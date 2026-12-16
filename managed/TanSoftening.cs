// KKS RT Bridge, stage 2 (the skin line, 2026-11-11): a tan line's transition ([Skin] Tan line transition).
//
// The card's tan line across the thighs is a hard edge, a transition is needed. A real tan line fades over a
// centimetre or two: the garment's edge moves while the skin tans, and the light under the skin mixes the two sides (the
// scattering itself only blurs it by the millimetres the epidermis' light travels). The game's tan patterns (the list's
// sunburn textures) are drawn hard, and the game bakes them into the body's texture (ChaControl.CreateBodyTexture:
// CustomTextureCreate.SetTexture for each layer - base, detail, two paints, the tan). Here the tan pattern is swapped for a
// softened copy as it is set: a Gaussian-like blur (three box passes) of the given width, made once per pattern on the CPU
// from a copy read off the GPU (the list's textures are not readable), at most 1024 texels across (the pattern is smooth).
// The tan layer is told by its texture's name (the game's own list names it "sunburn" / "hiyake"); every layer the
// body's texture is built from is logged once, so the name can be checked against what a mod brings.
// The width in texture units takes the body's atlas at about 1.5 m of skin a unit (an estimate: about 1.4 m^2 of skin in
// some 60 % of the square), so 1 cm is about 0.0067 of it.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class TanSoftening
    {
        internal static float WidthCm = 1.5f; // the transition (10 - 90 %), 0 off
        private static Harmony _harmony;
        private static ManualLogSource _log;
        private static readonly Dictionary<string, Texture2D> _soft = new Dictionary<string, Texture2D>();
        private static readonly HashSet<string> _seen = new HashSet<string>();

        internal static void Install(ManualLogSource log)
        {
            if (_harmony != null)
                return;
            _log = log;
            try
            {
                Type create = AccessTools.TypeByName("CustomTextureCreate");
                MethodInfo set = create != null ? create.GetMethod("SetTexture", new[] { typeof(int), typeof(Texture) }) : null;
                if (set == null)
                {
                    log.LogWarning("Tan: CustomTextureCreate.SetTexture(int, Texture) not found: tan lines as the game draws them");
                    return;
                }
                _harmony = new Harmony("kks.rtbridge.tansoftening");
                _harmony.Patch(set, prefix: new HarmonyMethod(typeof(TanSoftening).GetMethod(nameof(BeforeSetTexture), BindingFlags.Static | BindingFlags.NonPublic)));
                // and by the property's name (the first run saw only the main textures pass the int one)
                MethodInfo setByName = create.GetMethod("SetTexture", new[] { typeof(string), typeof(Texture) });
                if (setByName != null)
                    _harmony.Patch(setByName, prefix: new HarmonyMethod(typeof(TanSoftening).GetMethod(nameof(BeforeSetTextureByName), BindingFlags.Static | BindingFlags.NonPublic)));
                // and the body's own build (ChaControl.CreateBodyTexture): its creator's material (ChaInfo.customTexCtrlBody.matCreate)
                // looked at before the game draws it - the tan layers set on that material directly pass neither SetTexture
                Type cha = AccessTools.TypeByName("ChaControl");
                MethodInfo build = cha != null ? AccessTools.Method(cha, "CreateBodyTexture") : null;
                if (build != null)
                    _harmony.Patch(build, prefix: new HarmonyMethod(typeof(TanSoftening).GetMethod(nameof(BeforeCreateBodyTexture), BindingFlags.Static | BindingFlags.NonPublic)),
                        postfix: new HarmonyMethod(typeof(TanSoftening).GetMethod(nameof(AfterCreateBodyTexture), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception e)
            {
                log.LogWarning("Tan: hook failed (" + e.Message + "): tan lines as the game draws them");
            }
        }

        // ReSharper disable once UnusedMember.Local (Harmony)
        private static void BeforeCreateBodyTexture(object __instance)
        {
            try
            {
                object control = AccessTools.Property(__instance.GetType(), "customTexCtrlBody")?.GetValue(__instance, null);
                Material create = control != null ? AccessTools.Field(control.GetType(), "matCreate")?.GetValue(control) as Material : null;
                if (create == null)
                    return;
                foreach (string property in create.GetTexturePropertyNames())
                {
                    Texture tex = create.GetTexture(property);
                    if (tex == null)
                        continue;
                    string name = tex.name ?? "";
                    if (_seen.Count < 256 && _seen.Add("create|" + property + "|" + name))
                        _log?.LogInfo("Tan: the body's creator material '" + create.name + "' (" + create.shader.name + ") " + property + " = '" + name + "' " +
                                      tex.width + "x" + tex.height + (IsTan(name) ? " (the tan)" : ""));
                    if (WidthCm > 0f && IsTan(name) && tex.width >= 16 && tex.height >= 16)
                    {
                        Texture2D soft = Softened(tex, name);
                        if (soft != null)
                            create.SetTexture(property, soft);
                    }
                }
            }
            catch (Exception e)
            {
                _log?.LogWarning("Tan: looking at the body's creator failed: " + e.Message);
            }
        }

        // ReSharper disable once UnusedMember.Local (Harmony): what the build set on the creator (logged once per property and texture)
        private static void AfterCreateBodyTexture(object __instance)
        {
            try
            {
                object control = AccessTools.Property(__instance.GetType(), "customTexCtrlBody")?.GetValue(__instance, null);
                Material create = control != null ? AccessTools.Field(control.GetType(), "matCreate")?.GetValue(control) as Material : null;
                if (create == null)
                    return;
                foreach (string property in create.GetTexturePropertyNames())
                {
                    Texture tex = create.GetTexture(property);
                    string name = tex != null ? tex.name ?? "" : "(none)";
                    if (_seen.Count < 256 && _seen.Add("built|" + property + "|" + name))
                        _log?.LogInfo("Tan: after the body's build, its creator " + property + " = '" + name + "'" + (tex != null ? " " + tex.width + "x" + tex.height : "") +
                                      (tex != null && IsTan(name) ? " (the tan)" : ""));
                }
            }
            catch (Exception e)
            {
                _log?.LogWarning("Tan: looking at the body's creator after its build failed: " + e.Message);
            }
        }

        private static bool IsTan(string name)
        {
            string n = name.ToLowerInvariant();
            return n.Contains("sunburn") || n.Contains("hiyake");
        }

        // ReSharper disable once UnusedMember.Local (Harmony)
        private static void BeforeSetTexture(int propertyID, ref Texture tex)
        {
            if (tex == null)
                return;
            string name = tex.name ?? "";
            if (_seen.Count < 256 && _seen.Add(propertyID + "|" + name))
                _log?.LogInfo("Tan: a built texture's layer " + propertyID + " '" + name + "' " + tex.width + "x" + tex.height + (IsTan(name) ? " (the tan)" : ""));
            if (WidthCm <= 0f || !IsTan(name) || tex.width < 16 || tex.height < 16)
                return;
            Texture2D soft = Softened(tex, name);
            if (soft != null)
                tex = soft;
        }

        private static void BeforeSetTextureByName(string propertyName, ref Texture tex)
        {
            if (tex == null)
                return;
            string name = tex.name ?? "";
            if (_seen.Count < 256 && _seen.Add(propertyName + "|" + name))
                _log?.LogInfo("Tan: a built texture's layer '" + propertyName + "' '" + name + "' " + tex.width + "x" + tex.height + (IsTan(name) ? " (the tan)" : ""));
            if (WidthCm <= 0f || !IsTan(name) || tex.width < 16 || tex.height < 16)
                return;
            Texture2D soft = Softened(tex, name);
            if (soft != null)
                tex = soft;
        }

        private static Texture2D Softened(Texture source, string name)
        {
            int size = Mathf.Min(1024, Mathf.Max(source.width, source.height));
            string key = source.GetInstanceID() + "|" + WidthCm.ToString("0.00") + "|" + size;
            if (_soft.TryGetValue(key, out Texture2D cached) && cached != null)
                return cached;
            try
            {
                RenderTexture copy = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Graphics.Blit(source, copy);
                RenderTexture previous = RenderTexture.active;
                RenderTexture.active = copy;
                var read = new Texture2D(size, size, TextureFormat.RGBA32, false, true);
                read.ReadPixels(new Rect(0, 0, size, size), 0, 0, false);
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(copy);
                Color32[] px = read.GetPixels32();
                // sigma of three box passes of radius r: about r; the transition (10 - 90 %) is about 2.56 sigma
                float sigmaUv = WidthCm * 0.0067f / 2.56f;
                int r = Mathf.Max(1, Mathf.RoundToInt(sigmaUv * size));
                var a = new float[px.Length * 4];
                for (int i = 0; i < px.Length; i++)
                {
                    a[i * 4] = px[i].r;
                    a[i * 4 + 1] = px[i].g;
                    a[i * 4 + 2] = px[i].b;
                    a[i * 4 + 3] = px[i].a;
                }
                var b = new float[a.Length];
                for (int pass = 0; pass < 3; pass++)
                {
                    Box(a, b, size, r, true);
                    Box(b, a, size, r, false);
                }
                for (int i = 0; i < px.Length; i++)
                    px[i] = new Color32((byte)Mathf.Clamp(Mathf.RoundToInt(a[i * 4]), 0, 255), (byte)Mathf.Clamp(Mathf.RoundToInt(a[i * 4 + 1]), 0, 255),
                                        (byte)Mathf.Clamp(Mathf.RoundToInt(a[i * 4 + 2]), 0, 255), (byte)Mathf.Clamp(Mathf.RoundToInt(a[i * 4 + 3]), 0, 255));
                read.SetPixels32(px);
                read.wrapMode = source.wrapMode;
                read.filterMode = FilterMode.Bilinear;
                read.name = name + " (softened " + WidthCm.ToString("0.0") + " cm)";
                read.Apply(false, true);
                _soft[key] = read;
                _log?.LogInfo("Tan: '" + name + "' softened over about " + WidthCm.ToString("0.0") + " cm (" + size + "x" + size + ", box radius " + r + " x3)");
                return read;
            }
            catch (Exception e)
            {
                _log?.LogWarning("Tan: softening '" + name + "' failed: " + e.Message);
                return null;
            }
        }

        // one box pass along rows (horizontal) or columns, clamped at the borders, four channels
        private static void Box(float[] src, float[] dst, int size, int r, bool horizontal)
        {
            float inv = 1f / (2 * r + 1);
            for (int line = 0; line < size; line++)
            {
                for (int c = 0; c < 4; c++)
                {
                    float sum = 0f;
                    for (int k = -r; k <= r; k++)
                        sum += src[Index(line, Mathf.Clamp(k, 0, size - 1), size, horizontal) * 4 + c];
                    for (int x = 0; x < size; x++)
                    {
                        dst[Index(line, x, size, horizontal) * 4 + c] = sum * inv;
                        int add = Mathf.Min(x + r + 1, size - 1), remove = Mathf.Max(x - r, 0);
                        sum += src[Index(line, add, size, horizontal) * 4 + c] - src[Index(line, remove, size, horizontal) * 4 + c];
                    }
                }
            }
        }

        private static int Index(int line, int x, int size, bool horizontal) => horizontal ? line * size + x : x * size + line;
    }
}
