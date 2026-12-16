// KKS RT Bridge, HDR output (docs/hdr/方案.md): the display's peak found by eye, as other games do it (2026-12-12: a bar compared
// against a white picture). The layer shows a white bar at the signal's most with squares of the level tried in it (HdrLayer.hlsl,
// Calibration), black round it and these controls below; from the display's own peak up the two look alike. What a display
// reports is often far off, and no software can read its HDR modes.
//
// Made when the calibration starts and gone when it ends. Meanwhile the cursor is free and the game takes no input: it is cleared in
// the player loop, right after Unity reads it and before any script's Update. Cleared in an Update of our own it came too late - the
// game took Esc for its "quit?" question and the Enter after it for "yes".

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace KKSRTBridge
{
    internal sealed class HdrCalibration : MonoBehaviour
    {
        private const int WindowId = 0x4B4B4852;
        private const float Least = 200f, Most = 4000f;

        private Action<float> _done; // the peak; 0 as the display reports it; below 0 nothing changed
        private float _tried, _reported;
        private CursorLockMode _lockWas;
        private bool _visibleWas;
        private Texture2D _dark;
        private GUIStyle _box, _text, _number, _button, _slider, _thumb;

        /// <summary>The level of the squares, nits.</summary>
        internal float Tried => Mathf.Round(_tried / 10f) * 10f;

        internal void Begin(float peak, float reported, Action<float> done)
        {
            _tried = Mathf.Clamp(peak, Least, Most);
            _reported = reported;
            _done = done;
            _lockWas = Cursor.lockState;
            _visibleWas = Cursor.visible;
            InLoop(true);
        }

        internal void End()
        {
            InLoop(false);
            Cursor.lockState = _lockWas;
            Cursor.visible = _visibleWas;
            if (_dark != null)
                Destroy(_dark);
            Destroy(this);
        }

        // after the game's scripts (they may lock the cursor again every frame)
        private void LateUpdate() => Hold();

        // Hold at the end of EarlyUpdate (Unity's input is read there), or out again; whatever others put into the loop stays
        private static void InLoop(bool on)
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                if (loop.subSystemList[i].type != typeof(EarlyUpdate))
                    continue;
                var systems = new List<PlayerLoopSystem>(loop.subSystemList[i].subSystemList);
                systems.RemoveAll(s => s.type == typeof(HdrCalibration));
                if (on)
                    systems.Add(new PlayerLoopSystem { type = typeof(HdrCalibration), updateDelegate = Hold });
                loop.subSystemList[i].subSystemList = systems.ToArray();
            }
            PlayerLoop.SetPlayerLoop(loop);
        }

        private static void Hold()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            Input.ResetInputAxes();
        }

        private void OnGUI()
        {
            float scale = Mathf.Clamp(Screen.height / 1080f, 0.5f, 4f);
            if (_box == null)
            {
                _dark = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                _dark.SetPixel(0, 0, new Color(0.07f, 0.07f, 0.08f, 1f));
                _dark.Apply();
                _box = new GUIStyle { normal = { background = _dark } };
                _box.onNormal.background = _dark;
                _text = new GUIStyle(GUI.skin.label) { fontSize = 20, alignment = TextAnchor.MiddleCenter, wordWrap = true, normal = { textColor = new Color(0.85f, 0.85f, 0.85f) } };
                _number = new GUIStyle(_text) { fontSize = 30 };
                // the panel's own, larger
                Ui.ControlPanel.Styles.Ensure();
                _button = new GUIStyle(Ui.ControlPanel.Styles.Button) { fontSize = 18 };
                _slider = new GUIStyle(Ui.ControlPanel.Styles.Slider);
                _thumb = new GUIStyle(Ui.ControlPanel.Styles.Thumb) { fixedWidth = 26f, fixedHeight = 26f };
            }
            GUI.depth = -1000;
            Matrix4x4 before = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            // HdrLayer.hlsl's Controls: the one part of the screen where the interface shows
            float w = Screen.width / scale, h = Screen.height / scale;
            GUI.ModalWindow(WindowId, new Rect(0.2f * w, 0.62f * h, 0.6f * w, 0.28f * h), Controls, GUIContent.none, _box);
            GUI.matrix = before;
        }

        private void Controls(int id)
        {
            float w = 0.6f * Screen.width / Mathf.Clamp(Screen.height / 1080f, 0.5f, 4f), middle = w * 0.5f;
            GUI.Label(new Rect(20f, 14f, w - 40f, 60f), "从左往右慢慢拖，直到白色横条里的方块刚好看不见，然后保存。\n方块一直看不见，就先往左拖到看得见。", _text);
            GUI.Label(new Rect(20f, 82f, w - 40f, 40f), Tried.ToString("0") + " 尼特", _number);
            // even steps to the eye: the slider runs in the logarithm
            _tried = Mathf.Exp(GUI.HorizontalSlider(new Rect(60f, 138f, w - 120f, 24f), Mathf.Log(_tried), Mathf.Log(Least), Mathf.Log(Most), _slider, _thumb));
            if (GUI.Button(new Rect(middle - 330f, 190f, 200f, 44f), "保存", _button))
                _done(Tried);
            else if (GUI.Button(new Rect(middle - 100f, 190f, 200f, 44f), "取消", _button))
                _done(-1f);
            else if (GUI.Button(new Rect(middle + 130f, 190f, 200f, 44f), "用显示器报告的 " + _reported.ToString("0"), _button))
                _done(0f);
            GUI.Label(new Rect(20f, 246f, w - 40f, 40f), "左右方向键：每次 10 尼特 · 回车：保存 · Esc：取消", _text);
            Event e = Event.current;
            if (e.type != EventType.KeyDown)
                return;
            if (e.keyCode == KeyCode.LeftArrow || e.keyCode == KeyCode.RightArrow)
                _tried = Mathf.Clamp(Tried + (e.keyCode == KeyCode.LeftArrow ? -10f : 10f), Least, Most);
            else if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
                _done(Tried);
            else if (e.keyCode == KeyCode.Escape)
                _done(-1f);
            else
                return;
            e.Use();
        }
    }
}
