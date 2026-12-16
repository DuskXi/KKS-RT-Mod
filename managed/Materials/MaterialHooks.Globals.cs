// KKS RT Bridge, release prep (2026-11-10; docs/release/发布计划.md §5: the shaders customised without building anything
// again): shader global properties set by the rule packs (shaderGlobals:, rules/1.2) and by C# plugins
// (MaterialSystem.SetShaderGlobal), over what the bridge sets itself. Applied just before each camera culls (after the
// bridge's own per-frame and per-camera values), every frame, so they hold. Which pack entries are on is decided again
// only when the rules or the scene facts change (the map, the time of day, night / day, indoors, the mode: the same facts as
// the rule lights). Names: docs/materials/着色器参数手册.md.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using UnityEngine;

namespace KKSRTBridge
{
    internal static partial class MaterialHooks
    {
        internal sealed class ActiveGlobal
        {
            internal string Name, Origin, Description;
            internal int Id;
            internal float?[] Values;
            internal bool IsVector;
        }

        private static readonly List<ActiveGlobal> NoGlobals = new List<ActiveGlobal>();

        // per property set over: the value found before it (what the bridge set) and what was last written. A value that
        // differs from the last written one was set by someone since: that is the new "before". When nothing sets the
        // property any more and it still holds what was written, the "before" goes back (the bridge sets some properties
        // only when they change: they would keep the pack's value otherwise).
        private sealed class Held
        {
            internal Vector4 Before, Written;
            internal bool IsVector;
        }

        private static readonly Dictionary<int, Held> _held = new Dictionary<int, Held>();
        private static List<ActiveGlobal> _globals = NoGlobals;
        private static string _globalsKey;
        private static MaterialFacts _globalsScene;

        /// <summary>The scene facts the packs' shader globals are decided by (set with the rule lights'; null: none yet).</summary>
        internal static MaterialFacts GlobalsScene
        {
            get => _globalsScene;
            set
            {
                _globalsScene = value;
                _globalsKey = null;
            }
        }

        /// <summary>What is set now, packs first then plugins (for the inspector and the web page).</summary>
        internal static IList<ActiveGlobal> ActiveShaderGlobals => _globals;

        /// <summary>Every camera, before it culls (RtBridgePlugin.OnCameraPreCull).</summary>
        internal static void ApplyShaderGlobals()
        {
            if (Engine == null)
                return;
            try
            {
                string key = Engine.CacheKey + "|" + MaterialSystem.ShaderGlobalsVersion + "|" + (_globalsScene != null ? _globalsScene.Signature() : "-") +
                             "|" + MaterialSystem.Render.Mode;
                if (key != _globalsKey)
                    Decide(key);
                foreach (ActiveGlobal g in _globals)
                    Apply(g);
            }
            catch (Exception e)
            {
                Failed("shader globals", e);
                _globals = NoGlobals;
            }
        }

        private static void Decide(string key)
        {
            _globalsKey = key;
            Engine.EnsureBuilt();
            var list = new List<ActiveGlobal>();
            if (Engine.Rules.ShaderGlobals.Count > 0)
            {
                MaterialFacts scene = _globalsScene;
                if (scene == null)
                {
                    scene = new MaterialFacts();
                    scene.Set(MaterialFacts.Kind, "scene").Set(MaterialFacts.Mode, UnityFacts.ModeName(MaterialSystem.Render.Mode));
                    scene.Freeze();
                }
                foreach (CompiledShaderGlobal g in RuleShaderGlobals.Active(Engine.Rules, scene))
                    list.Add(new ActiveGlobal
                    {
                        Name = g.Name, Id = Shader.PropertyToID(g.Name), Origin = "pack " + g.PackId + " · " + g.Source,
                        Description = g.Label + ": " + g.Describe(), Values = Floats(g.Values), IsVector = g.IsVector,
                    });
            }
            foreach (MaterialSystem.ShaderGlobalOverride o in MaterialSystem.ShaderGlobalOverrides())
                list.Add(new ActiveGlobal
                {
                    Name = o.Name, Id = Shader.PropertyToID(o.Name), Origin = "plugin " + o.Origin, Description = o.Name,
                    Values = Floats(o.Values), IsVector = o.IsVector,
                });
            bool changed = list.Count != _globals.Count;
            _globals = list.Count > 0 ? list : NoGlobals;
            Release(list);
            if (list.Count > 0 || changed)
            {
                var sb = new System.Text.StringBuilder("Materials: shader globals set: " + list.Count);
                foreach (ActiveGlobal g in list)
                    sb.Append(" | ").Append(g.Description).Append(" (").Append(g.Origin).Append(')');
                Log.LogInfo(sb.ToString());
            }
        }

        private static float?[] Floats(double?[] values)
        {
            var f = new float?[values.Length];
            for (int i = 0; i < values.Length; i++)
                f[i] = values[i].HasValue ? (float)values[i].Value : (float?)null;
            return f;
        }

        private static void Apply(ActiveGlobal g)
        {
            Vector4 now = g.IsVector ? Shader.GetGlobalVector(g.Id) : new Vector4(Shader.GetGlobalFloat(g.Id), 0f, 0f, 0f);
            if (!_held.TryGetValue(g.Id, out Held held))
                _held[g.Id] = held = new Held { Before = now, Written = now, IsVector = g.IsVector };
            else if (now != held.Written)
                held.Before = now; // set by the bridge (or someone) since the last write
            if (!g.IsVector)
            {
                float f = g.Values[0] ?? 0f;
                Shader.SetGlobalFloat(g.Id, f);
                held.Written = new Vector4(f, 0f, 0f, 0f);
                return;
            }
            Vector4 v = now;
            if (g.Values[0].HasValue) v.x = g.Values[0].Value;
            if (g.Values[1].HasValue) v.y = g.Values[1].Value;
            if (g.Values[2].HasValue) v.z = g.Values[2].Value;
            if (g.Values[3].HasValue) v.w = g.Values[3].Value;
            Shader.SetGlobalVector(g.Id, v);
            held.Written = v;
        }

        // the properties nothing sets any more: their value from before, unless someone has set them since
        private static void Release(List<ActiveGlobal> on)
        {
            if (_held.Count == 0)
                return;
            var still = new HashSet<int>();
            foreach (ActiveGlobal g in on)
                still.Add(g.Id);
            var gone = new List<int>();
            foreach (KeyValuePair<int, Held> p in _held)
                if (!still.Contains(p.Key))
                    gone.Add(p.Key);
            foreach (int id in gone)
            {
                Held held = _held[id];
                _held.Remove(id);
                Vector4 now = held.IsVector ? Shader.GetGlobalVector(id) : new Vector4(Shader.GetGlobalFloat(id), 0f, 0f, 0f);
                if (now != held.Written)
                    continue;
                if (held.IsVector)
                    Shader.SetGlobalVector(id, held.Before);
                else
                    Shader.SetGlobalFloat(id, held.Before.x);
            }
        }
    }
}
