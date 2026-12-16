// KKS RT Bridge 0.11: lights the rule packs add to maps (lights: in a rule file, rules/1.1). RtBridgePlugin.SendRoomLights
// asks for them each time it builds the light list and adds them as lamps like the fixtures and street lamp heads it makes
// itself (sorted by how much of their light reaches the characters, ray-traced shadows, the scene's exposure). Which lights
// are on is decided again only when the map, the time of day, night / day or the rules change.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using UnityEngine;

namespace KKSRTBridge
{
    internal static partial class MaterialHooks
    {
        internal sealed class RuleLamp
        {
            internal string Id, Label, Origin, Description;
            internal Vector3 Position, Forward;
            internal float Cos, Candela, Range, NearPlane;
            internal Color Color;
            internal bool Shadows;
        }

        private static readonly List<RuleLamp> NoLamps = new List<RuleLamp>();
        private static List<RuleLamp> _lamps = NoLamps;
        private static string _lampsKey;

        /// <summary>The rule lights on now (for the inspector), and the scene facts they were decided by.</summary>
        internal static IList<RuleLamp> ActiveRuleLamps => _lamps;
        internal static MaterialFacts LampScene { get; private set; }

        internal static List<RuleLamp> RuleLights(BaseMap baseMap, int mapNo, string timeOfDay, bool night, bool indoors, string studioScene = "")
        {
            if (Engine == null)
                return NoLamps;
            try
            {
                Engine.EnsureBuilt();
                string key = Engine.CacheKey + "|" + mapNo + "|" + timeOfDay + "|" + night + "|" + indoors + "|" + MaterialSystem.Render.Mode + "|" + studioScene;
                if (key == _lampsKey)
                    return _lamps;
                _lampsKey = key;
                var scene = new MaterialFacts();
                scene.Set(MaterialFacts.Kind, "scene").Set(MaterialFacts.MapNo, mapNo).Set(MaterialFacts.Time, timeOfDay ?? "")
                     .Set(MaterialFacts.Night, night).Set(MaterialFacts.Indoors, indoors).Set(MaterialFacts.Mode, UnityFacts.ModeName(MaterialSystem.Render.Mode));
                try
                {
                    if (baseMap != null && baseMap.infoDic != null && baseMap.infoDic.TryGetValue(mapNo, out MapInfo.Param info) && info != null)
                    {
                        scene.Set(MaterialFacts.Map, info.MapName ?? "");
                        scene.Set(MaterialFacts.MapAsset, info.AssetName ?? "");
                        scene.Set("mapDisplay", info.DisplayName ?? "");
                    }
                }
                catch (Exception)
                {
                    // the map's names are a convenience; mapNo is enough
                }
                // 2026-12-15: in the studio a map is known by its scene alone (fact studio: true; mapAsset its scene's name)
                if (!string.IsNullOrEmpty(studioScene))
                    scene.Set(MaterialFacts.MapAsset, studioScene);
                scene.Set("studio", !string.IsNullOrEmpty(studioScene) || RtBridgePlugin.InStudioApp);
                scene.Freeze();
                LampScene = scene;
                GlobalsScene = scene; // 2026-11-10: the packs' shader globals are decided by the same scene facts
                if (Engine.Rules.Lights.Count == 0)
                {
                    _lamps = NoLamps;
                    return _lamps;
                }
                var lamps = new List<RuleLamp>();
                foreach (CompiledLight l in RuleLights_Active(scene))
                    lamps.Add(new RuleLamp
                    {
                        Id = l.Id, Label = l.Label, Origin = "pack " + l.PackId + " · " + l.Source, Description = l.Describe(),
                        Position = new Vector3((float)l.Position[0], (float)l.Position[1], (float)l.Position[2]),
                        Forward = new Vector3((float)l.Direction[0], (float)l.Direction[1], (float)l.Direction[2]),
                        Cos = (float)l.Cos, Candela = (float)l.Candela, Range = (float)l.Range, NearPlane = (float)l.NearPlane,
                        Color = new Color((float)l.Color[0], (float)l.Color[1], (float)l.Color[2]), Shadows = l.Shadows,
                    });
                _lamps = lamps;
                var sb = new System.Text.StringBuilder("Materials: rule lights on map " + mapNo + " " + scene.Text(MaterialFacts.Map) + " (" +
                                                       scene.Text(MaterialFacts.MapAsset) + ", " + (timeOfDay ?? "") + (night ? ", night" : ", day") + "): " + lamps.Count);
                foreach (RuleLamp r in lamps)
                    sb.Append(" | '").Append(r.Id).Append("' ").Append(r.Label).Append(": ").Append(r.Description).Append(" (").Append(r.Origin).Append(')');
                Log.LogInfo(sb.ToString());
                return _lamps;
            }
            catch (Exception e)
            {
                Failed("rule lights", e);
                _lamps = NoLamps;
                return _lamps;
            }
        }

        private static List<CompiledLight> RuleLights_Active(MaterialFacts scene) => KKSRT.Sdk.Materials.Engine.RuleLights.Active(Engine.Rules, scene);
    }
}
