// KKS Unified, 2026-11-13 (DLSS / FSR softer than native; docs/bot/超分默认.md): the textures' mip bias while super
// resolution runs. At the inner size (2560 x 1440 for a 4K screen at Quality) the GPU picks every texture's mip for that size,
// so the detail the upscaler would rebuild over its jittered frames is not in any frame. NVIDIA's DLSS and AMD's FSR guides both
// give the bias log2(inner width / screen width) - 1 (-1.58 at Quality). Unity's per-texture Texture.mipMapBias did not reach
// the samples (measured on the street fence: the upscaler's input 0.700 of native's sharpness with it, 0.713 without), so the
// unified shaders apply it themselves: every tex2D after this file becomes tex2Dbias with _KKSU_MipBias, which SuperResolution
// sets for the main camera while it upscales and keeps 0 for every other camera and render. Included right after UnityCG.cginc
// in the shaders that take over materials (eyes, hair, clothes and items, the room); not in the post-processing, sky or liquid
// shaders, and not in the skin's (SkinPlus*: frozen for the photoreal style, and their Forward program sits at the shader
// compiler's stack limit - the skin line, 2026-11-13: a few more lines and UnityShaderCompiler dies with 0xc00000fd).

#ifndef KKSU_MIPBIAS_INCLUDED
#define KKSU_MIPBIAS_INCLUDED

float _KKSU_MipBias;

#define tex2D(s, t) tex2Dbias(s, float4((t).xy, 0.0, _KKSU_MipBias))

#endif
