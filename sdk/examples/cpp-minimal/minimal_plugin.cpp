// KKS RT Bridge material system: the smallest C++ plugin (sdk/examples/cpp-minimal).
//
// What it does, all of it invisible on screen (the renderer reads none of it):
//   * declares its own parameter "example.visited" (a number 0 ... 1, reserved: no effect);
//   * registers a rule pack whose only rule tags a material name no game asset has;
//   * registers a stage (order 300, after the built-in asset readers) that offers example.visited = 1 at the estimate
//     layer for every map material, and logs one line the first time it runs.
// The inspector (Ctrl+Shift+I, click a map surface) shows example.visited with "stage example.minimal.visit".
//
// Build: tools\materials\build_examples.ps1 (-> bin\examples\cpp-minimal\ExampleMinimal.kksrt.dll).

#include <kksrt/kksrt_material.hpp>

#include <string>

namespace {

constexpr const char* kPluginId = "example.minimal";
constexpr const char* kVisited = "example.visited"; // a plugin's parameters carry its own prefix

// Rule packs are the same files BepInEx\config\kks.rtbridge.materials\ takes (format "kksrt: rules/1"). This one adds a
// group whose rule matches only a material named exactly "kksrt_example_minimal_no_such_material" and writes no
// parameter: it shows the mechanics and changes nothing.
constexpr const char* kRules = R"(kksrt: rules/1
pack:
  id: example.minimal
  name: KKSRT example (C++ minimal)
  version: 1.0.0
  description: Example rule pack registered from C++. Matches no real material and writes no parameter.
groups:
  - id: example.minimal.tags
    label: example tags (never matches a real material)
    applies: map
    select: all
    rules:
      - id: example.minimal.never
        label: example rule
        when: { material: { equals: kksrt_example_minimal_no_such_material } }
        tags: [example.minimal]
)";

// A stage: applies() is the cheap filter (facts only), resolve() reads and offers values.
struct VisitStage {
    bool logged = false;

    bool applies(const kksrt::Facts& facts) const { return facts.kind() == "map"; }

    void resolve(kksrt::Context& ctx)
    {
        if (!logged) {
            logged = true;
            ctx.host().info("first map material seen: '" + std::string(ctx.facts.material()) + "'");
        }
        // only our own parameter, never roughness / metallic / anything the renderer reads
        ctx.set(kVisited, 1.0, kksrt::Layer::Estimate, "example: seen by the C++ minimal stage");
    }
};

bool Load(kksrt::Host& host)
{
    host.info("loading (C ABI " + std::to_string(KKSRT_API_MAJOR) + "." + std::to_string(KKSRT_API_MINOR) + ", bridge " +
              std::string(host.version()) + ")");

    if (host.find_param(kVisited) < 0) {
        kksrt::ParamSpec spec;
        spec.name = kVisited;
        spec.type = kksrt::ParamType::Number;
        spec.status = kksrt::ParamStatus::Reserved;
        spec.min = 0.0;
        spec.max = 1.0;
        spec.defaults = {0.0};
        spec.doc = "Example: 1 when the C++ minimal example's stage saw the material.";
        spec.doc_zh = "示例：C++ 最小示例插件的 stage 处理过这个材质时为 1。";
        KKSRT_Result r = host.register_param(spec);
        if (r < 0) {
            host.error(std::string("register_param failed: ") + kksrt::result_name(r));
            return false;
        }
    }

    KKSRT_Result r = host.register_rule_pack("example-minimal.yaml", kRules, "yaml");
    if (r < 0) {
        host.error(std::string("register_rule_pack failed: ") + kksrt::result_name(r));
        return false;
    }

    r = kksrt::register_stage(host, "example.minimal.visit", 300, VisitStage{});
    if (r < 0) {
        host.error(std::string("register_stage failed: ") + kksrt::result_name(r));
        return false;
    }
    return true;
}

} // namespace

extern "C" KKSRT_EXPORT int32_t KKSRT_CALL kksrt_plugin_main(const KKSRT_Host* host, KKSRT_PluginInfo* info)
{
    return kksrt::plugin_main(host, info, {kPluginId, "KKSRT example (C++ minimal)", "1.0.0"}, Load);
}
