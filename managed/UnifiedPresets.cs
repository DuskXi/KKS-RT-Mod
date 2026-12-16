// KKS Unified: presets for the lighting styles. One preset = the style number, the ambient hemisphere and one row of
// parameters per material class (KKSUnified.cginc: _KKSU_ClassA / B / C / D, _KKSU_Tone). Kept as plain text files in
// BepInEx\config\KKSUnified\presets\<name>.txt, edited live from the panel and saved when it closes; a new style or a new
// class only needs new lines here and a new branch in the shaders.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace KKSRTBridge
{
    internal sealed class UnifiedPreset
    {
        internal const int ClassCount = 8;

        // the classes the shaders know (KKSU_CLASS_*), and their names in the panel
        internal static readonly string[] ClassNames = { "布料", "皮肤", "脸", "头发", "皮革", "金属", "宝石/玻璃", "半透明" };

        internal string Name = "现代二次元";
        internal float Style = 1f;
        // 0.5.2: off by default. Koikatsu's light already carries its own ambient (_CustomAmbient); the hemisphere on top
        // made everything brighter (so it is 0). It stays as the slot ray-traced indirect light will fill.
        internal Vector4 AmbientSky = new Vector4(0.55f, 0.58f, 0.66f, 0f);
        internal Vector4 AmbientGround = new Vector4(0.32f, 0.28f, 0.26f, 0f);
        internal readonly Vector4[] A = new Vector4[ClassCount]; // terminator position, softness, shadow-side brightness, cast shadow strength
        internal readonly Vector4[] B = new Vector4[ClassCount]; // highlight strength, tightness, rim strength, rim width
        internal readonly Vector4[] C = new Vector4[ClassCount]; // shadow-side tint rgb, saturation boost
        internal readonly Vector4[] D = new Vector4[ClassCount]; // 0.5.2: lit-side gradient, three free slots
        // 0.5.2: exposure, highlight knee (colours above it roll off towards white instead of clipping; 1 = off), two free
        internal Vector4 Tone = new Vector4(1f, 0.85f, 0f, 0f);
        // 0.6.0: how much the ray-traced occlusion darkens the shadow side and the lit side, two free
        internal Vector4 AO = new Vector4(0.8f, 0.3f, 0f, 0f);

        // the built-in modern anime starting point (this style since 2026-10-28)
        internal static UnifiedPreset ModernAnime()
        {
            var p = new UnifiedPreset();
            // terminators at 0.5 = where the geometry turns away from the light (geometry decides it)
            p.Set(0, new Vector4(0.50f, 0.06f, 0.55f, 1f), new Vector4(0.15f, 24f, 0.25f, 3f), new Vector4(0.85f, 0.85f, 0.95f, 0.25f)); // cloth
            p.Set(1, new Vector4(0.50f, 0.08f, 0.72f, 1f), new Vector4(0.10f, 32f, 0.30f, 3f), new Vector4(1.00f, 0.78f, 0.74f, 0.30f)); // skin (and face): warm shadow
            p.Set(2, new Vector4(0.50f, 0.08f, 0.72f, 1f), new Vector4(0.10f, 32f, 0.30f, 3f), new Vector4(1.00f, 0.78f, 0.74f, 0.30f)); // face: free slot, the shaders use the skin row
            p.Set(3, new Vector4(0.50f, 0.05f, 0.60f, 1f), new Vector4(0.00f, 1f, 0.30f, 3f), new Vector4(0.88f, 0.85f, 0.98f, 0.30f)); // hair
            p.Set(4, new Vector4(0.50f, 0.05f, 0.50f, 1f), new Vector4(0.60f, 48f, 0.30f, 3f), new Vector4(0.85f, 0.85f, 0.95f, 0.20f)); // leather
            p.Set(5, new Vector4(0.50f, 0.04f, 0.45f, 1f), new Vector4(1.00f, 64f, 0.40f, 2f), new Vector4(0.90f, 0.90f, 1.00f, 0.10f)); // metal
            p.Set(6, new Vector4(0.50f, 0.05f, 0.60f, 1f), new Vector4(1.20f, 96f, 0.50f, 2f), new Vector4(1.00f, 1.00f, 1.00f, 0.30f)); // gem / glass
            p.Set(7, new Vector4(0.50f, 0.08f, 0.65f, 0.7f), new Vector4(0.10f, 24f, 0.20f, 3f), new Vector4(0.90f, 0.90f, 0.95f, 0.20f)); // sheer
            // lit-side gradient (0.5.2): Koikatsu's ramp darkens the lit side towards the terminator; a flat lit side looked
            // over-lit ("像是灯打的很亮"). Less on hard, shiny materials.
            float[] gradient = { 0.20f, 0.25f, 0.25f, 0.20f, 0.20f, 0.10f, 0.10f, 0.20f };
            for (int i = 0; i < ClassCount; i++)
                p.D[i] = new Vector4(gradient[i], 0f, 0f, 0f);
            return p;
        }

        internal void Set(int index, Vector4 a, Vector4 b, Vector4 c)
        {
            A[index] = a;
            B[index] = b;
            C[index] = c;
        }

        internal void CopyFrom(UnifiedPreset other)
        {
            Name = other.Name;
            Style = other.Style;
            AmbientSky = other.AmbientSky;
            AmbientGround = other.AmbientGround;
            Array.Copy(other.A, A, ClassCount);
            Array.Copy(other.B, B, ClassCount);
            Array.Copy(other.C, C, ClassCount);
            Array.Copy(other.D, D, ClassCount);
            Tone = other.Tone;
            AO = other.AO;
        }

        // ---- files

        internal static string Folder => Path.Combine(Path.Combine(BepInEx.Paths.ConfigPath, "KKSUnified"), "presets");

        internal static string PathOf(string name) => Path.Combine(Folder, Sanitize(name) + ".txt");

        private static string Sanitize(string name)
        {
            var sb = new StringBuilder();
            foreach (char ch in name.Trim())
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
            return sb.Length > 0 ? sb.ToString() : "preset";
        }

        internal static List<string> List()
        {
            var names = new List<string>();
            if (Directory.Exists(Folder))
                foreach (string file in Directory.GetFiles(Folder, "*.txt"))
                    names.Add(Path.GetFileNameWithoutExtension(file));
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        internal void Save()
        {
            Directory.CreateDirectory(Folder);
            var sb = new StringBuilder();
            sb.AppendLine("# KKS Unified preset: style 0 = Vanilla Plus as forked, 1 = modern anime");
            sb.AppendLine("# class rows: A = terminator position, softness, shadow-side brightness, cast shadow strength;");
            sb.AppendLine("#             B = highlight strength, tightness, rim strength, rim width; C = shadow tint r g b, saturation boost;");
            sb.AppendLine("#             D = lit-side gradient, free, free, free");
            sb.AppendLine("# tone = exposure, highlight knee (1 = off), free, free");
            sb.AppendLine("# ao = ray-traced occlusion on the shadow side, on the lit side, free, free");
            sb.AppendLine("style=" + Style.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("ambientSky=" + Format(AmbientSky));
            sb.AppendLine("ambientGround=" + Format(AmbientGround));
            sb.AppendLine("tone=" + Format(Tone));
            sb.AppendLine("ao=" + Format(AO));
            for (int i = 0; i < ClassCount; i++)
            {
                sb.AppendLine("class." + i + ".A=" + Format(A[i]) + "    # " + ClassNames[i]);
                sb.AppendLine("class." + i + ".B=" + Format(B[i]));
                sb.AppendLine("class." + i + ".C=" + Format(C[i]));
                sb.AppendLine("class." + i + ".D=" + Format(D[i]));
            }
            File.WriteAllText(PathOf(Name), sb.ToString(), new UTF8Encoding(false));
        }

        // missing or broken lines keep the built-in values
        internal static UnifiedPreset Load(string name)
        {
            UnifiedPreset p = ModernAnime();
            p.Name = name;
            string path = PathOf(name);
            if (!File.Exists(path))
                return p;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw;
                int comment = line.IndexOf('#');
                if (comment >= 0)
                    line = line.Substring(0, comment);
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();
                if (key == "style")
                {
                    if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float style))
                        p.Style = style;
                }
                else if (key == "ambientSky")
                    TryParse(value, ref p.AmbientSky);
                else if (key == "ambientGround")
                    TryParse(value, ref p.AmbientGround);
                else if (key == "tone")
                    TryParse(value, ref p.Tone);
                else if (key == "ao")
                    TryParse(value, ref p.AO);
                else if (key.StartsWith("class.", StringComparison.Ordinal))
                {
                    string[] parts = key.Split('.');
                    if (parts.Length != 3 || !int.TryParse(parts[1], out int index) || index < 0 || index >= ClassCount)
                        continue;
                    if (parts[2] == "A")
                        TryParse(value, ref p.A[index]);
                    else if (parts[2] == "B")
                        TryParse(value, ref p.B[index]);
                    else if (parts[2] == "C")
                        TryParse(value, ref p.C[index]);
                    else if (parts[2] == "D")
                        TryParse(value, ref p.D[index]);
                }
            }
            return p;
        }

        private static string Format(Vector4 v) =>
            string.Join(",", new[] { v.x, v.y, v.z, v.w }.Select(f => f.ToString("0.###", CultureInfo.InvariantCulture)));

        private static void TryParse(string text, ref Vector4 target)
        {
            string[] parts = text.Split(',');
            var values = new float[4];
            for (int i = 0; i < 4; i++)
            {
                if (i >= parts.Length || !float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                    values[i] = target[i];
            }
            target = new Vector4(values[0], values[1], values[2], values[3]);
        }
    }

    internal static class FloatArrayExtensions
    {
        internal static IEnumerable<string> Select(this float[] values, Func<float, string> map)
        {
            foreach (float v in values)
                yield return map(v);
        }
    }
}
