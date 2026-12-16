// KKS RT Bridge, release prep (2026-11-10, docs/release/发布计划.md §5): which card a character material belongs to, as the
// fact "card" (rules/1.2) - the scope of a card's own rule pack (CardData.cs). Noted by unified shading's scan (it walks each
// character's renderers) before it switches a material; read where a character material's facts are set.

using System.Collections.Generic;
using UnityEngine;

namespace KKSRTBridge
{
    internal static partial class MaterialHooks
    {
        private static readonly Dictionary<int, string> CardOfMaterial = new Dictionary<int, string>();

        /// <summary>A card's key: its seed as the skin keeps per-card values by (SkinBodyMask.SeedOf), "c" and eight hex digits.</summary>
        internal static string CardKeyOf(ChaControl character) =>
            character == null ? null : "c" + SkinBodyMask.SeedOf(character).ToString("x8");

        internal static void NoteCard(Material material, string key)
        {
            if (material != null && key != null)
                CardOfMaterial[material.GetInstanceID()] = key;
        }

        private static string CardOf(Material material) =>
            material != null && CardOfMaterial.TryGetValue(material.GetInstanceID(), out string key) ? key : null;
    }
}
