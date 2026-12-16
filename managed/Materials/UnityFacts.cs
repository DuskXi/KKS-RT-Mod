// KKS RT Bridge 0.11: a Unity material's facts for the material system (names, shader, kind, properties on demand).

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KKSRTBridge
{
    internal static class UnityFacts
    {
        internal static MaterialFacts Build(MaterialEngine.Entry e)
        {
            Material m = e.Material;
            var facts = new MaterialFacts { UnityObject = m, Id = m != null ? m.GetInstanceID() : 0 };
            foreach (var t in e.Text)
                facts.Set(t.Key, t.Value);
            foreach (var n in e.Numbers)
                facts.Set(n.Key, n.Value);
            if (m == null)
                return facts;
            facts.Set(MaterialFacts.Material, m.name);
            facts.Set(MaterialFacts.Shader, m.shader != null ? m.shader.name : "");
            if (!e.Text.ContainsKey(MaterialFacts.Texture))
                facts.Set(MaterialFacts.Texture, ReadTexture(m, "_MainTex") ?? "");
            facts.Set(MaterialFacts.Queue, m.renderQueue);
            if (!e.Text.ContainsKey(MaterialFacts.Map))
            {
                MapNow(out int no, out string name, out string asset);
                facts.Set(MaterialFacts.Map, name ?? SceneManager.GetActiveScene().name);
                if (no >= 0)
                    facts.Set(MaterialFacts.MapNo, no);
                if (asset != null)
                    facts.Set(MaterialFacts.MapAsset, asset);
            }
            facts.Set(MaterialFacts.Mode, ModeName(MaterialSystem.Render.Mode));
            foreach (string k in m.shaderKeywords)
                facts.Keyword(k);
            // whether the shader declares any _KKSRT_* property (the material-properties stage skips the ~40 reads if not)
            facts.Set(MaterialPropertyStage.DeclaresFact, DeclaresKksrt(m.shader));
            // the readers hold the material weakly (the cached result keeps them for the inspector)
            var weak = new WeakReference(m);
            facts.PropertyReader = name => ReadProperty(weak.Target as Material, name);
            facts.TextureReader = name => ReadTexture(weak.Target as Material, name);
            return facts;
        }

        private static int _mapFrame = -1, _mapNo = -1;
        private static string _mapName, _mapAsset;
        private static BaseMap _baseMap;
        private static float _baseMapAt = -10f;

        /// <summary>A map destroyed is not kept by its managed half (2026-12-12; from RtBridgePlugin's one-second sweep).</summary>
        internal static void ForgetGone()
        {
            if (!ReferenceEquals(_baseMap, null) && _baseMap == null)
                _baseMap = null;
        }

        /// <summary>The map the game shows (its BaseMap: number, MapInfo name and asset), looked up at most once a frame.</summary>
        internal static void MapNow(out int no, out string name, out string asset)
        {
            if (_mapFrame != Time.frameCount)
            {
                _mapFrame = Time.frameCount;
                _mapNo = -1;
                _mapName = _mapAsset = null;
                try
                {
                    if (_baseMap == null && Time.unscaledTime - _baseMapAt > 1f)
                    {
                        _baseMapAt = Time.unscaledTime;
                        _baseMap = UnityEngine.Object.FindObjectOfType<BaseMap>();
                    }
                    if (_baseMap != null)
                    {
                        _mapNo = _baseMap.no;
                        if (_baseMap.infoDic != null && _baseMap.infoDic.TryGetValue(_mapNo, out MapInfo.Param info) && info != null)
                        {
                            _mapName = info.MapName;
                            _mapAsset = info.AssetName;
                        }
                    }
                }
                catch (Exception)
                {
                    _mapNo = -1;
                }
            }
            no = _mapNo;
            name = _mapName;
            asset = _mapAsset;
        }

        internal static string ModeName(GameMode mode)
        {
            switch (mode)
            {
                case GameMode.Title: return "title";
                case GameMode.MainGame: return "main";
                case GameMode.FreeH: return "freeh";
                case GameMode.Maker: return "maker";
                case GameMode.Studio: return "studio";
                case GameMode.Video: return "video";
                default: return "unknown";
            }
        }

        private static readonly Dictionary<string, int> Ids = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<int, bool> Declares = new Dictionary<int, bool>();

        private static int Id(string name)
        {
            if (!Ids.TryGetValue(name, out int id))
                Ids[name] = id = Shader.PropertyToID(name);
            return id;
        }

        private static bool DeclaresKksrt(Shader shader)
        {
            if (shader == null)
                return false;
            int key = shader.GetInstanceID();
            if (Declares.TryGetValue(key, out bool known))
                return known;
            bool any = false;
            for (int i = 0, n = shader.GetPropertyCount(); i < n && !any; i++)
                any = shader.GetPropertyName(i).StartsWith("_KKSRT_", StringComparison.Ordinal);
            return Declares[key] = any;
        }

        /// <summary>A property for the facts: "name" (a float), "name.r" / .g / .b / .a (a colour's channel), "texid:name"
        /// (the texture's instance id: a dependency on which texture is there). Null when the material has none.</summary>
        internal static double? ReadProperty(Material m, string name)
        {
            if (m == null)
                return null;
            try
            {
                if (name.StartsWith("texid:", StringComparison.Ordinal))
                {
                    int prop = Id(name.Substring(6));
                    if (!m.HasProperty(prop))
                        return null;
                    Texture t = m.GetTexture(prop);
                    return t != null ? t.GetInstanceID() : 0;
                }
                int dot = name.Length - 2;
                if (dot > 0 && name[dot] == '.' && "rgba".IndexOf(name[dot + 1]) >= 0)
                {
                    int prop = Id(name.Substring(0, dot));
                    if (!m.HasProperty(prop))
                        return null;
                    Color c = m.GetColor(prop);
                    switch (name[dot + 1])
                    {
                        case 'r': return c.r;
                        case 'g': return c.g;
                        case 'b': return c.b;
                        default: return c.a;
                    }
                }
                int id = Id(name);
                return m.HasProperty(id) ? m.GetFloat(id) : (double?)null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static string ReadTexture(Material m, string name)
        {
            if (m == null || !m.HasProperty(name))
                return null;
            Texture t = m.GetTexture(name);
            return t != null ? t.name : null;
        }
    }
}
