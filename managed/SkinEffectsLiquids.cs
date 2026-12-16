// KKS RT Bridge, stage 2 (the skin line): the SkinEffects mod's liquids (KKS_SkinEffects), found so the skin's shader can shade
// them as liquid. SkinEffects lays painted textures over the body's and the face's main texture through KoiSkinOverlayX (an
// AdditionalTexture, BodyOver / FaceOver): sweat (with the H scene's gauge), tears, saliva, drool, love juice, semen. In the main
// texture they are paint: lit as dry skin, flat decals whose highlights never move (2026-11-02: the sweat drops looked like flat pale
// stickers; after the first fix some sweat was right, some still like a texture - the other liquids were still paint).
// Read back by reflection (no reference to either mod): the overlays among the character's KoiSkinOverlayX additional textures
// that are one of SkinEffects' liquid textures, combined per body part into one texture (SkinLiquidOverlay.shader): r the clear
// liquids' alpha, g the milky one's (semen), each the most of its overlays. Blood, blush and the spanked bottom are colour, left
// as SkinEffects paints them. No SkinEffects, an older one without these members, or nothing on: null.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class SkinEffectsLiquids
    {
        // SkinEffects' TextureLoader properties: the clear liquids, then the milky
        private static readonly string[] Clear = { "WetTexturesBody", "WetTexturesFace", "TearTextures", "SalivaTextures", "DroolTextures", "PussyJuiceTextures" };
        private static readonly string[] Milky = { "CumTextures", "AnalCumTextures", "CumInNoseTextures" };

        private static bool _looked, _usable;
        private static Type _overlayController;            // KoiSkinOverlayX.KoiSkinOverlayController
        private static PropertyInfo _additional;           // its AdditionalTextures (List<AdditionalTexture>)
        private static PropertyInfo _texture, _overlayType; // AdditionalTexture.Texture, .OverlayType (TexType)
        private static readonly List<PropertyInfo> _clear = new List<PropertyInfo>(), _milky = new List<PropertyInfo>();
        private static readonly HashSet<Texture2D> _clearSet = new HashSet<Texture2D>(), _milkySet = new HashSet<Texture2D>();
        private static int _collectedAt = -1;

        private static Type Find(string fullName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t;
                try { t = assembly.GetType(fullName, false); }
                catch { continue; }
                if (t != null)
                    return t;
            }
            return null;
        }

        private static bool Look()
        {
            if (_looked)
                return _usable;
            _looked = true;
            try
            {
                const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                _overlayController = Find("KoiSkinOverlayX.KoiSkinOverlayController");
                Type additional = Find("KoiSkinOverlayX.AdditionalTexture");
                Type loader = Find("KK_SkinEffects.TextureLoader");
                if (_overlayController == null || additional == null || loader == null)
                    return false;
                _additional = _overlayController.GetProperty("AdditionalTextures", any);
                _texture = additional.GetProperty("Texture", any);
                _overlayType = additional.GetProperty("OverlayType", any);
                foreach (string name in Clear)
                    if (loader.GetProperty(name, any) is PropertyInfo p) _clear.Add(p);
                foreach (string name in Milky)
                    if (loader.GetProperty(name, any) is PropertyInfo p) _milky.Add(p);
                _usable = _additional != null && _texture != null && _overlayType != null && _clear.Count + _milky.Count > 0;
            }
            catch
            {
                _usable = false;
            }
            return _usable;
        }

        private static void Collect(List<PropertyInfo> from, HashSet<Texture2D> into)
        {
            foreach (PropertyInfo p in from)
            {
                try
                {
                    if (p.GetValue(null, null) is Texture2D[] textures)
                        foreach (Texture2D t in textures)
                            if (t != null) into.Add(t);
                }
                catch { }
            }
        }

        // SkinEffects' liquid overlays now laid over this character's face (face) or body, in the order applied: each with
        // whether it is milky
        internal static List<KeyValuePair<Texture2D, bool>> Overlays(ChaControl character, bool face)
        {
            var found = new List<KeyValuePair<Texture2D, bool>>();
            if (character == null || !Look())
                return found;
            try
            {
                Component controller = character.GetComponent(_overlayController);
                if (controller == null || !(_additional.GetValue(controller, null) is IList list) || list.Count == 0)
                    return found;
                // SkinEffects loads its textures lazily: the sets read again every second
                if (Time.frameCount - _collectedAt > 60 || _collectedAt < 0)
                {
                    _clearSet.Clear();
                    _milkySet.Clear();
                    Collect(_clear, _clearSet);
                    Collect(_milky, _milkySet);
                    _collectedAt = Time.frameCount;
                }
                HashSet<Texture2D> clear = _clearSet, milky = _milkySet;
                string type = face ? "FaceOver" : "BodyOver";
                foreach (object entry in list)
                {
                    if (entry == null || _overlayType.GetValue(entry, null)?.ToString() != type)
                        continue;
                    if (!(_texture.GetValue(entry, null) is Texture2D t) || t == null)
                        continue;
                    if (milky.Contains(t))
                        found.Add(new KeyValuePair<Texture2D, bool>(t, true));
                    else if (clear.Contains(t))
                        found.Add(new KeyValuePair<Texture2D, bool>(t, false));
                }
            }
            catch
            {
                found.Clear();
            }
            return found;
        }
    }

    // the combined texture per renderer (r clear, g milky), rebuilt when its set of overlays changes
    internal sealed class SkinLiquidCombiner
    {
        private sealed class Combined
        {
            public string Key = "";
            public RenderTexture Texture;
        }

        private readonly Dictionary<int, Combined> _byRenderer = new Dictionary<int, Combined>();
        // the largest combined texture (the video memory tier: Low 1024, docs/skin/显存.md L6; SkinScattering sets it)
        internal static int MaxSize = 2048;

        // the bytes held now (the performance probe's ledger, module skin)
        internal long Bytes()
        {
            long sum = 0;
            foreach (Combined c in _byRenderer.Values)
                sum += MemoryLedger.Bytes(c.Texture);
            return sum;
        }
        private Material _material;
        internal static Shader OverlayShader; // KKSUnified/SkinLiquidOverlay, set by SkinScattering
        private static readonly int ChannelId = Shader.PropertyToID("_KKSU_Channel");

        // the combined texture for this renderer's overlays (rebuilt is true when it was drawn now); null: none, or no shader
        internal RenderTexture For(int rendererId, List<KeyValuePair<Texture2D, bool>> overlays, out bool rebuilt)
        {
            rebuilt = false;
            if (overlays.Count == 0 || OverlayShader == null)
            {
                Release(rendererId);
                return null;
            }
            int size = Mathf.Clamp(Mathf.NextPowerOfTwo(overlays.Max(o => Mathf.Max(o.Key.width, o.Key.height))), 256, Mathf.Max(256, MaxSize));
            string key = string.Join("|", overlays.Select(o => o.Key.GetInstanceID() + (o.Value ? "m" : "c")).ToArray()) + "@" + size;
            _byRenderer.TryGetValue(rendererId, out Combined combined);
            if (combined != null && combined.Key == key && combined.Texture != null && combined.Texture.IsCreated())
                return combined.Texture;
            if (_material == null)
                _material = new Material(OverlayShader) { hideFlags = HideFlags.HideAndDontSave };
            if (combined == null)
                _byRenderer[rendererId] = combined = new Combined();
            if (combined.Texture == null || combined.Texture.width != size)
            {
                if (combined.Texture != null)
                {
                    combined.Texture.Release();
                    UnityEngine.Object.Destroy(combined.Texture);
                }
                // two channels (clear, milky): RG16 where it is there (Direct3D 11: R8G8_UNORM, blended and its mips made), half of
                // ARGB32's memory (2048: 10.7 MB with mips)
                RenderTextureFormat format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RG16) ? RenderTextureFormat.RG16 :
                                             RenderTextureFormat.ARGB32;
                combined.Texture = new RenderTexture(size, size, 0, format, RenderTextureReadWrite.Linear)
                {
                    name = "KKS RT Bridge: skin liquids",
                    useMipMap = true,
                    autoGenerateMips = true,
                    filterMode = FilterMode.Trilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                combined.Texture.Create();
            }
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = combined.Texture;
            GL.Clear(false, true, Color.clear);
            RenderTexture.active = previous;
            foreach (KeyValuePair<Texture2D, bool> o in overlays)
            {
                _material.SetVector(ChannelId, o.Value ? new Vector4(0f, 1f, 0f, 0f) : new Vector4(1f, 0f, 0f, 0f));
                Graphics.Blit(o.Key, combined.Texture, _material);
            }
            combined.Key = key;
            rebuilt = true;
            return combined.Texture;
        }

        // the textures of renderers not drawn this frame (a character removed: its renderer gone) given back
        internal void Sweep(HashSet<int> seen)
        {
            if (_byRenderer.Count == 0)
                return;
            foreach (int id in _byRenderer.Keys.Where(k => !seen.Contains(k)).ToList())
                Release(id);
        }

        internal void Release(int rendererId)
        {
            if (_byRenderer.TryGetValue(rendererId, out Combined combined))
            {
                if (combined.Texture != null)
                {
                    combined.Texture.Release();
                    UnityEngine.Object.Destroy(combined.Texture);
                }
                _byRenderer.Remove(rendererId);
            }
        }
    }
}
