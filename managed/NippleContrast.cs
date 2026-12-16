// KKS RT Bridge, stage 2 (the skin line): how deep each nipple type's painted relief is read (KKPNormals.cginc KKSU_NippleRelief),
// from how strongly its overlay paints it. One depth for every overlay gave each type the relief of its paint's contrast: a type
// whose folds are faint lines in the paint (庄方宜's Nipple_2: the dimple at the nipple's tip) read flat while another's
// (Vulpisfoglia's inverted slit) read plain (2026-11-02: each nipple type gets a sensible gain; and the default a little
// stronger still). Measured once per overlay and colour: the overlay drawn at 256 x 256 in linear colour (as the shader samples it),
// its ink as the shader reads it (alpha x (1 - luminance x the nipple colour)), less its mean around (the shader's own high-pass:
// 0.06 of its coordinates on the nipple, 0.03 on the areola), the 95th percentile of what is left on the nipple itself (within 0.07
// of the middle) and on the areola (0.09 - 0.35 out, where the paint is); the depth for full ink that brings that percentile to
// 1.0 mm on the nipple and 0.08 mm on the areola. Calibrated (linear colour) against the version before, 4 / 1.5 mm for every type:
// Vulpisfoglia's nipple 0.73 mm, 庄方宜's 0.55 mm at that percentile; now both 1.0 mm.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class NippleContrast
    {
        private const int Size = 256;
        private const float HeadTarget = 0.0010f, AreolaTarget = 0.00008f; // metres at the 95th percentile
        private static readonly Dictionary<string, Vector4> _depths = new Dictionary<string, Vector4>();

        // x the areola's depth for full ink, y the nipple's (metres); zero: not measured (the shader's defaults)
        internal static Vector4 DepthOf(Material material, out string measured)
        {
            measured = null;
            if (material == null || !material.HasProperty("_overtex1"))
                return Vector4.zero;
            Texture texture = material.GetTexture("_overtex1");
            if (texture == null || texture.width < 8)
                return Vector4.zero;
            Color tint = material.HasProperty("_overcolor1") ? material.GetColor("_overcolor1") : Color.white;
            string key = texture.GetInstanceID() + "|" + tint.r.ToString("0.000") + "," + tint.g.ToString("0.000") + "," + tint.b.ToString("0.000");
            if (_depths.TryGetValue(key, out Vector4 depth))
                return depth;
            if (!SkinBodyMask.TakeFirstTime()) // a GPU read-back: a few a frame (SkinBodyMask.TakeFirstTime)
                return Vector4.zero;
            depth = Measure(texture, tint, out float head95, out float areola95);
            _depths[key] = depth;
            measured = texture.name + " " + texture.width + "x" + texture.height + ": ink on the nipple " + head95.ToString("0.000") + ", on the areola " +
                       areola95.ToString("0.000") + " (95th percentile) -> " + (depth.y * 1000f).ToString("0.0") + " / " + (depth.x * 1000f).ToString("0.00") +
                       " mm for full ink";
            return depth;
        }

        private static Vector4 Measure(Texture texture, Color tint, out float head95, out float areola95)
        {
            head95 = areola95 = 0f;
            Color32[] px;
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
                px = copy.GetPixels32();
                UnityEngine.Object.Destroy(copy);
            }
            catch
            {
                return Vector4.zero;
            }
            var ink = new float[Size * Size];
            var alpha = new float[Size * Size];
            float tr = tint.r * 0.2126f, tg = tint.g * 0.7152f, tb = tint.b * 0.0722f;
            for (int i = 0; i < px.Length; i++)
            {
                float a = px[i].a / 255f;
                float lum = px[i].r / 255f * tr + px[i].g / 255f * tg + px[i].b / 255f * tb;
                alpha[i] = a;
                ink[i] = a * (1f - lum);
            }
            float[] aroundHead = Box(ink, Mathf.RoundToInt(0.06f * Size)), aroundAreola = Box(ink, Mathf.RoundToInt(0.03f * Size));
            float[] paint = Box(alpha, Mathf.RoundToInt(0.03f * Size));
            var head = new List<float>();
            var areola = new List<float>();
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    int i = y * Size + x;
                    float dx = (x + 0.5f) / Size - 0.5f, dy = (y + 0.5f) / Size - 0.5f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    if (r < 0.07f)
                        head.Add(Mathf.Abs(ink[i] - aroundHead[i]));
                    else if (r > 0.09f && r < 0.35f && paint[i] > 0.3f)
                        areola.Add(Mathf.Abs(ink[i] - aroundAreola[i]));
                }
            head95 = Percentile(head, 0.95f);
            areola95 = Percentile(areola, 0.95f);
            float headDepth = head95 > 1e-4f ? Mathf.Clamp(HeadTarget / head95, 0.002f, 0.012f) : 0.005f;
            float areolaDepth = areola95 > 1e-4f ? Mathf.Clamp(AreolaTarget / areola95, 0.0005f, 0.004f) : 0.0015f;
            return new Vector4(areolaDepth, headDepth, 0f, 0f);
        }

        // a box blur of radius r, twice (about a tent), edges clamped
        private static float[] Box(float[] src, int r)
        {
            float[] a = (float[])src.Clone(), b = new float[src.Length];
            for (int pass = 0; pass < 2; pass++)
            {
                for (int y = 0; y < Size; y++) // along x
                {
                    float sum = 0f;
                    for (int k = -r; k <= r; k++)
                        sum += a[y * Size + Mathf.Clamp(k, 0, Size - 1)];
                    for (int x = 0; x < Size; x++)
                    {
                        b[y * Size + x] = sum / (2 * r + 1);
                        sum += a[y * Size + Mathf.Min(x + r + 1, Size - 1)] - a[y * Size + Mathf.Max(x - r, 0)];
                    }
                }
                for (int x = 0; x < Size; x++) // along y
                {
                    float sum = 0f;
                    for (int k = -r; k <= r; k++)
                        sum += b[Mathf.Clamp(k, 0, Size - 1) * Size + x];
                    for (int y = 0; y < Size; y++)
                    {
                        a[y * Size + x] = sum / (2 * r + 1);
                        sum += b[Mathf.Min(y + r + 1, Size - 1) * Size + x] - b[Mathf.Max(y - r, 0) * Size + x];
                    }
                }
            }
            return a;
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
