//! P1, the wetness atlas' layout: which mesh has which rectangle (shelf packing on 16-texel tiles), and the tables the
//! shaders and Unity read from it. Plain logic; the GPU side (the texture both devices share, the commands) is in system.rs.

use std::collections::{HashMap, HashSet};

use crate::gpu::{AtlasTier, ATLAS_TIERS, MAX_RECTS, RECT_TILE, RECT_UV_COVER};

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Rect {
    pub x: u32,
    pub y: u32,
    pub w: u32,
    pub h: u32,
    pub texels_per_metre: f32,
    pub uv_set: u32,
    pub profile: u32,
    pub index: u32,
    pub seen: u64,
}

#[derive(Clone, Copy, Debug, Default)]
struct Shelf {
    y: u32,
    height: u32,
    used: u32,
}

/// A geometry record of the frame as the packing sees it
#[derive(Clone, Copy, Debug)]
pub struct MeshUse {
    pub mesh: i32,
    /// the rays have positions and uvs for it (a descriptor slot and the record's kind bit 4)
    pub traced: bool,
    pub room: bool,
    /// its uv1 (lightmap coordinates, unique) is in the bridge's tables
    pub uv1: bool,
    /// how much of its uv square its triangles cover (RECT_UV_COVER when not known), and its rectangle's side against
    /// the plain rule's (1: the plain rule; lq_set_mesh_density)
    pub cover: f32,
    pub scale: f32,
}

pub struct Packer {
    pub tier: usize,
    pub rects: HashMap<i32, Rect>,
    shelves: Vec<Shelf>,
    shelf_top: u32,
    pub next_rect: u32,
    density_scale: f32,
    /// set when the rectangles move: the atlas starts dry (cleared), the tile map is made again, Unity's copy is stale
    pub clear: bool,
    pub tile_map_dirty: bool,
    pub repacked: bool,
    /// (2026-12-14) the atlas holds liquid: nothing is packed again (that clears it - films still wet came back as dry
    /// traces, a white veil on her skin when the room's meshes asked mid-scene, renders 20261214_211224); a newcomer that
    /// does not fit gets a smaller rectangle, or none
    pub keep: bool,
    left_out: HashSet<i32>,
}

impl Default for Packer {
    fn default() -> Packer {
        Packer {
            tier: 0,
            rects: HashMap::new(),
            shelves: Vec::new(),
            shelf_top: 0,
            next_rect: 0,
            density_scale: 1.0,
            clear: false,
            tile_map_dirty: false,
            repacked: false,
            keep: false,
            left_out: HashSet::new(),
        }
    }
}

impl Packer {
    fn tier(&self) -> &AtlasTier {
        &ATLAS_TIERS[self.tier]
    }

    /// Every rectangle gone (a new atlas, or none); the density scale is kept
    pub fn reset(&mut self) {
        self.rects.clear();
        self.shelves.clear();
        self.shelf_top = 0;
        self.next_rect = 0;
    }

    /// The rectangle's side (texels, on 16-texel tiles) for a surface of this area at this density, and the density it gets
    pub fn rect_side(&self, area: f32, texels_per_metre: f32) -> (u32, f32) {
        self.rect_side_of(area, texels_per_metre, RECT_UV_COVER, 1.0)
    }

    /// (2026-12-14) with the mesh's own measure: `scale` x the plain rule's side (a mesh whose uv islands are small in
    /// their square, or stretched over part of it, had texels of 8 mm there: her top's wet patch was 10 texels wide), and
    /// the mean density by what its triangles really cover
    pub fn rect_side_of(&self, area: f32, texels_per_metre: f32, cover: f32, scale: f32) -> (u32, f32) {
        let tier = self.tier();
        let side = (area.max(1e-6) / RECT_UV_COVER).sqrt() * texels_per_metre * scale.clamp(0.01, 4.0);
        let n = ((side / RECT_TILE as f32).ceil() as u32 * RECT_TILE).clamp(2 * RECT_TILE, tier.max_side);
        (n, n as f32 * (cover.clamp(0.01, 1.0) / area.max(1e-6)).sqrt())
    }

    /// Shelf packing on 16-texel tiles; None when the atlas has no room left
    fn place(&mut self, side: u32) -> Option<(u32, u32)> {
        let size = self.tier().size;
        for shelf in &mut self.shelves {
            if shelf.height >= side && shelf.used + side <= size {
                let at = (shelf.used, shelf.y);
                shelf.used += side;
                return Some(at);
            }
        }
        if self.shelf_top + side > size {
            return None;
        }
        self.shelves.push(Shelf { y: self.shelf_top, height: side, used: side });
        let at = (0, self.shelf_top);
        self.shelf_top += side;
        Some(at)
    }

    fn add(&mut self, mesh: i32, side: u32, x: u32, y: u32, density: f32, uv_set: u32, frame: u64) {
        let rect = Rect { x, y, w: side, h: side, texels_per_metre: density, uv_set, profile: 0, index: self.next_rect, seen: frame };
        self.next_rect += 1;
        self.rects.insert(mesh, rect);
    }

    /// Who has a rectangle: every character mesh the rays have positions and uvs for, and the room meshes the liquid
    /// reached (`requested`, emptied here). New ones go into the free space; when it runs out everything is packed again,
    /// smaller (the atlas starts dry then: rare, a new scene's meshes). `area(r)`: record r's mesh's surface area (m2).
    /// None: nothing new wanted a rectangle (nothing changed); Some(a line for the log when it packed again).
    pub fn allocate(
        &mut self,
        meshes: &[MeshUse],
        frame: u64,
        requested: &mut HashSet<i32>,
        area: &mut dyn FnMut(usize) -> f32,
    ) -> Option<Option<String>> {
        struct Want {
            mesh: i32,
            area: f32,
            uv_set: u32,
            cover: f32,
            scale: f32,
        }
        let mut wants = Vec::new();
        let mut present = HashSet::new();
        for (r, m) in meshes.iter().enumerate() {
            if m.mesh == 0 || !m.traced || !present.insert(m.mesh) {
                continue;
            }
            if let Some(has) = self.rects.get_mut(&m.mesh) {
                has.seen = frame;
                continue;
            }
            if m.room && !requested.contains(&m.mesh) {
                continue;
            }
            let a = area(r);
            if a > 1e-5 && a < 1e5 {
                wants.push(Want { mesh: m.mesh, area: a, uv_set: u32::from(m.room && m.uv1), cover: m.cover, scale: m.scale });
            }
        }
        requested.clear();
        if wants.is_empty() {
            return None;
        }
        let density = self.tier().texels_per_metre * self.density_scale;
        let mut repack = false;
        let mut smaller: Vec<String> = Vec::new();
        for w in &wants {
            let (mut side, mut actual) = self.rect_side_of(w.area, density, w.cover, w.scale);
            let mut at = if self.next_rect < MAX_RECTS { self.place(side) } else { None };
            if at.is_none() && self.keep && self.next_rect < MAX_RECTS {
                // the atlas is wet: this one smaller, down to the smallest
                let full = side;
                let mut scale = w.scale;
                while at.is_none() && side > 2 * RECT_TILE {
                    scale *= 0.5;
                    let (s, a) = self.rect_side_of(w.area, density, w.cover, scale.max(1e-3));
                    if s >= side {
                        break;
                    }
                    side = s;
                    actual = a;
                    at = self.place(side);
                }
                if at.is_some() {
                    smaller.push(format!("{} at {side} texels (for {full})", w.mesh));
                }
            }
            if at.is_none() && self.keep {
                if self.left_out.insert(w.mesh) {
                    smaller.push(format!("{} left out", w.mesh));
                }
                continue;
            }
            let Some((x, y)) = at else {
                repack = true;
                break;
            };
            self.add(w.mesh, side, x, y, actual, w.uv_set, frame);
            self.tile_map_dirty = true;
        }
        if !repack {
            return Some(if smaller.is_empty() {
                None
            } else {
                Some(format!("liquid: the wetness atlas holds liquid and is not packed again: {}", smaller.join(", ")))
            });
        }
        self.left_out.clear();
        // everything present again, the new ones too, at a density that fits (the atlas starts dry)
        let mut all: Vec<(i32, f32, u32, f32, f32)> = Vec::new(); // mesh, area, uv set, cover, scale
        let mut added = HashSet::new();
        for (r, m) in meshes.iter().enumerate() {
            if m.mesh == 0 || !m.traced || added.contains(&m.mesh) {
                continue;
            }
            let had = self.rects.contains_key(&m.mesh);
            let wanted = wants.iter().any(|w| w.mesh == m.mesh);
            if !had && !wanted {
                continue;
            }
            let a = area(r);
            if a > 1e-5 && a < 1e5 {
                added.insert(m.mesh);
                all.push((m.mesh, a, u32::from(m.room && m.uv1), m.cover, m.scale));
            }
        }
        let tier = *self.tier();
        let texels: f64 = all.iter().map(|a| f64::from(a.1 / RECT_UV_COVER * a.4 * a.4 * tier.texels_per_metre * tier.texels_per_metre)).sum();
        let room = 0.85 * f64::from(tier.size) * f64::from(tier.size);
        self.density_scale = if texels > room { (room / texels).sqrt() as f32 } else { 1.0 };
        all.sort_by(|a, b| (b.1 * b.4 * b.4).total_cmp(&(a.1 * a.4 * a.4)));
        let mut placed = false;
        for attempt in 0..6 {
            if attempt > 0 {
                self.density_scale *= 0.9;
            }
            self.reset();
            placed = true;
            for &(mesh, a, uv_set, cover, scale) in &all {
                let (side, actual) = self.rect_side_of(a, tier.texels_per_metre * self.density_scale, cover, scale);
                let at = if self.next_rect < MAX_RECTS { self.place(side) } else { None };
                let Some((x, y)) = at else {
                    placed = false;
                    break;
                };
                self.add(mesh, side, x, y, actual, uv_set, frame);
            }
            if placed {
                break;
            }
        }
        self.clear = true;
        self.tile_map_dirty = true;
        self.repacked = true;
        Some(Some(format!(
            "liquid: wetness atlas packed again: {} rectangles at {:.0}% of the tier's density{}",
            self.rects.len(),
            100.0 * self.density_scale,
            if placed { "" } else { " (some meshes left out)" }
        )))
    }

    /// Rects in Liquid.hlsl: 2 float4 per rectangle index, (x0, y0, w, h) texels; (texels per metre, uv set, profile, the mesh's
    /// id as bits: P1b finds the mesh's pose from it)
    pub fn rect_table(&self) -> Vec<f32> {
        let mut data = vec![0.0f32; MAX_RECTS as usize * 8];
        for (mesh, r) in &self.rects {
            if r.index >= MAX_RECTS {
                continue;
            }
            let d = &mut data[r.index as usize * 8..r.index as usize * 8 + 8];
            d.copy_from_slice(&[
                r.x as f32,
                r.y as f32,
                r.w as f32,
                r.h as f32,
                r.texels_per_metre,
                r.uv_set as f32,
                r.profile as f32,
                f32::from_bits(*mesh as u32),
            ]);
        }
        data
    }

    /// Per geometry record its mesh's rectangle (as Unity's _KKSU_WetRect), uv set, the atlas' encoding, the record's
    /// wetting profile: what a ray-traced hit needs to read the atlas there (2 float4 a record)
    pub fn wet_records(&self, meshes: &[i32]) -> Vec<f32> {
        let tier = self.tier();
        let size = tier.size as f32;
        let mut data = vec![0.0f32; meshes.len().max(1) * 8];
        for (r, mesh) in meshes.iter().enumerate() {
            let Some(rect) = (if *mesh != 0 { self.rects.get(mesh) } else { None }) else {
                continue;
            };
            data[r * 8..r * 8 + 7].copy_from_slice(&[
                rect.w as f32 / size,
                rect.h as f32 / size,
                rect.x as f32 / size,
                rect.y as f32 / size,
                rect.uv_set as f32,
                tier.encoding,
                rect.profile as f32,
            ]);
        }
        data
    }

    /// Which rectangle each 16 x 16 tile belongs to (+ 1; 0 none)
    pub fn tile_map(&self) -> Vec<u32> {
        let tiles = self.tier().size / RECT_TILE;
        let mut map = vec![0u32; tiles as usize * tiles as usize];
        for r in self.rects.values() {
            for ty in r.y / RECT_TILE..((r.y + r.h) / RECT_TILE).min(tiles) {
                for tx in r.x / RECT_TILE..((r.x + r.w) / RECT_TILE).min(tiles) {
                    map[ty as usize * tiles as usize + tx as usize] = r.index + 1;
                }
            }
        }
        map
    }

    /// The rectangles for Unity: mesh ids, uv scale (x y) and offset (z w) in the atlas, uv sets
    pub fn published(&self) -> (Vec<i32>, Vec<f32>, Vec<i32>) {
        let size = self.tier().size as f32;
        let mut ids = Vec::with_capacity(self.rects.len());
        let mut st = Vec::with_capacity(self.rects.len() * 4);
        let mut uv_sets = Vec::with_capacity(self.rects.len());
        for (mesh, r) in &self.rects {
            ids.push(*mesh);
            st.extend_from_slice(&[r.w as f32 / size, r.h as f32 / size, r.x as f32 / size, r.y as f32 / size]);
            uv_sets.push(r.uv_set as i32);
        }
        (ids, st, uv_sets)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn character(mesh: i32) -> MeshUse {
        MeshUse { mesh, traced: true, room: false, uv1: false, cover: RECT_UV_COVER, scale: 1.0 }
    }

    fn overlap(a: &Rect, b: &Rect) -> bool {
        a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h
    }

    #[test]
    fn sides_are_on_tiles_and_capped() {
        let p = Packer { tier: 2, ..Packer::default() };
        let (side, density) = p.rect_side(0.5, 500.0);
        assert_eq!(side % RECT_TILE, 0);
        assert!(side >= 2 * RECT_TILE && side <= 512);
        assert!((density - side as f32 * (RECT_UV_COVER / 0.5).sqrt()).abs() < 1e-3);
        assert_eq!(p.rect_side(1e4, 500.0).0, 512); // the tier's largest
        assert_eq!(p.rect_side(1e-9, 500.0).0, 32); // the smallest
    }

    #[test]
    fn characters_get_rectangles_rooms_only_when_asked() {
        let mut p = Packer { tier: 2, ..Packer::default() };
        let meshes = [character(1), character(2), character(1), MeshUse { mesh: 3, traced: true, room: true, uv1: true, cover: RECT_UV_COVER, scale: 1.0 },
                      MeshUse { mesh: 4, traced: false, room: false, uv1: false, cover: RECT_UV_COVER, scale: 1.0 }];
        let mut requested = HashSet::new();
        assert_eq!(p.allocate(&meshes, 1, &mut requested, &mut |_| 0.2), Some(None));
        assert_eq!(p.rects.len(), 2); // 1 and 2; not the room mesh, not the untraced one
        requested.insert(3);
        p.allocate(&meshes, 2, &mut requested, &mut |_| 0.2);
        assert!(requested.is_empty());
        assert_eq!(p.rects[&3].uv_set, 1);
        assert_eq!(p.rects[&1].seen, 2);
        let rects: Vec<&Rect> = p.rects.values().collect();
        for i in 0..rects.len() {
            for j in 0..i {
                assert!(!overlap(rects[i], rects[j]));
            }
        }
        // the tile map marks each rectangle's tiles with its index + 1
        let map = p.tile_map();
        let tiles = ATLAS_TIERS[2].size / RECT_TILE;
        let r = p.rects[&2];
        assert_eq!(map[(r.y / RECT_TILE * tiles + r.x / RECT_TILE) as usize], r.index + 1);
    }

    #[test]
    fn a_full_atlas_packs_again_smaller() {
        let mut p = Packer { tier: 2, ..Packer::default() };
        // 40 meshes of 2 m2 at 500 texels a metre: 40 x 512^2 texels, far more than a 2048^2 atlas holds
        let meshes: Vec<MeshUse> = (1..=40).map(character).collect();
        let line = p.allocate(&meshes, 1, &mut HashSet::new(), &mut |_| 2.0);
        assert!(line.flatten().unwrap().contains("packed again"));
        assert!(p.clear && p.repacked);
        assert_eq!(p.rects.len(), 40);
        let size = ATLAS_TIERS[2].size;
        let rects: Vec<&Rect> = p.rects.values().collect();
        for (i, a) in rects.iter().enumerate() {
            assert!(a.x + a.w <= size && a.y + a.h <= size);
            for b in &rects[..i] {
                assert!(!overlap(a, b));
            }
        }
        // nothing new: nothing changes
        p.repacked = false;
        assert_eq!(p.allocate(&meshes, 2, &mut HashSet::new(), &mut |_| 2.0), None);
        assert!(!p.repacked);
    }
}
