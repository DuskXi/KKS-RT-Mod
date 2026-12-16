// KKS RT Bridge, 2026-11-12: the creator tools (docs/创作者工具.md). What they read from the rest of the bridge, handed over
// once by RtBridgePlugin.Start (Bridge), and what the rays were last given per material (RayNotes: noted where RtBridgePlugin
// sends a material's surface and cut-out to the native side, so the panel shows what was sent, not a guess at it).

using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKSRTBridge.Creator
{
    internal sealed class Bridge
    {
        internal UnifiedShading Unified;
        internal Func<Camera> Camera;               // the camera the bridge hooked (its command buffers, its picture)
        internal Func<Renderer, bool> InRays;       // the renderer's mesh is in the ray-traced scene
        internal Action<Material> Resend;           // forget what was sent for a material: its colour, glow and surface go again
        internal Func<Material, Shader> RoomOriginal; // a room material's shader before the bridge switched it (null: not switched)
    }

    /// <summary>What the panel asks of the studio and the maker (CreatorKkapi fills it when KKSAPI is loaded). Plain delegates:
    /// the tool itself never names a KKSAPI type, so it loads without KKSAPI.</summary>
    internal static class Link
    {
        internal static Func<bool> InStudio = () => false, InMaker = () => false;
        internal static Func<Renderer, string> OwnerName = r => null;          // the studio object holding a renderer (its workspace name)
        internal static Func<Renderer, string> SelectOwner = r => null;        // that object selected in the workspace; its name
        internal static Func<string> SelectedName = () => null;                // the workspace's selection
        internal static Func<List<Renderer>> SelectedRenderers = () => null;   // the parts of the workspace's selection
        internal static Func<ChaControl> MakerCharacter = () => null;          // the character the maker makes
        internal static Func<ChaControl, string, string> IntoCard = (c, yaml) => "KKSAPI 没装：卡里放不了规则包"; // null: done
        internal static Action Sync = () => { };
        internal static Action<Rect> EatInput = r => { };                      // clicks on the panel kept from the game's own interface
        internal static int SelectionVersion;                                  // bumped when the workspace's selection changes
    }

    internal static class RayNotes
    {
        internal struct Note
        {
            internal bool HasSurface;
            internal float Smoothness, Metallic, Transmission;
            internal bool HasCutout;
            internal float Cutoff; // < 0: solid (no cut-out)
            internal float At;
        }

        private static readonly Dictionary<int, Note> Notes = new Dictionary<int, Note>();

        // cutoff: NaN = not decided here (characters: SendMaterial notes it), < 0 = solid, else the alpha below which it is a hole
        internal static void Surface(int id, float smoothness, float metallic, float transmission, float cutoff)
        {
            Notes.TryGetValue(id, out Note n);
            n.HasSurface = true;
            n.Smoothness = smoothness;
            n.Metallic = metallic;
            n.Transmission = transmission;
            if (!float.IsNaN(cutoff))
            {
                n.HasCutout = true;
                n.Cutoff = cutoff;
            }
            n.At = Time.unscaledTime;
            Put(id, n);
        }

        internal static void Cutout(int id, float cutoff)
        {
            Notes.TryGetValue(id, out Note n);
            n.HasCutout = true;
            n.Cutoff = cutoff;
            n.At = Time.unscaledTime;
            Put(id, n);
        }

        private static void Put(int id, Note n)
        {
            if (Notes.Count > 50000 && !Notes.ContainsKey(id))
                Notes.Clear(); // materials of many scenes ago; what is drawn now is noted again within a second
            Notes[id] = n;
        }

        internal static bool TryGet(int id, out Note note) => Notes.TryGetValue(id, out note);
    }
}
