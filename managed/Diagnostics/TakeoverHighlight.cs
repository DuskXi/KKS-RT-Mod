// KKS RT Bridge, 2026-11-11 (a highlight view of every part not taken over): every visible part whose material
// is still on its own shader (not one of KKSUnified's) drawn over in a flat colour on the hooked camera: magenta a surface
// (queue below 3000), orange an overlay (a lens glow, a silhouette, glasses, tears). Rebuilt once a second while on; each new
// set is logged with its shaders and counts. Off by default ([Debug] Highlight what is not taken over).

using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge.Diagnostics
{
    internal sealed class TakeoverHighlight
    {
        private readonly ConfigEntry<bool> _on;
        private readonly ManualLogSource _log;
        private CommandBuffer _buffer;
        private Camera _camera;
        private Material _surface, _overlay;
        private float _next;
        private string _logged = "";
        private readonly List<Material> _materials = new List<Material>();
        private readonly Dictionary<string, string> _samples = new Dictionary<string, string>();

        internal TakeoverHighlight(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _on = config.Bind("Debug", "Highlight what is not taken over", false,
                "Every visible part whose material is still on its own shader, drawn over in a flat colour: magenta a surface, " +
                "orange an overlay (queue 3000 and up). The log lists the shaders and counts each time the set changes.");
        }

        internal void Update(Camera camera)
        {
            if (!_on.Value || camera == null)
            {
                Detach();
                return;
            }
            if (_camera != camera)
            {
                Detach();
                _next = 0f;
            }
            if (Time.unscaledTime < _next)
                return;
            _next = Time.unscaledTime + 1f;
            Build(camera);
        }

        private static Material Flat(Color colour)
        {
            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null)
                return null;
            var m = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            m.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            m.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            m.SetInt("_Cull", (int)CullMode.Off);
            m.SetInt("_ZWrite", 0);
            m.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            m.SetColor("_Color", colour);
            return m;
        }

        private static bool Ours(Shader shader) => shader.name.StartsWith("KKSUnified/", System.StringComparison.Ordinal) ||
                                                   shader.name.StartsWith("Hidden/KKSUnified", System.StringComparison.Ordinal);

        private void Build(Camera camera)
        {
            if (_surface == null)
                _surface = Flat(new Color(1f, 0f, 1f, 0.6f));
            if (_overlay == null)
                _overlay = Flat(new Color(1f, 0.55f, 0f, 0.6f));
            if (_surface == null || _overlay == null)
            {
                _log.LogWarning("Highlight: Hidden/Internal-Colored not found; nothing drawn");
                _on.Value = false;
                return;
            }
            if (_buffer == null)
                _buffer = new CommandBuffer { name = "KKS RT Bridge: not taken over (highlight)" };
            if (_camera != camera)
            {
                // after the bridge's exposure and film curve (same event, added later): the colours are shown as they are
                camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _buffer);
                _camera = camera;
            }
            _buffer.Clear();
            var counts = new Dictionary<string, int>();
            int parts = 0;
            foreach (Renderer r in Object.FindObjectsOfType<Renderer>())
            {
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer) || !r.enabled || !r.gameObject.activeInHierarchy ||
                    r.shadowCastingMode == ShadowCastingMode.ShadowsOnly || (camera.cullingMask & (1 << r.gameObject.layer)) == 0)
                    continue;
                int submeshes = r is SkinnedMeshRenderer smr ? (smr.sharedMesh != null ? smr.sharedMesh.subMeshCount : 0)
                                                               : r.GetComponent<MeshFilter>() is MeshFilter f && f.sharedMesh != null ? f.sharedMesh.subMeshCount : 0;
                if (submeshes == 0)
                    continue;
                r.GetSharedMaterials(_materials);
                for (int i = 0; i < _materials.Count; i++)
                {
                    Material m = _materials[i];
                    if (m == null || m.shader == null || Ours(m.shader) || Leftovers.DrawsNothing(m))
                        continue;
                    bool overlay = !Leftovers.Lit(m) || Leftovers.Additive(m);
                    _buffer.DrawRenderer(r, overlay ? _overlay : _surface, Mathf.Min(i, submeshes - 1));
                    parts++;
                    ChaControl owner = r.GetComponentInParent<ChaControl>();
                    string who = owner == null ? "" : "[" + (owner.fileParam != null && !string.IsNullOrEmpty(owner.fileParam.fullname) ? owner.fileParam.fullname : owner.name) + "] ";
                    string key = who + m.shader.name + " q" + m.renderQueue + " " + m.GetTag("RenderType", false, "-") + (overlay ? " (overlay)" : "") +
                                 (r is SkinnedMeshRenderer ? " skinned" : "");
                    counts.TryGetValue(key, out int n);
                    counts[key] = n + 1;
                    if (n == 0)
                        _samples[key] = r.name; // 2026-11-12: one renderer of each kind, by name, to find it
                }
            }
            string summary = parts + " parts: " + string.Join(", ", counts.OrderByDescending(e => e.Value)
                .Select(e => e.Key + " x" + e.Value + (_samples.TryGetValue(e.Key, out string sample) ? " (e.g. '" + sample + "')" : "")).ToArray());
            if (summary != _logged)
            {
                _logged = summary;
                _log.LogInfo("Highlight, not taken over: " + summary);
            }
        }

        private void Detach()
        {
            if (_camera != null && _buffer != null)
                _camera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _buffer);
            _camera = null;
        }
    }
}
