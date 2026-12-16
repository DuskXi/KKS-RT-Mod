// KKS RT Bridge 0.10.82 (stage 2, hair): which way a hair's fibres run in its texture, texture island by texture island, for
// the procedural strands (KKSUHairStrands.cginc KKSU_FibreWay reads it from the mesh's uv3).
//
// The rule (2026-11-03, after strands drew stripes across 黍's hair and 0.10.80 had to leave them off there): only a general
// algorithm, nothing set per card. Everything here comes from the card's own mesh and texture, the same for every card:
//
// - A texture island is a piece of the mesh connected in its texture coordinates (uv0): usually one lock or one card. An atlas
//   may hold its locks turned any way (黍's has some turned a quarter), so each island gets its own way; one way per material
//   (0.10.79 - 0.10.81) either drew across the turned ones or had to give up on the whole material.
// - Its painted lines: the structure tensor of the texture's fine luminance (the texture blitted to 512 x 512, minus a 5 x 5
//   blur: strands are narrow, a painted highlight band or shading is broad), summed over the island. Each texel with a line
//   counts about the same (its gradient's direction, its strength saturating at the texture's mean), so the few strong edges
//   of a highlight band do not outweigh many faint strands (忍冬's crown in 0.10.79). The lines run across the strongest
//   change: the fibres at right angles to the tensor's main direction; how one-way the island's lines are: its coherence.
// - The angel ring's coordinates, only where the card's own shader draws an angel ring from them (Koikatsu's hair shaders;
//   a rip's uv1 may be anything, a lightmap's): the gloss band lies across the fibres and slides along uv1.y, so on the surface
//   the fibres run up uv1.y's slope. Per triangle that slope on the surface (through uv0's metric), its angle measured in uv0
//   scaled to lengths on the hair (|dP/du|, |dP/dv|): a texture stretched nine times along its locks turned a 5 degree slant
//   on the hair into 38 degrees in uv0 and no island looked one-way (the first try of 0.10.82). The island's ring says when
//   it covers half its area and 85 % of that lies within 25 degrees of the island's way (0.10.80's rule per material, vanilla
//   hair 95 - 100 %). A triangle whose uv1 runs parallel to uv0 on both axes (a copy, scaled, moved or flipped) says only
//   "along v" and weakly: the game slides the ring along v there, which looks right only if v runs along the fibres, so the
//   author meant it - unless they did not care (黍's bangs: uv1 = uv0 with uv0 at a slant, stripes across). Most of
//   Koikatsu's own hair is such a copy (the first try of 0.10.82 took it as no say and left almost all hair bare).
// - Its shape: a lock's island lies long along its fibres on the hair (its area's long axis, uv0 scaled to lengths on the
//   hair, at least twice its width). Alone it says nothing (a fringe's island may lie long across the forehead); with the
//   copied ring's "along v" within 25 degrees it does (黍's slanted bangs and a piece turned in an atlas fail it).
// - Strands are drawn on an island when its lines and its ring agree (within 25 degrees on the hair), or when only one of
//   them speaks and is clear (lines coherence 0.6, the ring's 85 %); where they disagree, none.
// - An island with no say of its own (Koikatsu's own hair textures are painted shading without strand lines; a lock with no
//   usable uv1) takes its material's way when the islands that do say agree on one (their uv0 ways within a coherence of
//   0.95, over half the material), unless it lies long across that way (a piece turned in an atlas): so a material keeps the
//   strands it had with one way per material (0.10.80) where its islands give no reason against it. Otherwise none: the
//   card's own look there (a crown whose locks fan out, a flat texture without a ring).
// A picture of the decisions (the texture with each island in its colour, as debug view 21) goes into BepInEx\hairdump when
// that folder exists.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class HairFibres
    {
        internal const int Size = 512;
        // uv3.z on the vertices the plugin wrote (KKSUHairStrands.cginc KKSU_FibreFromUv3): a mesh's own uv3 is never read as a way
        internal const float Mark = 0.6180339f;

        // decisions' limits (constants of the method, the same for every card)
        private const float AgreeDegrees = 25f, LinesAlone = 0.6f, LinesSay = 0.25f, LinesClear = 0.5f, RingWithin = 0.85f,
                            MaterialCoherence = 0.95f, TurnedDegrees = 30f, TurnedElongation = 2f, Elongated = 2f;

        // what a texture's lines say per texel: their direction tensor (each line texel about equally), solid and lined texels
        internal sealed class Lines
        {
            public float[] Xx, Yy, Xy;
            public bool[] Solid, Lined;
            public float[] Luma;
        }

        internal static Lines Read(Texture main)
        {
            RenderTexture rt = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            RenderTexture previous = RenderTexture.active;
            Graphics.Blit(main, rt);
            RenderTexture.active = rt;
            var read = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
            read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0, false);
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
            Color32[] p = read.GetPixels32();
            UnityEngine.Object.Destroy(read);

            int n = Size * Size;
            var lines = new Lines { Xx = new float[n], Yy = new float[n], Xy = new float[n], Solid = new bool[n], Lined = new bool[n], Luma = new float[n] };
            float[] l = lines.Luma;
            for (int i = 0; i < n; i++)
            {
                l[i] = (0.2126f * p[i].r + 0.7152f * p[i].g + 0.0722f * p[i].b) / 255f;
                lines.Solid[i] = p[i].a >= 128;
            }
            // the fine part: minus a 5 x 5 box blur (wrapping: hair textures tile)
            float[] row = new float[n], fine = new float[n];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    float s = 0f;
                    for (int k = -2; k <= 2; k++)
                        s += l[y * Size + ((x + k) & (Size - 1))];
                    row[y * Size + x] = s / 5f;
                }
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    float s = 0f;
                    for (int k = -2; k <= 2; k++)
                        s += row[((y + k) & (Size - 1)) * Size + x];
                    fine[y * Size + x] = l[y * Size + x] - s / 5f;
                }
            // gradients (central, wrapping) where the texel and its four neighbours are solid (a cut-out's edge is no line)
            float[] gx = new float[n], gy = new float[n], m = new float[n];
            bool[] alpha = (bool[])lines.Solid.Clone();
            double sum = 0.0;
            int count = 0;
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    int i = y * Size + x;
                    int xl = y * Size + ((x - 1) & (Size - 1)), xr = y * Size + ((x + 1) & (Size - 1));
                    int yd = ((y - 1) & (Size - 1)) * Size + x, yu = ((y + 1) & (Size - 1)) * Size + x;
                    if (!(alpha[i] && alpha[xl] && alpha[xr] && alpha[yd] && alpha[yu]))
                    {
                        lines.Solid[i] = false;
                        continue;
                    }
                    gx[i] = 0.5f * (fine[xr] - fine[xl]);
                    gy[i] = 0.5f * (fine[yu] - fine[yd]);
                    m[i] = Mathf.Sqrt(gx[i] * gx[i] + gy[i] * gy[i]);
                    sum += m[i];
                    count++;
                }
            float mean = count > 0 ? (float)(sum / count) : 0f;
            // a line: above the texture's own mean change and above 1/400 (a 0.6 / 255 step: a compression's noise is not one)
            float floor = Mathf.Max(mean, 0.0025f);
            for (int i = 0; i < n; i++)
            {
                if (!lines.Solid[i] || m[i] <= 1e-6f)
                    continue;
                float w = m[i] / (m[i] + floor); // saturating: every line texel about the same
                float cx = gx[i] / m[i], cy = gy[i] / m[i];
                lines.Xx[i] = w * cx * cx;
                lines.Yy[i] = w * cy * cy;
                lines.Xy[i] = w * cx * cy;
                lines.Lined[i] = m[i] >= floor;
            }
            return lines;
        }

        internal struct Island
        {
            public double Txx, Tyy, Txy, Solid, Lined; // the texture's lines (sample weights: texture area)
            public double Uxx, Uyy, Uxy, RingArea, CopyArea, Area, RingWithin; // the ring's slope on the hair (weights: surface area)
            public double Su, Sv; // area-weighted |dP/du|, |dP/dv|: lengths on the hair per unit of u and of v
            public double Mw, Mu, Mv, Muu, Mvv, Muv; // its shape in uv0 (area-weighted moments of its triangles' centres)
            public float Way;      // radians in uv0, from u towards v; NaN: none
            public string Verdict;
            public float LinesCoherence, RingShare, LinesWay, RingWay; // RingWay: on the hair (uv0 scaled to lengths)
            public float LongWay, Elongation; // its shape on the hair: the long axis, how many times longer than wide
        }

        internal sealed class Result
        {
            public string MaterialWay = "none";
            public int Islands, WithStrands;
            public double AreaWithStrands, Area;
            public readonly Dictionary<string, int> Verdicts = new Dictionary<string, int>();
            public string Largest = "";
        }

        // one submesh's triangles: the fibres' way into fibre[] (a unit vector in uv0 per vertex, zero where none)
        // ring: whether the card's own shader draws an angel ring from uv1 (Koikatsu's hair shaders)
        internal static Result Measure(List<Vector3> vertices, List<Vector2> uv0, List<Vector2> uv1, bool ring, int[] triangles, Lines lines,
                                       Vector2[] fibre, string dumpPath)
        {
            bool haveRing = ring && uv1 != null && uv1.Count == uv0.Count;
            // texture islands: vertices joined where they share a texture coordinate
            var keyIds = new Dictionary<long, int>();
            var parent = new List<int>();
            int[] vertexId = new int[uv0.Count];
            for (int v = 0; v < vertexId.Length; v++)
                vertexId[v] = -1;
            foreach (int v in triangles)
            {
                if (vertexId[v] >= 0)
                    continue;
                long key = ((long)Mathf.RoundToInt(uv0[v].x * 65536f) << 32) ^ (uint)Mathf.RoundToInt(uv0[v].y * 65536f);
                if (!keyIds.TryGetValue(key, out int id))
                {
                    id = parent.Count;
                    keyIds[key] = id;
                    parent.Add(id);
                }
                vertexId[v] = id;
            }
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                Union(parent, vertexId[triangles[t]], vertexId[triangles[t + 1]]);
                Union(parent, vertexId[triangles[t]], vertexId[triangles[t + 2]]);
            }
            var islandOf = new Dictionary<int, int>();
            var islands = new List<Island>();
            int[] triIsland = new int[triangles.Length / 3];
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                int root = Find(parent, vertexId[triangles[t]]);
                if (!islandOf.TryGetValue(root, out int k))
                {
                    k = islands.Count;
                    islandOf[root] = k;
                    islands.Add(new Island());
                }
                triIsland[t / 3] = k;
            }

            Island[] acc = islands.ToArray();
            float[] triRing = new float[triangles.Length / 3];
            double[] triArea = new double[triangles.Length / 3];
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                int i0 = triangles[t], i1 = triangles[t + 1], i2 = triangles[t + 2];
                ref Island isl = ref acc[triIsland[t / 3]];
                triRing[t / 3] = float.NaN;
                Vector3 e1 = vertices[i1] - vertices[i0], e2 = vertices[i2] - vertices[i0];
                double area = Vector3.Cross(e1, e2).magnitude * 0.5;
                triArea[t / 3] = area;
                isl.Area += area;
                Vector2 d1 = uv0[i1] - uv0[i0], d2 = uv0[i2] - uv0[i0];
                Vector2 centre = (uv0[i0] + uv0[i1] + uv0[i2]) / 3f;
                isl.Mw += area;
                isl.Mu += area * centre.x;
                isl.Mv += area * centre.y;
                isl.Muu += area * centre.x * centre.x;
                isl.Mvv += area * centre.y * centre.y;
                isl.Muv += area * centre.x * centre.y;
                float det0 = d1.x * d2.y - d2.x * d1.y;
                if (Mathf.Abs(det0) < 1e-12f)
                    continue;
                float inv0 = 1f / det0;
                Vector3 pu = (e1 * d2.y - e2 * d1.y) * inv0, pv = (e2 * d1.x - e1 * d2.x) * inv0; // dP/du, dP/dv
                float lu = pu.magnitude, lv = pv.magnitude;
                isl.Su += area * lu;
                isl.Sv += area * lv;
                // the texture's lines under the triangle: about one sample per two texels (at most 48), each the texture area it stands for
                float uvArea = Mathf.Abs(det0) * 0.5f;
                int samples = lines == null ? 0 : Mathf.Clamp((int)(uvArea * Size * Size * 0.5f), 1, 48);
                double weight = uvArea / samples;
                for (int s = 0; s < samples; s++)
                {
                    float r1 = (s + 0.5f) / samples, r2 = Frac(s * 0.618034f + 0.5f);
                    float sq = Mathf.Sqrt(r1);
                    Vector2 uv = uv0[i0] + d1 * (sq * (1f - r2)) + d2 * (sq * r2);
                    int x = (int)(Frac(uv.x) * Size) & (Size - 1), y = (int)(Frac(uv.y) * Size) & (Size - 1);
                    int i = y * Size + x;
                    if (!lines.Solid[i])
                        continue;
                    isl.Solid += weight;
                    if (lines.Lined[i])
                        isl.Lined += weight;
                    isl.Txx += weight * lines.Xx[i];
                    isl.Tyy += weight * lines.Yy[i];
                    isl.Txy += weight * lines.Xy[i];
                }
                if (!haveRing || lu <= 1e-12f || lv <= 1e-12f)
                    continue;
                Vector2 f1 = uv1[i1] - uv1[i0], f2 = uv1[i2] - uv1[i0];
                // uv1 parallel to uv0 on both axes (a copy: scaled, moved, flipped): no say (0.10.80's test)
                float det1 = f1.x * f2.y - f2.x * f1.y;
                if (Mathf.Abs(det1) > 1e-12f)
                {
                    Vector3 pu1 = (e1 * f2.y - e2 * f1.y) / det1, pv1 = (e2 * f1.x - e1 * f2.x) / det1;
                    if (Mathf.Abs(Vector3.Dot(pv.normalized, pv1.normalized)) > 0.999f && Mathf.Abs(Vector3.Dot(pu.normalized, pu1.normalized)) > 0.999f)
                    {
                        isl.CopyArea += area;
                        continue;
                    }
                }
                // uv1.y's slope in uv0 (m10, m11); on the surface its steepest way (through the metric), back in uv0: (a, b)
                float m10 = (f1.y * d2.y - f2.y * d1.y) * inv0, m11 = (f2.y * d1.x - f1.y * d2.x) * inv0;
                if (Mathf.Abs(m10) + Mathf.Abs(m11) < 1e-9f)
                    continue; // uv1.y flat here
                double g00 = Vector3.Dot(pu, pu), g01 = Vector3.Dot(pu, pv), g11 = Vector3.Dot(pv, pv);
                double gdet = g00 * g11 - g01 * g01;
                if (gdet <= 1e-20)
                    continue;
                double a = (g11 * m10 - g01 * m11) / gdet, b = (-g01 * m10 + g00 * m11) / gdet;
                // its angle on the hair: uv0 scaled to lengths on the surface
                double an = a * lu, bn = b * lv, len = Math.Sqrt(an * an + bn * bn);
                if (len <= 1e-12)
                    continue;
                an /= len;
                bn /= len;
                triRing[t / 3] = (float)Math.Atan2(bn, an);
                isl.RingArea += area;
                isl.Uxx += area * an * an;
                isl.Uyy += area * bn * bn;
                isl.Uxy += area * an * bn;
            }
            for (int k = 0; k < acc.Length; k++)
            {
                acc[k].Su = acc[k].Area > 0.0 ? acc[k].Su / acc[k].Area : 1.0;
                acc[k].Sv = acc[k].Area > 0.0 ? acc[k].Sv / acc[k].Area : 1.0;
                acc[k].RingWay = (float)(0.5 * Math.Atan2(2.0 * acc[k].Uxy, acc[k].Uxx - acc[k].Uyy));
            }
            // how much of each island's ring lies within 25 degrees of its way on the hair
            for (int t = 0; t < triRing.Length; t++)
                if (!float.IsNaN(triRing[t]))
                {
                    ref Island isl = ref acc[triIsland[t]];
                    if (AxisApartDegrees(triRing[t], isl.RingWay) <= AgreeDegrees)
                        isl.RingWithin += triArea[t];
                }

            var result = new Result { Islands = acc.Length };
            for (int k = 0; k < acc.Length; k++)
            {
                ref Island isl = ref acc[k];
                // its shape on the hair: the long axis of its area (its triangles' centres in uv0, scaled to lengths)
                double mu = isl.Mu / Math.Max(isl.Mw, 1e-20), mv = isl.Mv / Math.Max(isl.Mw, 1e-20);
                double cuu = (isl.Muu / Math.Max(isl.Mw, 1e-20) - mu * mu) * isl.Su * isl.Su;
                double cvv = (isl.Mvv / Math.Max(isl.Mw, 1e-20) - mv * mv) * isl.Sv * isl.Sv;
                double cuv = (isl.Muv / Math.Max(isl.Mw, 1e-20) - mu * mv) * isl.Su * isl.Sv;
                double half = Math.Sqrt((cuu - cvv) * (cuu - cvv) / 4.0 + cuv * cuv), mean = (cuu + cvv) / 2.0;
                isl.Elongation = (float)Math.Sqrt(Math.Max(mean + half, 0.0) / Math.Max(mean - half, 1e-20));
                isl.LongWay = (float)(0.5 * Math.Atan2(2.0 * cuv, cuu - cvv));
            }
            for (int k = 0; k < acc.Length; k++)
            {
                ref Island isl = ref acc[k];
                isl.Way = float.NaN;
                // the lines (in uv0): the main direction of change, the fibres at right angles to it; on the hair for comparing
                double tr = isl.Txx + isl.Tyy;
                bool linesThere = isl.Solid > 0.0 && isl.Lined >= 0.2 * isl.Solid && isl.Solid * Size * Size >= 32.0 && tr > 0.0;
                isl.LinesCoherence = linesThere ? (float)(Math.Sqrt((isl.Txx - isl.Tyy) * (isl.Txx - isl.Tyy) + 4.0 * isl.Txy * isl.Txy) / tr) : 0f;
                isl.LinesWay = (float)(0.5 * Math.Atan2(2.0 * isl.Txy, isl.Txx - isl.Tyy) + Math.PI * 0.5);
                float linesOnHair = (float)Math.Atan2(Math.Sin(isl.LinesWay) * isl.Sv, Math.Cos(isl.LinesWay) * isl.Su);
                isl.RingShare = isl.RingArea > 0.0 ? (float)(isl.RingWithin / isl.RingArea) : 0f;
                bool linesSay = isl.LinesCoherence >= LinesSay;
                bool ringSays = isl.RingArea >= 0.5 * isl.Area && isl.RingShare >= RingWithin;
                float ringInUv = FromHair(isl.RingWay, isl.Su, isl.Sv);
                if (linesSay && ringSays)
                {
                    if (AxisApartDegrees(linesOnHair, isl.RingWay) <= AgreeDegrees)
                    {
                        isl.Way = isl.LinesCoherence >= LinesClear ? isl.LinesWay : ringInUv;
                        isl.Verdict = "lines and ring agree";
                    }
                    else if (isl.LinesCoherence >= LinesClear)
                        isl.Verdict = "lines and ring disagree";
                    else if (isl.Elongation >= Elongated && AxisApartDegrees(isl.RingWay, isl.LongWay) > AgreeDegrees)
                        isl.Verdict = "ring and shape disagree";
                    else
                    {
                        isl.Way = ringInUv;
                        isl.Verdict = "ring (lines unclear)";
                    }
                }
                // the ring alone against a clearly long island's shape: off (uv1.y is often the height on the head, the angel
                // ring a band round it: along the fibres only where the hair hangs; cf_hair_f_13's thin locks lying sideways got
                // strands 30 degrees across them, hs12, 0.10.82's survey)
                else if (ringSays && isl.Elongation >= Elongated && AxisApartDegrees(isl.RingWay, isl.LongWay) > AgreeDegrees)
                    isl.Verdict = "ring and shape disagree";
                else if (ringSays)
                {
                    isl.Way = ringInUv;
                    isl.Verdict = "ring";
                }
                else if (linesThere && isl.LinesCoherence >= LinesAlone)
                {
                    isl.Way = isl.LinesWay;
                    isl.Verdict = "lines";
                }
                else if (isl.CopyArea >= 0.5 * isl.Area && isl.Elongation >= Elongated && AxisApartDegrees(isl.LongWay, (float)(Math.PI * 0.5)) <= AgreeDegrees &&
                         !(linesSay && AxisApartDegrees(linesOnHair, (float)(Math.PI * 0.5)) > AgreeDegrees))
                {
                    isl.Way = (float)(Math.PI * 0.5); // v
                    isl.Verdict = "copied ring and shape agree";
                }
                else
                    isl.Verdict = isl.CopyArea >= 0.5 * isl.Area ? "unclear (uv1 a copy of uv0)" : "unclear";
                result.Area += isl.Area;
            }
            // the material's way, where the islands that say agree on one; given to those with no say that do not lie across it
            double wTotal = 0.0, wxx = 0.0, wyy = 0.0, wxy = 0.0;
            foreach (Island isl in acc)
                if (!float.IsNaN(isl.Way))
                {
                    double cx = Math.Cos(isl.Way), cy = Math.Sin(isl.Way);
                    wTotal += isl.Area;
                    wxx += isl.Area * cx * cx;
                    wyy += isl.Area * cy * cy;
                    wxy += isl.Area * cx * cy;
                }
            double wtr = wxx + wyy;
            float materialCoherence = wtr > 0.0 ? (float)(Math.Sqrt((wxx - wyy) * (wxx - wyy) + 4.0 * wxy * wxy) / wtr) : 0f;
            float materialWay = (float)(0.5 * Math.Atan2(2.0 * wxy, wxx - wyy));
            result.MaterialWay = wTotal >= 0.5 * result.Area && materialCoherence >= MaterialCoherence ? Degrees(materialWay).ToString("0") + " deg" : "none";
            if (result.MaterialWay != "none")
                for (int k = 0; k < acc.Length; k++)
                {
                    ref Island isl = ref acc[k];
                    if (!float.IsNaN(isl.Way) || isl.Verdict == "lines and ring disagree" || isl.Verdict == "ring and shape disagree")
                        continue;
                    float materialOnHair = (float)Math.Atan2(Math.Sin(materialWay) * isl.Sv, Math.Cos(materialWay) * isl.Su);
                    if (isl.Elongation >= TurnedElongation && AxisApartDegrees(isl.LongWay, materialOnHair) > TurnedDegrees)
                    {
                        isl.Verdict = "lies across its material's way";
                        continue;
                    }
                    isl.Way = materialWay;
                    isl.Verdict = "its material's way";
                }
            foreach (Island isl in acc)
            {
                result.Verdicts[isl.Verdict] = (result.Verdicts.TryGetValue(isl.Verdict, out int c) ? c : 0) + 1;
                if (!float.IsNaN(isl.Way))
                {
                    result.WithStrands++;
                    result.AreaWithStrands += isl.Area;
                }
            }
            // per vertex
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                float way = acc[triIsland[t / 3]].Way;
                Vector2 d = float.IsNaN(way) ? Vector2.zero : new Vector2(Mathf.Cos(way), Mathf.Sin(way));
                fibre[triangles[t]] = d;
                fibre[triangles[t + 1]] = d;
                fibre[triangles[t + 2]] = d;
            }
            // the largest islands, for the log
            var order = new List<int>();
            for (int k = 0; k < acc.Length; k++)
                order.Add(k);
            order.Sort((x, y) => acc[y].Area.CompareTo(acc[x].Area));
            var text = new System.Text.StringBuilder();
            for (int j = 0; j < order.Count && j < 6; j++)
            {
                Island isl = acc[order[j]];
                text.Append(j == 0 ? "" : "; ").Append((100.0 * isl.Area / Math.Max(result.Area, 1e-12)).ToString("0")).Append(" %: ")
                    .Append(isl.Verdict);
                if (!float.IsNaN(isl.Way))
                    text.Append(" ").Append(Degrees(isl.Way).ToString("0")).Append(" deg");
                text.Append(" (lines ").Append(isl.LinesCoherence.ToString("0.00")).Append(" at ").Append(Degrees(isl.LinesWay).ToString("0"))
                    .Append(", ring on ").Append((100.0 * isl.RingArea / Math.Max(isl.Area, 1e-12)).ToString("0")).Append(" %, ")
                    .Append((100f * isl.RingShare).ToString("0")).Append(" % within 25 deg of ").Append(Degrees(FromHair(isl.RingWay, isl.Su, isl.Sv)).ToString("0"))
                    .Append(", copy ").Append((100.0 * isl.CopyArea / Math.Max(isl.Area, 1e-12)).ToString("0")).Append(" %, shape ")
                    .Append(isl.Elongation.ToString("0.0")).Append("x along ").Append(Degrees(isl.LongWay).ToString("0")).Append(" deg on the hair)");
            }
            result.Largest = text.ToString();
            if (dumpPath != null && lines != null)
                Dump(dumpPath, lines, uv0, triangles, triIsland, acc);
            return result;
        }

        // the texture dimmed, each island painted as debug view 21 paints it: red along u, green along v, yellow between,
        // blue none; magenta where lines and ring disagree
        private static void Dump(string path, Lines lines, List<Vector2> uv0, int[] triangles, int[] triIsland, Island[] acc)
        {
            var pixels = new Color32[Size * Size];
            for (int i = 0; i < pixels.Length; i++)
            {
                byte g = (byte)(Mathf.Clamp01(lines.Luma[i]) * 90f);
                pixels[i] = new Color32(g, g, g, 255);
            }
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                Island isl = acc[triIsland[t / 3]];
                Color32 c = !float.IsNaN(isl.Way)
                    ? new Color32((byte)(Mathf.Abs(Mathf.Cos(isl.Way)) * 255f), (byte)(Mathf.Abs(Mathf.Sin(isl.Way)) * 255f), 12, 255)
                    : isl.Verdict == "lines and ring disagree" ? new Color32(255, 0, 255, 255) : new Color32(12, 25, 255, 255);
                Vector2 a = uv0[triangles[t]] * Size, b = uv0[triangles[t + 1]] * Size, d = uv0[triangles[t + 2]] * Size;
                int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, Mathf.Min(b.x, d.x)))), x1 = Mathf.Min(Size - 1, Mathf.CeilToInt(Mathf.Max(a.x, Mathf.Max(b.x, d.x))));
                int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, Mathf.Min(b.y, d.y)))), y1 = Mathf.Min(Size - 1, Mathf.CeilToInt(Mathf.Max(a.y, Mathf.Max(b.y, d.y))));
                float area = (b.x - a.x) * (d.y - a.y) - (d.x - a.x) * (b.y - a.y);
                if (Mathf.Abs(area) < 1e-9f)
                    continue;
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float px = x + 0.5f, py = y + 0.5f;
                        float w0 = ((b.x - px) * (d.y - py) - (d.x - px) * (b.y - py)) / area;
                        float w1 = ((d.x - px) * (a.y - py) - (a.x - px) * (d.y - py)) / area;
                        if (w0 < 0f || w1 < 0f || w0 + w1 > 1f)
                            continue;
                        int i = y * Size + x;
                        byte g = pixels[i].r; // the texture under it, faintly
                        pixels[i] = new Color32((byte)Mathf.Min(255, c.r * 3 / 4 + g), (byte)Mathf.Min(255, c.g * 3 / 4 + g), (byte)Mathf.Min(255, c.b * 3 / 4 + g), 255);
                    }
            }
            var tex = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
            tex.SetPixels32(pixels);
            tex.Apply(false);
            System.IO.File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
        }

        // a way on the hair (uv0 scaled to lengths) back in uv0
        private static float FromHair(float onHair, double su, double sv)
        {
            return (float)Math.Atan2(Math.Sin(onHair) / Math.Max(sv, 1e-12), Math.Cos(onHair) / Math.Max(su, 1e-12));
        }

        private static float Frac(float x)
        {
            return x - Mathf.Floor(x);
        }

        private static float Degrees(float radians)
        {
            float d = radians * Mathf.Rad2Deg % 180f;
            return d < 0f ? d + 180f : d;
        }

        // two axes (lines have no sign) apart, 0 - 90 degrees
        private static float AxisApartDegrees(float a, float b)
        {
            float d = Mathf.Abs(Degrees(a) - Degrees(b));
            return d > 90f ? 180f - d : d;
        }

        private static int Find(List<int> parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }

        private static void Union(List<int> parent, int a, int b)
        {
            a = Find(parent, a);
            b = Find(parent, b);
            if (a != b)
                parent[a < b ? b : a] = a < b ? a : b;
        }
    }
}
