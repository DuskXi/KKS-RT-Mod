// KKS RT Bridge material system: a header-only C++17 layer over the C ABI (kksrt_material.h, 1.0).
//
//   extern "C" KKSRT_EXPORT int32_t KKSRT_CALL kksrt_plugin_main(const KKSRT_Host* host, KKSRT_PluginInfo* info)
//   {
//       return kksrt::plugin_main(host, info, {"com.example.mine", "My plugin", "1.0.0"}, [](kksrt::Host& h) {
//           h.register_rule_pack("my-rules.yaml", kRulesText, "yaml");
//           return kksrt::register_stage(h, "com.example.mine.stage", 300, MyStage{}) >= 0;
//       });
//   }
//
// Nothing here throws across the ABI: the entry point and every stage callback catch exceptions (and log them); the
// wrappers of host functions are noexcept and return the host's KKSRT_Result codes. Strings the host returns come back
// as std::string_view and live as the C ABI says (a stage callback's until it returns; parameter descriptions for the
// whole process).

#pragma once

#include "kksrt_material.h"

#include <cmath>
#include <cstdio>
#include <exception>
#include <new>
#include <optional>
#include <string>
#include <string_view>
#include <type_traits>
#include <utility>
#include <vector>

namespace kksrt {

enum class Layer : int32_t {
    Fallback = KKSRT_LAYER_FALLBACK,
    Learned = KKSRT_LAYER_LEARNED,
    Estimate = KKSRT_LAYER_ESTIMATE,
    Default = KKSRT_LAYER_DEFAULT,
    Asset = KKSRT_LAYER_ASSET,
    Set = KKSRT_LAYER_SET,
    AssetExplicit = KKSRT_LAYER_ASSET_EXPLICIT,
    Material = KKSRT_LAYER_MATERIAL,
    Force = KKSRT_LAYER_FORCE,
};

enum class ParamType : int32_t {
    Number = KKSRT_PARAM_NUMBER,
    Color3 = KKSRT_PARAM_COLOR3,
    Color4 = KKSRT_PARAM_COLOR4,
    Bool = KKSRT_PARAM_BOOL,
    Text = KKSRT_PARAM_TEXT,
    Enum = KKSRT_PARAM_ENUM,
    Data = KKSRT_PARAM_DATA,
};

enum class ParamStatus : int32_t {
    Active = KKSRT_STATUS_ACTIVE,
    Reserved = KKSRT_STATUS_RESERVED,
};

enum class LogLevel : int32_t {
    Info = KKSRT_LOG_INFO,
    Warning = KKSRT_LOG_WARNING,
    Error = KKSRT_LOG_ERROR,
};

/// KKSRT_OK, KKSRT_NOT_FOUND and KKSRT_CLAMPED are successes; the KKSRT_E_* codes are not.
inline bool succeeded(KKSRT_Result r) noexcept { return r >= 0; }

inline const char* result_name(KKSRT_Result r) noexcept
{
    switch (r) {
    case KKSRT_OK: return "ok";
    case KKSRT_NOT_FOUND: return "not found";
    case KKSRT_CLAMPED: return "clamped";
    case KKSRT_E_ARGUMENT: return "bad argument";
    case KKSRT_E_UNKNOWN_PARAM: return "unknown parameter";
    case KKSRT_E_TYPE: return "wrong type";
    case KKSRT_E_VALUE: return "value not allowed";
    case KKSRT_E_STATE: return "not allowed now";
    case KKSRT_E_HOST: return "host failure";
    case KKSRT_E_UNSUPPORTED: return "not supported by this bridge";
    default: return "unknown result";
    }
}

/// A linear colour: components 3 (RGB, a ignored) or 4 (RGBA).
struct Color {
    double r = 0.0, g = 0.0, b = 0.0, a = 1.0;
    int32_t components = 3;

    static Color rgb(double red, double green, double blue) noexcept { return Color{red, green, blue, 1.0, 3}; }
    static Color rgba(double red, double green, double blue, double alpha) noexcept { return Color{red, green, blue, alpha, 4}; }
};

namespace detail {
inline std::string_view view(const char* s) noexcept { return s != nullptr ? std::string_view(s) : std::string_view(); }

template <class T>
inline constexpr bool always_false = false;

inline std::string number_text(double v)
{
    char buffer[64];
    std::snprintf(buffer, sizeof buffer, "%.9g", v);
    return buffer;
}
} // namespace detail

/// A parameter as the host describes it (param_info). The strings belong to the host and live for the whole process.
struct ParamDesc {
    int32_t index = -1;
    std::string_view name, unit, since, origin, gltf_name, doc, doc_zh, default_text;
    ParamType type = ParamType::Number;
    ParamStatus status = ParamStatus::Reserved;
    int32_t components = 0;
    bool has_min = false, has_max = false;
    double min = -HUGE_VAL, max = HUGE_VAL;
    std::vector<double> defaults;
    std::vector<std::string_view> enum_values;
};

/// A parameter a plugin declares (register_param). Defaults: a number without bounds, reserved, since 1.0.
struct ParamSpec {
    std::string name; // "myplugin.wetness": a plugin's parameters need its own prefix
    ParamType type = ParamType::Number;
    ParamStatus status = ParamStatus::Reserved;
    std::optional<double> min, max;
    std::vector<double> defaults; // up to 4
    std::string default_text;
    std::string unit;
    std::string since = "1.0";
    std::string origin; // empty: the plugin's id
    std::string doc, doc_zh;
    std::vector<std::string> enum_values; // ParamType::Enum
};

/// The host's function table.
class Host {
public:
    Host() noexcept = default;
    explicit Host(const KKSRT_Host* raw) noexcept : raw_(raw) {}

    const KKSRT_Host* raw() const noexcept { return raw_; }
    /// A host this header can talk to (C ABI major version 1).
    bool compatible() const noexcept { return raw_ != nullptr && raw_->api_major == KKSRT_API_MAJOR; }
    int32_t api_minor() const noexcept { return raw_ != nullptr ? raw_->api_minor : 0; }
    std::string_view version() const noexcept
    {
        return KKSRT_HAS_FIELD(raw_, KKSRT_Host, host_version) ? detail::view(raw_->host_version) : std::string_view();
    }

    void log(LogLevel level, const char* message) const noexcept
    {
        if (KKSRT_HOST_HAS(raw_, log) && message != nullptr)
            raw_->log(static_cast<int32_t>(level), message);
    }
    void log(LogLevel level, const std::string& message) const noexcept { log(level, message.c_str()); }
    void info(const char* message) const noexcept { log(LogLevel::Info, message); }
    void info(const std::string& message) const noexcept { log(LogLevel::Info, message); }
    void warn(const char* message) const noexcept { log(LogLevel::Warning, message); }
    void warn(const std::string& message) const noexcept { log(LogLevel::Warning, message); }
    void error(const char* message) const noexcept { log(LogLevel::Error, message); }
    void error(const std::string& message) const noexcept { log(LogLevel::Error, message); }

    /// format: "yaml" or "json" (nullptr: from the name's extension).
    KKSRT_Result register_rule_pack(const char* name, const char* text, const char* format) const noexcept
    {
        return KKSRT_HOST_HAS(raw_, register_rule_pack) ? raw_->register_rule_pack(name, text, format) : KKSRT_E_UNSUPPORTED;
    }

    KKSRT_Result register_stage(const KKSRT_StageDesc& desc) const noexcept
    {
        return KKSRT_HOST_HAS(raw_, register_stage) ? raw_->register_stage(&desc) : KKSRT_E_UNSUPPORTED;
    }

    KKSRT_Result remove_stage(const char* id) const noexcept
    {
        return KKSRT_HOST_HAS(raw_, remove_stage) ? raw_->remove_stage(id) : KKSRT_E_UNSUPPORTED;
    }

    KKSRT_Result register_param(const ParamSpec& spec) const noexcept
    {
        if (!KKSRT_HOST_HAS(raw_, register_param))
            return KKSRT_E_UNSUPPORTED;
        try {
            KKSRT_ParamInfo info;
            KKSRT_INIT(info);
            info.type = static_cast<int32_t>(spec.type);
            info.status = static_cast<int32_t>(spec.status);
            if (spec.min) {
                info.flags |= KKSRT_PARAM_HAS_MIN;
                info.min = *spec.min;
            }
            if (spec.max) {
                info.flags |= KKSRT_PARAM_HAS_MAX;
                info.max = *spec.max;
            }
            for (size_t i = 0; i < spec.defaults.size() && i < 4; i++)
                info.default_value[i] = spec.defaults[i];
            info.default_count = static_cast<int32_t>(spec.defaults.size() < 4 ? spec.defaults.size() : 4);
            info.name = spec.name.c_str();
            info.unit = spec.unit.c_str();
            info.since = spec.since.empty() ? nullptr : spec.since.c_str();
            info.origin = spec.origin.empty() ? nullptr : spec.origin.c_str();
            info.doc = spec.doc.c_str();
            info.doc_zh = spec.doc_zh.c_str();
            info.default_text = spec.default_text.empty() ? nullptr : spec.default_text.c_str();
            std::vector<const char*> values;
            values.reserve(spec.enum_values.size());
            for (const std::string& v : spec.enum_values)
                values.push_back(v.c_str());
            info.enum_values = values.empty() ? nullptr : values.data();
            info.enum_count = static_cast<int32_t>(values.size());
            return raw_->register_param(&info);
        } catch (...) {
            return KKSRT_E_ARGUMENT; // out of memory building the description
        }
    }

    int32_t param_count() const noexcept { return KKSRT_HOST_HAS(raw_, param_count) ? raw_->param_count() : 0; }

    /// The index of the parameter with exactly this name, or -1.
    int32_t find_param(const char* name) const noexcept
    {
        return KKSRT_HOST_HAS(raw_, param_find) && name != nullptr ? raw_->param_find(name) : -1;
    }

    std::optional<ParamDesc> param(int32_t index) const
    {
        if (!KKSRT_HOST_HAS(raw_, param_info))
            return std::nullopt;
        KKSRT_ParamInfo info;
        KKSRT_INIT(info);
        if (raw_->param_info(index, &info) != KKSRT_OK)
            return std::nullopt;
        ParamDesc d;
        d.index = index;
        d.name = detail::view(info.name);
        d.unit = detail::view(info.unit);
        d.since = detail::view(info.since);
        d.origin = detail::view(info.origin);
        d.gltf_name = detail::view(info.gltf_name);
        d.doc = detail::view(info.doc);
        d.doc_zh = detail::view(info.doc_zh);
        d.default_text = detail::view(info.default_text);
        d.type = static_cast<ParamType>(info.type);
        d.status = static_cast<ParamStatus>(info.status);
        d.components = info.components;
        d.has_min = (info.flags & KKSRT_PARAM_HAS_MIN) != 0;
        d.has_max = (info.flags & KKSRT_PARAM_HAS_MAX) != 0;
        d.min = info.min;
        d.max = info.max;
        for (int32_t i = 0; i < info.default_count && i < 4; i++)
            d.defaults.push_back(info.default_value[i]);
        for (int32_t i = 0; info.enum_values != nullptr && i < info.enum_count; i++)
            d.enum_values.push_back(detail::view(info.enum_values[i]));
        return d;
    }

    std::optional<ParamDesc> param(const char* name) const
    {
        int32_t index = find_param(name);
        return index >= 0 ? param(index) : std::nullopt;
    }

private:
    const KKSRT_Host* raw_ = nullptr;
};

/// What is known about the material being resolved (read-only). Valid during the callback only.
class Facts {
public:
    Facts(const KKSRT_Host* host, KKSRT_ResolveCtx* ctx) noexcept : host_(host), ctx_(ctx) {}

    /// A text fact ("kind", "material", "texture", "renderer", "shader", "family", "part", "map" ...); empty if none.
    std::string_view text(const char* key) const noexcept
    {
        return KKSRT_HOST_HAS(host_, facts_text) ? detail::view(host_->facts_text(ctx_, key)) : std::string_view();
    }
    bool has_text(const char* key) const noexcept
    {
        return KKSRT_HOST_HAS(host_, facts_text) && host_->facts_text(ctx_, key) != nullptr;
    }
    std::optional<double> number(const char* key) const noexcept
    {
        double v = 0.0;
        if (KKSRT_HOST_HAS(host_, facts_number) && host_->facts_number(ctx_, key, &v) == KKSRT_OK)
            return v;
        return std::nullopt;
    }
    bool keyword(const char* keyword) const noexcept
    {
        return KKSRT_HOST_HAS(host_, facts_keyword) && host_->facts_keyword(ctx_, keyword) == KKSRT_OK;
    }

    std::string_view kind() const noexcept { return text("kind"); } // "map" | "character" | "item"
    std::string_view material() const noexcept { return text("material"); }
    std::string_view texture() const noexcept { return text("texture"); }
    std::string_view renderer() const noexcept { return text("renderer"); }
    std::string_view shader() const noexcept { return text("shader"); }

private:
    const KKSRT_Host* host_;
    KKSRT_ResolveCtx* ctx_;
};

/// The material being resolved: its facts, its properties, the values so far, and where values are offered.
class Context {
public:
    Context(const KKSRT_Host* host, KKSRT_ResolveCtx* ctx) noexcept : facts(host, ctx), host_(host), ctx_(ctx) {}

    Facts facts;

    Host host() const noexcept { return Host(host_); }
    KKSRT_ResolveCtx* raw() const noexcept { return ctx_; }

    /// The value the chain has so far: get<double>, get<bool>, get<std::string_view> (text, enum), get<Color>.
    template <class T>
    std::optional<T> get(const char* param) const noexcept
    {
        if constexpr (std::is_same_v<T, double> || std::is_same_v<T, bool>) {
            double v = 0.0;
            if (KKSRT_HOST_HAS(host_, get_number) && host_->get_number(ctx_, param, &v) == KKSRT_OK) {
                if constexpr (std::is_same_v<T, bool>)
                    return v != 0.0;
                else
                    return v;
            }
            return std::nullopt;
        } else if constexpr (std::is_same_v<T, std::string_view>) {
            const char* s = KKSRT_HOST_HAS(host_, get_text) ? host_->get_text(ctx_, param) : nullptr;
            if (s == nullptr)
                return std::nullopt;
            return std::string_view(s);
        } else if constexpr (std::is_same_v<T, Color>) {
            double rgba[4] = {0.0, 0.0, 0.0, 1.0};
            int32_t n = 0;
            if (KKSRT_HOST_HAS(host_, get_color) && host_->get_color(ctx_, param, rgba, &n) == KKSRT_OK)
                return Color{rgba[0], rgba[1], rgba[2], n >= 4 ? rgba[3] : 1.0, n};
            return std::nullopt;
        } else {
            static_assert(detail::always_false<T>, "kksrt::Context::get<T>: double, bool, std::string_view or kksrt::Color");
        }
    }

    /// Any parameter's value so far as JSON.
    std::optional<std::string_view> json(const char* param) const noexcept
    {
        const char* s = KKSRT_HOST_HAS(host_, get_json) ? host_->get_json(ctx_, param) : nullptr;
        if (s == nullptr)
            return std::nullopt;
        return std::string_view(s);
    }

    /// A material property ("_Glossiness", "_Color.r", "texid:_MainTex"); the material is resolved again when it changes.
    std::optional<double> property(const char* name) const noexcept
    {
        double v = 0.0;
        if (KKSRT_HOST_HAS(host_, property) && host_->property(ctx_, name, &v) == KKSRT_OK)
            return v;
        return std::nullopt;
    }

    /// The name of the texture in a material property (empty: none).
    std::string_view texture(const char* property) const noexcept
    {
        return KKSRT_HOST_HAS(host_, texture_name) ? detail::view(host_->texture_name(ctx_, property)) : std::string_view();
    }

    /// A number (or bool: non-zero is true).
    KKSRT_Result set(const char* param, double value, Layer layer, const char* note = nullptr) const noexcept
    {
        return KKSRT_HOST_HAS(host_, set_number) ? host_->set_number(ctx_, param, value, static_cast<int32_t>(layer), note)
                                                 : KKSRT_E_UNSUPPORTED;
    }

    KKSRT_Result set(const char* param, const Color& c, Layer layer, const char* note = nullptr) const noexcept
    {
        const double rgba[4] = {c.r, c.g, c.b, c.a};
        return KKSRT_HOST_HAS(host_, set_color)
                   ? host_->set_color(ctx_, param, rgba, c.components, static_cast<int32_t>(layer), note)
                   : KKSRT_E_UNSUPPORTED;
    }

    /// A text or enum value ("cloth").
    KKSRT_Result set_text(const char* param, const char* text, Layer layer, const char* note = nullptr) const noexcept
    {
        return KKSRT_HOST_HAS(host_, set_text) ? host_->set_text(ctx_, param, text, static_cast<int32_t>(layer), note)
                                               : KKSRT_E_UNSUPPORTED;
    }
    KKSRT_Result set_text(const char* param, const std::string& text, Layer layer, const char* note = nullptr) const noexcept
    {
        return set_text(param, text.c_str(), layer, note);
    }

    /// Any parameter from JSON, as a rule file would write it ("0.5", "[1, 0.5, 0.2]", "[{...}]").
    KKSRT_Result set_json(const char* param, const char* json, Layer layer, const char* note = nullptr) const noexcept
    {
        return KKSRT_HOST_HAS(host_, set_json) ? host_->set_json(ctx_, param, json, static_cast<int32_t>(layer), note)
                                               : KKSRT_E_UNSUPPORTED;
    }
    KKSRT_Result set_json(const char* param, const std::string& json, Layer layer, const char* note = nullptr) const noexcept
    {
        return set_json(param, json.c_str(), layer, note);
    }

    void note(const char* message) const noexcept
    {
        if (KKSRT_HOST_HAS(host_, note) && message != nullptr)
            host_->note(ctx_, message);
    }
    void note(const std::string& message) const noexcept { note(message.c_str()); }

private:
    const KKSRT_Host* host_;
    KKSRT_ResolveCtx* ctx_;
};

/// The outcome of Params::validate: empty errors = valid.
struct Validation {
    std::vector<std::string> errors;

    bool ok() const noexcept { return errors.empty(); }
    explicit operator bool() const noexcept { return ok(); }

    std::string message() const
    {
        std::string s;
        for (const std::string& e : errors) {
            if (!s.empty())
                s += "; ";
            s += e;
        }
        return s;
    }
};

/// The parameters the renderer uses today (status Active in kksrt.material/1), as optional fields: a "Pydantic" model
/// of a material. Only the fields that hold a value are written by apply(); validate() checks them against the host's
/// parameter table (type, range, enum values). kksrt.atlasParts (structured) goes through Context::set_json; a plugin's
/// own parameters through Context::set.
struct Params {
    std::optional<double> roughness;            // "roughness": perceptual, 0 mirror ... 1 matte
    std::optional<double> metallic;             // "metallic": 0 dielectric ... 1 bare metal
    std::optional<double> transmission;         // "transmission": light passing straight through
    std::optional<double> diffuse_transmission; // "diffuseTransmission": light passing through scattered
    std::optional<double> clearcoat;            // "clearcoat": weight of a clear coat
    std::optional<double> clearcoat_roughness;  // "clearcoatRoughness"
    std::optional<Color> sheen_color;           // "sheenColor": linear RGB, black = none
    std::optional<double> sheen_roughness;      // "sheenRoughness"
    std::optional<std::string> shading_class;   // "kksrt.class": cloth, skin, face, hair, leather, metal, gem, sheer

    /// Calls f(name, field) for every field (const and non-const).
    template <class Self, class F>
    static void visit(Self& self, F&& f)
    {
        f("roughness", self.roughness);
        f("metallic", self.metallic);
        f("transmission", self.transmission);
        f("diffuseTransmission", self.diffuse_transmission);
        f("clearcoat", self.clearcoat);
        f("clearcoatRoughness", self.clearcoat_roughness);
        f("sheenColor", self.sheen_color);
        f("sheenRoughness", self.sheen_roughness);
        f("kksrt.class", self.shading_class);
    }

    bool empty() const noexcept
    {
        bool any = false;
        visit(*this, [&](const char*, const auto& field) { any = any || field.has_value(); });
        return !any;
    }

    /// The values the chain has so far for every field.
    static Params read(const Context& ctx)
    {
        Params p;
        visit(p, [&](const char* name, auto& field) {
            using T = typename std::decay_t<decltype(field)>::value_type;
            if constexpr (std::is_same_v<T, std::string>) {
                if (std::optional<std::string_view> v = ctx.get<std::string_view>(name))
                    field = std::string(*v);
            } else {
                field = ctx.get<T>(name);
            }
        });
        return p;
    }

    /// Offers every field that holds a value at this layer. Returns the first failure, else KKSRT_CLAMPED if a value
    /// was clamped, else KKSRT_OK.
    KKSRT_Result apply(const Context& ctx, Layer layer, const char* note = nullptr) const noexcept
    {
        KKSRT_Result result = KKSRT_OK;
        visit(*this, [&](const char* name, const auto& field) {
            if (!field.has_value())
                return;
            using T = typename std::decay_t<decltype(field)>::value_type;
            KKSRT_Result r;
            if constexpr (std::is_same_v<T, std::string>)
                r = ctx.set_text(name, *field, layer, note);
            else
                r = ctx.set(name, *field, layer, note);
            if (r < 0 && result >= 0)
                result = r;
            else if (r == KKSRT_CLAMPED && result == KKSRT_OK)
                result = KKSRT_CLAMPED;
        });
        return result;
    }

    /// Checks every field that holds a value against the host's parameter table.
    Validation validate(const Host& host) const
    {
        Validation v;
        visit(*this, [&](const char* name, const auto& field) {
            if (!field.has_value())
                return;
            std::optional<ParamDesc> d = host.param(name);
            if (!d) {
                v.errors.push_back(std::string(name) + ": not a parameter of this bridge");
                return;
            }
            using T = typename std::decay_t<decltype(field)>::value_type;
            if constexpr (std::is_same_v<T, double>) {
                if (d->type != ParamType::Number && d->type != ParamType::Bool)
                    v.errors.push_back(std::string(name) + ": is not a number");
                else
                    check_number(v, name, *d, *field);
            } else if constexpr (std::is_same_v<T, Color>) {
                if (d->type != ParamType::Color3 && d->type != ParamType::Color4)
                    v.errors.push_back(std::string(name) + ": is not a colour");
                else if (field->components != 3 && field->components != 4)
                    v.errors.push_back(std::string(name) + ": a colour has 3 or 4 components");
                else {
                    const double c[4] = {field->r, field->g, field->b, field->a};
                    for (int32_t i = 0; i < field->components; i++)
                        check_number(v, name, *d, c[i]);
                }
            } else {
                if (d->type != ParamType::Text && d->type != ParamType::Enum)
                    v.errors.push_back(std::string(name) + ": is not text");
                else if (d->type == ParamType::Enum) {
                    bool known = false;
                    for (std::string_view e : d->enum_values)
                        known = known || e == *field;
                    if (!known) {
                        std::string list;
                        for (std::string_view e : d->enum_values)
                            list += (list.empty() ? "" : ", ") + std::string(e);
                        v.errors.push_back(std::string(name) + ": '" + *field + "' is not one of " + list);
                    }
                }
            }
        });
        return v;
    }

private:
    static void check_number(Validation& v, const char* name, const ParamDesc& d, double x)
    {
        if (std::isnan(x))
            v.errors.push_back(std::string(name) + ": not a number (NaN)");
        else if (d.has_min && x < d.min)
            v.errors.push_back(std::string(name) + ": " + detail::number_text(x) + " is below " + detail::number_text(d.min));
        else if (d.has_max && x > d.max)
            v.errors.push_back(std::string(name) + ": " + detail::number_text(x) + " is above " + detail::number_text(d.max));
    }
};

// ---- stages

namespace detail {
template <class S, class = void>
struct has_applies : std::false_type {};
template <class S>
struct has_applies<S, std::void_t<decltype(std::declval<S&>().applies(std::declval<const Facts&>()))>> : std::true_type {};

template <class Stage>
struct StageBox {
    const KKSRT_Host* host;
    std::string id;
    Stage stage;
};

template <class Stage>
void report(const StageBox<Stage>* box, const char* where, const char* what) noexcept
{
    try {
        Host(box->host).error("stage " + box->id + ": " + where + " threw: " + what);
    } catch (...) {
        Host(box->host).error("a stage threw (and the message could not be built)");
    }
}

template <class Stage>
int32_t KKSRT_CALL applies_trampoline(void* user, KKSRT_ResolveCtx* ctx) noexcept
{
    auto* box = static_cast<StageBox<Stage>*>(user);
    try {
        const Facts facts(box->host, ctx);
        return box->stage.applies(facts) ? 1 : 0;
    } catch (const std::exception& e) {
        report(box, "applies", e.what());
    } catch (...) {
        report(box, "applies", "an unknown exception");
    }
    return 0;
}

template <class Stage>
void KKSRT_CALL resolve_trampoline(void* user, KKSRT_ResolveCtx* ctx) noexcept
{
    auto* box = static_cast<StageBox<Stage>*>(user);
    try {
        Context context(box->host, ctx);
        box->stage.resolve(context);
    } catch (const std::exception& e) {
        report(box, "resolve", e.what());
    } catch (...) {
        report(box, "resolve", "an unknown exception");
    }
}

template <class Stage>
void KKSRT_CALL destroy_trampoline(void* user) noexcept
{
    delete static_cast<StageBox<Stage>*>(user);
}

template <class Applies, class Resolve>
struct FnStage {
    Applies applies_fn;
    Resolve resolve_fn;
    bool applies(const Facts& f) { return applies_fn(f); }
    void resolve(Context& c) { resolve_fn(c); }
};

template <class Resolve>
struct FnStageAll {
    Resolve resolve_fn;
    void resolve(Context& c) { resolve_fn(c); }
};
} // namespace detail

/// Registers a stage object: void resolve(kksrt::Context&) and, optionally, bool applies(const kksrt::Facts&) (without
/// it the stage sees every material). The host owns the object from here on (deleted when the stage goes).
template <class Stage>
KKSRT_Result register_stage(const Host& host, const char* id, int32_t order, Stage stage) noexcept
{
    using Box = detail::StageBox<Stage>;
    if (host.raw() == nullptr || id == nullptr)
        return KKSRT_E_ARGUMENT;
    Box* box = nullptr;
    try {
        box = new Box{host.raw(), id, std::move(stage)};
    } catch (...) {
        return KKSRT_E_ARGUMENT;
    }
    KKSRT_StageDesc desc;
    KKSRT_INIT(desc);
    desc.order = order;
    desc.id = id;
    desc.user = box;
    if constexpr (detail::has_applies<Stage>::value)
        desc.applies = &detail::applies_trampoline<Stage>;
    desc.resolve = &detail::resolve_trampoline<Stage>;
    desc.destroy = &detail::destroy_trampoline<Stage>;
    KKSRT_Result r = host.register_stage(desc);
    if (r < 0)
        delete box; // not taken: the host never calls destroy for it
    return r;
}

/// The same with functions: resolve(kksrt::Context&), or applies(const kksrt::Facts&) -> bool and resolve.
template <class Resolve>
KKSRT_Result register_stage_fn(const Host& host, const char* id, int32_t order, Resolve resolve) noexcept
{
    return register_stage(host, id, order, detail::FnStageAll<Resolve>{std::move(resolve)});
}

template <class Applies, class Resolve>
KKSRT_Result register_stage_fn(const Host& host, const char* id, int32_t order, Applies applies, Resolve resolve) noexcept
{
    return register_stage(host, id, order, detail::FnStage<Applies, Resolve>{std::move(applies), std::move(resolve)});
}

// ---- the entry point

struct PluginDesc {
    const char* id;      // unique, "prefix.name"; string literal
    const char* name;    // string literal
    const char* version; // string literal
};

/// The body of kksrt_plugin_main: fills *info, checks the host, runs init(kksrt::Host&) -> bool (true: loaded) and turns
/// an exception into a logged failure.
template <class Init>
int32_t plugin_main(const KKSRT_Host* host, KKSRT_PluginInfo* info, const PluginDesc& desc, Init&& init) noexcept
{
    if (host == nullptr || info == nullptr)
        return 1;
    kksrt_plugin_info_fill(info, desc.id, desc.name, desc.version);
    Host h(host);
    if (!h.compatible())
        return 1;
    try {
        static_assert(std::is_same_v<decltype(init(h)), bool>, "kksrt::plugin_main: init(kksrt::Host&) returns bool");
        return init(h) ? 0 : 1;
    } catch (const std::exception& e) {
        try {
            h.error(std::string("kksrt_plugin_main threw: ") + e.what());
        } catch (...) {
            h.error("kksrt_plugin_main threw");
        }
    } catch (...) {
        h.error("kksrt_plugin_main threw an unknown exception");
    }
    return 1;
}

} // namespace kksrt
