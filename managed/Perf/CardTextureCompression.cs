// KKS RT Bridge (2026-11-12: VRAM for 12 / 16 GB cards, docs/显存与性能方案.md section 8). Material Editor 3.9 keeps
// every texture of a card as an uncompressed ARGB32 render texture with mips (TextureContainerManager.TextureFromBytes decodes
// the card's PNG and blits it into one; its normal maps the same way: ConvertNormalMap): seventeen characters held 7 GB of
// them. Each such texture, as Material Editor makes it, is compressed to BC7 on the game's own D3D11 device (native
// TexCompress.h and Bc7.hlsl: a quarter of the memory; 40 real card textures decoded by the GPU: RGB PSNR 50.5 dB, the worst
// corners the same to the eye at 3x) and handed back in its place; the render texture is destroyed. The game's own assets
// are compressed the same way (DXT); only these card textures were not.
//
// Generality: every texture those Material Editor methods return, whatever the card, the texture or the shader; nothing by
// name. Material Editor never casts them (checked in its IL), its export reads any texture. Textures of other makers are not
// touched. Without the native bridge, or for a texture the encoder cannot take (sides not a multiple of 4, other formats),
// Material Editor's render texture stays as it was.
//
// The BC7 texture is Unity's view of a D3D11 texture the bridge made (Texture2D.CreateExternalTexture): Unity does not own it.
// When Material Editor destroys it (its last user let go), the sweep below tells the native side on the render thread, after
// every draw that still used it.

using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge.Perf
{
    /// <summary>2026-11-18 (the standalone renderer, WP9 9E: a card texture's final BC7 blocks kept by content). Two hooks a host
    /// may set; nobody sets them in the game (both null: nothing changes). Lookup is asked before Material Editor's
    /// TextureFromBytes(bytes, format, mipmaps) runs: a texture it returns is used in place of that whole call (decode, render
    /// texture, encode). Store is told after a texture from such a call was compressed here: the card's bytes, the call's
    /// arguments, the BC7 view (Unity's external texture) and whether that view is sRGB.</summary>
    public static class CardTextureHooks
    {
        public static Func<byte[], TextureFormat, bool, Texture> Lookup;
        public static Action<byte[], TextureFormat, bool, IntPtr, bool, Texture2D> Store;
    }

    internal static class CardTextureCompression
    {
        private const int EventCompress = 300, EventRelease = 301; // native TexCompress.h
        private const int Candidates = 2; // two-subset partitions tried per mode (Bc7.hlsl); 40 textures: 3 - 26 ms for 4096 x 4096

        private struct Live
        {
            public Texture2D Texture; // held only where Unity's lookup by instance id is not there (FindById null)
            public int TextureId;
            public int Id;
            public long Bytes, Before;
        }

        // 2026-11-18 (the standalone line's reload leak scan: this list kept 71 more card textures a load): a reference here
        // was enough to keep each compressed texture from Resources.UnloadUnusedAssets, so a texture Material Editor left to the
        // unload (not destroyed) lived on with its BC7 copy. Kept by instance id; alive while Unity's own lookup by that id
        // still finds it (Object.FindObjectFromInstanceID, internal in 2019.4: found by reflection; not there: the reference
        // as before)
        private static bool Gone(Live l) => UnityIds.Known ? !UnityIds.Alive(l.TextureId) : l.Texture == null;

        private static Harmony _harmony;
        private static ManualLogSource _log;
        private static ConfigEntry<bool> _enabled, _check, _normals;
        private static CommandBuffer _commands;
        private static readonly List<Live> LiveTextures = new List<Live>();
        private static int _compressed, _left, _released;
        private static long _liveBytes, _liveBefore;
        private static float _nextSweep, _nextLog;
        private static int _loggedCompressed = -1;
        private static bool _pointerChecked;

        internal static void Install(ConfigFile config, ManualLogSource log)
        {
            if (_harmony != null)
                return;
            _log = log;
            // 2026-11-13: on by default - checked in the game (tools/rtbot/scripts/card_textures_check.py, the fourth round:
            // renders/20261113_045732_session off, 20261113_052904_session on): 105 card textures to BC7, 194 MB in use for 775,
            // no encoder failure; the same views' mean brightness within 1.3 % (the third round's hair 26 % darker: fixed by the
            // sRGB view's mips), hair, eye whites and make-up as they were
            _enabled = config.Bind("Performance", "Compress card textures", true,
                "2026-11-12: the textures Material Editor loads from cards (and the normal maps it converts), uncompressed RGBA " +
                "render textures (4096 x 4096: 85 MB each), compressed to BC7 on the graphics card as they load: a quarter of the " +
                "video memory, the same to the eye. Takes effect for textures loaded after the change. Off costs about 6 GB more " +
                "with 17 characters.");
            // 2026-12-13: a changed default never reaches a config file that has the key, and files written before
            // 11-13 hold "false" from when it was the default: the user's game stood at 17.7 GB of video memory with 17
            // characters, 10 GB of it uncompressed card textures. Once for each file: switched on, and said; what is chosen
            // after that stays
            ConfigEntry<int> version = config.Bind("Performance", "Card texture settings version", 0,
                "Kept by the bridge: which of the card textures' changed defaults this file has been given.");
            if (version.Value < 1)
            {
                if (!_enabled.Value)
                {
                    _enabled.Value = true;
                    log.LogInfo("卡片贴图压缩已按新默认打开，可在面板关掉（Card textures: compression switched on once, as the default is now; " +
                                "switched off in the panel it stays off, at about 6 GB more video memory with 17 characters)");
                }
                version.Value = 1;
            }
            // 2026-12-13 (VRAM line, tools/vram/card_compress_check.py): the normal maps Material Editor converts are not quite the
            // same after BC7 - 75 maps: the mean angle 0.43 degrees for the median map, 4.5 for the worst, its 99th percentile 23 -
            // so they wait for a look at those maps before they are compressed by default (only when lossless)
            _normals = config.Bind("Performance", "Compress card normal maps", false,
                "2026-12-13: also the normal maps Material Editor converts from cards. Off until checked by eye: BC7 moves some of " +
                "their normals by several degrees (the colour textures stay compressed either way).");
            _check = config.Bind("Performance", "Check compressed card textures", false,
                "2026-12-13 (VRAM line): reads back the middle (up to 1024 x 1024) of each card texture before and after its compression and " +
                "logs the error: for normal maps the angle between the two normals. A stall per texture: for test runs.");
            _harmony = new Harmony("kks.rtbridge.cardtextures");
            var postfix = new HarmonyMethod(typeof(CardTextureCompression).GetMethod(nameof(After), BindingFlags.Static | BindingFlags.NonPublic));
            var prefix = new HarmonyMethod(typeof(CardTextureCompression).GetMethod(nameof(Before), BindingFlags.Static | BindingFlags.NonPublic));
            int patched = 0;
            foreach (MethodBase target in Targets())
            {
                try
                {
                    // the host's lookup only for TextureFromBytes (its argument is the card's bytes)
                    if (target.Name == "TextureFromBytes")
                        _harmony.Patch(target, prefix: prefix, postfix: postfix);
                    else
                        _harmony.Patch(target, postfix: postfix);
                    patched++;
                }
                catch (Exception e)
                {
                    log.LogWarning("Card textures: " + target.DeclaringType?.Name + "." + target.Name + " not patched: " + e.Message);
                }
            }
            log.LogInfo(patched > 0
                ? "Card textures: " + patched + " Material Editor methods watched (their textures compressed to BC7 on the graphics card)"
                : "Card textures: Material Editor's texture methods not found (another version?): card textures stay uncompressed");
        }

        // the methods that return a new render texture of a card's texture: TextureFromBytes(byte[], TextureFormat, bool) and
        // ConvertNormalMap(Texture) (the base's and the game-specific override)
        private static IEnumerable<MethodBase> Targets()
        {
            Type manager = AccessTools.TypeByName("KK_Plugins.TextureContainerManager");
            if (manager != null)
                foreach (MethodInfo m in manager.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (m.Name == "TextureFromBytes" && typeof(Texture).IsAssignableFrom(m.ReturnType))
                        yield return m;
            foreach (string name in new[] { "MaterialEditorAPI.MaterialEditorPluginBase", "KK_Plugins.MaterialEditor.MaterialEditorPlugin" })
            {
                Type type = AccessTools.TypeByName(name);
                if (type == null)
                    continue;
                foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    ParameterInfo[] p = m.GetParameters();
                    if (m.Name == "ConvertNormalMap" && !m.IsAbstract && p.Length == 1 && p[0].ParameterType == typeof(Texture) &&
                        typeof(Texture).IsAssignableFrom(m.ReturnType))
                        yield return m;
                }
            }
        }

        // TextureFromBytes(byte[], TextureFormat, bool): the arguments, or false (another overload)
        private static bool FromBytesArgs(object[] args, out byte[] bytes, out TextureFormat format, out bool mipmaps)
        {
            bytes = null;
            format = default(TextureFormat);
            mipmaps = false;
            if (args == null || args.Length != 3 || !(args[0] is byte[] b) || !(args[1] is TextureFormat f) || !(args[2] is bool m))
                return false;
            bytes = b;
            format = f;
            mipmaps = m;
            return true;
        }

        private static bool Before(object[] __args, ref Texture __result)
        {
            Func<byte[], TextureFormat, bool, Texture> lookup = CardTextureHooks.Lookup;
            if (lookup == null || _enabled == null || !_enabled.Value || !FromBytesArgs(__args, out byte[] bytes, out TextureFormat format, out bool mipmaps))
                return true;
            try
            {
                Texture made = lookup(bytes, format, mipmaps);
                if (made == null)
                    return true;
                __result = made;
                return false;
            }
            catch (Exception e)
            {
                _log.LogWarning("Card textures: the host's lookup failed: " + e.Message);
                return true;
            }
        }

        private static void After(ref Texture __result, object[] __args, MethodBase __originalMethod)
        {
            if (!(__result is RenderTexture rt) || _enabled == null || !_enabled.Value)
                return;
            if (__originalMethod.Name == "ConvertNormalMap" && !_normals.Value)
                return;
            try
            {
                bool srgb = rt.sRGB;
                Texture2D packed = Compress(rt, __originalMethod.Name == "ConvertNormalMap", out IntPtr view);
                if (packed != null)
                {
                    __result = packed;
                    Action<byte[], TextureFormat, bool, IntPtr, bool, Texture2D> store = CardTextureHooks.Store;
                    if (store != null && FromBytesArgs(__args, out byte[] bytes, out TextureFormat format, out bool mipmaps))
                    {
                        try
                        {
                            store(bytes, format, mipmaps, view, srgb, packed);
                        }
                        catch (Exception e)
                        {
                            _log.LogWarning("Card textures: the host's store failed: " + e.Message);
                        }
                    }
                }
                else
                    _left++;
            }
            catch (Exception e)
            {
                _left++;
                _log.LogWarning("Card textures: a " + rt.width + "x" + rt.height + " texture left uncompressed: " + e.Message);
            }
        }

        private static Texture2D Compress(RenderTexture rt, bool normals, out IntPtr view)
        {
            view = IntPtr.Zero;
            IntPtr eventFunc = RtBridgePlugin.RenderEventAndDataFunc;
            if (eventFunc == IntPtr.Zero)
                return null; // the native bridge is not loaded
            int width = rt.width, height = rt.height;
            if (width < 64 || height < 64 || width % 4 != 0 || height % 4 != 0 || rt.antiAliasing > 1 || rt.dimension != TextureDimension.Tex2D ||
                (rt.format != RenderTextureFormat.ARGB32 && rt.format != RenderTextureFormat.Default && rt.format != RenderTextureFormat.BGRA32) ||
                !rt.IsCreated())
                return null;
            // the source's pixels are drawn by Unity's render thread later (the blit before this was only queued); the encode
            // event below is queued after it, so it reads them
            IntPtr source = rt.GetNativeTexturePtr();
            view = Native.RTB_TexCompressBegin(source, rt.sRGB ? 1 : 0, Candidates, out int id);
            if (view == IntPtr.Zero)
                return null;
            if (_commands == null)
                _commands = new CommandBuffer { name = "KKS RT card textures to BC7" };
            _commands.Clear();
            _commands.IssuePluginEventAndData(eventFunc, EventCompress, new IntPtr(id));
            Graphics.ExecuteCommandBuffer(_commands);
            Texture2D packed = Texture2D.CreateExternalTexture(width, height, TextureFormat.BC7, rt.useMipMap, !rt.sRGB, view);
            packed.name = rt.name;
            packed.wrapMode = rt.wrapMode;
            packed.filterMode = rt.filterMode;
            packed.anisoLevel = rt.anisoLevel;
            packed.mipMapBias = rt.mipMapBias;
            long before = PerformanceProbe.RenderTextureBytes(rt);
            long after = Bc7Bytes(width, height, rt.useMipMap);
            LiveTextures.Add(new Live { Texture = UnityIds.Known ? null : packed, TextureId = packed.GetInstanceID(), Id = id, Bytes = after, Before = before });
            _compressed++;
            _liveBytes += after;
            _liveBefore += before;
            if (_check.Value)
                Measure(rt, packed, normals);
            UnityEngine.Object.Destroy(rt); // queued after the encode on the render thread; the native job holds its own reference
            if (!_pointerChecked)
            {
                // the bridge's copies for the rays take Unity's native pointer of a material's texture as a D3D11 resource: say
                // once what Unity hands out for such an external texture
                _pointerChecked = true;
                int kind = Native.RTB_TexCompressPointerKind(packed.GetNativeTexturePtr());
                _log.LogInfo("Card textures: colour space " + QualitySettings.activeColorSpace + ", Material Editor's render texture sRGB " + rt.sRGB +
                             " (an sRGB one's mips are averaged in linear light); Unity's native pointer of a compressed texture is " +
                             (kind == 1 ? "its D3D11 texture (the rays' copies read it as before)" : kind == 2 ? "its shader view (the bridge reads the texture behind it)" : "unknown (" + kind + ")"));
            }
            return packed;
        }

        // ---- the check: how far a compressed texture is from what it was

        private static int _measured;

        private static Color32[] Middle(Texture source, int width, int height)
        {
            RenderTexture into = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            FilterMode filter = source.filterMode;
            source.filterMode = FilterMode.Point;
            var scale = new Vector2((float)width / source.width, (float)height / source.height);
            Graphics.Blit(source, into, scale, (Vector2.one - scale) * 0.5f);
            source.filterMode = filter;
            RenderTexture active = RenderTexture.active;
            RenderTexture.active = into;
            var read = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            read.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(into);
            Color32[] pixels = read.GetPixels32();
            UnityEngine.Object.Destroy(read);
            return pixels;
        }

        // a normal as the shaders unpack it (UnpackNormalmapRGorAG): x in red times alpha, y in green
        private static Vector3 Normal(Color32 c)
        {
            float x = c.r / 255f * (c.a / 255f) * 2f - 1f, y = c.g / 255f * 2f - 1f;
            return new Vector3(x, y, Mathf.Sqrt(Mathf.Max(0f, 1f - x * x - y * y))).normalized;
        }

        private static void Measure(RenderTexture before, Texture2D after, bool normals)
        {
            int width = Math.Min(before.width, 1024), height = Math.Min(before.height, 1024);
            Color32[] a = Middle(before, width, height), b = Middle(after, width, height);
            var bins = new int[2000]; // 0.05 degrees, or 0.05 of 255, each
            double sum = 0, most = 0;
            for (int i = 0; i < a.Length; i++)
            {
                double error = normals ? Vector3.Angle(Normal(a[i]), Normal(b[i]))
                    : Math.Sqrt((Sq(a[i].r - b[i].r) + Sq(a[i].g - b[i].g) + Sq(a[i].b - b[i].b)) / 3.0);
                sum += error;
                most = Math.Max(most, error);
                bins[Math.Min(bins.Length - 1, (int)(error / 0.05))]++;
            }
            int seen = 0, at = 0;
            while (at < bins.Length - 1 && (seen += bins[at]) < a.Length * 0.99)
                at++;
            _measured++;
            _log.LogInfo("Card texture check " + _measured + ": " + (normals ? "normal" : "colour") + " " + before.width + "x" + before.height +
                         ": mean " + (sum / a.Length).ToString("0.000") + ", 99th percentile " + (at * 0.05 + 0.05).ToString("0.00") + ", most " +
                         most.ToString("0.0") + (normals ? " degrees" : " of 255"));
        }

        private static double Sq(int x) => (double)x * x;

        private static long Bc7Bytes(int width, int height, bool mips)
        {
            long bytes = 0;
            for (int w = width, h = height; ; w = Math.Max(1, w / 2), h = Math.Max(1, h / 2))
            {
                bytes += (long)((w + 3) / 4) * ((h + 3) / 4) * 16;
                if (!mips || (w == 1 && h == 1))
                    break;
            }
            return bytes;
        }

        /// <summary>Every frame (the plugin's Update): every 2 s the textures Material Editor destroyed are let go natively; a
        /// line in the log when the count changed (at most once a minute).</summary>
        internal static void Update()
        {
            if (_harmony == null || Time.unscaledTime < _nextSweep)
                return;
            _nextSweep = Time.unscaledTime + 2f;
            IntPtr eventFunc = RtBridgePlugin.RenderEventAndDataFunc;
            bool any = false;
            for (int i = LiveTextures.Count - 1; i >= 0; i--)
            {
                if (!Gone(LiveTextures[i]))
                    continue;
                if (eventFunc != IntPtr.Zero)
                {
                    if (!any)
                    {
                        if (_commands == null)
                            _commands = new CommandBuffer { name = "KKS RT card textures to BC7" };
                        _commands.Clear();
                        any = true;
                    }
                    _commands.IssuePluginEventAndData(eventFunc, EventRelease, new IntPtr(LiveTextures[i].Id));
                }
                _liveBytes -= LiveTextures[i].Bytes;
                _liveBefore -= LiveTextures[i].Before;
                _released++;
                LiveTextures.RemoveAt(i);
            }
            if (any)
                Graphics.ExecuteCommandBuffer(_commands);
            if (_compressed != _loggedCompressed && Time.unscaledTime >= _nextLog)
            {
                _loggedCompressed = _compressed;
                _nextLog = Time.unscaledTime + 60f;
                int[] counts = new int[4];
                double[] mb = new double[2];
                int state = Native.RTB_TexCompressStats(counts, mb);
                _log.LogInfo("Card textures: " + _compressed + " compressed to BC7 so far (" + LiveTextures.Count + " in use: " +
                             (_liveBytes / 1048576.0).ToString("0") + " MB instead of " + (_liveBefore / 1048576.0).ToString("0") + " MB), " +
                             _left + " left as they were, " + _released + " let go | native: encoded " + counts[0] + ", failed " + counts[1] +
                             (state < 0 ? " (the encoder is unavailable: see the log)" : ""));
            }
        }
    }
}
