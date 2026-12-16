// KKSR Host, WP9 9E (2026-12-12): the assets a scene will ask for, read ahead on Unity's own loading thread.
//
// A 4-character first load spends 2.7 s of main thread inside AssetBundle.LoadAsset, one asset after the other, after the map's
// own load has ended. What is asked for is the same every time for the same cards on the same map: recorded once (the game's
// AssetBundleManager.LoadAsset calls that gave an object: bundle, asset, type, manifest), it can be asked for at once, early,
// with LoadAssetAsync - the reading and deserializing on Unity's loading thread, the main thread left with the integration.
// The game's own call later gets the very object Unity has in memory (a bundle gives one object per asset while it is held).
//
// Sideloader turns every LoadAssetAsync into a wait on the main thread (its redirector hook); the host's own requests pass it by
// (ResourceRedirector's public hook, a higher priority) - only for assets whose plain call gave the bundle's own object when
// recorded (Plain), so that what Sideloader replaces (a covering bundle, a PNG, a list) is left to the game's call.
//
// Measured (trials/prefetch_trial.py, 4 characters, 350 assets): one after the other 1.9 s of main thread; ahead 0.3 s opening the
// bundles and 0.9 s of integration, spread over the frames.
//
// In use (KKSR_PREFETCH=1): the lists are kept by who asked - each card (the character whose Load / Reload / ChangeClothes is
// running) and each map - in KKSR_PREFETCH_DIR, so any group on any map finds its parts; a scene's lists are written when it
// stands (Keep), with what its assets proved to be (below). The bot says what comes (Coming: the cards and the map) as soon as it
// has the command. An asset goes into a list only if the bundle's own asynchronous load gives the very object the game's call
// got (asked once, when recorded: it is in memory then); sounds never (an instance is mute and reads none: QuietAudio.cs).
//
// Commands (the trial): prefetchRecord {on} / {file}; prefetchRun {file, mode: sync | async | check}.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using XUnity.ResourceRedirector;

namespace KKSR.Host
{
    public static class Prefetch
    {
        private struct Item
        {
            internal string Bundle, Asset, Type, Manifest;
            internal double Ms;
            internal bool Plain;
        }

        private static ManualLogSource _log;
        private static bool _recording, _ours;
        private static readonly List<Item> Recorded = new List<Item>();
        private static readonly HashSet<string> Seen = new HashSet<string>();
        private static readonly List<UnityEngine.Object> Held = new List<UnityEngine.Object>(); // what was read ahead stays until asked for

        private static string _dir;
        private static readonly Dictionary<string, List<Item>> Lists = new Dictionary<string, List<Item>>(); // by who asked, this scene's
        private static string _map = "map";
        private static int _asked, _kept;

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            if (Environment.GetEnvironmentVariable("KKSR_PREFETCH") == "1")
            {
                _dir = Environment.GetEnvironmentVariable("KKSR_PREFETCH_DIR");
                if (!string.IsNullOrEmpty(_dir))
                {
                    Directory.CreateDirectory(_dir);
                    Patch();
                    _recording = true;
                    log.LogInfo("KKSR Host: a scene's assets read ahead (KKSR_PREFETCH=1, lists in " + _dir + ")");
                }
            }
            HostCommands.Register("prefetchRecord", Record);
            HostCommands.Register("prefetchRun", Run);
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 2);

        private static bool _patched;

        private static void Patch()
        {
            if (_patched)
                return;
            _patched = true;
            MethodInfo load = typeof(AssetBundleManager).GetMethod("LoadAsset", BindingFlags.Static | BindingFlags.Public, null,
                new[] { typeof(string), typeof(string), typeof(Type), typeof(string) }, null);
            new Harmony("kksr.host.loader.prefetch").Patch(load, prefix: new HarmonyMethod(typeof(Prefetch), nameof(Before)),
                                                           postfix: new HarmonyMethod(typeof(Prefetch), nameof(After)));
            ResourceRedirection.RegisterAsyncAssetLoadingHook(int.MaxValue, OnAsync);
            var making = new Harmony("kksr.host.loader.prefetch.who");
            foreach (string name in new[] { "Load", "Reload", "ChangeClothes", "ChangeCoordinateTypeAndReload" })
                foreach (MethodInfo m in typeof(ChaControl).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (m.Name == name && !m.ContainsGenericParameters)
                        making.Patch(m, prefix: new HarmonyMethod(typeof(Prefetch), nameof(MakingBefore)), finalizer: new HarmonyMethod(typeof(Prefetch), nameof(MakingAfter)));
        }

        private static void OnAsync(AsyncAssetLoadingContext context)
        {
            if (_ours)
                context.Complete(true, false, null); // nobody else decides about it; Unity's own call runs
        }

        private static void Before(out long __state) => __state = Stopwatch.GetTimestamp();

        private static void After(object __result, string assetBundleName, string assetName, Type type, string manifestAssetBundleName, long __state)
        {
            if (!_recording || __result == null || assetBundleName == null || assetName == null || type == null)
                return;
            double ms = Ms(Stopwatch.GetTimestamp() - __state);
            if (type == typeof(AudioClip) || !Seen.Add(assetBundleName + "|" + assetName + "|" + type.FullName + "|" + manifestAssetBundleName))
                return;
            bool plain = false;
            try
            {
                // the same object from the bundle's own asynchronous load, Sideloader passed by (in memory now: no reading)?
                object o = AccessTools.Method(__result.GetType(), "GetAsset", new Type[0], new[] { typeof(UnityEngine.Object) })?.Invoke(__result, null);
                AssetBundle ab = AssetBundleManager.GetLoadedAssetBundle(assetBundleName, manifestAssetBundleName)?.Bundle;
                if (o is UnityEngine.Object got && got != null && ab != null)
                {
                    _ours = true;
                    try { plain = ReferenceEquals(ab.LoadAssetAsync(assetName, type)?.asset, got); }
                    finally { _ours = false; }
                }
            }
            catch (Exception)
            {
                // not told: left to the game
            }
            if (_dir != null)
            {
                string who = Who();
                if (!Lists.TryGetValue(who, out List<Item> list))
                    Lists[who] = list = new List<Item>();
                list.Add(new Item { Bundle = assetBundleName, Asset = assetName, Type = type.AssemblyQualifiedName, Manifest = manifestAssetBundleName, Ms = ms, Plain = plain });
            }
            Recorded.Add(new Item { Bundle = assetBundleName, Asset = assetName, Type = type.AssemblyQualifiedName, Manifest = manifestAssetBundleName, Ms = ms, Plain = plain });
        }

        // ---- in use

        // who asks: the character being made (her card's file name), else the map
        private static readonly Stack<string> Making = new Stack<string>();

        private static string Who() => Making.Count > 0 ? "card:" + Making.Peek() : _map;

        private static void MakingBefore(ChaControl __instance) => Making.Push(Path.GetFileName(__instance?.chaFile?.charaFileName ?? "?"));

        private static Exception MakingAfter(Exception __exception)
        {
            if (Making.Count > 0)
                Making.Pop();
            return __exception;
        }

        private static string FileOf(string who)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return Path.Combine(_dir, BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("2|" + who))).Replace("-", "").Substring(0, 24).ToLowerInvariant() + ".tsv");
        }

        // from the bot, as soon as it knows the scene: the cards' files and the map ("map:<number or name>|<time of day>")
        public static void Coming(string[] cards, string map)
        {
            try { CardAhead.Coming(cards); } catch (Exception e) { _log.LogWarning("KKSR Host: cards not read ahead: " + e.Message); }
            if (_dir == null)
                return;
            _map = "map:" + map;
            if (!CardAhead.On)
                Warm(cards);
            Lists.Clear();
            Seen.Clear();
            Recorded.Clear();
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                var items = new List<Item>();
                var had = new HashSet<string>();
                int lists = 0;
                foreach (string who in new[] { _map }.Concat(cards.Select(c => "card:" + Path.GetFileName(c))).Distinct())
                {
                    string file = FileOf(who);
                    if (!File.Exists(file))
                        continue;
                    lists++;
                    foreach (Item i in Read(file))
                        if (i.Plain && had.Add(i.Bundle + "|" + i.Asset + "|" + i.Type + "|" + i.Manifest))
                            items.Add(i);
                }
                foreach (Item i in items)
                    if (AssetBundleManager.GetLoadedAssetBundle(i.Bundle, i.Manifest) == null)
                        AssetBundleManager.LoadAssetBundle(i.Bundle, i.Manifest);
                _ours = true;
                foreach (Item i in items)
                {
                    AssetBundle ab = AssetBundleManager.GetLoadedAssetBundle(i.Bundle, i.Manifest)?.Bundle;
                    Type type = Type.GetType(i.Type);
                    if (ab == null || type == null)
                        continue;
                    AssetBundleRequest r = ab.LoadAssetAsync(i.Asset, type);
                    if (r == null)
                        continue;
                    _asked++;
                    r.completed += _ => { if (r.asset != null) Held.Add(r.asset); };
                }
                _log.LogInfo("KKSR Host: " + items.Count + " assets asked for ahead from " + lists + " lists of " + (cards.Length + 1) + " in " + Ms(Stopwatch.GetTimestamp() - t0) + " ms");
            }
            catch (Exception e)
            {
                _log.LogWarning("KKSR Host: reading ahead failed, the scene loads as before: " + e);
            }
            finally
            {
                _ours = false;
            }
        }

        // the card files themselves (60 - 120 MB each with their mods' textures) read once on workers of their own into Windows' file
        // cache: the game reads them as it always does, from memory. Nothing of the game is touched
        private static void Warm(string[] cards)
        {
            foreach (string card in cards.Distinct().Where(File.Exists))
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        long t0 = Stopwatch.GetTimestamp(), all = 0;
                        var block = new byte[1 << 20];
                        using (var f = new FileStream(card, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
                            for (int n; (n = f.Read(block, 0, block.Length)) > 0;)
                                all += n;
                        System.Threading.Interlocked.Add(ref _warmBytes, all);
                        System.Threading.Interlocked.Add(ref _warmTicks, Stopwatch.GetTimestamp() - t0);
                    }
                    catch (Exception)
                    {
                        // only a head start
                    }
                });
        }

        private static long _warmBytes, _warmTicks;

        // from the bot, when the scene stands: what was asked for, by whom (an asset asked for ahead was recorded as the game
        // asked for it all the same: the lists stay whole)
        public static void Keep()
        {
            if (_dir == null)
                return;
            foreach (KeyValuePair<string, List<Item>> l in Lists)
                try
                {
                    string file = FileOf(l.Key), aside = file + "." + Process.GetCurrentProcess().Id;
                    // what an earlier scene of hers asked for stays (another outfit, another map): the new first, 600 at most
                    var all = new List<string>(l.Value.Select(Row));
                    var had = new HashSet<string>(l.Value.Select(i => i.Bundle + "|" + i.Asset + "|" + i.Type + "|" + i.Manifest));
                    if (File.Exists(file))
                        all.AddRange(Read(file).Where(i => had.Add(i.Bundle + "|" + i.Asset + "|" + i.Type + "|" + i.Manifest)).Select(Row));
                    File.WriteAllLines(aside, all.Take(600).ToArray());
                    File.Copy(aside, file, true);
                    File.Delete(aside);
                    _kept++;
                }
                catch (Exception)
                {
                    // another instance writes it now: its list is as good
                }
            _log.LogInfo("KKSR Host: asked for in this scene: " + string.Join(", ", Lists.Select(l => l.Key + " " + l.Value.Count + " (" + l.Value.Count(i => i.Plain) + " to read ahead)").ToArray()));
            Lists.Clear();
        }

        private static string Row(Item i) => string.Join("\t", new[] { i.Bundle, i.Asset, i.Type, i.Manifest ?? "", i.Ms.ToString("R", System.Globalization.CultureInfo.InvariantCulture), i.Plain ? "1" : "0" });

        // from the bot: nobody sees the frames of a load (Clock/NoRenderWhileLoading.cs)
        public static void Unseen(bool yes) => NoRenderWhileLoading.Unseen(yes);

        internal static string Line() => _dir != null ? "read ahead: " + _asked + " asked for, " + Held.Count(o => o != null) + " held, " + _kept + " lists written, card files read first " + (_warmBytes >> 20) + " MB in " + Ms(_warmTicks) + " ms of workers" : null;

        private static IEnumerator Record(Dictionary<string, object> request, JObj result)
        {
            Patch();
            string file = HostCommands.Str(request, "file", null);
            if (file == null)
            {
                Recorded.Clear();
                Seen.Clear();
                _recording = true;
                result["recording"] = true;
                yield break;
            }
            _recording = false;
            File.WriteAllLines(file, Recorded.Select(Row).ToArray());
            result["items"] = Recorded.Count;
            result["plain"] = Recorded.Count(i => i.Plain);
            result["ms"] = Math.Round(Recorded.Sum(i => i.Ms), 1);
        }

        private static List<Item> Read(string file) => File.ReadAllLines(file).Select(l => l.Split('\t')).Where(p => p.Length >= 6).Select(p => new Item
        {
            Bundle = p[0], Asset = p[1], Type = p[2], Manifest = p[3].Length > 0 ? p[3] : null,
            Ms = double.Parse(p[4], System.Globalization.CultureInfo.InvariantCulture), Plain = p[5] == "1"
        }).ToList();

        private static IEnumerator Run(Dictionary<string, object> request, JObj result)
        {
            Patch();
            string mode = HostCommands.Str(request, "mode", "async");
            List<Item> items = Read(HostCommands.Str(request, "file", "")).Where(i => i.Plain).ToList();
            result["items"] = items.Count;
            long t0 = Stopwatch.GetTimestamp();
            if (mode != "async")
            {
                int same = 0, other = 0, none = 0;
                var ahead = new HashSet<int>(Held.Where(o => o != null).Select(o => o.GetInstanceID()));
                foreach (Item i in items)
                {
                    object op = AssetBundleManager.LoadAsset(i.Bundle, i.Asset, Type.GetType(i.Type), i.Manifest);
                    var o = op == null ? null : AccessTools.Method(op.GetType(), "GetAsset", new Type[0], new[] { typeof(UnityEngine.Object) })?.Invoke(op, null) as UnityEngine.Object;
                    if (o == null)
                        none++;
                    else if (ahead.Contains(o.GetInstanceID()))
                        same++;
                    else
                        other++;
                    if (mode == "sync" && o != null)
                        Held.Add(o);
                }
                result["ms"] = Ms(Stopwatch.GetTimestamp() - t0);
                result["theObjectReadAhead"] = same;
                result["another"] = other;
                result["nothing"] = none;
                yield break;
            }
            // the bundles opened first (the game's own function: its tables, its dependencies, Sideloader's redirection)
            var requests = new List<AssetBundleRequest>();
            int refused = 0;
            foreach (Item i in items)
                if (AssetBundleManager.GetLoadedAssetBundle(i.Bundle, i.Manifest) == null)
                    AssetBundleManager.LoadAssetBundle(i.Bundle, i.Manifest);
            result["openMs"] = Ms(Stopwatch.GetTimestamp() - t0);
            long t1 = Stopwatch.GetTimestamp();
            _ours = true;
            try
            {
                foreach (Item i in items)
                {
                    AssetBundle ab = AssetBundleManager.GetLoadedAssetBundle(i.Bundle, i.Manifest)?.Bundle;
                    AssetBundleRequest r = ab == null ? null : ab.LoadAssetAsync(i.Asset, Type.GetType(i.Type));
                    if (r == null)
                        refused++;
                    else
                        requests.Add(r);
                }
            }
            finally
            {
                _ours = false;
            }
            result["askMs"] = Ms(Stopwatch.GetTimestamp() - t1);
            int frames = 0;
            while (requests.Any(r => !r.isDone))
            {
                frames++;
                yield return null;
            }
            result["wallMs"] = Ms(Stopwatch.GetTimestamp() - t0);
            result["frames"] = frames;
            result["refused"] = refused;
            foreach (AssetBundleRequest r in requests)
                if (r.asset != null)
                    Held.Add(r.asset);
            result["got"] = Held.Count;
        }
    }
}
