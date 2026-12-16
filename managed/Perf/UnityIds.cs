// KKS RT Bridge (2026-11-18, the standalone line's reload leak scan): whether a Unity object still exists, by its instance id,
// without holding a reference to it - a managed reference is enough to keep an asset from Resources.UnloadUnusedAssets, so a
// cache that held its source to know when the source goes kept it (and what it reaches) alive for good.
// Object.FindObjectFromInstanceID is internal in Unity 2019.4: found by reflection. Not there: Known is false and callers keep
// their old behaviour.

using System;
using System.Reflection;

namespace KKSRTBridge.Perf
{
    internal static class UnityIds
    {
        private static readonly Func<int, UnityEngine.Object> FindById = Make();

        internal static bool Known => FindById != null;

        /// <summary>The object with this instance id exists (not destroyed, not unloaded); true when that cannot be known.</summary>
        internal static bool Alive(int id) => FindById == null || FindById(id) != null;

        private static Func<int, UnityEngine.Object> Make()
        {
            MethodInfo m = typeof(UnityEngine.Object).GetMethod("FindObjectFromInstanceID", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                                                                null, new[] { typeof(int) }, null);
            if (m == null)
                return null;
            try
            {
                return (Func<int, UnityEngine.Object>)Delegate.CreateDelegate(typeof(Func<int, UnityEngine.Object>), m);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
