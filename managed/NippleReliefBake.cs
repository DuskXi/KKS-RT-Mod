// KKS RT Bridge, stage 2 (the skin line): the nipple overlay's relief worked out once per overlay, colour and mask, on the CPU
// (2026-11-03), for KKPNormals.cginc KKSU_NippleRelief. The relief the overlay only paints - creases, an inverted nipple's slit,
// the tip's cleft, Montgomery's tubercles - read as depth, but not what is light in the paint. A survey of all 241 nipple types in
// the user's game (the 7 of the game and 234 of mods; bot job skin_nipple_types) showed three things the per-pixel reading
// (ink = alpha x (1 - luminance), dark = down against the mean around) took for relief on most of them:
//   - painted glints: with the body material's _tex1mask 1 (every character's: Vulpisfoglia's with a mod's overlay too) the game
//     shows R x the nipple colour and whitens by G x the gloss slider, so G is gloss; the per-pixel reading took the luminance of
//     all three, and the game's own overlays' G read as bumps shaped like keyholes, the mods' white and yellow glints as plateaus
//     with a cliff round them
//   - the paint's edge: alpha is how much it paints, not how deep, and the areola's rim read as a ring-shaped step (strongest on
//     the 100-odd "Anime Nipples"); likewise an outline or shadow painted along the rim
//   - the painter's light on the nipple itself: a lit side and a shaded side read as one side up, the other down. Mostly in the
//     colour channels: read by R as the game shows it, little of it is left (taking its first harmonic round the centre out as
//     well left swirls and rings on Nipple_2, asa2, asa4: not done)
//   - the game's own 512 overlays are block-compressed: their 4 x 4 blocks read as a grid
// Here, per overlay (at 512 x 512, linear colour, as the shader samples it):
//   1 the colour as the game shows it: masked (_tex1mask 1) R x the nipple colour; else rgb x the colour (and its luminance)
//   2 a slight blur by the source's own texel (512 / its width, at least none): no compression blocks
//   3 luminance where it paints, filled under no paint (normalised convolution): the rim is no edge
//   4 glints filled from around: masked, where G stands out above its ring's usual G for that R by a quarter (a grey overlay has
//     G = R everywhere, a pink one G about 0.6 R: neither is a glint); else paint a quarter brighter than its ring's median or
//     whiter by its least channel
//   5 dark down, bright up against the mean around (0.06 of its coordinates on the nipple, 0.03 on the areola, as before), the mean over
//     painted, unglinted texels
//   6 holes in the paint narrower than about 2.5 mm (the tubercles, where the skin shows through) up, as before
//   7 nothing along the paint's outer edge (holes closed first: tubercles stay)
//   8 the same calibration as NippleContrast: the 95th percentile 1.0 mm on the nipple, 0.08 mm on the areola
// The result is a height in metres (R half float, mipmapped), handed to the body's renderer with _KKSU_NippleDepth.z = 1; until it
// is ready (worked out on a worker thread) or where it fails, the per-pixel reading stays. Prototype and the survey's sheets:
// docs/skin/乳头起伏.md.

using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class NippleReliefBake
    {
        internal const int Size = 512;
        private const float HeadTarget = 0.0010f, AreolaTarget = 0.00008f; // metres at the 95th percentile (NippleContrast's)

        private sealed class Entry
        {
            public volatile bool Done;
            public float[] Height; // metres
            public string Note;
            public Texture2D Texture;
            public bool Failed;
            public int SourceId; // 2026-11-18: the overlay texture it was baked from (its owner)
        }

        private static readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();
        private static readonly List<string> _gone = new List<string>();

        /// <summary>2026-11-18 (the reload leak scan: 5 more baked textures a load): the bakes whose overlay texture is gone
        /// (destroyed or unloaded) - their texture destroyed, forgotten. By owner; every 2 s from the bridge's owner check.</summary>
        internal static void ForgetGone()
        {
            if (!Perf.UnityIds.Known)
                return;
            _gone.Clear();
            foreach (KeyValuePair<string, Entry> kv in _entries)
                if ((kv.Value.Done || kv.Value.Failed) && kv.Value.SourceId != 0 && !Perf.UnityIds.Alive(kv.Value.SourceId))
                    _gone.Add(kv.Key);
            foreach (string key in _gone)
            {
                if (_entries[key].Texture != null)
                    UnityEngine.Object.Destroy(_entries[key].Texture);
                _entries.Remove(key);
            }
            _gone.Clear();
        }

        // 2026-11-18 (read-only, BotStats): bakes not in use yet - still on a worker, or done and their texture not
        // made yet (a few a frame)
        internal static int Pending
        {
            get
            {
                int n = 0;
                foreach (Entry e in _entries.Values)
                    if (!e.Failed && (!e.Done || (e.Height != null && e.Texture == null)))
                        n++;
                return n;
            }
        }

        // the baked relief for this material's overlay, or null (not yet, or none): measured, when it is new, says what was found
        internal static Texture2D HeightOf(Material material, out string measured)
        {
            measured = null;
            if (material == null || !material.HasProperty("_overtex1"))
                return null;
            Texture texture = material.GetTexture("_overtex1");
            if (texture == null || texture.width < 8)
                return null;
            Color tint = material.HasProperty("_overcolor1") ? material.GetColor("_overcolor1") : Color.white;
            float mask = material.HasProperty("_tex1mask") ? Mathf.Clamp01(material.GetFloat("_tex1mask")) : 0f;
            string key = texture.GetInstanceID() + "|" + tint.r.ToString("0.000") + "," + tint.g.ToString("0.000") + "," + tint.b.ToString("0.000") + "|" + mask.ToString("0.0");
            if (_entries.TryGetValue(key, out Entry entry))
            {
                if (entry.Failed || !entry.Done)
                    return null;
                if (entry.Texture == null && entry.Height != null)
                {
                    if (!SkinBodyMask.TakeFirstTime()) // a texture made and uploaded: a few a frame (SkinBodyMask.TakeFirstTime)
                        return null;
                    var t = new Texture2D(Size, Size, TextureFormat.RHalf, true, true) { name = "KKSU_NippleHeight_" + texture.name, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
                    var colours = new Color[Size * Size];
                    for (int i = 0; i < colours.Length; i++)
                        colours[i] = new Color(entry.Height[i], 0f, 0f, 1f);
                    t.SetPixels(colours);
                    t.Apply(true, true);
                    entry.Texture = t;
                    entry.Height = null;
                    measured = texture.name + " " + texture.width + "x" + texture.height + (mask > 0.5f ? " (masked)" : "") + ": " + entry.Note;
                }
                return entry.Texture;
            }
            if (!SkinBodyMask.TakeFirstTime()) // a GPU read-back: a few a frame
                return null;
            entry = new Entry { SourceId = texture.GetInstanceID() };
            _entries[key] = entry;
            Color32[] px = Read(texture);
            if (px == null)
            {
                entry.Failed = true;
                measured = texture.name + ": could not be read, the per-pixel relief stays";
                return null;
            }
            Vector3 tintV = new Vector3(tint.r, tint.g, tint.b);
            bool masked = mask > 0.5f;
            int sourceWidth = texture.width;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    entry.Height = Bake(px, tintV, masked, sourceWidth, out entry.Note);
                }
                catch (Exception e)
                {
                    entry.Failed = true;
                    entry.Note = e.Message;
                }
                entry.Done = true;
            });
            return null;
        }

        private static Color32[] Read(Texture texture)
        {
            try
            {
                RenderTexture rt = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                RenderTexture before = RenderTexture.active;
                Graphics.Blit(texture, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true);
                copy.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                copy.Apply(false);
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                Color32[] px = copy.GetPixels32();
                UnityEngine.Object.Destroy(copy);
                return px;
            }
            catch
            {
                return null;
            }
        }

        // the relief, metres per texel of the overlay (row y = v)
        internal static float[] Bake(Color32[] px, Vector3 tint, bool masked, int sourceWidth, out string note)
        {
            int n = Size * Size;
            var L = new float[n];
            var white = new float[n];
            var alpha = new float[n];
            var paint = new float[n];
            var glint = new float[n];
            var ratio = new float[n];
            var green = new float[n];
            var rr = new float[n];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    int i = y * Size + x;
                    Color32 c = px[i];
                    float r = c.r / 255f, g = c.g / 255f, b = c.b / 255f, a = c.a / 255f;
                    float cr, cg, cb;
                    if (masked)
                    {
                        cr = r * tint.x; cg = r * tint.y; cb = r * tint.z;
                        ratio[i] = g / Mathf.Max(r, 0.05f);
                        green[i] = g;
                    }
                    else
                    {
                        cr = r * tint.x; cg = g * tint.y; cb = b * tint.z;
                    }
                    L[i] = 0.2126f * cr + 0.7152f * cg + 0.0722f * cb;
                    white[i] = Mathf.Min(cr, Mathf.Min(cg, cb));
                    alpha[i] = a;
                    paint[i] = Clamp01((a - 0.05f) / 0.25f);
                    float dx = (x + 0.5f) / Size - 0.5f, dy = (y + 0.5f) / Size - 0.5f;
                    float rad = Mathf.Sqrt(dx * dx + dy * dy);
                    rr[i] = rad;
                }
            // 2: no compression blocks
            float texel = (float)Size / Mathf.Max(sourceWidth, 1);
            if (texel > 0.75f)
            {
                L = Blur(L, 0.5f * texel);
                white = Blur(white, 0.5f * texel);
            }
            // 3: filled under no paint
            float[] filled = NormConv(L, paint, 0.01f * Size);
            var Lf = new float[n];
            for (int i = 0; i < n; i++)
                Lf[i] = paint[i] * L[i] + (1f - paint[i]) * filled[i];
            // 4: glints
            if (masked)
            {
                const int bins = 64;
                var opaque = new float[n];
                for (int i = 0; i < n; i++)
                    opaque[i] = alpha[i] > 0.3f ? 1f : 0f;
                float[] medRatio = RingMedian(ratio, opaque, rr, bins);
                for (int i = 0; i < n; i++)
                {
                    int bin = Mathf.Clamp((int)(rr[i] / 0.5f * bins), 0, bins - 1);
                    glint[i] = Clamp01((ratio[i] - medRatio[bin] * 1.25f - 0.05f) / 0.2f) * Clamp01((green[i] - 0.15f) / 0.2f);
                }
            }
            else
            {
                const int bins = 64;
                float[] medL = RingMedian(L, paint, rr, bins), medW = RingMedian(white, paint, rr, bins);
                for (int i = 0; i < n; i++)
                {
                    int bin = Mathf.Clamp((int)(rr[i] / 0.5f * bins), 0, bins - 1);
                    float bright = Clamp01((L[i] / Mathf.Max(medL[bin], 1e-3f) - 1.25f) / 0.15f);
                    float whiter = Clamp01((white[i] - medW[bin] - 0.04f) / 0.08f);
                    glint[i] = paint[i] > 0.3f ? Mathf.Max(bright, whiter) : 0f;
                }
            }
            glint = MaxFilter(glint, Mathf.Max(1, Mathf.RoundToInt(0.006f * Size)));
            var keep = new float[n];
            for (int i = 0; i < n; i++)
                keep[i] = paint[i] * (1f - glint[i]) + 1e-4f;
            float[] fromAround = NormConv(Lf, keep, 0.012f * Size);
            var Lg = new float[n];
            int glinted = 0;
            for (int i = 0; i < n; i++)
            {
                Lg[i] = (1f - glint[i]) * Lf[i] + glint[i] * fromAround[i];
                if (glint[i] > 0.5f && paint[i] > 0.5f)
                    glinted++;
            }
            float[] Lh = Lg;
            // 5: dark down, bright up against the mean around, the nipple's wider (blended, no edge between them)
            float[] meanHead = NormConv(Lh, keep, 0.03f * Size), meanAreola = NormConv(Lh, keep, 0.015f * Size);
            float[] paintMean = NormConv(L, paint, 0.03f * Size);
            // 6: holes in the paint (white top-hat of 1 - alpha)
            var gap = new float[n];
            for (int i = 0; i < n; i++)
                gap[i] = 1f - alpha[i];
            int holeR = Mathf.Max(1, Mathf.RoundToInt(0.012f * Size));
            float[] opened = MaxFilter(MinFilter(gap, holeR), holeR);
            // 7: the paint's outer edge (holes closed first)
            int closeR = Mathf.Max(1, Mathf.RoundToInt(0.015f * Size));
            float[] closed = MinFilter(MaxFilter(paint, closeR), closeR);
            float[] closedBlur = Blur(closed, 0.012f * Size);
            var h = new float[n];
            for (int i = 0; i < n; i++)
            {
                float headW = 1f - Clamp01((rr[i] - 0.05f) / 0.04f);
                float mean = Mathf.Lerp(meanAreola[i], meanHead[i], headW);
                float v = Lh[i] - mean; // luminance: dark down, bright up
                v += (gap[i] - opened[i]) * (1f - Clamp01(paintMean[i]));
                float interior = Clamp01((closedBlur[i] - 0.7f) / 0.25f);
                h[i] = v * interior;
            }
            // 8: the calibration: the 95th percentile on the nipple and on the areola
            var headAbs = new List<float>();
            var areolaAbs = new List<float>();
            for (int i = 0; i < n; i++)
            {
                if (rr[i] < 0.07f)
                    headAbs.Add(Mathf.Abs(h[i]));
                else if (rr[i] > 0.09f && rr[i] < 0.35f && paint[i] > 0.5f)
                    areolaAbs.Add(Mathf.Abs(h[i]));
            }
            float head95 = Percentile(headAbs, 0.95f), areola95 = Percentile(areolaAbs, 0.95f);
            float kHead = head95 > 1e-5f ? HeadTarget / head95 : 0f, kAreola = areola95 > 1e-5f ? AreolaTarget / areola95 : 0f;
            for (int i = 0; i < n; i++)
            {
                float w = Clamp01((0.09f - rr[i]) / 0.04f);
                h[i] *= (w * kHead + (1f - w) * kAreola) * Clamp01(alpha[i] * 1.5f);
            }
            note = "glints " + (100f * glinted / n).ToString("0.0") + " % of it, blur " + (texel > 0.75f ? (0.5f * texel).ToString("0.0") + " texels" : "none") +
                   ", relief 95th percentile " +
                   head95.ToString("0.000") + " on the nipple, " + areola95.ToString("0.000") + " on the areola -> 1.0 / 0.08 mm";
            return h;
        }

        private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;

        // the weighted mean around (Gaussian of sigma texels, as three box passes): sum(w x) / sum(w)
        private static float[] NormConv(float[] x, float[] w, float sigma)
        {
            var xw = new float[x.Length];
            for (int i = 0; i < x.Length; i++)
                xw[i] = x[i] * w[i];
            float[] a = Blur(xw, sigma), b = Blur(w, sigma);
            for (int i = 0; i < a.Length; i++)
                a[i] = a[i] / Mathf.Max(b[i], 1e-5f);
            return a;
        }

        // about a Gaussian of sigma texels: three box blurs (Wells 1986), edges clamped
        private static float[] Blur(float[] src, float sigma)
        {
            int r = Mathf.Max(1, Mathf.RoundToInt((Mathf.Sqrt(12f * sigma * sigma / 3f + 1f) - 1f) * 0.5f));
            float[] a = (float[])src.Clone(), b = new float[src.Length];
            for (int pass = 0; pass < 3; pass++)
            {
                BoxRows(a, b, r);
                BoxCols(b, a, r);
            }
            return a;
        }

        private static void BoxRows(float[] src, float[] dst, int r)
        {
            float inv = 1f / (2 * r + 1);
            for (int y = 0; y < Size; y++)
            {
                int row = y * Size;
                float sum = 0f;
                for (int k = -r; k <= r; k++)
                    sum += src[row + Mathf.Clamp(k, 0, Size - 1)];
                for (int x = 0; x < Size; x++)
                {
                    dst[row + x] = sum * inv;
                    sum += src[row + Mathf.Min(x + r + 1, Size - 1)] - src[row + Mathf.Max(x - r, 0)];
                }
            }
        }

        private static void BoxCols(float[] src, float[] dst, int r)
        {
            float inv = 1f / (2 * r + 1);
            for (int x = 0; x < Size; x++)
            {
                float sum = 0f;
                for (int k = -r; k <= r; k++)
                    sum += src[Mathf.Clamp(k, 0, Size - 1) * Size + x];
                for (int y = 0; y < Size; y++)
                {
                    dst[y * Size + x] = sum * inv;
                    sum += src[Mathf.Min(y + r + 1, Size - 1) * Size + x] - src[Mathf.Max(y - r, 0) * Size + x];
                }
            }
        }

        // the greatest (least) within a square r texels each way, rows then columns
        private static float[] MaxFilter(float[] src, int r) => Extreme(src, r, true);
        private static float[] MinFilter(float[] src, int r) => Extreme(src, r, false);

        private static float[] Extreme(float[] src, int r, bool max)
        {
            var tmp = new float[src.Length];
            var dst = new float[src.Length];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    float e = src[y * Size + x];
                    for (int k = Math.Max(0, x - r); k <= Math.Min(Size - 1, x + r); k++)
                    {
                        float v = src[y * Size + k];
                        e = max ? (v > e ? v : e) : (v < e ? v : e);
                    }
                    tmp[y * Size + x] = e;
                }
            for (int x = 0; x < Size; x++)
                for (int y = 0; y < Size; y++)
                {
                    float e = tmp[y * Size + x];
                    for (int k = Math.Max(0, y - r); k <= Math.Min(Size - 1, y + r); k++)
                    {
                        float v = tmp[k * Size + x];
                        e = max ? (v > e ? v : e) : (v < e ? v : e);
                    }
                    dst[y * Size + x] = e;
                }
            return dst;
        }

        // each ring's median over the painted texels (rings 0.5 / bins wide out from the middle), smoothed over 1.5 rings
        private static float[] RingMedian(float[] v, float[] paint, float[] rr, int bins)
        {
            var lists = new List<float>[bins];
            for (int b = 0; b < bins; b++)
                lists[b] = new List<float>();
            for (int i = 0; i < v.Length; i++)
                if (paint[i] > 0.5f)
                    lists[Mathf.Clamp((int)(rr[i] / 0.5f * bins), 0, bins - 1)].Add(v[i]);
            var med = new float[bins];
            for (int b = 0; b < bins; b++)
                med[b] = lists[b].Count > 8 ? Percentile(lists[b], 0.5f) : 0f;
            return Smooth1D(med, 1.5f);
        }

        private static float[] Smooth1D(float[] a, float sigma)
        {
            int r = Mathf.CeilToInt(sigma * 3f);
            var o = new float[a.Length];
            for (int i = 0; i < a.Length; i++)
            {
                float s = 0f, w = 0f;
                for (int k = -r; k <= r; k++)
                {
                    int j = Mathf.Clamp(i + k, 0, a.Length - 1);
                    float g = Mathf.Exp(-0.5f * k * k / (sigma * sigma));
                    s += a[j] * g;
                    w += g;
                }
                o[i] = s / w;
            }
            return o;
        }

        private static float Percentile(List<float> values, float p)
        {
            if (values.Count == 0)
                return 0f;
            values.Sort();
            return values[Mathf.Clamp((int)(p * (values.Count - 1)), 0, values.Count - 1)];
        }
    }
}
