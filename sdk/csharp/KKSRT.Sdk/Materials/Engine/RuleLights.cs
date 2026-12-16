// KKS RT Bridge SDK engine: lights the rule packs add to maps (lights: in a rule file). Merged by id like rules; which are
// on is decided by their conditions against the scene's facts (map, time of day, night, indoors, mode). Engine-neutral:
// positions and directions as numbers, brightness in candela, colour as linear RGB.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials.Engine
{
    public sealed class CompiledLight
    {
        public string Id, Label, PackId;
        public SourceSpan Source = SourceSpan.None;
        public Condition When;
        public LightKind Kind;
        public double[] Position = new double[3];
        public double[] Direction = { 0, -1, 0 };
        /// <summary>Cosine of the cone's half-angle; -1 for a point light (every way).</summary>
        public double Cos = -1;
        public double Candela, Flux, Range = 60, NearPlane = 0.1;
        public double[] Color = { 1, 1, 1 };
        public double Temperature;
        public bool Shadows = true;
        public LightModel Model;

        public string Describe() =>
            Kind.ToString().ToLowerInvariant() + " at (" + N(Position[0]) + ", " + N(Position[1]) + ", " + N(Position[2]) + ")" +
            (Kind == LightKind.Spot ? " toward (" + N(Direction[0]) + ", " + N(Direction[1]) + ", " + N(Direction[2]) + "), cone " +
                                      N(Math.Acos(Cos) * 180 / Math.PI) + "°" : "") +
            ", " + N(Flux) + " lm (" + N(Candela) + " cd), " + (Temperature > 0 ? N(Temperature) + " K" : "colour (" + N(Color[0]) + ", " + N(Color[1]) + ", " + N(Color[2]) + ")") +
            ", range " + N(Range) + " m" + (Shadows ? "" : ", no shadows");

        private static string N(double v) => Math.Round(v, 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public static class RuleLights
    {
        /// <summary>Compiles a light (null: skipped, with the reason in errors).</summary>
        public static CompiledLight Compile(LightModel m, string packId, List<DataError> errors)
        {
            string path = "lights." + m.Id;
            if (m.Type == LightKind.Directional || m.Position == null || m.Position.Count != 3 || m.Intensity.HasValue == m.Flux.HasValue)
                return null;
            var l = new CompiledLight
            {
                Id = m.Id, Label = m.Label ?? m.Id, PackId = packId, Source = m.Source, Model = m, Kind = m.Type ?? LightKind.Point,
                Range = m.Range ?? 60, NearPlane = m.NearPlane ?? 0.1, Shadows = m.Shadows ?? true,
            };
            l.When = Conditions.Compile(m.When, errors, path + ".when");
            if (l.When == null)
                return null;
            for (int i = 0; i < 3; i++)
                l.Position[i] = m.Position[i];
            if (l.Kind == LightKind.Spot)
            {
                double[] d = m.Rotation != null ? Forward(m.Rotation[0], m.Rotation[1], m.Rotation[2]) : m.Direction != null ? m.Direction.ToArray() : new double[] { 0, -1, 0 };
                double len = Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]);
                l.Direction = new[] { d[0] / len, d[1] / len, d[2] / len };
                double angle = m.OuterConeAngle ?? (m.OuterConeDegrees.HasValue ? m.OuterConeDegrees.Value * Math.PI / 180 : Math.PI / 4);
                l.Cos = Math.Cos(Math.Min(Math.Max(angle, 1e-3), Math.PI));
            }
            double solid = l.Cos > -0.999 ? 2 * Math.PI * (1 - l.Cos) : 4 * Math.PI;
            l.Candela = m.Intensity ?? m.Flux.Value / solid;
            l.Flux = m.Flux ?? m.Intensity.Value * solid;
            if (m.Temperature.HasValue)
            {
                l.Temperature = m.Temperature.Value;
                l.Color = Kelvin(m.Temperature.Value);
            }
            else if (m.Color != null && m.Color.Count == 3)
                l.Color = m.Color.ToArray();
            return l;
        }

        /// <summary>Unity's forward (0, 0, 1) turned by Quaternion.Euler(x, y, z) (degrees: z, then x, then y).</summary>
        public static double[] Forward(double x, double y, double z)
        {
            double rx = x * Math.PI / 180, ry = y * Math.PI / 180;
            return new[] { Math.Sin(ry) * Math.Cos(rx), -Math.Sin(rx), Math.Cos(ry) * Math.Cos(rx) };
        }

        /// <summary>A black body's colour (Tanner Helland's fit, 1000 - 40000 K) as linear RGB, the largest channel 1.</summary>
        public static double[] Kelvin(double kelvin)
        {
            double t = kelvin / 100, r, g, b;
            r = t <= 66 ? 255 : 329.698727446 * Math.Pow(t - 60, -0.1332047592);
            g = t <= 66 ? 99.4708025861 * Math.Log(t) - 161.1195681661 : 288.1221695283 * Math.Pow(t - 60, -0.0755148492);
            b = t >= 66 ? 255 : t <= 19 ? 0 : 138.5177312231 * Math.Log(t - 10) - 305.0447927307;
            double[] c = { Linear(r), Linear(g), Linear(b) };
            double max = Math.Max(c[0], Math.Max(c[1], c[2]));
            return new[] { c[0] / max, c[1] / max, c[2] / max };
        }

        private static double Linear(double v)
        {
            double s = Math.Max(0, Math.Min(255, v)) / 255;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        /// <summary>The lights whose conditions hold for a scene (kind "scene": map, mapNo, mapAsset, time, night, indoors, mode).</summary>
        public static List<CompiledLight> Active(RuleSet rules, MaterialFacts scene)
        {
            var on = new List<CompiledLight>();
            var eval = new EvalContext { Facts = scene, State = new ResolveState(new ResolvedMaterial(scene)), NamesSources = new[] { MaterialFacts.Map } };
            foreach (CompiledLight l in rules.Lights)
            {
                eval.NamesSource = null;
                if (l.When.Test(eval))
                    on.Add(l);
            }
            return on;
        }
    }
}
