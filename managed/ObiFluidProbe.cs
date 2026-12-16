// KKS RT Bridge, stage 2 (the skin line): what draws the H scene's semen, and drawing it physically. KKS simulates it with Obi Fluid
// (Obi.dll: particles that collide with simple colliders on the body - capsules and spheres, not the skinned mesh, so the stream
// can pass into the body or hang off it) and draws it in screen space (Obi.ObiFluidRenderer on the camera: the particles'
// thickness and depth, blurred, their normals rebuilt, shaded by its fluidMaterial over the picture). Not the skin's shader: none of
// the skin's liquid work reaches it, and its own shader ('Obi/Fluid/DielectricFluid') lights it with Unity's reflection cubemap -
// under the bridge the sky, read blurred: a flat blue-grey blob (2026-11-02: not like a layer on the skin).
// Each renderer's materials are logged once (shader, every property). With [Skin] Obi fluid with bridge lighting its fluidMaterial
// is shaded by KKSUnified/ObiFluid instead (the original shader put back when it is off), and the camera's axes handed to it each
// frame (a blit has only its orthographic quad's matrices).

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    internal static class ObiFluidProbe
    {
        private static bool _looked;
        private static Type _renderer;
        private static FieldInfo _fluidMaterial;
        private static readonly HashSet<int> _logged = new HashSet<int>();
        private static readonly Dictionary<int, Shader> _original = new Dictionary<int, Shader>(); // material id: Obi's own shader
        private static float _nextLook;
        private static readonly List<Component> _renderers = new List<Component>();
        private static readonly int RightId = Shader.PropertyToID("_KKSU_FluidRight"), UpId = Shader.PropertyToID("_KKSU_FluidUp"),
                                    ForwardId = Shader.PropertyToID("_KKSU_FluidForward"), ScaleId = Shader.PropertyToID("_KKSU_FluidScale");

        internal static void Frame(Camera camera, ManualLogSource log, Shader physical, bool on)
        {
            if (camera == null)
                return;
            try
            {
                if (!_looked)
                {
                    _looked = true;
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type t = null;
                        try { t = assembly.GetType("Obi.ObiFluidRenderer", false); } catch { }
                        if (t != null) { _renderer = t; break; }
                    }
                    _fluidMaterial = _renderer?.GetField("fluidMaterial", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                if (_renderer == null || _fluidMaterial == null)
                    return;
                // the camera's axes for KKSUnified/ObiFluid, every frame
                float tanY = Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad), tanX = tanY * camera.aspect;
                Transform t0 = camera.transform;
                Shader.SetGlobalVector(RightId, new Vector4(t0.right.x, t0.right.y, t0.right.z, tanX));
                Shader.SetGlobalVector(UpId, new Vector4(t0.up.x, t0.up.y, t0.up.z, tanY));
                Shader.SetGlobalVector(ForwardId, new Vector4(t0.forward.x, t0.forward.y, t0.forward.z, 1f));
                Shader.SetGlobalVector(ScaleId, new Vector4(1f, 0f, 0f, 0f));
                // the renderers on the camera: looked up every two seconds, their materials swapped every frame (Obi may rebuild)
                if (Time.unscaledTime >= _nextLook)
                {
                    _nextLook = Time.unscaledTime + 2f;
                    _renderers.Clear();
                    _renderers.AddRange(camera.GetComponents(_renderer));
                    foreach (Component c in _renderers)
                        Log(c, camera, log);
                }
                foreach (Component c in _renderers)
                {
                    if (c == null || !(_fluidMaterial.GetValue(c) is Material m) || m == null)
                        continue;
                    int id = m.GetInstanceID();
                    if (on && physical != null)
                    {
                        if (m.shader != physical)
                        {
                            _original[id] = m.shader;
                            m.shader = physical;
                            log.LogInfo("Obi fluid: '" + m.name + "' shaded by KKSUnified/ObiFluid (Obi's '" + _original[id]?.name + "' kept to put back)");
                        }
                    }
                    else if (_original.TryGetValue(id, out Shader own) && own != null && m.shader != own)
                    {
                        m.shader = own;
                        log.LogInfo("Obi fluid: '" + m.name + "' back on Obi's own shader '" + own.name + "'");
                    }
                }
            }
            catch (Exception e)
            {
                if (_logged.Add(-1))
                    log.LogWarning("Obi fluid: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void Log(Component c, Camera camera, ManualLogSource log)
        {
            if (c == null)
                return;
            foreach (string field in new[] { "fluidMaterial", "colorMaterial", "thickness_Material", "normal_ReconstructMaterial", "depth_BlurMaterial" })
            {
                FieldInfo f = _renderer.GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (!(f?.GetValue(c) is Material m) || m == null || !_logged.Add(m.GetInstanceID()))
                    continue;
                log.LogInfo("Obi fluid: " + field + " '" + m.name + "' shader '" + (m.shader != null ? m.shader.name : "-") + "' queue " +
                            m.renderQueue + " enabled " + ((Behaviour)c).enabled + " | " + Describe(m));
            }
            if (_logged.Add(c.GetInstanceID()))
            {
                // the thickness buffer's clear colour is a static of Obi.FluidRenderingUtils (what its rgb and alpha start from)
                FieldInfo clear = _renderer.Assembly.GetType("Obi.FluidRenderingUtils")?.GetField("thicknessBufferClear",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                log.LogInfo("Obi fluid renderer on " + camera.name + ": blurRadius " + _renderer.GetField("blurRadius")?.GetValue(c) + ", thicknessCutoff " +
                            _renderer.GetField("thicknessCutoff")?.GetValue(c) + ", thicknessBufferClear " + clear?.GetValue(null));
            }
        }

        private static string Describe(Material m)
        {
            var sb = new StringBuilder();
            Shader s = m.shader;
            if (s == null)
                return "";
            int count = s.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                string name = s.GetPropertyName(i);
                switch (s.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: sb.Append(name).Append('=').Append(m.GetColor(name)).Append(' '); break;
                    case ShaderPropertyType.Vector: sb.Append(name).Append('=').Append(m.GetVector(name)).Append(' '); break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range: sb.Append(name).Append('=').Append(m.GetFloat(name).ToString("0.###")).Append(' '); break;
                    case ShaderPropertyType.Texture:
                        Texture t = m.GetTexture(name);
                        sb.Append(name).Append('=').Append(t != null ? t.name : "-").Append(' ');
                        break;
                }
            }
            sb.Append("| keywords ").Append(string.Join(",", m.shaderKeywords));
            return sb.ToString();
        }
    }
}
