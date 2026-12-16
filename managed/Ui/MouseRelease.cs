// KKS RT Bridge (2026-11-13; seen in a live test: in the main game's walk the 3D view holds the mouse, so the F7 panel could not be
// clicked without opening Esc or the F1 / F2 menus first. Holding Alt gives the mouse to the panel, letting go gives it back to the game's 3D view). While the key is
// held and the game has the cursor locked or hidden, the cursor is free and shown and the game's input is cleared every frame (the
// view does not turn, a click on the panel does not reach the game); released, the cursor goes back to how the game had it.
// Generality: whatever locked the cursor (the main game's walk, another plugin's camera) - only Unity's own cursor state is touched,
// nothing of the game by name. Where the cursor is already free (the studio, H scenes, the maker) the key does nothing, so a game or
// plugin control on Alt there is left alone.

using System;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using UnityEngine;

namespace KKSRTBridge.Ui
{
    internal sealed class MouseRelease : MonoBehaviour
    {
        private ConfigEntry<KeyboardShortcut> _key;
        private bool _pressed, _engaged;
        private CursorLockMode _lockWas;
        private bool _visibleWas;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        internal static MouseRelease Install(GameObject host, ConfigFile config)
        {
            MouseRelease m = host.AddComponent<MouseRelease>();
            m._key = config.Bind("General", "Free the mouse while held", new KeyboardShortcut(KeyCode.LeftAlt),
                "2026-11-13: held, the mouse leaves the game's 3D view (the main game's walk keeps it) for the settings panel and other " +
                "windows; released, it goes back to the view. Only where the game holds the cursor.");
            return m;
        }

        // the key from Windows (Unity's own key state is cleared with the rest of the input while the key is held)
        private bool Down()
        {
            KeyCode key = _key.Value.MainKey;
            if (key == KeyCode.None || !Application.isFocused)
                return false;
            int vk = VirtualKey(key);
            if (vk != 0)
            {
                try { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
                catch (Exception) { }
            }
            return Input.GetKey(key);
        }

        private static int VirtualKey(KeyCode key)
        {
            switch (key)
            {
                case KeyCode.LeftAlt: return 0xA4;
                case KeyCode.RightAlt: return 0xA5;
                case KeyCode.LeftControl: return 0xA2;
                case KeyCode.RightControl: return 0xA3;
                case KeyCode.LeftShift: return 0xA0;
                case KeyCode.RightShift: return 0xA1;
                case KeyCode.Space: return 0x20;
                case KeyCode.Tab: return 0x09;
                case KeyCode.BackQuote: return 0xC0;
            }
            if (key >= KeyCode.A && key <= KeyCode.Z)
                return 0x41 + (key - KeyCode.A);
            if (key >= KeyCode.Alpha0 && key <= KeyCode.Alpha9)
                return 0x30 + (key - KeyCode.Alpha0);
            if (key >= KeyCode.F1 && key <= KeyCode.F12)
                return 0x70 + (key - KeyCode.F1);
            return 0;
        }

        private void Update()
        {
            bool down = Down();
            if (down && !_pressed)
            {
                _pressed = true;
                // only where the game holds the cursor
                _engaged = Cursor.lockState != CursorLockMode.None || !Cursor.visible;
                _lockWas = Cursor.lockState;
                _visibleWas = Cursor.visible;
            }
            else if (!down && _pressed)
            {
                _pressed = false;
                if (_engaged)
                {
                    _engaged = false;
                    Cursor.lockState = _lockWas;
                    Cursor.visible = _visibleWas;
                }
                return;
            }
            if (_engaged)
                Hold();
        }

        // after the game's own scripts (which may lock the cursor again every frame), and once more before the frame's GUI
        private void LateUpdate()
        {
            if (_engaged)
                Hold();
        }

        private void OnGUI()
        {
            if (_engaged && Event.current.type == EventType.Layout)
                Free();
        }

        private static void Hold()
        {
            Free();
            Input.ResetInputAxes(); // the view does not turn and the game takes no click while the mouse is out
        }

        private static void Free()
        {
            if (Cursor.lockState != CursorLockMode.None)
                Cursor.lockState = CursorLockMode.None;
            if (!Cursor.visible)
                Cursor.visible = true;
        }
    }
}
