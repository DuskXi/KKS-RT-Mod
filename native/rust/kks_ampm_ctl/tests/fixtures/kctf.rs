//! Reader of the fixture containers written by kp/liquid_offline/ampm_ref/ctl_scripts/gen_fixtures.py:
//! b"KCTF0001", u32 count, then per item u16 name length, name, u8 dtype (1 f32, 2 f64, 3 i32, 4 i64, 5 u8), u8 ndim,
//! ndim x u64 dims, the data (little endian, C order). Scalars are stored as 1-element arrays.

use std::collections::HashMap;

pub struct Arr {
    pub dtype: u8,
    pub dims: Vec<usize>,
    pub data: Vec<u8>,
}

pub struct Kctf {
    pub items: HashMap<String, Arr>,
}

fn rd<const N: usize>(b: &[u8], p: &mut usize) -> [u8; N] {
    let mut a = [0u8; N];
    a.copy_from_slice(&b[*p..*p + N]);
    *p += N;
    a
}

impl Kctf {
    pub fn load(path: &str) -> Kctf {
        let b = std::fs::read(path).unwrap_or_else(|e| panic!("cannot read {path}: {e}"));
        assert_eq!(&b[..8], b"KCTF0001", "{path}: not a fixture container");
        let mut p = 8;
        let n = u32::from_le_bytes(rd::<4>(&b, &mut p)) as usize;
        let mut items = HashMap::new();
        for _ in 0..n {
            let ln = u16::from_le_bytes(rd::<2>(&b, &mut p)) as usize;
            let name = String::from_utf8(b[p..p + ln].to_vec()).unwrap();
            p += ln;
            let dtype = b[p];
            let nd = b[p + 1] as usize;
            p += 2;
            let mut dims = Vec::with_capacity(nd);
            for _ in 0..nd {
                dims.push(u64::from_le_bytes(rd::<8>(&b, &mut p)) as usize);
            }
            let cnt: usize = dims.iter().product();
            let sz = match dtype {
                1 | 3 => 4,
                2 | 4 => 8,
                5 => 1,
                _ => panic!("{path}: dtype {dtype}"),
            };
            let data = b[p..p + cnt * sz].to_vec();
            p += cnt * sz;
            items.insert(name, Arr { dtype, dims, data });
        }
        Kctf { items }
    }

    pub fn has(&self, name: &str) -> bool {
        self.items.contains_key(name)
    }

    fn get(&self, name: &str) -> &Arr {
        self.items.get(name).unwrap_or_else(|| panic!("fixture item {name} missing"))
    }

    pub fn dims(&self, name: &str) -> Vec<usize> {
        self.get(name).dims.clone()
    }

    pub fn f32s(&self, name: &str) -> Vec<f32> {
        let a = self.get(name);
        assert_eq!(a.dtype, 1, "{name}: not f32");
        a.data.chunks_exact(4).map(|c| f32::from_le_bytes(c.try_into().unwrap())).collect()
    }

    pub fn f64s(&self, name: &str) -> Vec<f64> {
        let a = self.get(name);
        match a.dtype {
            2 => a.data.chunks_exact(8).map(|c| f64::from_le_bytes(c.try_into().unwrap())).collect(),
            1 => self.f32s(name).into_iter().map(|x| x as f64).collect(),
            3 => self.i32s(name).into_iter().map(|x| x as f64).collect(),
            4 => self.i64s(name).into_iter().map(|x| x as f64).collect(),
            5 => a.data.iter().map(|&x| x as f64).collect(),
            _ => unreachable!(),
        }
    }

    pub fn i32s(&self, name: &str) -> Vec<i32> {
        let a = self.get(name);
        match a.dtype {
            3 => a.data.chunks_exact(4).map(|c| i32::from_le_bytes(c.try_into().unwrap())).collect(),
            4 => self.i64s(name).into_iter().map(|x| x as i32).collect(),
            5 => a.data.iter().map(|&x| x as i32).collect(),
            d => panic!("{name}: dtype {d} is not an integer"),
        }
    }

    pub fn i64s(&self, name: &str) -> Vec<i64> {
        let a = self.get(name);
        assert_eq!(a.dtype, 4, "{name}: not i64");
        a.data.chunks_exact(8).map(|c| i64::from_le_bytes(c.try_into().unwrap())).collect()
    }

    pub fn bools(&self, name: &str) -> Vec<bool> {
        let a = self.get(name);
        assert_eq!(a.dtype, 5, "{name}: not u8");
        a.data.iter().map(|&x| x != 0).collect()
    }

    pub fn f64(&self, name: &str) -> f64 {
        self.f64s(name)[0]
    }

    pub fn i64(&self, name: &str) -> i64 {
        let a = self.get(name);
        match a.dtype {
            4 => self.i64s(name)[0],
            _ => self.f64(name) as i64,
        }
    }

    pub fn nt(&self, name: &str) -> [usize; 3] {
        let v = self.i64s(name);
        [v[0] as usize, v[1] as usize, v[2] as usize]
    }

    pub fn v3s(&self, name: &str) -> Vec<[f64; 3]> {
        self.f64s(name).chunks_exact(3).map(|c| [c[0], c[1], c[2]]).collect()
    }

    pub fn m3s(&self, name: &str) -> Vec<[[f64; 3]; 3]> {
        self.f64s(name)
            .chunks_exact(9)
            .map(|c| [[c[0], c[1], c[2]], [c[3], c[4], c[5]], [c[6], c[7], c[8]]])
            .collect()
    }
}
