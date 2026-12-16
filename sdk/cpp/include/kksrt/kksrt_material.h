/*
 * KKS RT Bridge material system: the C ABI for native plugins (C and C++; Rust, Python, Zig ... through their C FFI).
 * Specification "kksrt.material/1" (parameters: sdk/csharp/KKSRT.Sdk/Materials/Params.cs), C ABI 1.0.
 *
 * A plugin is a 64-bit DLL named <Name>.kksrt.dll anywhere under BepInEx\plugins that exports
 *
 *     int32_t KKSRT_CALL kksrt_plugin_main(const KKSRT_Host* host, KKSRT_PluginInfo* info);
 *
 * The bridge calls it once while the game starts, on the game's main thread. The plugin fills *info, registers what it
 * brings through the host's function table (rule packs, resolution stages, parameters) and returns 0. Any other value,
 * an api_major other than KKSRT_API_MAJOR, or an exception reaching the bridge, and the plugin is skipped: the rule packs
 * and stages it registered during kksrt_plugin_main are dropped (parameters stay: they cannot be removed). The DLL is
 * never unloaded.
 *
 * Rules of this ABI, kept forever once published:
 *   - it is only added to. New functions go at the end of KKSRT_Host, new fields at the end of a struct; nothing is
 *     renamed, reordered, retyped or removed. KKSRT_API_MINOR counts the additions; KKSRT_API_MAJOR stays 1.
 *   - every struct starts with uint32_t struct_size: sizeof the struct as its writer was compiled. The reader reads
 *     only the fields both sides know; fields the writer does not have read as zero. Before calling a host function
 *     newer than 1.0, check it: KKSRT_HOST_HAS(host, name). Old plugins keep loading in every later bridge.
 *   - zero is "not set" for every field: a zeroed struct with struct_size filled in is a valid default.
 *   - strings are UTF-8, NUL-terminated. A string the host returns belongs to the host (never free it); one returned
 *     inside a stage callback lives until that callback returns, those of param_info and host_version for the whole
 *     process. A string the plugin passes in is read during the call only (the host copies what it keeps).
 *   - plain C types only (fixed-width integers, double, pointers), natural alignment, no #pragma pack, cdecl.
 *   - no C++ exceptions, longjmp or Rust panics across the boundary (kksrt_material.hpp catches them for C++).
 *   - the host's functions return a KKSRT_Result: >= 0 success (KKSRT_OK, KKSRT_NOT_FOUND, KKSRT_CLAMPED), < 0 failure.
 *     They never crash on a NULL or stale argument; they return KKSRT_E_ARGUMENT / KKSRT_E_STATE.
 *
 * How resolution works (see the C# SDK, Materials/MaterialSystem.cs): every material is resolved when the bridge first
 * sees it and again when something it depends on changes (the rules, a material property read through property(), the
 * facts) -- not per frame. The rule groups (order 100 by default) and the stages (the material's own _KKSRT_* values at
 * order 0, the built-in asset readers at 200, plugins' stages anywhere) run by their order; each offers values at a
 * layer; the highest layer wins (the later write within one layer). A stage's order decides what it sees from earlier
 * ones (get_number), its layer decides whether its value wins.
 */

#ifndef KKSRT_MATERIAL_H
#define KKSRT_MATERIAL_H

#include <stddef.h>
#include <stdint.h>
#include <string.h>

#define KKSRT_API_MAJOR 1
#define KKSRT_API_MINOR 0

/* the name GetProcAddress looks for (undecorated: extern "C", x64) */
#define KKSRT_PLUGIN_MAIN_NAME "kksrt_plugin_main"
/* the file name the bridge loads */
#define KKSRT_PLUGIN_SUFFIX ".kksrt.dll"

#if defined(_WIN32)
#  define KKSRT_CALL __cdecl
#  define KKSRT_EXPORT __declspec(dllexport)
#else
#  define KKSRT_CALL
#  define KKSRT_EXPORT __attribute__((visibility("default")))
#endif

#if defined(__cplusplus)
#  define KKSRT_INLINE inline
#elif defined(_MSC_VER)
#  define KKSRT_INLINE static __inline
#else
#  define KKSRT_INLINE static inline
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* ---- results (int32_t) */
typedef int32_t KKSRT_Result;
#define KKSRT_OK               0   /* done */
#define KKSRT_NOT_FOUND        1   /* nothing there (a fact, a property, a parameter without a value yet); not an error */
#define KKSRT_CLAMPED          2   /* the value was outside the parameter's range: clamped to it and used (noted) */
#define KKSRT_E_ARGUMENT     (-1)  /* a NULL or malformed argument, a struct_size too small, an empty name */
#define KKSRT_E_UNKNOWN_PARAM (-2) /* no parameter with that name (param_count / param_info list them) */
#define KKSRT_E_TYPE         (-3)  /* the parameter has another type (set_number on a colour ...) */
#define KKSRT_E_VALUE        (-4)  /* the value is not allowed: NaN, an enum value not in the list, JSON that does not parse */
#define KKSRT_E_STATE        (-5)  /* not now: the ctx is stale or from another thread, or applies() tried to read or write */
#define KKSRT_E_HOST         (-6)  /* the host failed (its log says why) */
#define KKSRT_E_UNSUPPORTED  (-7)  /* (wrappers) the host is older and does not have this function */

/* ---- layers of the resolution chain (C# KKSRT.Sdk.Materials.Layer): the highest wins */
#define KKSRT_LAYER_FALLBACK        0   /* the engine's last resort */
#define KKSRT_LAYER_LEARNED        10   /* a neural network's estimate */
#define KKSRT_LAYER_ESTIMATE       20   /* automatic estimators (heuristics): where plugins usually write */
#define KKSRT_LAYER_DEFAULT        40   /* rule packs: default: (used where the asset says nothing) */
#define KKSRT_LAYER_ASSET          60   /* the asset's own standard values */
#define KKSRT_LAYER_SET            80   /* rule packs: set: (corrects what the asset says) */
#define KKSRT_LAYER_ASSET_EXPLICIT 90   /* asset values that are unmistakable (bare metal) */
#define KKSRT_LAYER_MATERIAL      100   /* the material's own _KKSRT_* properties (card / map author) */
#define KKSRT_LAYER_FORCE         110   /* rule packs: force: (the player's own overrides) */

/* ---- parameter types (C# ParamType, same order) */
#define KKSRT_PARAM_NUMBER 0   /* one number */
#define KKSRT_PARAM_COLOR3 1   /* linear RGB */
#define KKSRT_PARAM_COLOR4 2   /* linear RGBA */
#define KKSRT_PARAM_BOOL   3   /* 0 / 1 (set_number: any non-zero is true) */
#define KKSRT_PARAM_TEXT   4
#define KKSRT_PARAM_ENUM   5   /* one of enum_values (set_text) */
#define KKSRT_PARAM_DATA   6   /* structured: a list or a map (set_json / get_json) */

/* ---- parameter status (C# ParamStatus, same order) */
#define KKSRT_STATUS_ACTIVE   0   /* something uses it now */
#define KKSRT_STATUS_RESERVED 1   /* named, checked, stored and shown in the inspector; no effect yet */

/* ---- KKSRT_ParamInfo.flags */
#define KKSRT_PARAM_HAS_MIN 0x1u  /* min is set (otherwise: no lower bound) */
#define KKSRT_PARAM_HAS_MAX 0x2u  /* max is set (otherwise: no upper bound) */

/* ---- log levels (C# MaterialSystem.Log) */
#define KKSRT_LOG_INFO    0
#define KKSRT_LOG_WARNING 1
#define KKSRT_LOG_ERROR   2

/* Does the struct behind ptr have this field (its writer knew it)? */
#define KKSRT_HAS_FIELD(ptr, type, member) \
    ((ptr) != NULL && (size_t)(ptr)->struct_size >= offsetof(type, member) + sizeof(((type*)0)->member))
/* Does the host have this function? (1.0 functions always are; check newer ones before calling them) */
#define KKSRT_HOST_HAS(host, fn) (KKSRT_HAS_FIELD(host, KKSRT_Host, fn) && (host)->fn != NULL)
/* Zeroes a struct and sets its struct_size: KKSRT_StageDesc d; KKSRT_INIT(d); */
#define KKSRT_INIT(s) (memset(&(s), 0, sizeof(s)), (void)((s).struct_size = (uint32_t)sizeof(s)))

/* The material being resolved, inside a stage callback. Opaque; valid only during the callback it was passed to and
   only on that thread (afterwards every host function returns KKSRT_E_STATE for it). */
typedef struct KKSRT_ResolveCtx KKSRT_ResolveCtx;

/* ---- what the plugin says about itself. The HOST allocates it (zeroed) and sets struct_size to its own size; the
   plugin writes at most struct_size bytes and sets struct_size to the size it wrote (kksrt_plugin_info_fill does
   both). The strings must stay valid after kksrt_plugin_main returns until the host has copied them: use literals. */
typedef struct KKSRT_PluginInfo {
    uint32_t struct_size;
    int32_t api_major;          /* KKSRT_API_MAJOR the plugin was built with (must be 1) */
    int32_t api_minor;          /* KKSRT_API_MINOR the plugin was built with */
    int32_t reserved0;          /* 0 */
    const char* id;             /* unique, "prefix.name" (e.g. "com.example.wetness"): the origin of its rule packs */
    const char* name;           /* for people and the log */
    const char* version;        /* the plugin's own version, e.g. "1.0.0" */
} KKSRT_PluginInfo;

/* ---- a parameter's description: what param_info fills, what register_param reads (C# ParamInfo) */
typedef struct KKSRT_ParamInfo {
    uint32_t struct_size;
    int32_t type;                    /* KKSRT_PARAM_* */
    int32_t status;                  /* KKSRT_STATUS_* */
    uint32_t flags;                  /* KKSRT_PARAM_HAS_MIN | KKSRT_PARAM_HAS_MAX */
    double min;                      /* with KKSRT_PARAM_HAS_MIN; param_info writes -infinity without it */
    double max;                      /* with KKSRT_PARAM_HAS_MAX; param_info writes +infinity without it */
    double default_value[4];         /* number, bool (0 / 1) or colour components */
    int32_t default_count;           /* how many of default_value are used (0 ... 4) */
    int32_t components;              /* param_info: 1 number / bool, 3 / 4 colours, 0 text / enum / data (register: ignored) */
    const char* name;                /* "roughness", "kksrt.class"; a plugin's own need a prefix: "myplugin.wetness" */
    const char* unit;                /* "", "perceptual", "linear", "m", "mm", "nm", "rad", "cd/m2" ... */
    const char* since;               /* specification version it appeared in (register: NULL = "1.0") */
    const char* origin;              /* "glTF core", "KHR_materials_clearcoat", "kksrt", a plugin's id (register: NULL = the plugin's id) */
    const char* gltf_name;           /* the full glTF path, for reference ("pbrMetallicRoughness.roughnessFactor") */
    const char* doc;                 /* what it means, English */
    const char* doc_zh;              /* what it means, Chinese */
    const char* default_text;        /* default of a text / enum parameter, or NULL */
    const char* const* enum_values;  /* KKSRT_PARAM_ENUM: the allowed values */
    int32_t enum_count;
    int32_t reserved0;               /* 0 */
} KKSRT_ParamInfo;

/* ---- stage callbacks. user is KKSRT_StageDesc.user. Called on the game's main thread, one call at a time. */
/* Cheap filter: non-zero = resolve this material. Only the facts_* functions work here (everything else returns
   KKSRT_E_STATE). NULL in the desc: every material. */
typedef int32_t (KKSRT_CALL *KKSRT_AppliesFn)(void* user, KKSRT_ResolveCtx* ctx);
/* Reads facts, properties and the values so far; offers values at a layer. */
typedef void (KKSRT_CALL *KKSRT_ResolveFn)(void* user, KKSRT_ResolveCtx* ctx);
/* The stage is gone (replaced by a stage with the same id, removed, or its plugin was skipped): free user. Never
   called while one of the stage's own callbacks runs, and not when the game exits. */
typedef void (KKSRT_CALL *KKSRT_DestroyFn)(void* user);

/* ---- a resolution stage (C# IMaterialStage). The host copies it during register_stage. */
typedef struct KKSRT_StageDesc {
    uint32_t struct_size;
    int32_t order;              /* when it runs among the rule groups (groups 100, built-in asset readers 200) */
    const char* id;             /* unique, "prefix.name"; the same id again replaces the earlier stage (a built-in one too) */
    void* user;                 /* passed back to every callback */
    KKSRT_AppliesFn applies;    /* may be NULL (every material) */
    KKSRT_ResolveFn resolve;    /* required */
    KKSRT_DestroyFn destroy;    /* may be NULL */
} KKSRT_StageDesc;

/* ---- the host's function table: filled by the bridge, valid for the whole process, only appended to. */
typedef struct KKSRT_Host {
    uint32_t struct_size;
    int32_t api_major;          /* KKSRT_API_MAJOR of the bridge (1) */
    int32_t api_minor;          /* KKSRT_API_MINOR of the bridge: which functions exist */
    int32_t reserved0;
    const char* host_version;   /* the bridge's version, e.g. "0.11.0" (process lifetime) */

    /* ---- anywhere (kksrt_plugin_main, a stage callback, any thread) */

    /* A line in the BepInEx log, prefixed with the plugin's id. level: KKSRT_LOG_*. */
    void (KKSRT_CALL *log)(int32_t level, const char* utf8);

    /* A rule pack (format "kksrt: rules/1", the same files as BepInEx\config\kks.rtbridge.materials\ takes), as text.
       name: a file-like name for messages ("my-rules.yaml"); the same name again replaces the earlier pack.
       format: "yaml" or "json" (NULL: from the name's extension). KKSRT_E_VALUE if the text does not parse (the log
       says where); rule errors are reported when the rule set is built. */
    KKSRT_Result (KKSRT_CALL *register_rule_pack)(const char* name, const char* text, const char* format);

    /* A resolution stage (copied). From kksrt_plugin_main it takes effect when that returns 0. */
    KKSRT_Result (KKSRT_CALL *register_stage)(const KKSRT_StageDesc* desc);

    /* Removes a stage this plugin registered (its destroy is called). KKSRT_NOT_FOUND: no such stage of this plugin. */
    KKSRT_Result (KKSRT_CALL *remove_stage)(const char* id);

    /* A parameter of the plugin's own ("prefix.name"). Takes effect at once and stays. The same name again with the same
       type: KKSRT_OK (plugins may share a prefix); with another type: KKSRT_E_TYPE. */
    KKSRT_Result (KKSRT_CALL *register_param)(const KKSRT_ParamInfo* info);

    /* The parameter table (the C side of the SDK's "Pydantic" models): every parameter with its type, range, unit,
       version and documentation. Indexes are stable (parameters are only added). */
    int32_t (KKSRT_CALL *param_count)(void);
    /* Fills *out (set out->struct_size first). KKSRT_NOT_FOUND: no parameter at that index. */
    KKSRT_Result (KKSRT_CALL *param_info)(int32_t index, KKSRT_ParamInfo* out);
    /* The index of the parameter with exactly this name, or -1. */
    int32_t (KKSRT_CALL *param_find)(const char* name);

    /* ---- inside a stage callback (ctx) */

    /* A text fact ("kind", "material", "texture", "renderer", "shader", "originalShader", "family", "target", "part",
       "map", "mod", "shading", "mode" ...; open-ended), or NULL when the material has none. */
    const char* (KKSRT_CALL *facts_text)(KKSRT_ResolveCtx* ctx, const char* key);
    /* A number fact ("queue", "mapNo", "overlay" ...). KKSRT_NOT_FOUND when the material has none. out may be NULL. */
    KKSRT_Result (KKSRT_CALL *facts_number)(KKSRT_ResolveCtx* ctx, const char* key, double* out);
    /* A shader keyword of the material: KKSRT_OK set, KKSRT_NOT_FOUND not. */
    KKSRT_Result (KKSRT_CALL *facts_keyword)(KKSRT_ResolveCtx* ctx, const char* keyword);

    /* A material property: "name" (a float), "name.r" / ".g" / ".b" / ".a" (a colour's channel), "texid:name" (the
       texture's id: a dependency on which texture is there). Read through here, the material is resolved again when it
       changes. KKSRT_NOT_FOUND when the material has none. Not in applies (KKSRT_E_STATE). */
    KKSRT_Result (KKSRT_CALL *property)(KKSRT_ResolveCtx* ctx, const char* name, double* out);
    /* The name of the texture in a material property, or NULL (also a dependency). */
    const char* (KKSRT_CALL *texture_name)(KKSRT_ResolveCtx* ctx, const char* property);

    /* The value the chain has so far (the winner of every layer up to now). KKSRT_NOT_FOUND: none yet. */
    KKSRT_Result (KKSRT_CALL *get_number)(KKSRT_ResolveCtx* ctx, const char* param, double* out);   /* number, bool */
    KKSRT_Result (KKSRT_CALL *get_color)(KKSRT_ResolveCtx* ctx, const char* param, double rgba[4],
                                         int32_t* components);                                       /* colours */
    const char* (KKSRT_CALL *get_text)(KKSRT_ResolveCtx* ctx, const char* param);                   /* text, enum */
    const char* (KKSRT_CALL *get_json)(KKSRT_ResolveCtx* ctx, const char* param);                   /* any, as JSON */

    /* Offers a value at a layer (KKSRT_LAYER_*). Checked against the parameter's type; outside its range it is clamped
       (KKSRT_CLAMPED). note (may be NULL) is shown in the inspector next to the value. */
    KKSRT_Result (KKSRT_CALL *set_number)(KKSRT_ResolveCtx* ctx, const char* param, double value, int32_t layer,
                                          const char* note);                                         /* number, bool */
    /* components 3 or 4: on an RGB parameter the alpha is ignored, on an RGBA one a missing alpha is 1. */
    KKSRT_Result (KKSRT_CALL *set_color)(KKSRT_ResolveCtx* ctx, const char* param, const double rgba[4],
                                         int32_t components, int32_t layer, const char* note);
    KKSRT_Result (KKSRT_CALL *set_text)(KKSRT_ResolveCtx* ctx, const char* param, const char* utf8, int32_t layer,
                                        const char* note);                                           /* text, enum */
    /* Any parameter from JSON, read exactly like a rule file's value: 0.5, true, [1, 0.5, 0.2], "cloth", [{...}].
       KKSRT_E_VALUE when the JSON does not parse or does not fit the parameter (the inspector notes why). get_json
       writes compact JSON with ", " between list items: [0.1, 0.2, 0.3]. */
    KKSRT_Result (KKSRT_CALL *set_json)(KKSRT_ResolveCtx* ctx, const char* param, const char* json, int32_t layer,
                                        const char* note);

    /* A note for the inspector (and the log of the material's resolution). */
    void (KKSRT_CALL *note)(KKSRT_ResolveCtx* ctx, const char* utf8);

    /* (1.1 and later: new functions here, after every 1.0 one) */
} KKSRT_Host;

/* ---- the plugin's entry point */
typedef int32_t (KKSRT_CALL *KKSRT_PluginMainFn)(const KKSRT_Host* host, KKSRT_PluginInfo* info);

#ifndef KKSRT_NO_PLUGIN_PROTOTYPE
/* Defined by the plugin (once). Returns 0 when it loaded. */
KKSRT_EXPORT int32_t KKSRT_CALL kksrt_plugin_main(const KKSRT_Host* host, KKSRT_PluginInfo* info);
#endif

/* Fills the host-allocated *info as the ABI asks (writes at most info->struct_size bytes, then the size written). */
KKSRT_INLINE void kksrt_plugin_info_fill(KKSRT_PluginInfo* info, const char* id, const char* name, const char* version)
{
    KKSRT_PluginInfo mine;
    uint32_t n;
    if (info == NULL)
        return;
    memset(&mine, 0, sizeof(mine));
    mine.api_major = KKSRT_API_MAJOR;
    mine.api_minor = KKSRT_API_MINOR;
    mine.id = id;
    mine.name = name;
    mine.version = version;
    n = info->struct_size < (uint32_t)sizeof(mine) ? info->struct_size : (uint32_t)sizeof(mine);
    mine.struct_size = n;
    memcpy(info, &mine, n);
}

/* ---- the layout every language binding must reproduce (x64; checked at compile time) */
#if defined(_WIN64) || defined(__x86_64__) || defined(__aarch64__)
#  ifdef __cplusplus
#    define KKSRT_LAYOUT_CHECK(name, cond) static_assert(cond, "kksrt_material.h layout: " #name)
#  else
#    define KKSRT_LAYOUT_CHECK(name, cond) typedef char kksrt_layout_check_##name[(cond) ? 1 : -1]
#  endif
KKSRT_LAYOUT_CHECK(plugin_info, sizeof(KKSRT_PluginInfo) == 40 && offsetof(KKSRT_PluginInfo, id) == 16);
KKSRT_LAYOUT_CHECK(param_info, sizeof(KKSRT_ParamInfo) == 152 && offsetof(KKSRT_ParamInfo, min) == 16 &&
                               offsetof(KKSRT_ParamInfo, name) == 72 && offsetof(KKSRT_ParamInfo, enum_count) == 144);
KKSRT_LAYOUT_CHECK(stage_desc, sizeof(KKSRT_StageDesc) == 48 && offsetof(KKSRT_StageDesc, id) == 8 &&
                               offsetof(KKSRT_StageDesc, destroy) == 40);
KKSRT_LAYOUT_CHECK(host, sizeof(KKSRT_Host) == 200 && offsetof(KKSRT_Host, log) == 24 &&
                         offsetof(KKSRT_Host, facts_text) == 88 && offsetof(KKSRT_Host, note) == 192);
#  undef KKSRT_LAYOUT_CHECK
#endif

#ifdef __cplusplus
} /* extern "C" */
#endif

#endif /* KKSRT_MATERIAL_H */
