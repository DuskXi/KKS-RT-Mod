// KKS Unified shaders: packs every shader under Assets/KKSUnified/Shaders into one AssetBundle the game (Unity 2019.4.9,
// Windows 64-bit, Direct3D 11) loads at run time. Run by build_shaders.ps1:
//   Unity.exe -batchmode -quit -projectPath <this project> -executeMethod KKSUnifiedBuild.Build -outputDir <folder>
// The shaders are a fork of xukmi's KKShadersPlus (MIT, see Assets/KKSUnified/LICENSE_KKShadersPlus.txt), renamed to
// KKSUnified/* so they never clash with the Vanilla Plus zipmod the game already has.

using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

public static class KKSUnifiedBuild
{
    public const string BundleName = "kks_unified.unity3d";

    public static void Build()
    {
        string output = Argument("-outputDir") ?? Path.GetFullPath("Build");
        Directory.CreateDirectory(output);
        string[] shaders = AssetDatabase.FindAssets("t:Shader", new[] { "Assets/KKSUnified/Shaders" })
            .Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        // 0.10.81: -shaderList <file>: only the shaders listed (asset paths, one a line). build_shaders.ps1 has copies of this
        // project compile groups of shaders at once this way; their compiled programs go into this project's shader cache
        // (Library/ShaderCache, named by their content), and the whole bundle is then built here from it
        string list = Argument("-shaderList");
        if (list != null)
        {
            var wanted = new System.Collections.Generic.HashSet<string>(File.ReadAllLines(list).Select(l => l.Trim()).Where(l => l.Length > 0),
                StringComparer.Ordinal);
            shaders = shaders.Where(wanted.Contains).ToArray();
        }
        Debug.Log("[KKSUnified] " + shaders.Length + " shaders: " + string.Join(", ", shaders));
        if (shaders.Length == 0)
        {
            Debug.LogError("[KKSUnified] no shaders found");
            EditorApplication.Exit(2);
            return;
        }
        // 0.9.55: the game renders in linear colour space: the shaders are compiled for it (UNITY_COLORSPACE_GAMMA undefined).
        // This project was in gamma space until 0.9.54: Unity's Standard BRDF then took a dielectric's F0 as 0.22 instead of
        // 0.04 and its diffuse x 0.78 - a grey sheen over every room surface (the ColorChecker's black came out 2.8 stops
        // too bright). Forced, and the bundle rebuilt whole (the incremental build does not see a colour space change)
        if (PlayerSettings.colorSpace != ColorSpace.Linear)
            PlayerSettings.colorSpace = ColorSpace.Linear;
        Debug.Log("[KKSUnified] colour space " + PlayerSettings.colorSpace);
        var bundle = new AssetBundleBuild { assetBundleName = BundleName, assetNames = shaders };
        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(output, new[] { bundle },
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.StrictMode | BuildAssetBundleOptions.DeterministicAssetBundle |
            BuildAssetBundleOptions.ForceRebuildAssetBundle,
            BuildTarget.StandaloneWindows64);
        if (manifest == null)
        {
            Debug.LogError("[KKSUnified] BuildAssetBundles failed");
            EditorApplication.Exit(1);
            return;
        }
        Debug.Log("[KKSUnified] built " + Path.Combine(output, BundleName));
    }

    private static string Argument(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
