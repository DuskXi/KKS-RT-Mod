// KKS RT Bridge, 2026-11-14 (Angelina's eyeliner, on Koikatsu's eye white shader and left to the card by the
// takeover, white in a bright street with unified shading on and dark in every light in the game's own drawing, while
// Leftovers draws it at x1): what the game's shaders left on the characters read besides their own materials - the lights
// (Unity's forward passes take the brightest directional light the renderer's layer sees as _LightColor0 /
// _WorldSpaceLightPos0), the ambient (unity_SH* from RenderSettings' ambient probe), Illusion's globals - logged once each
// time [Debug] Log what game shaders read turns on, to set beside the same with unified shading off (the render bot:
// tools/rtbot/scripts/face_mesh_layer_ab.py --globals). Only reads.

using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge.Diagnostics
{
    internal static class GameShaderInputs
    {
        private static bool _was;

        // Illusion's globals the character shaders read (the KKP ports' includes: KKPEyeInput, KKPDiffuse, ...)
        private static readonly string[] VectorGlobals =
            { "_ambientshadowG", "_LineColorG", "_linewidthG", "_FaceNormalG", "_FaceShadowG", "_DetailBLineG", "_CustomAmbient" };

        internal static void Poll(bool on, BepInEx.Logging.ManualLogSource log, Camera camera)
        {
            if (on && !_was && log != null)
            {
                try
                {
                    log.LogInfo(Describe(camera));
                }
                catch (System.Exception e)
                {
                    log.LogWarning("Game shader inputs: " + e.GetType().Name + ": " + e.Message);
                }
            }
            _was = on;
        }

        private static string Describe(Camera camera)
        {
            var sb = new StringBuilder("Game shader inputs (frame ").Append(Time.frameCount).Append("): ");
            // the lights, brightest first: what a forward base pass may take as its main light, and the rest as pixel / vertex lights
            Light[] lights = Object.FindObjectsOfType<Light>().Where(l => l != null && l.isActiveAndEnabled)
                .OrderByDescending(l => l.intensity * l.color.maxColorComponent).Take(12).ToArray();
            sb.Append("lights ").Append(lights.Length).Append(" [");
            for (int i = 0; i < lights.Length; i++)
            {
                Light l = lights[i];
                Color lin = l.color.linear;
                sb.Append(i > 0 ? " | " : "").Append(l.name).Append(' ').Append(l.type).Append(" colour ").Append(Rgb(l.color))
                  .Append(" (linear ").Append(Rgb(lin)).Append(") x").Append(l.intensity.ToString("0.###"))
                  .Append(" mask 0x").Append(l.cullingMask.ToString("X8")).Append(' ').Append(l.renderMode).Append(" shadows ").Append(l.shadows);
                if (l.type == LightType.Directional)
                    sb.Append(" dir ").Append(V3(-l.transform.forward));
                else
                    sb.Append(" at ").Append(V3(l.transform.position)).Append(" range ").Append(l.range.ToString("0.#"));
            }
            sb.Append("]; ambient ").Append(RenderSettings.ambientMode).Append(" x").Append(RenderSettings.ambientIntensity.ToString("0.###"))
              .Append(" colour ").Append(Rgb(RenderSettings.ambientLight)).Append(" sky ").Append(Rgb(RenderSettings.ambientSkyColor))
              .Append(" equator ").Append(Rgb(RenderSettings.ambientEquatorColor)).Append(" ground ").Append(Rgb(RenderSettings.ambientGroundColor));
            SphericalHarmonicsL2 sh = RenderSettings.ambientProbe;
            sb.Append(" probe L0 ").Append(sh[0, 0].ToString("0.###")).Append('/').Append(sh[1, 0].ToString("0.###")).Append('/').Append(sh[2, 0].ToString("0.###"));
            sb.Append("; globals");
            foreach (string name in VectorGlobals)
                sb.Append(' ').Append(name).Append('=').Append(V4(Shader.GetGlobalVector(name)));
            Texture ramp = Shader.GetGlobalTexture("_RampG");
            sb.Append(" _RampG=").Append(ramp != null ? ramp.name + " " + ramp.width + "x" + ramp.height : "none");
            if (camera != null)
                sb.Append("; camera ").Append(camera.name).Append(" hdr ").Append(camera.allowHDR).Append(" mask 0x").Append(camera.cullingMask.ToString("X8"));
            sb.Append("; ").Append(KKSRTBridge.Leftovers.DescribeForDiagnostics(16));
            // the face renderers' own state and every material on them as it is now (a value the game or a mod sets on a material
            // after the takeover saved it would show here, against the same with unified shading off)
            int faces = 0;
            foreach (SkinnedMeshRenderer face in Object.FindObjectsOfType<SkinnedMeshRenderer>())
            {
                if (face == null || face.name != "cf_O_face" || faces >= 3)
                    continue;
                faces++;
                sb.Append("; face '").Append(face.transform.root.name).Append("' layer ").Append(face.gameObject.layer).Append(" receive ")
                  .Append(face.receiveShadows).Append(" cast ").Append(face.shadowCastingMode).Append(" probes ").Append(face.lightProbeUsage)
                  .Append(" block ").Append(face.HasPropertyBlock()).Append(':');
                foreach (Material m in face.sharedMaterials)
                {
                    if (m == null)
                        continue;
                    sb.Append(" [").Append(m.name).Append(" on ").Append(m.shader != null ? m.shader.name : "?").Append(" q").Append(m.renderQueue);
                    foreach (string p in new[] { "_Color", "_shadowcolor", "_ShadowColor", "_overcolor1" })
                        if (m.HasProperty(p))
                            sb.Append(' ').Append(p).Append('=').Append(V4(m.GetColor(p)));
                    if (m.HasProperty("_MainTex") && m.GetTexture("_MainTex") != null)
                        sb.Append(" _MainTex ").Append(m.GetTexture("_MainTex").width).Append('x').Append(m.GetTexture("_MainTex").height);
                    if (m.shaderKeywords.Length > 0)
                        sb.Append(" kw ").Append(string.Join(",", m.shaderKeywords));
                    sb.Append(']');
                }
            }
            return sb.ToString();
        }

        private static string Rgb(Color c) => "(" + c.r.ToString("0.###") + "," + c.g.ToString("0.###") + "," + c.b.ToString("0.###") + ")";

        private static string V3(Vector3 v) => "(" + v.x.ToString("0.##") + "," + v.y.ToString("0.##") + "," + v.z.ToString("0.##") + ")";

        private static string V4(Vector4 v) => "(" + v.x.ToString("0.###") + "," + v.y.ToString("0.###") + "," + v.z.ToString("0.###") + "," +
                                               v.w.ToString("0.###") + ")";
    }
}
