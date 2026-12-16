// KKS RT render bot, 2026-11-13 (docs/release/Mod体验优化路线.md section 2: a census of every shader the installed zipmods ship, not
// only those the cards use): the census's game side. The asset bundles given (extracted from the mods by
// tools/rtbot/scripts/zipmod_shader_census.py) are loaded one at a time, their shaders read and each asked of the bridge
// (KKSRTBridge.ShaderCensus.Ask, found by reflection as BotStats is) what its unified shading would do with it; one JSON line a
// shader into the session folder. Each bundle is unloaded (Unload(true)) as soon as it is read: nothing of a mod stays loaded.
// A bundle that cannot be loaded because the game already holds one with the same files (Sideloader, Material Editor's shader
// bundles) is read from the loaded one when its name matches, and left loaded; else written as not loaded - a result, not a
// failure.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRtBot
{
    public partial class RtBot
    {
        private MethodInfo _censusAsk;
        // the shader signatures (name, properties and passes) asked of the bridge in this session: a shader shipped again by
        // another mod is not measured again, its line names the signature (reused) instead of repeating the answer
        private readonly Dictionary<string, object> _censusAnswers = new Dictionary<string, object>();

        [BotCommand("shadercensus", Doc = "The zipmod shader census's game side: every shader of the asset bundles listed (files already " +
                                          "extracted), one JSON line each in the session folder - its name, properties, passes, queue and " +
                                          "what the bridge's unified shading would do with it for each part (KKSRTBridge.ShaderCensus.Ask). " +
                                          "Each bundle loaded, read and unloaded at once; one the game already holds is read from the loaded " +
                                          "one (by its name) and left loaded. Lines by their type: begin (a bundle about to be read: a crash " +
                                          "names its bundle), shader (name, supported, queue, renderType, properties [name, type, flags, " +
                                          "description, attributes, default, range, dimension], passes [name, lightMode], signature, bridge: " +
                                          "the measured facts (lit, seeThrough, solid, additive, multiplies) and kinds - clothes, skin, hair, " +
                                          "layer, faceLayer, faceMeshLayer, faceMeshPart, iris, sclera, room - each with target (null: left), route, left (why), " +
                                          "notUnderstood, protocol, coverage, protocolNotUnderstood; room also way and withoutPlace; reused: " +
                                          "a signature met earlier in the session, whose first line has the properties, passes and answer), " +
                                          "bundle (loaded own / held / no, scene, shaders, " +
                                          "ms, error), memory (every unloadevery bundles). Asked with the shader's own defaults (its queue, no " +
                                          "textures set). tools/rtbot/scripts/zipmod_shader_census.py drives it.")]
        [BotParam("list", "string", Doc = "a text file (UTF-8), one bundle a line: its file, a tab, the zipmod it came from, a tab, its entry " +
                                           "in the zipmod (abdata/...)")]
        [BotParam("out", "string", Default = "shaders.jsonl", Doc = "the JSON lines file in the session folder (appended)")]
        [BotParam("unloadevery", "int", Default = "20", Doc = "Resources.UnloadUnusedAssets after this many bundles")]
        [BotParam("stopmb", "number", Default = "0", Unit = "MB", Doc = "stops early (stopped: memory) when Unity's reserved memory passes " +
                                                                        "this after an unload; 0: never")]
        private IEnumerator CmdShaderCensus(BotCall call)
        {
            string listFile = call.Need("list");
            var bundles = new List<string[]>();
            foreach (string line in File.ReadAllLines(listFile, Encoding.UTF8))
                if (line.Trim().Length > 0)
                    bundles.Add(line.Split('\t'));
            string outPath = Path.Combine(_outDir, call.Str("out", "shaders.jsonl"));
            int unloadEvery = Math.Max(1, (int)call.Num("unloadevery", 20));
            double stopMb = call.Num("stopmb", 0);
            MethodInfo ask = CensusAsk();
            int done = 0, shaders = 0, own = 0, held = 0, notLoaded = 0, asked = 0;
            string stopped = null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using (var writer = new StreamWriter(outPath, true, new UTF8Encoding(false)))
            {
                foreach (string[] entry in bundles)
                {
                    string file = entry[0].Trim(), zipmod = entry.Length > 1 ? entry[1] : "", inZip = entry.Length > 2 ? entry[2] : "";
                    var begin = new Dictionary<string, object> { { "type", "begin" }, { "bundle", file }, { "zipmod", zipmod }, { "entry", inZip } };
                    writer.WriteLine(MiniJson.Write(begin));
                    writer.Flush();
                    var record = new Dictionary<string, object> { { "type", "bundle" }, { "bundle", file }, { "zipmod", zipmod }, { "entry", inZip } };
                    var bundleWatch = System.Diagnostics.Stopwatch.StartNew();
                    AssetBundle bundle = null;
                    bool ours = false;
                    Shader[] found = null;
                    try
                    {
                        bundle = AssetBundle.LoadFromFile(file);
                        ours = bundle != null;
                        if (bundle == null)
                            bundle = HeldBundle(inZip);
                        record["loaded"] = ours ? "own" : bundle != null ? "held" : "no";
                        if (bundle == null)
                        {
                            notLoaded++;
                            record["error"] = File.Exists(file) ? "not loaded (not a bundle for this Unity, or another with the same files is loaded and not found by its name)" : "file missing";
                        }
                        else
                        {
                            if (ours) own++; else held++;
                            record["name"] = bundle.name;
                            // a map's scene bundle: its shaders come only with its scene (not loaded here)
                            if (bundle.isStreamedSceneAssetBundle)
                                record["scene"] = true;
                            else
                                found = bundle.LoadAllAssets<Shader>();
                        }
                    }
                    catch (Exception e)
                    {
                        record["error"] = e.GetType().Name + ": " + e.Message;
                    }
                    int n = 0;
                    var frameWatch = System.Diagnostics.Stopwatch.StartNew();
                    if (found != null)
                        foreach (Shader shader in found)
                        {
                            // a frame now and then within a bundle of many shaders (the heartbeat; each question renders probes)
                            if (frameWatch.ElapsedMilliseconds > 2000)
                            {
                                writer.Flush();
                                yield return null;
                                frameWatch.Reset();
                                frameWatch.Start();
                            }
                            if (shader == null)
                                continue;
                            Dictionary<string, object> line;
                            try
                            {
                                line = DescribeShader(shader, ask, out bool reused);
                                if (!reused)
                                    asked++;
                            }
                            catch (Exception e)
                            {
                                line = new Dictionary<string, object> { { "name", SafeName(shader) }, { "error", e.GetType().Name + ": " + e.Message } };
                            }
                            line["type"] = "shader";
                            line["bundle"] = file;
                            line["zipmod"] = zipmod;
                            line["entry"] = inZip;
                            line["loaded"] = ours ? "own" : "held";
                            writer.WriteLine(MiniJson.Write(line));
                            n++;
                        }
                    shaders += n;
                    if (bundle != null && ours)
                    {
                        try
                        {
                            bundle.Unload(true);
                        }
                        catch (Exception e)
                        {
                            record["unloadError"] = e.Message;
                        }
                    }
                    record["shaders"] = n;
                    record["ms"] = Math.Round(bundleWatch.Elapsed.TotalMilliseconds, 1);
                    writer.WriteLine(MiniJson.Write(record));
                    writer.Flush();
                    done++;
                    if (done % unloadEvery == 0)
                    {
                        yield return Resources.UnloadUnusedAssets();
                        GC.Collect();
                        long reserved = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong();
                        writer.WriteLine(MiniJson.Write(new Dictionary<string, object>
                        {
                            { "type", "memory" }, { "bundles", done }, { "reservedMb", reserved / (1024 * 1024) },
                            { "allocatedMb", UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / (1024 * 1024) },
                            { "monoMb", GC.GetTotalMemory(false) / (1024 * 1024) }
                        }));
                        writer.Flush();
                        if (stopMb > 0 && reserved / (1024.0 * 1024.0) > stopMb)
                        {
                            stopped = "memory";
                            Log("shadercensus: Unity's reserved memory " + (reserved / (1024 * 1024)) + " MB past " + stopMb.ToString("0") + " MB: stopped after " + done + " bundles");
                            break;
                        }
                    }
                    else
                        yield return null; // a frame between bundles: the heartbeat goes on
                }
            }
            yield return Resources.UnloadUnusedAssets();
            Log("shadercensus: " + done + " of " + bundles.Count + " bundles (" + own + " loaded, " + held + " held by the game, " + notLoaded +
                " not loaded), " + shaders + " shaders (" + asked + " asked of the bridge, the rest known by their signature) in " +
                watch.Elapsed.TotalSeconds.ToString("0.0") + " s");
            call.Result["bundles"] = done;
            call.Result["listed"] = bundles.Count;
            call.Result["shaders"] = shaders;
            call.Result["asked"] = asked;
            call.Result["own"] = own;
            call.Result["held"] = held;
            call.Result["notLoaded"] = notLoaded;
            call.Result["seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 1);
            call.Result["out"] = Path.GetFileName(outPath);
            call.Result["stopped"] = stopped;
            call.Result["bridge"] = ask != null;
        }

        // the bridge's ShaderCensus.Ask (null: the bridge not loaded, or older than the census)
        private MethodInfo CensusAsk()
        {
            if (_censusAsk != null)
                return _censusAsk;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = a.GetType("KKSRTBridge.ShaderCensus", false);
                MethodInfo m = t?.GetMethod("Ask", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Shader) }, null);
                if (m != null && typeof(IDictionary<string, object>).IsAssignableFrom(m.ReturnType))
                    return _censusAsk = m;
            }
            Log("shadercensus: the bridge's KKSRTBridge.ShaderCensus.Ask not found: shaders are described, not asked");
            return null;
        }

        // a bundle the game holds that has these files: by its name against the entry's path under abdata (case and slashes aside)
        private static AssetBundle HeldBundle(string entry)
        {
            if (string.IsNullOrEmpty(entry))
                return null;
            string want = entry.Replace('\\', '/').ToLowerInvariant();
            int abdata = want.IndexOf("abdata/", StringComparison.Ordinal);
            if (abdata >= 0)
                want = want.Substring(abdata + "abdata/".Length);
            AssetBundle match = null;
            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (loaded == null || string.IsNullOrEmpty(loaded.name))
                    continue;
                string name = loaded.name.Replace('\\', '/').ToLowerInvariant();
                if (name == want || name.EndsWith("/" + want, StringComparison.Ordinal) || want.EndsWith("/" + name, StringComparison.Ordinal))
                {
                    if (match != null)
                        return null; // more than one: not told apart
                    match = loaded;
                }
            }
            return match;
        }

        private static string SafeName(Shader shader)
        {
            try
            {
                return shader.name;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        // a shader as it declares itself: its properties (name, type, flags, description, attributes, default), its passes (name,
        // LightMode), its queue and tags; and the bridge's answer
        private Dictionary<string, object> DescribeShader(Shader shader, MethodInfo ask, out bool reused)
        {
            reused = false;
            var line = new Dictionary<string, object> { { "name", shader.name }, { "supported", shader.isSupported }, { "queue", shader.renderQueue } };
            var properties = new List<object>();
            var signature = new StringBuilder(shader.name).Append('|').Append(shader.renderQueue);
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                string name = shader.GetPropertyName(i);
                ShaderPropertyType type = shader.GetPropertyType(i);
                var p = new Dictionary<string, object> { { "name", name }, { "type", type.ToString() } };
                ShaderPropertyFlags flags = shader.GetPropertyFlags(i);
                if (flags != ShaderPropertyFlags.None)
                    p["flags"] = flags.ToString();
                string description = shader.GetPropertyDescription(i);
                if (!string.IsNullOrEmpty(description) && description != name)
                    p["description"] = description;
                try
                {
                    string[] attributes = shader.GetPropertyAttributes(i);
                    if (attributes != null && attributes.Length > 0)
                        p["attributes"] = attributes;
                }
                catch (Exception)
                {
                }
                switch (type)
                {
                    case ShaderPropertyType.Float:
                        p["default"] = shader.GetPropertyDefaultFloatValue(i);
                        break;
                    case ShaderPropertyType.Range:
                        p["default"] = shader.GetPropertyDefaultFloatValue(i);
                        Vector2 range = shader.GetPropertyRangeLimits(i);
                        p["range"] = new List<object> { range.x, range.y };
                        break;
                    case ShaderPropertyType.Color:
                    case ShaderPropertyType.Vector:
                        Vector4 v = shader.GetPropertyDefaultVectorValue(i);
                        p["default"] = new List<object> { v.x, v.y, v.z, v.w };
                        break;
                    case ShaderPropertyType.Texture:
                        p["default"] = shader.GetPropertyTextureDefaultName(i);
                        p["dimension"] = shader.GetPropertyTextureDimension(i).ToString();
                        break;
                }
                properties.Add(p);
                signature.Append('|').Append(name).Append(':').Append((int)type).Append(':').Append((int)flags);
            }
            line["properties"] = properties;
            var passes = new List<object>();
            var lightModes = new ShaderTagId("LightMode");
            Material probe = null;
            try
            {
                probe = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                line["renderType"] = probe.GetTag("RenderType", false, "");
                for (int i = 0; i < probe.passCount; i++)
                {
                    string pass = probe.GetPassName(i);
                    string mode = i < shader.passCount ? shader.FindPassTagValue(i, lightModes).name : "";
                    passes.Add(new Dictionary<string, object> { { "name", pass }, { "lightMode", mode } });
                    signature.Append("|pass:").Append(pass).Append(':').Append(mode);
                }
            }
            finally
            {
                if (probe != null)
                    DestroyImmediate(probe);
            }
            line["passes"] = passes;
            string key;
            using (SHA1 sha = SHA1.Create())
                key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(signature.ToString()))).Replace("-", "").Substring(0, 16).ToLowerInvariant();
            line["signature"] = key;
            if (ask == null)
                return line;
            // a signature met before in this session: its line there has the properties, the passes and the answer
            if (_censusAnswers.ContainsKey(key))
            {
                reused = true;
                line.Remove("properties");
                line.Remove("passes");
                line["reused"] = true;
                return line;
            }
            object answer;
            try
            {
                answer = ask.Invoke(null, new object[] { shader });
            }
            catch (TargetInvocationException e)
            {
                answer = new Dictionary<string, object> { { "error", (e.InnerException ?? e).GetType().Name + ": " + (e.InnerException ?? e).Message } };
            }
            _censusAnswers[key] = answer;
            line["bridge"] = answer;
            return line;
        }
    }
}
