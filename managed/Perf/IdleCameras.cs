// KKS RT Bridge, release prep (M1, docs/release/性能优化方案.md: seventeen characters rendered 22 cameras a frame).
// [Performance] Plugin cameras that draw nothing off. Each found by the plugin's own type and fields; if they are not there
// (another version) nothing is touched.
//
// AmazingNewAccessoryLogic (KKS_AmazingNewAccessoryLogic.dll) gives every character an "ANAL_UI_Camera" (AnalCharaController.Start,
// from its IL 2026-11-11): culling mask 0 (it draws no objects), its own render texture the screen's size with a 32-bit depth
// buffer, cleared every frame. Its only use is the logic graph editor: while displayGraph is true its post-render event draws the
// graph with GL and OnGUI shows it; displayGraph is set only by Show / Hide. Otherwise each one cleared a 4K colour and depth
// target and ran a camera every frame for nothing: 0.3 ms of main thread each (seventeen characters: about 5 ms) and about 66 MB
// of video memory each. Here: the camera is off while its graph is hidden (its texture released; Unity makes it again when the
// camera draws into it) and on again the frame the graph is shown.
//
// DynamicBoneDistributionEditor (KKS_DynamicBoneDistributionEditor.dll, DBDEUI.Start, from its IL 2026-11-11): one "DBDE_UI_Camera",
// the same kind (culling mask 0, a screen-sized texture with a 32-bit depth buffer cleared to transparent every frame); its
// AnimationCurveEditor sits on that camera and draws the bone curves only while a bone is being edited (currentEdit has a value)
// or the editor window is open (DBDEGetter set by Open, cleared by Close). 1.5 ms of main thread a frame with seventeen characters.
// Its OnGUI draws the texture over the whole screen every frame whatever it holds, so the texture is not released (a released
// one comes back with undefined contents) but cleared to transparent once as the camera goes off: what the camera last left in it
// when nothing was edited.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class IdleCameras
    {
        // one plugin's kind of idle camera: where its camera and texture are, when it is needed, what happens to the texture
        private sealed class Kind
        {
            internal string Plugin, Use;
            internal Type Type;
            internal FieldInfo Camera, Texture;
            internal Func<UnityEngine.Object, bool> Needed;
            internal bool ReleaseTexture; // false: cleared to transparent instead (the plugin draws it whatever it holds)
            internal UnityEngine.Object[] Owners = new UnityEngine.Object[0];
            internal readonly HashSet<Camera> Off = new HashSet<Camera>();
            internal int LoggedCount = -1;
        }

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly ConfigEntry<bool> _on;
        private readonly ManualLogSource _log;
        private readonly List<Kind> _kinds = new List<Kind>();
        private bool _looked;
        private float _nextScan;

        internal static IdleCameras Install(ConfigFile config, ManualLogSource log, MonoBehaviour host)
        {
            var cameras = new IdleCameras(config, log);
            host.StartCoroutine(cameras.EveryFrame());
            return cameras;
        }

        private IdleCameras(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _on = config.Bind("Performance", "Plugin cameras that draw nothing off", true,
                "2026-11-11 (M1): cameras plugins add that draw no objects into a screen-sized texture every frame, needed only while " +
                "the plugin's editor is open, off while it is closed and on again the moment it opens: AmazingNewAccessoryLogic's one " +
                "per character (its logic graph editor; seventeen characters: about 5 ms of the main thread and 1 GB of video memory) " +
                "and DynamicBoneDistributionEditor's one (its bone editor; 1.5 ms).");
        }

        private IEnumerator EveryFrame()
        {
            while (true)
            {
                yield return null; // after the frame's Update (the editors are opened from the UI there), before it renders
                try
                {
                    Step();
                }
                catch (Exception e)
                {
                    _log.LogWarning("Plugin cameras: stopped (" + e.Message + ")");
                    Restore();
                    _kinds.Clear();
                }
            }
        }

        private void Step()
        {
            if (!_looked)
                Look();
            if (_kinds.Count == 0)
                return;
            if (!_on.Value)
            {
                Restore();
                return;
            }
            bool scan = Time.unscaledTime >= _nextScan;
            if (scan)
                _nextScan = Time.unscaledTime + 2f;
            foreach (Kind kind in _kinds)
            {
                if (scan)
                {
                    kind.Owners = UnityEngine.Object.FindObjectsOfType(kind.Type);
                    kind.Off.RemoveWhere(c => c == null);
                }
                foreach (UnityEngine.Object owner in kind.Owners)
                {
                    if (owner == null)
                        continue;
                    if (!(kind.Camera.GetValue(owner) is Camera camera) || camera == null)
                        continue;
                    bool needed = kind.Needed(owner);
                    if (!needed && camera.enabled && camera.cullingMask == 0)
                    {
                        camera.enabled = false;
                        kind.Off.Add(camera);
                        if (kind.Texture.GetValue(owner) is RenderTexture texture && texture != null && texture.IsCreated())
                        {
                            if (kind.ReleaseTexture)
                                texture.Release();
                            else
                                ClearTexture(texture);
                        }
                    }
                    else if (needed && kind.Off.Remove(camera))
                        camera.enabled = true;
                }
                if (kind.Off.Count != kind.LoggedCount)
                {
                    kind.LoggedCount = kind.Off.Count;
                    _log.LogInfo("Plugin cameras: " + kind.Off.Count + " of " + kind.Plugin + "'s cameras off (" + kind.Use + " closed)");
                }
            }
        }

        private static void ClearTexture(RenderTexture texture)
        {
            RenderTexture before = RenderTexture.active;
            RenderTexture.active = texture;
            GL.Clear(true, true, Color.clear);
            RenderTexture.active = before;
        }

        private void Restore()
        {
            foreach (Kind kind in _kinds)
            {
                foreach (Camera camera in kind.Off)
                    if (camera != null)
                        camera.enabled = true;
                kind.Off.Clear();
            }
        }

        private void Look()
        {
            _looked = true;
            Type anal = null, dbde = null;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                anal = anal ?? assembly.GetType("AmazingNewAccessoryLogic.AnalCharaController", false);
                dbde = dbde ?? assembly.GetType("DynamicBoneDistributionEditor.DBDEUI", false);
            }
            if (anal != null)
            {
                FieldInfo camera = anal.GetField("rCam", Any), texture = anal.GetField("rTex", Any), shown = anal.GetField("displayGraph", Any);
                if (camera != null && texture != null && shown != null && camera.FieldType == typeof(Camera) &&
                    shown.FieldType == typeof(bool) && typeof(UnityEngine.Object).IsAssignableFrom(anal))
                    Add(new Kind
                    {
                        Plugin = "AmazingNewAccessoryLogic", Use = "its logic graph editor", Type = anal, Camera = camera, Texture = texture,
                        Needed = owner => (bool)shown.GetValue(owner), ReleaseTexture = true
                    });
                else
                    _log.LogInfo("Plugin cameras: AmazingNewAccessoryLogic without the fields known (rCam, rTex, displayGraph): left alone");
            }
            if (dbde != null)
            {
                FieldInfo camera = dbde.GetField("rCam", Any), texture = dbde.GetField("rTex", Any), edit = dbde.GetField("currentEdit", Any),
                          window = dbde.GetField("DBDEGetter", Any);
                bool nullable = edit != null && edit.FieldType.IsGenericType && edit.FieldType.GetGenericTypeDefinition() == typeof(Nullable<>);
                if (camera != null && texture != null && nullable && window != null && camera.FieldType == typeof(Camera) &&
                    !window.FieldType.IsValueType && typeof(UnityEngine.Object).IsAssignableFrom(dbde))
                    // a Nullable without a value comes back from GetValue as null
                    Add(new Kind
                    {
                        Plugin = "DynamicBoneDistributionEditor", Use = "its bone editor", Type = dbde, Camera = camera, Texture = texture,
                        Needed = owner => edit.GetValue(owner) != null || window.GetValue(owner) != null, ReleaseTexture = false
                    });
                else
                    _log.LogInfo("Plugin cameras: DynamicBoneDistributionEditor without the fields known (rCam, rTex, currentEdit, DBDEGetter): left alone");
            }
        }

        private void Add(Kind kind)
        {
            _kinds.Add(kind);
            _log.LogInfo("Plugin cameras: " + kind.Plugin + " found; its cameras off while " + kind.Use + " is closed");
        }
    }
}
