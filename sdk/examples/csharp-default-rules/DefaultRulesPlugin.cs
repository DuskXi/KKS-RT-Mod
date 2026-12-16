// Example: a side-loaded C# plugin that brings rules to KKS RT Bridge's material system.
//
// It registers default-rules.json (next to this DLL): the bridge's own default rules, the same as the built-in ones,
// written as one JSON file (KKSRT.Tool to-json rules\kksrt-default). Installed together with the built-in rules nothing
// changes (it overrides them rule by rule with the same rules); with [Materials] Only these sources (testing) =
// PluginsOnly the bridge uses only what plugins registered, and the picture must be the same as with the built-in rules.
//
// It also shows the two other things a C# plugin can do:
//   * a stage (code in the resolution chain): here one that only leaves a note on tatami materials (the inspector shows
//     it), changing nothing;
//   * a listener for the game's mode (main game, Free H, maker, CharaStudio, video), which is logged.
//
// Build: tools\materials\build_examples.ps1 (references KKSRT.Sdk.dll; never ship your own copy of it).

using System.IO;
using BepInEx;
using KKSRT.Sdk.Materials;

namespace KKSRT.Examples
{
    [BepInPlugin(GUID, "KKSRT example: default rules from a plugin", "1.0.0")]
    [BepInDependency("kks.rtbridge", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class DefaultRulesPlugin : BaseUnityPlugin, IRenderModeListener
    {
        public const string GUID = "kksrt.example.default-rules";

        private void Awake()
        {
            // the rules as text: from a file next to the DLL when there is one (edit it, no rebuild), else the copy compiled into
            // the DLL (an embedded resource: build_examples.ps1 embeds every .json / .yaml of the example's folder)
            string file = Path.Combine(Path.GetDirectoryName(Info.Location) ?? "", "default-rules.json");
            string text = null, from;
            if (File.Exists(file))
            {
                text = File.ReadAllText(file);
                from = file;
            }
            else
            {
                using (Stream s = typeof(DefaultRulesPlugin).Assembly.GetManifestResourceStream("default-rules.json"))
                    if (s != null)
                        using (var r = new StreamReader(s))
                            text = r.ReadToEnd();
                from = "the copy inside " + Path.GetFileName(Info.Location);
            }
            if (text == null)
            {
                Logger.LogWarning("default-rules.json is neither next to " + Info.Location + " nor inside it");
                return;
            }
            MaterialSystem.RegisterRulePack(GUID, "default-rules.json", text, "json");
            MaterialSystem.RegisterStage(new TatamiNote());
            MaterialSystem.AddRenderModeListener(this);
            Logger.LogInfo("registered default-rules.json (" + text.Length + " characters, from " + from + ") and a stage with KKS RT Bridge's material system " +
                           MaterialSystem.ApiMajor + "." + MaterialSystem.ApiMinor);
        }

        public void OnRenderContextChanged(RenderContext context) => Logger.LogInfo("game mode: " + context);

        /// <summary>A stage that changes nothing: it notes, on tatami floors, that a plugin saw them.</summary>
        private sealed class TatamiNote : IMaterialStage
        {
            public string Id => "kksrt.example.tatami-note";
            public int Order => 300; // after the rules and the built-in readers
            public bool AppliesTo(MaterialFacts facts) => facts.Text(MaterialFacts.Kind) == "map";

            public void Resolve(MaterialFacts facts, IResolveContext context)
            {
                string name = facts.Text(MaterialFacts.Material) ?? "";
                if (name.IndexOf("tatami", System.StringComparison.OrdinalIgnoreCase) < 0)
                    return;
                double roughness = context.Number(Params.Roughness, -1);
                context.Note("example plugin: a tatami, roughness " + roughness.ToString("0.00") + " as the rules decided");
            }
        }
    }
}
