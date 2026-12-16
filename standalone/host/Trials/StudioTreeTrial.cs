// KKSR Host, WP9 9F trial (2026-11-18): the Studio workspace tree's root inactive while a scene loads.
//
//   studioTree {active}      Studio.TreeNodeCtrl's m_ObjectRoot set active / inactive; answers how many nodes it holds
//
// A 33-person scene makes 9520 tree nodes (TreeNodeCtrl.AddNode 15.7 - 19.9 s). Made under an inactive parent, a node's UI
// components wake only when the root is activated again; this trial measures whether that is cheaper than waking each as it is
// made. The nodes themselves are still made (an object's visibility hangs on its tree node).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace KKSR.Host
{
    internal static class StudioTreeTrial
    {
        internal static void Register()
        {
            HostCommands.Register("studioTree", Run);
        }

        private static IEnumerator Run(Dictionary<string, object> request, JObj result)
        {
            bool active = HostCommands.Int(request, "active", 1) != 0;
            Type type = HarmonyLib.AccessTools.TypeByName("Studio.TreeNodeCtrl");
            UnityEngine.Object ctrl = type != null ? UnityEngine.Object.FindObjectOfType(type) : null;
            if (ctrl == null)
                throw new Exception("no Studio.TreeNodeCtrl (not in Studio?)");
            var root = type.GetField("m_ObjectRoot", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(ctrl) as GameObject;
            if (root == null)
                throw new Exception("no m_ObjectRoot");
            float t0 = Time.realtimeSinceStartup;
            root.SetActive(active);
            result["active"] = root.activeSelf;
            result["seconds"] = Math.Round(Time.realtimeSinceStartup - t0, 3);
            result["children"] = root.transform.childCount;
            yield break;
        }
    }
}
