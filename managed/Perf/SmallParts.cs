// KKS RT Bridge, release prep (M1, docs/release/性能优化方案.md). [Performance] Character parts smaller than (px) not drawn: a
// character renderer whose bounds come out smaller than this on the screen is left out of Unity's drawing (forceRenderingOff).
// Measured 2026-11-11: Unity drawing the characters is the main thread's largest part with many of them - seventeen characters,
// 1202 renderers, each drawn several times (depth, outline, the colour): 11 ms a frame, the frame 34 -> 21 ms without them. At group
// distances most of a character's parts (accessories, nails, lashes, the inside of the mouth) are a few pixels or less.
// The ray tracing keeps every part (the bridge sends a renderer this hides: Culled), so their shadows and reflections stay.
// Each renderer is looked at every fourth frame (the cost spread); it comes back above 1.25 times the size (no flicker on the
// edge). Only renderers that were drawn are touched; one another plugin hides is left as it is.

using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class SmallParts
    {
        // the renderers hidden here (the bridge still sends them to the ray tracing)
        internal static readonly HashSet<Renderer> Culled = new HashSet<Renderer>();

        private readonly ConfigEntry<float> _pixels;
        private readonly ManualLogSource _log;
        private readonly List<Renderer> _renderers = new List<Renderer>();
        private readonly List<Renderer> _scratch = new List<Renderer>();
        private float _scanAt, _logAt;
        private int _turn;

        internal static SmallParts Install(ConfigFile config, ManualLogSource log, MonoBehaviour host)
        {
            var parts = new SmallParts(config, log);
            host.StartCoroutine(parts.EveryFrame());
            return parts;
        }

        private SmallParts(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _pixels = config.Bind("Performance", "Character parts smaller than (px) not drawn", 0f, new ConfigDescription(
                "2026-11-11 (M1): a character part (an accessory, nails, lashes ...) whose size on the screen is below this many pixels is " +
                "not drawn by Unity (with many characters drawing them is the main thread's largest cost); the ray tracing keeps it. " +
                "Back above 1.25 times this. 0: every part drawn.", new AcceptableValueRange<float>(0f, 64f)));
        }

        private IEnumerator EveryFrame()
        {
            while (true)
            {
                yield return null; // after Update, before LateUpdate and the cameras (the bounds are a frame old at most)
                try
                {
                    Step();
                }
                catch (Exception e)
                {
                    _log.LogWarning("Small character parts: " + e.Message);
                    RestoreAll();
                    _scanAt = Time.unscaledTime + 5f;
                }
            }
        }

        private void Step()
        {
            float limit = _pixels.Value;
            if (limit <= 0f)
            {
                RestoreAll();
                return;
            }
            Camera camera = Camera.main;
            if (camera == null)
                return;
            if (Time.unscaledTime >= _scanAt)
            {
                _scanAt = Time.unscaledTime + 2f;
                _renderers.Clear();
                foreach (ChaControl character in UnityEngine.Object.FindObjectsOfType<ChaControl>())
                {
                    character.GetComponentsInChildren(true, _scratch);
                    foreach (Renderer r in _scratch)
                        if (r != null && !(r is ParticleSystemRenderer))
                            _renderers.Add(r);
                }
                Culled.RemoveWhere(r => r == null);
            }
            // pixels per metre of size at one metre away: the screen's height over the view's height there
            float perMetre = camera.orthographic ? Screen.height / (2f * camera.orthographicSize)
                                                 : Screen.height / (2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad));
            Vector3 eye = camera.transform.position;
            _turn = (_turn + 1) & 3;
            for (int i = _turn; i < _renderers.Count; i += 4)
            {
                Renderer r = _renderers[i];
                if (r == null)
                    continue;
                bool culled = Culled.Contains(r);
                // only what is drawn otherwise: enabled, active, not hidden by anyone else
                if (!r.enabled || !r.gameObject.activeInHierarchy || (r.forceRenderingOff && !culled))
                {
                    if (culled)
                        Culled.Remove(r); // someone else took it over
                    continue;
                }
                float radius = Radius(r, out Vector3 centre);
                float distance = Vector3.Distance(eye, centre);
                float size = distance > radius ? 2f * radius * perMetre / (camera.orthographic ? 1f : distance) : float.MaxValue;
                if (!culled && size < limit)
                {
                    r.forceRenderingOff = true;
                    Culled.Add(r);
                }
                else if (culled && size > limit * 1.25f)
                {
                    r.forceRenderingOff = false;
                    Culled.Remove(r);
                }
            }
            if (Time.unscaledTime >= _logAt)
            {
                _logAt = Time.unscaledTime + 10f;
                LogSizes(camera, perMetre);
                _log.LogInfo("Small character parts: " + Culled.Count + " of " + _renderers.Count + " renderers below " + limit.ToString("0.#") + " px not drawn");
            }
        }

        // the part's own size: its mesh's bounds at the renderer's scale (a skinned part's renderer bounds are often set to the
        // whole body); where it is: the renderer's bounds' centre, or for a skinned one its mesh's centre through the root bone
        private static float Radius(Renderer r, out Vector3 centre)
        {
            Mesh mesh = null;
            Transform frame = r.transform;
            if (r is SkinnedMeshRenderer skinned)
            {
                mesh = skinned.sharedMesh;
                if (skinned.rootBone != null)
                    frame = skinned.rootBone;
            }
            else if (r is MeshRenderer)
            {
                MeshFilter filter = r.GetComponent<MeshFilter>();
                mesh = filter != null ? filter.sharedMesh : null;
            }
            if (mesh == null)
            {
                Bounds b = r.bounds;
                centre = b.center;
                return b.extents.magnitude;
            }
            Bounds local = mesh.bounds;
            Vector3 scale = r.transform.lossyScale;
            float s = Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
            centre = r is SkinnedMeshRenderer ? r.bounds.center : r.transform.TransformPoint(local.center);
            return local.extents.magnitude * s;
        }

        // 2026-11-11 (measurement): how big the drawn character parts are on the screen, every 10 s while the switch is on
        private void LogSizes(Camera camera, float perMetre)
        {
            int[] limits = { 4, 8, 16, 32, 64, 128, 256 };
            var skinned = new int[limits.Length + 1];
            var plain = new int[limits.Length + 1];
            int hidden = 0;
            Vector3 eye = camera.transform.position;
            foreach (Renderer r in _renderers)
            {
                if (r == null)
                    continue;
                if (!r.enabled || !r.gameObject.activeInHierarchy || (r.forceRenderingOff && !Culled.Contains(r)))
                {
                    hidden++;
                    continue;
                }
                float radius = Radius(r, out Vector3 centre);
                float distance = Vector3.Distance(eye, centre);
                float size = distance > radius ? 2f * radius * perMetre / (camera.orthographic ? 1f : distance) : float.MaxValue;
                int k = 0;
                while (k < limits.Length && size >= limits[k])
                    k++;
                if (r is SkinnedMeshRenderer)
                    skinned[k]++;
                else
                    plain[k]++;
            }
            var text = new System.Text.StringBuilder("Small character parts: sizes (skinned / other) ");
            for (int k = 0; k <= limits.Length; k++)
                text.Append(k == 0 ? "" : ", ").Append(k < limits.Length ? "<" + limits[k] : ">=" + limits[limits.Length - 1]).Append(" px ")
                    .Append(skinned[k]).Append('/').Append(plain[k]);
            text.Append("; not drawn anyway ").Append(hidden);
            _log.LogInfo(text.ToString());
        }

        private void RestoreAll()
        {
            if (Culled.Count == 0)
                return;
            foreach (Renderer r in Culled)
                if (r != null)
                    r.forceRenderingOff = false;
            _log.LogInfo("Small character parts: " + Culled.Count + " drawn again");
            Culled.Clear();
        }
    }
}
