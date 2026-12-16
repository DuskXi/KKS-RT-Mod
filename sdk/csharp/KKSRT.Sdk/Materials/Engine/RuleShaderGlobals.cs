// KKS RT Bridge SDK engine: shader global properties the rule packs set (shaderGlobals: in a rule file, rules/1.2). Merged by
// id like the lights; which are on is decided by their conditions against the scene's facts (map, time of day, night,
// indoors, mode). Engine-neutral: the values as numbers, the host sets them on the engine's shader globals.

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials.Engine
{
    public sealed class CompiledShaderGlobal
    {
        public string Id, Label, PackId, Name;
        public SourceSpan Source = SourceSpan.None;
        public Condition When;
        /// <summary>Float: one value. Vector: four values, null where the bridge's own component stays.</summary>
        public double?[] Values;
        public bool IsVector;

        public string Describe()
        {
            if (!IsVector)
                return Name + " = " + N(Values[0]);
            string[] parts = Values.Select(v => v.HasValue ? N(v.Value) : "·").ToArray();
            return Name + " = (" + string.Join(", ", parts) + ")";
        }

        private static string N(double? v) => v.HasValue ? System.Math.Round(v.Value, 4).ToString(CultureInfo.InvariantCulture) : "·";
    }

    public static class RuleShaderGlobals
    {
        /// <summary>Compiles an entry (null: skipped, with the reason in errors).</summary>
        public static CompiledShaderGlobal Compile(ShaderGlobalModel m, string packId, List<DataError> errors)
        {
            if (m.Name == null)
                return null;
            bool components = m.X.HasValue || m.Y.HasValue || m.Z.HasValue || m.W.HasValue;
            if ((m.Value == null) == !components || (m.Value != null && (m.Value.Count < 1 || m.Value.Count > 4)))
                return null;
            var g = new CompiledShaderGlobal { Id = m.Id, Label = m.Label ?? m.Id, PackId = packId, Source = m.Source, Name = m.Name };
            g.When = Conditions.Compile(m.When, errors, "shaderGlobals." + m.Id + ".when");
            if (g.When == null)
                return null;
            if (components)
            {
                g.IsVector = true;
                g.Values = new[] { m.X, m.Y, m.Z, m.W };
            }
            else if (m.Value.Count == 1)
                g.Values = new double?[] { m.Value[0] };
            else
            {
                g.IsVector = true;
                g.Values = new double?[4];
                for (int i = 0; i < 4; i++)
                    g.Values[i] = i < m.Value.Count ? m.Value[i] : 0.0;
            }
            return g;
        }

        /// <summary>The entries whose conditions hold for a scene (kind "scene"), in merge order (later wins on one name).</summary>
        public static List<CompiledShaderGlobal> Active(RuleSet rules, MaterialFacts scene)
        {
            var on = new List<CompiledShaderGlobal>();
            var eval = new EvalContext { Facts = scene, State = new ResolveState(new ResolvedMaterial(scene)), NamesSources = new[] { MaterialFacts.Map } };
            foreach (CompiledShaderGlobal g in rules.ShaderGlobals)
            {
                eval.NamesSource = null;
                if (g.When.Test(eval))
                    on.Add(g);
            }
            return on;
        }
    }
}
