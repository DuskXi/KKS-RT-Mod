// KKS RT Bridge, 2026-11-13 (docs/release/Mod体验优化路线.md section 2: a census of every shader the installed zipmods ship, not
// only those the cards use): what the bridge would do with a shader, asked by the render bot (tools/rtbot, its shadercensus
// command; found by reflection, as BotStats) for each shader of each mod bundle. Read-only: a temporary material made from the
// shader is put to the real takeover's decisions (UnifiedShading.Decide, OverlayDecision, EyeDecision; RtBridgePlugin.RoomDecision)
// with a census note - nothing switched, logged or remembered (Leftovers.Scratch forgets the measurements, the shader's protocol
// properties are dropped after). The material carries the shader's own defaults: its queue, no textures set; a real material
// on the same shader may be decided otherwise by its queue, its keywords and what it sets.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKSRTBridge
{
    public static class ShaderCensus
    {
        /// <summary>What the bridge would do with a material on this shader, for each part it can be: clothes (clothes and items),
        /// skin, hair, layer (a layer over another), faceLayer, iris, sclera (the face's layers and eyes by the game's lists), faceMeshLayer
        /// and faceMeshPart (another material on the face renderer than its skin: a layer past its submeshes, a submesh of its own;
        /// 2026-11-13) and
        /// room (a map's or a studio item's material). Each kind: target (the shader it would switch to, null: left), route,
        /// left (why), notUnderstood (its properties the target has no place for), and the protocol match when one ran (protocol,
        /// coverage, protocolNotUnderstood). Besides: the measured facts (lit, seeThrough, solid, additive, multiplies). An
        /// error entry instead when it cannot be asked. Main thread, outside a camera's rendering.</summary>
        public static IDictionary<string, object> Ask(Shader shader)
        {
            var answer = new Dictionary<string, object>();
            if (shader == null)
            {
                answer["error"] = "no shader";
                return answer;
            }
            UnifiedShading unified = UnifiedShading.Current;
            if (unified == null || unified.BundleShader("MainItemPlus") == null)
            {
                answer["error"] = "unified shading is not loaded (kks_unified.unity3d)";
                return answer;
            }
            bool known = unified.CensusKnows(shader); // a shader a real material uses (its bundle already loaded): its memory kept
            Material material = null;
            var scratch = new Leftovers.Scratch();
            try
            {
                material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                answer["queue"] = material.renderQueue;
                answer["renderType"] = material.GetTag("RenderType", false, "");
                answer["litPasses"] = Leftovers.Lit(shader);
                Fact(answer, "lit", () => Leftovers.Lit(material));
                Fact(answer, "seeThrough", () => Number(Leftovers.SeeThrough(material)));
                Fact(answer, "solid", () => Leftovers.SolidSurface(material));
                Fact(answer, "additive", () => Leftovers.Additive(material));
                Fact(answer, "multiplies", () => Leftovers.Multiplies(material));
                Dictionary<string, object> kinds = unified.CensusKinds(material);
                RtBridgePlugin plugin = BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(RtBridgePlugin.GUID, out BepInEx.PluginInfo info) ?
                    info.Instance as RtBridgePlugin : null;
                kinds["room"] = plugin != null ? plugin.RoomCensus(material) : new Dictionary<string, object> { { "error", "the bridge's plugin not found" } };
                answer["kinds"] = kinds;
            }
            catch (Exception e)
            {
                answer["error"] = e.GetType().Name + ": " + e.Message;
            }
            finally
            {
                if (material != null)
                    UnityEngine.Object.DestroyImmediate(material);
                scratch.Dispose();
                if (!known)
                    unified.CensusForget(shader);
            }
            return answer;
        }

        private static void Fact(Dictionary<string, object> answer, string name, Func<object> read)
        {
            try
            {
                answer[name] = read();
            }
            catch (Exception e)
            {
                answer[name] = "error: " + e.GetType().Name + ": " + e.Message;
            }
        }

        // a measurement for JSON: NaN (not measured) as null
        internal static object Number(float value) =>
            float.IsNaN(value) || float.IsInfinity(value) ? null : (object)Math.Round(value, 3);
    }

    internal sealed partial class UnifiedShading
    {
        // what ReadPbr takes from a PBR shader besides what its target has (the metal and gloss maps, the specular setup)
        private static readonly string[] PbrReads = { "_metallicglossmap", "_specglossmap", "_speccolor", "_colormask", "_basecolor" }; // 2026-11-13: _basecolor

        internal bool CensusKnows(Shader shader) => shader != null && _protocolProperties.ContainsKey(shader);

        // the census shader's protocol properties dropped (a shader of a bundle unloaded after the question)
        internal void CensusForget(Shader shader)
        {
            if (shader != null)
                _protocolProperties.Remove(shader);
        }

        // the character's parts, as the scan asks each (Update): the material on its own (clothes and items), as the body or the
        // face (skin), as hair, as a layer drawn over another (past the mesh's submeshes), as one of the face's layers and eyes
        internal Dictionary<string, object> CensusKinds(Material material)
        {
            var layer = CensusKind(material, false, true, false);
            // a layer over hair that is a gloss layer is hidden instead ([Unified shading] its option, IsGlossLayer)
            layer["glossLayerOnHair"] = IsGlossLayer(material);
            return new Dictionary<string, object>
            {
                { "clothes", CensusKind(material, false, false, false) },
                { "skin", CensusKind(material, true, false, false) },
                { "hair", CensusKind(material, false, false, true) },
                { "layer", layer },
                { "faceLayer", CensusFace(material, false, false) },
                { "faceMeshLayer", CensusFaceMeshLayer(material, true) },
                { "faceMeshPart", CensusFaceMeshLayer(material, false) },
                { "iris", CensusFace(material, true, false) },
                { "sclera", CensusFace(material, true, true) },
            };
        }

        // 2026-11-13: another material on the face renderer than the face's skin - a layer drawn again over its last submesh
        // (overlay: faceMeshLayer) or a submesh of its own (faceMeshPart: a modded head's eyeliner as cf_O_face's second material,
        // 2026-11-14) - as the scan asks it: the takeover (Decide, as the face's skin; a KKUTS layer over the face), then, when left,
        // the face layer's way (FaceMeshLayerDecision; UnifiedShading.cs SwitchFaceMeshLayer, [Unified shading] its switch on)
        private Dictionary<string, object> CensusFaceMeshLayer(Material material, bool overlay)
        {
            Dictionary<string, object> answer = CensusKind(material, true, overlay, false, true);
            if (answer.ContainsKey("error") || answer["target"] != null)
                return answer;
            object takeover = answer["left"]; // why the takeover left it
            var note = new CensusNote();
            try
            {
                string target = FaceMeshLayerDecision(material, out string route, out string why, note);
                answer = new Dictionary<string, object>
                {
                    { "target", target },
                    { "route", target != null ? route + " (left by the takeover: " + takeover + ")" : null },
                    { "left", target != null ? null : "the takeover: " + takeover + "; the face layer's way: " + why },
                };
                if (target != null)
                    answer["notUnderstood"] = NotUnderstoodBy(ProtocolProperties(material.shader), target.Substring(Prefix.Length));
                AddNote(answer, note);
            }
            catch (Exception e)
            {
                answer["error"] = e.GetType().Name + ": " + e.Message;
            }
            return answer;
        }

        private Dictionary<string, object> CensusKind(Material material, bool skin, bool overlay, bool hair, bool face = false)
        {
            var answer = new Dictionary<string, object>();
            var note = new CensusNote();
            try
            {
                Decision d = Decide(material, skin, overlay, hair, note, face);
                answer["target"] = d.Target != null ? Prefix + d.Target : null;
                answer["route"] = d.Target != null ? d.Route + (d.ByRole ? " (by the part, no protocol matched)" : "") : null;
                answer["left"] = d.Why;
                if (d.Target != null)
                    answer["notUnderstood"] = CensusNotUnderstood(material.shader, d);
                AddNote(answer, note);
            }
            catch (Exception e)
            {
                answer["error"] = e.GetType().Name + ": " + e.Message;
            }
            return answer;
        }

        private Dictionary<string, object> CensusFace(Material material, bool eye, bool sclera)
        {
            var answer = new Dictionary<string, object>();
            var note = new CensusNote();
            try
            {
                string route, why;
                string target = eye ? EyeDecision(material, sclera, out route, out why, note) : OverlayDecision(material, out route, out why, note);
                // ours must be in the bundle (an eye rule may name one of the game's own shaders: not looked up here)
                if (target != null && target.StartsWith(Prefix, StringComparison.Ordinal) && !_shaders.ContainsKey(target.Substring(Prefix.Length)))
                {
                    why = "the unified shader " + target + " is not in the bundle";
                    target = null;
                }
                answer["target"] = target;
                answer["route"] = target != null ? route : null;
                answer["left"] = why;
                if (target != null && target.StartsWith(Prefix, StringComparison.Ordinal))
                    answer["notUnderstood"] = NotUnderstoodBy(ProtocolProperties(material.shader), target.Substring(Prefix.Length));
                AddNote(answer, note);
            }
            catch (Exception e)
            {
                answer["error"] = e.GetType().Name + ": " + e.Message;
            }
            return answer;
        }

        // what the target has no place for whatever the route: the shader's protocol properties, less what the name rule's copy
        // map carries over and what the PBR translation reads
        private string[] CensusNotUnderstood(Shader shader, Decision d)
        {
            var own = new Dictionary<string, string>(ProtocolProperties(shader));
            Dictionary<string, string> copies = MaterialHooks.ShaderCopies(shader.name, out _, out _);
            if (copies != null)
                foreach (string source in copies.Values)
                    own.Remove(ProtocolName(source));
            if (d.PbrBySignature || MaterialHooks.PbrTarget(shader.name, out _))
                foreach (string read in PbrReads)
                    own.Remove(read);
            return NotUnderstoodBy(own, d.Target);
        }

        private static void AddNote(Dictionary<string, object> answer, CensusNote note)
        {
            if (note.Protocol != null || note.Overlay)
            {
                answer["protocol"] = note.Protocol != null ? Prefix + note.Protocol : null;
                answer["coverage"] = ShaderCensus.Number(note.Coverage);
                answer["protocolNotUnderstood"] = note.NotUnderstood ?? new string[0];
                if (note.Overlay)
                    answer["overlay"] = true;
            }
            if (!float.IsNaN(note.CoverOwn) || !float.IsNaN(note.CoverTheirs))
            {
                answer["coverOwn"] = ShaderCensus.Number(note.CoverOwn);
                answer["coverTheirs"] = ShaderCensus.Number(note.CoverTheirs);
            }
        }
    }

    public partial class RtBridgePlugin
    {
        // the room's answer for the census (RoomDecision with a census note: nothing logged, no shader noted)
        internal Dictionary<string, object> RoomCensus(Material material)
        {
            var answer = new Dictionary<string, object>();
            try
            {
                Shader room = _roomShader != null ? _roomShader : _unified != null ? _unified.BundleShader("RoomStandard") : null;
                var note = new UnifiedShading.CensusNote();
                RoomWay way = RoomDecision(material, "(census)", room, note, out bool cutout, out string blended, out string why);
                string target = way == RoomWay.Foliage ? "KKSUnified/RoomFoliage" :
                                way == RoomWay.MapItem || way == RoomWay.Standard || way == RoomWay.ByProperties ? "KKSUnified/RoomStandard" :
                                way == RoomWay.BlendedByProperties ? "KKSUnified/RoomBlend" :
                                way == RoomWay.Blended ? "KKSUnified/" + blended : null;
                answer["way"] = way.ToString();
                answer["target"] = target;
                answer["route"] = target != null ? why : null;
                answer["left"] = target == null ? why : null;
                if (target != null)
                    answer["cutout"] = cutout;
                // the textures that keep a material of this shader on its own once it sets them (the takeover's LosesTextures)
                if (room != null)
                    answer["withoutPlace"] = RoomTexturesWithoutPlace(material.shader, room, null).ToArray();
                if (note.Protocol != null)
                {
                    answer["protocol"] = "KKSUnified/" + note.Protocol;
                    answer["coverage"] = ShaderCensus.Number(note.Coverage);
                    answer["protocolNotUnderstood"] = note.NotUnderstood ?? new string[0];
                }
                answer["roomLightingOn"] = _rtLightingOn != null && _rtLightingOn.Value;
            }
            catch (Exception e)
            {
                answer["error"] = e.GetType().Name + ": " + e.Message;
            }
            return answer;
        }
    }
}
