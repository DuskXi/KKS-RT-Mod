// KKSR Host (2026-11-18, the reload leak's video memory beyond Unity's textures): the bridge's own accounting, read only.
//
//   ledger {}  ->  {d3d11: [used, budget, nonLocalUsed, nonLocalBudget] MB through Unity's adapter, d3d12: the same through the
//                   bridge's, modules: {name: MB} (the bridge's memory ledger by module), counts: [meshes, texture copies, kept
//                   views, waiting], cardBc7: {encoded, failed, released, live, liveMB, sourceMB} (the card textures it compressed)}
using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace KKSR.Host
{
    internal static class Ledger
    {
        [DllImport("KKS_RTBridgeNative")] private static extern double RTB_GetMemoryLedger(double[] mb, int count, int[] counts4);
        [DllImport("KKS_RTBridgeNative")] private static extern int RTB_GetMemoryStatsBoth(double[] mb8);
        [DllImport("KKS_RTBridgeNative")] private static extern int RTB_TexCompressStats(int[] counts4, double[] mb2);

        private static readonly string[] Names =
        {
            "rtFull", "rtHalf", "reservoirs", "skin", "fixed", "accelerationStructures", "micromaps", "skinning", "textureCopies",
            "keptViews", "garbage", "liquid", "system"
        };

        internal static void Register()
        {
            HostCommands.Register("ledger", Run);
        }

        private static IEnumerator Run(Dictionary<string, object> request, JObj result)
        {
            try
            {
                var mb8 = new double[8];
                RTB_GetMemoryStatsBoth(mb8);
                result["d3d11"] = new List<object> { Math.Round(mb8[0]), Math.Round(mb8[1]), Math.Round(mb8[2]), Math.Round(mb8[3]) };
                result["d3d12"] = new List<object> { Math.Round(mb8[4]), Math.Round(mb8[5]), Math.Round(mb8[6]), Math.Round(mb8[7]) };
                var mb = new double[Names.Length];
                var counts = new int[4];
                double age = RTB_GetMemoryLedger(mb, mb.Length, counts);
                var modules = new JObj();
                for (int i = 0; i < Names.Length; i++)
                    modules[Names[i]] = Math.Round(mb[i], 1);
                result["modules"] = modules;
                result["ledgerAge"] = Math.Round(age, 1);
                result["counts"] = new List<object> { counts[0], counts[1], counts[2], counts[3] };
                var c4 = new int[4];
                var m2 = new double[2];
                RTB_TexCompressStats(c4, m2);
                result["cardBc7"] = new JObj
                {
                    ["encoded"] = c4[0], ["failed"] = c4[1], ["released"] = c4[2], ["live"] = c4[3], ["liveMB"] = Math.Round(m2[0], 1), ["sourceMB"] = Math.Round(m2[1], 1)
                };
            }
            catch (Exception e)
            {
                result["error"] = e.Message;
            }
            yield break;
        }
    }
}
