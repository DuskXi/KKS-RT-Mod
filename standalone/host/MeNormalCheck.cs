// KKSR Host: Material Editor's normal-map check made cheap (2026-11-17, the asset cache's second block;
// for instances only, in this host, not in the mod). On only in an instance started with KKSR_ME_NORMAL=1.
//
// MaterialEditorPluginBase.IsUncompressedNormalMap(Texture) (measured: 130 calls, 2.7 s in a 17-character load; 128 false, 2
// true) blits the texture into a temporary render texture (default format, default read/write, cleared to transparent
// black), reads the whole of it back into a new RGBA32 texture, builds that texture's mips and uploads them (Apply(true)) -
// and then looks at one pixel: (0, 0), whether its alpha is about 1 (Material Editor's own Color overload decides). The same
// blit is done here and only that pixel is read back (a 1x1 RGBA32 texture read from (0, 0) of the same render texture: the
// same 8-bit value), and Material Editor's own Color overload decides: the same answer, without the full read-back, the mips
// and the upload (for an 8192x8192 texture 256 MB read and 340 MB uploaded per call).
// Read only from the IL (KK_Plugins is GPL; nothing of its source is copied): ildump.ps1 -Mode il.
// Verify (KKSR_TEXCACHE_VERIFY=1 or KKSR_VERIFY=1): Material Editor's own method runs too and the two answers are compared.
using System;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Host
{
    internal static class MeNormalCheck
    {
        private static ManualLogSource _log;
        private static MethodInfo _colorCheck; // Material Editor's IsUncompressedNormalMap(Color)
        private static bool _verify;
        private static int _calls, _same, _differ, _fallback, _topSame, _top;
        private static long _ticks;

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            if (Environment.GetEnvironmentVariable("KKSR_ME_NORMAL") != "1")
                return;
            _verify = Environment.GetEnvironmentVariable("KKSR_TEXCACHE_VERIFY") == "1" || Environment.GetEnvironmentVariable("KKSR_VERIFY") == "1";
            Type me = AccessTools.TypeByName("MaterialEditorAPI.MaterialEditorPluginBase");
            MethodInfo texCheck = me?.GetMethod("IsUncompressedNormalMap", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Texture) }, null);
            _colorCheck = me?.GetMethod("IsUncompressedNormalMap", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Color) }, null);
            if (texCheck == null || _colorCheck == null)
            {
                log.LogWarning("KKSR Host: ME normal check off: Material Editor's IsUncompressedNormalMap(Texture / Color) not found");
                return;
            }
            var harmony = new Harmony("kksr.host.menormal");
            harmony.Patch(texCheck, prefix: new HarmonyMethod(typeof(MeNormalCheck), nameof(Prefix)) { priority = Priority.Last },
                          postfix: new HarmonyMethod(typeof(MeNormalCheck), nameof(Postfix)) { priority = Priority.First });
            MeNormalMemo.Install(harmony, me.Assembly.Location, log);
            log.LogInfo("KKSR Host: ME normal check on (one pixel read back)" + (_verify ? " (verify: Material Editor's own check runs too, compared)" : ""));
        }

        // the one pixel Material Editor looks at, read the same way it reads the whole texture
        // Material Editor's (0, 0) after its whole-texture read is the render texture's row height-1 in a one-pixel read
        // (D3D11: a partial ReadPixels rectangle counts its y from the other end). Measured 11-17: row 0 disagreed once in 125
        // (cf_swim_swimclub_d_n, whose two ends differ), row height-1 agreed 125 of 125.
        private static Color PixelZero(Texture tex) => PixelAt(tex, tex.height - 1);

        private static Color PixelAt(Texture tex, int y)
        {
            RenderTexture rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.Default, RenderTextureReadWrite.Default);
            RenderTexture before = RenderTexture.active;
            Texture2D one = null;
            try
            {
                RenderTexture.active = rt;
                GL.Clear(false, true, new Color(0f, 0f, 0f, 0f));
                Graphics.Blit(tex, rt);
                one = new Texture2D(1, 1);
                one.ReadPixels(new Rect(0f, y, 1f, 1f), 0, 0);
                return one.GetPixel(0, 0);
            }
            finally
            {
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                if (one != null)
                    UnityEngine.Object.Destroy(one);
            }
        }

        private static bool Prefix(Texture tex, ref bool __result, out int __state)
        {
            __state = -1;
            if (tex == null)
                return true;
            long start = Stopwatch.GetTimestamp();
            // 2026-11-18 (Material Editor's answer kept by provenance, instances only): a texture whose asset is
            // named in exactly one loaded bundle file: the answer kept under that file and asset (MeNormalMemo.cs)
            string key = MeNormalMemo.KeyOf(tex);
            if (key != null && !_verify && MeNormalMemo.TryGet(key, out bool kept))
            {
                _memoHits++;
                _memoTicks += Stopwatch.GetTimestamp() - start;
                __result = kept;
                Count();
                return false;
            }
            bool mine;
            try
            {
                mine = (bool)_colorCheck.Invoke(null, new object[] { PixelZero(tex) });
                if (key != null)
                {
                    if (_verify && MeNormalMemo.TryGet(key, out bool before))
                    {
                        if (before == mine)
                            _memoSame++;
                        else
                        {
                            _memoDiffer++;
                            _log.LogWarning("KKSR Host: ME normal memo VERIFY MISMATCH " + key + ": kept " + before + ", now " + mine);
                        }
                    }
                    else
                        MeNormalMemo.Put(key, mine);
                }
                else
                    _memoUnknown++;
            }
            catch (Exception e)
            {
                _fallback++;
                if (_fallback < 10)
                    _log.LogWarning("KKSR Host: ME normal check: " + e.Message + ": Material Editor's own check");
                return true;
            }
            _ticks += Stopwatch.GetTimestamp() - start;
            _calls++;
            if (_verify)
            {
                __state = mine ? 1 : 0;
                // which row is Material Editor's (0, 0)? the other end read too, its answer kept for the comparison
                try
                {
                    _top = (bool)_colorCheck.Invoke(null, new object[] { PixelAt(tex, 0) }) ? 1 : 0;
                }
                catch (Exception)
                {
                    _top = -1;
                }
                return true; // Material Editor's own check runs; the postfix compares
            }
            __result = mine;
            Count();
            return false;
        }

        private static void Postfix(Texture tex, bool __result, int __state)
        {
            if (__state < 0)
                return;
            if ((_top == 1) == __result)
                _topSame++;
            if ((__state == 1) == __result)
                _same++;
            else
            {
                _differ++;
                _log.LogWarning("KKSR Host: ME normal check VERIFY MISMATCH " + (tex != null ? tex.name + " " + tex.width + "x" + tex.height : "?") +
                                ": one pixel (row height-1) says " + (__state == 1) + ", row 0 " + (_top == 1) + ", Material Editor " + __result);
            }
            Count();
        }

        private static void Count()
        {
            if ((_calls + _fallback) % 25 == 0)
                Summary();
        }

        private static int _memoHits, _memoUnknown, _memoSame, _memoDiffer;
        private static long _memoTicks;

        internal static void Summary()
        {
            _log.LogInfo("KKSR Host: ME normal check: " + _calls + " calls (" + Math.Round(_ticks * 1000.0 / Stopwatch.Frequency, 1) + " ms), fell back " + _fallback +
                         (_verify ? ", verify same " + _same + " / differ " + _differ + " (row 0 would agree " + _topSame + ")" : "") +
                         "; memo by provenance: hits " + _memoHits + " (" + Math.Round(_memoTicks * 1000.0 / Stopwatch.Frequency, 1) + " ms), no provenance " + _memoUnknown +
                         ", kept " + MeNormalMemo.Count + (_verify ? ", verify same " + _memoSame + " / differ " + _memoDiffer : ""));
            MeNormalMemo.Flush();
        }
    }
}
