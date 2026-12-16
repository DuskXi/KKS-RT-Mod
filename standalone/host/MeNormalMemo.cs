// KKSR Host: Material Editor's normal-map answer kept by the texture's provenance (2026-11-18, WP9 9E item 2:
// a key that proves the same content - the bundle file and the asset in it -, instances only, not in the game). Used by
// MeNormalCheck.cs (KKSR_ME_NORMAL=1) when the cache folder is set (KKSR_TEXCACHE).
//
// Provenance of a texture Material Editor asks about: a loaded asset bundle that names an asset whose file name is the
// texture's name, and whose LoadAsset of that path gives back this very object (Unity hands out the one object an asset has
// once loaded: the proof that the texture is that asset). Every such bundle is looked at; anything but exactly one proven
// asset (none, or the name in two places) = no provenance, Material Editor's check runs as before.
// Key: the bundle file's path, the offset inside it (Sideloader reads bundles inside zipmods), its size and last write time,
// the asset's path, and the texture's size, format and mip count. The folder: Material Editor's DLL hash (its decision) and
// Unity's version. Each process appends its answers to its own file; all files are read at start.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Host
{
    internal static unsafe class MeNormalMemo
    {
        [DllImport("kksr_texcache")] private static extern void tc_hash128(byte* p, UIntPtr n, ulong* out128);

        private static ManualLogSource _log;
        private static string _dir, _mine;
        private static readonly Dictionary<string, bool> Kept = new Dictionary<string, bool>();
        private static readonly StringBuilder Fresh = new StringBuilder();
        // bundle -> its file (path|offset), from the LoadFromFile calls; async loads through their request
        private static readonly Dictionary<int, string> BundleFile = new Dictionary<int, string>();
        private static readonly Dictionary<int, string> RequestFile = new Dictionary<int, string>();
        // bundle -> its assets by file name (lower case, no extension) -> paths
        private static readonly Dictionary<int, Dictionary<string, List<string>>> Names = new Dictionary<int, Dictionary<string, List<string>>>();
        private static readonly Dictionary<string, string> FileIdentity = new Dictionary<string, string>();

        internal static int Count => Kept.Count;

        internal static void Install(Harmony harmony, string meDll, ManualLogSource log)
        {
            _log = log;
            // 11-18 measured: provenance proven for 12 of 75 checks in a 4-character load (the rest are textures a prefab pulls
            // in, not named in their bundle): a separate switch, off by default
            string root = Environment.GetEnvironmentVariable("KKSR_TEXCACHE");
            if (string.IsNullOrEmpty(root) || Environment.GetEnvironmentVariable("KKSR_ME_MEMO") != "1")
                return;
            try
            {
                string dll = Path.Combine(Path.GetDirectoryName(typeof(MeNormalMemo).Assembly.Location), "kksr_texcache.dll");
                LoadLibraryW(dll);
                byte[] me = File.ReadAllBytes(meDll);
                ulong* h = stackalloc ulong[2];
                fixed (byte* p = me)
                    tc_hash128(p, (UIntPtr)me.Length, h);
                _dir = Path.Combine(root, "menormal1_" + h[0].ToString("x16") + "_unity" + Application.unityVersion);
                Directory.CreateDirectory(_dir);
                foreach (string f in Directory.GetFiles(_dir, "*.tsv"))
                    foreach (string line in File.ReadAllLines(f))
                    {
                        int tab = line.LastIndexOf('\t');
                        if (tab > 0)
                            Kept[line.Substring(0, tab)] = line.Substring(tab + 1) == "1";
                    }
                _mine = Path.Combine(_dir, DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Process.GetCurrentProcess().Id + ".tsv");
                var post = new HarmonyMethod(typeof(MeNormalMemo), nameof(AfterLoad));
                foreach (MethodInfo m in typeof(AssetBundle).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    ParameterInfo[] p = m.GetParameters();
                    if ((m.Name == "LoadFromFile" || m.Name == "LoadFromFileAsync") && p.Length >= 1 && p[0].ParameterType == typeof(string))
                        harmony.Patch(m, postfix: post);
                }
                MethodInfo get = typeof(AssetBundleCreateRequest).GetProperty("assetBundle")?.GetGetMethod();
                if (get != null)
                    harmony.Patch(get, postfix: new HarmonyMethod(typeof(MeNormalMemo), nameof(AfterRequest)));
                log.LogInfo("KKSR Host: ME normal memo on: " + _dir + " (" + Kept.Count + " answers kept)");
            }
            catch (Exception e)
            {
                _dir = null;
                log.LogWarning("KKSR Host: ME normal memo off: " + e.Message);
            }
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryW(string path);

        private static void AfterLoad(object __result, object[] __args)
        {
            if (__result == null || __args == null || __args.Length == 0 || !(__args[0] is string path))
                return;
            ulong offset = __args.Length >= 3 && __args[2] is ulong o ? o : 0UL;
            string file = path + "|" + offset;
            if (__result is AssetBundle bundle)
                BundleFile[bundle.GetInstanceID()] = file;
            else if (__result is AssetBundleCreateRequest request)
                RequestFile[request.GetHashCode()] = file;
        }

        private static void AfterRequest(AssetBundleCreateRequest __instance, AssetBundle __result)
        {
            if (__result != null && RequestFile.TryGetValue(__instance.GetHashCode(), out string file))
                BundleFile[__result.GetInstanceID()] = file;
        }

        private static string Identity(string file)
        {
            if (FileIdentity.TryGetValue(file, out string id))
                return id;
            string path = file.Substring(0, file.LastIndexOf('|'));
            var info = new FileInfo(path);
            id = info.Exists ? file + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks : null;
            FileIdentity[file] = id;
            return id;
        }

        /// <summary>The texture's provenance key, or null when it has none proven.</summary>
        internal static string KeyOf(Texture tex)
        {
            if (_dir == null || tex == null || string.IsNullOrEmpty(tex.name))
                return null;
            string stem = tex.name.ToLowerInvariant();
            string found = null;
            foreach (AssetBundle bundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (bundle == null)
                    continue;
                int id = bundle.GetInstanceID();
                if (!Names.TryGetValue(id, out Dictionary<string, List<string>> names))
                {
                    names = new Dictionary<string, List<string>>();
                    try
                    {
                        foreach (string a in bundle.GetAllAssetNames())
                        {
                            string s = Path.GetFileNameWithoutExtension(a).ToLowerInvariant();
                            if (!names.TryGetValue(s, out List<string> list))
                                names[s] = list = new List<string>();
                            list.Add(a);
                        }
                    }
                    catch (Exception)
                    {
                    }
                    Names[id] = names;
                }
                if (!names.TryGetValue(stem, out List<string> paths))
                    continue;
                foreach (string asset in paths)
                {
                    UnityEngine.Object o;
                    try
                    {
                        o = bundle.LoadAsset(asset, typeof(Texture));
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (!ReferenceEquals(o, tex))
                        continue;
                    if (found != null || !BundleFile.TryGetValue(id, out string file))
                        return null; // in two places, or a bundle not read from a file: no provenance
                    string identity = Identity(file);
                    if (identity == null)
                        return null;
                    found = identity + "|" + asset + "|" + tex.width + "x" + tex.height + "|" + (tex is Texture2D t2 ? t2.format.ToString() + "|" + t2.mipmapCount : tex.GetType().Name);
                }
            }
            return found;
        }

        internal static bool TryGet(string key, out bool answer) => Kept.TryGetValue(key, out answer);

        internal static void Put(string key, bool answer)
        {
            if (key.IndexOf('\t') >= 0 || key.IndexOf('\n') >= 0)
                return;
            Kept[key] = answer;
            Fresh.Append(key).Append('\t').Append(answer ? '1' : '0').Append('\n');
        }

        internal static void Flush()
        {
            if (_mine == null || Fresh.Length == 0)
                return;
            try
            {
                File.AppendAllText(_mine, Fresh.ToString());
                Fresh.Length = 0;
            }
            catch (Exception e)
            {
                _log.LogWarning("KKSR Host: ME normal memo: " + e.Message);
            }
        }
    }
}
