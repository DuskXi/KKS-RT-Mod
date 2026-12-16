/* KKS RT Bridge: the release build's stand-in for the liquid host (kks_liquid.h; docs/release/发布计划.md). The release is built
 * without the liquid simulation (build.ps1 -Release defines KKSRT_NO_LIQUID): the Rust host is neither built nor linked, and
 * these definitions answer its C ABI instead. lq_create says the system could not be made (LQ_UNAVAILABLE), so the bridge goes
 * on as it does when the liquid fails to start: no atlas (the shaders read every surface dry), no liquid passes, the RTB_Liquid*
 * exports harmless. Included once, by Liquid.h in RTBridge.cpp (the DLL's one translation unit). MIT. */
#ifndef KKS_LIQUID_STUB_H
#define KKS_LIQUID_STUB_H

#include "kks_liquid.h"

#ifdef __cplusplus
extern "C" {
#endif

uint32_t lq_abi_version(void) { return KKS_LIQUID_ABI_VERSION; }
int32_t lq_create(const LqCreateInfo* info)
{
    if (info != NULL && info->log != NULL)
        info->log("liquid: not in this build (release)");
    return LQ_UNAVAILABLE;
}
int32_t lq_record(const LqFrame* frame) { (void)frame; return LQ_OFF; }
int32_t lq_end_frame(void* list) { (void)list; return LQ_OFF; }
int32_t lq_destroy(void) { return LQ_OK; }

int32_t lq_settings(const float* values, int32_t count) { (void)values; (void)count; return LQ_OFF; }
int32_t lq_set_type(int32_t index, const float* values, int32_t count) { (void)index; (void)values; (void)count; return LQ_OFF; }
int32_t lq_set_wetting(int32_t index, const float* values, int32_t count) { (void)index; (void)values; (void)count; return LQ_OFF; }
int32_t lq_set_mesh_density(int32_t meshId, float cover, float scale) { (void)meshId; (void)cover; (void)scale; return LQ_OFF; }
int32_t lq_set_mesh(int32_t meshId, int32_t flags, int32_t profile) { (void)meshId; (void)flags; (void)profile; return LQ_OFF; }
int32_t lq_mesh_records(int32_t meshId) { (void)meshId; return 0; }
int32_t lq_mesh_flags(int32_t meshId) { (void)meshId; return 0; }
int32_t lq_surface_jumps(const int32_t* meshIds, int32_t count) { (void)meshIds; (void)count; return LQ_OFF; }
int32_t lq_world_request(float cx, float cy, float cz, float extent, float room, int32_t cell)
{
    (void)cx; (void)cy; (void)cz; (void)extent; (void)room; (void)cell;
    return LQ_OFF;
}
int32_t lq_world_result(int32_t* width, int32_t* height, uint32_t* texels, int32_t capacity)
{
    (void)texels; (void)capacity;
    if (width != NULL) *width = 0;
    if (height != NULL) *height = 0;
    return LQ_OFF;
}
int32_t lq_world_records(int32_t* out, int32_t capacity) { (void)out; (void)capacity; return 0; }
int32_t lq_set_material(int32_t materialId, int32_t profile) { (void)materialId; (void)profile; return LQ_OFF; }
int32_t lq_commit(int32_t frame, double time, int32_t emitterCount, const float* emitters, int32_t boxCount, const float* boxes)
{
    (void)frame; (void)time; (void)emitterCount; (void)emitters; (void)boxCount; (void)boxes;
    return LQ_OFF;
}
int32_t lq_clear(void) { return LQ_OFF; }
int32_t lq_reset(void) { return LQ_OFF; }
int32_t lq_get_stats(int32_t* counts, int32_t countCapacity, float* ms, int32_t msCapacity)
{
    (void)counts; (void)countCapacity; (void)ms; (void)msCapacity;
    return 0; /* no liquid system */
}
void* lq_get_debug_view(int32_t* width, int32_t* height)
{
    if (width != NULL) *width = 0;
    if (height != NULL) *height = 0;
    return NULL;
}
int32_t lq_deposit_surface(int32_t meshId, float u0, float v0, float u1, float v1, float clearMicrometres, float turbidMicrometres)
{
    (void)meshId; (void)u0; (void)v0; (void)u1; (void)v1; (void)clearMicrometres; (void)turbidMicrometres;
    return LQ_OFF;
}
void* lq_get_atlas(int32_t* width, int32_t* height, int32_t* encoding, int32_t* generation)
{
    if (width != NULL) *width = 0;
    if (height != NULL) *height = 0;
    if (encoding != NULL) *encoding = 0;
    if (generation != NULL) *generation = 0;
    return NULL;
}
void* lq_get_atlas_types(void) { return NULL; }
int32_t lq_get_rects(int32_t* ids, float* st4, int32_t* uvSets, int32_t capacity) { (void)ids; (void)st4; (void)uvSets; (void)capacity; return 0; }
int32_t lq_set_lights(const float* values, int32_t count) { (void)values; (void)count; return LQ_OFF; }
void* lq_get_surface(void** second, int32_t* width, int32_t* height)
{
    if (second != NULL) *second = NULL;
    if (width != NULL) *width = 0;
    if (height != NULL) *height = 0;
    return NULL;
}

#ifdef __cplusplus
}
#endif

#endif
