// Stand-alone test of KKS_RTBridgeNative.dll without the game: this program plays Unity's part. It creates its own
// D3D11 device, hands the bridge a texture of it, runs the render events (init, frames, shutdown) the way
// GL.IssuePluginEvent would on Unity's render thread, copies the shared output back to the CPU and checks pixels.
//   1. test triangle (no meshes sent): the centre pixel is the triangle, a corner the background gradient
//   2. scene (milestone 2): a floor and a plate 1 m above it, light straight down, camera looking at the floor at 45°:
//      the floor under the plate must be in the ray-traced shadow, the floor beside it lit
//   3. mesh validation: an out-of-range index is rejected; removing the meshes goes back to the test triangle
//   bin\test\BridgeTest.exe [path\to\KKS_RTBridgeNative.dll]
// Exit code 0 = everything passed on this GPU.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11_4.h>
#include <wrl/client.h>

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#pragma comment(lib, "d3d11.lib")
#include <d3dcompiler.h> // 2026-11-12: the BC7 test's decode shader (compiled at run time; test only)
#pragma comment(lib, "d3dcompiler.lib")

using Microsoft::WRL::ComPtr;

typedef void(__stdcall* UnityRenderingEvent)(int eventId);
typedef UnityRenderingEvent (*GetRenderEventFunc)();
typedef void (*SetUnityTexture)(void*);
typedef void (*SetOutputSize)(int, int);
typedef void (*SetTime)(float);
typedef int (*GetState)();
typedef void* (*GetOutputSRV)();
typedef float (*GetMs)();
typedef int (*PopLog)(char*, int);
typedef int (*GetInfo)(char*, int);
typedef int (*SetMesh)(int, const float*, int, const int*, int, const float*);
typedef void (*RemoveMesh)(int);
typedef void (*SetCamera)(const float*, const float*);
typedef void (*SetLight)(float, float, float);
typedef void (*SetViewParams)(float, float);
typedef void (*GetSceneStats)(int*, int*, int*);
typedef void(__stdcall* UnityRenderingEventAndData)(int eventId, void* data);
typedef UnityRenderingEventAndData (*GetRenderEventAndDataFunc)();
typedef int (*CommitFrame)(int, const float*, const float*, const float*, const float*);
typedef void (*SetDepthSource)(void*, int, int);
typedef void (*SetShadowParams)(float, float, int, int);
typedef void (*GetShadowStats)(int*, unsigned*, unsigned*, int*);
typedef void (*ResetOrientation)();
typedef void (*GetShadowDebug)(unsigned*, unsigned*);
typedef int (*SetMeshSurfaces)(int, const float*, int, const int*, const int*, int);
typedef int (*SetMaterial)(int, void*, long long, float, float, const float*, int, int, float, float);
typedef void (*GetAlphaStats)(int*, int*, int*);
typedef void (*SetAOParams)(int, float, int);
typedef void* (*GetAOView)(int*, int*, unsigned*);
typedef int (*SetMeshKind)(int, int);
typedef int (*SetMeshFromGpu)(int, void*, void*, int, int, int, int, int, const int*, const int*, const int*, int, const float*);
typedef void (*GetRoomStats)(unsigned*, unsigned*, unsigned*);
typedef void (*SetRoomAO)(float);
typedef void (*SetRoomShadow)(float);
typedef int (*SetRoomMaterial)(int, void*, long long, const float*, const float*);
typedef int (*SetMeshLightmap)(int, int, const float*);
typedef int (*SetLightmap)(int, void*, long long, int, float, float);
typedef void (*SetGIParams)(int, int, float, float, float, float, float);
typedef void* (*GetGIView)(int*, int*, unsigned*);
typedef void (*GetCopyStats)(unsigned*, unsigned*, unsigned*);
typedef void (*SetRoomLights)(int, const float*);
typedef void (*SetRoomAmbient)(const float*, const float*, const float*, int);
typedef int (*GetBounceAverage)(float*);
typedef void (*SetUnified)(int, float, float, float);
typedef void (*SetBounceFeedback)(float);
typedef void (*GetPassMs)(float*);
typedef void (*SetGIThroughAlpha)(int);
typedef void* (*GetLightMaskView)(int*, int*);
typedef int (*SetMaterialColor)(int, void*, void*, long long, const float*);
typedef void (*SetBounceMaterial)(int, float);
typedef void (*SetLightProbes)(int, const float*);
typedef void (*GetLightReach)(float*);
typedef int (*SetMaterialEmission)(int, void*, long long, const float*);
typedef void (*SetEmissionStrength)(float);
typedef int (*SetSkin)(int, int, const int*, const float*, int, const float*, const int*, int);
typedef int (*SetPalette)(int, const float*, int);
typedef void (*GetSkinStats)(int*, int*);
typedef int (*SetMaterialSurface)(int, float, float, float);
typedef void* (*GetReflectionView)(int*, int*);
typedef void (*SetProbeVolume)(int, float, int, int, int, float);

namespace
{
    struct Api
    {
        GetRenderEventFunc getRenderEventFunc = nullptr;
        SetUnityTexture setUnityTexture = nullptr;
        SetOutputSize setOutputSize = nullptr;
        SetTime setTime = nullptr;
        GetState getState = nullptr;
        GetOutputSRV getOutputSrv = nullptr;
        GetMs getGpuMs = nullptr;
        GetMs getBuildMs = nullptr;
        PopLog popLog = nullptr;
        GetInfo getInfo = nullptr;
        SetMesh setMesh = nullptr;
        RemoveMesh removeMesh = nullptr;
        SetCamera setCamera = nullptr;
        SetLight setLight = nullptr;
        SetViewParams setViewParams = nullptr;
        GetSceneStats getSceneStats = nullptr;
        GetOutputSRV getBadgeSrv = nullptr;
        GetRenderEventAndDataFunc getRenderEventAndDataFunc = nullptr;
        CommitFrame commitFrame = nullptr;
        SetDepthSource setDepthSource = nullptr;
        SetShadowParams setShadowParams = nullptr;
        GetShadowStats getShadowStats = nullptr;
        ResetOrientation resetOrientation = nullptr;
        GetShadowDebug getShadowDebug = nullptr;
        SetMeshSurfaces setMeshSurfaces = nullptr;
        SetMaterial setMaterial = nullptr;
        GetAlphaStats getAlphaStats = nullptr;
        SetAOParams setAOParams = nullptr;
        GetAOView getAOView = nullptr;
        SetMeshKind setMeshKind = nullptr;
        SetMeshFromGpu setMeshFromGpu = nullptr;
        GetRoomStats getRoomStats = nullptr;
        SetRoomAO setRoomAO = nullptr;
        SetRoomShadow setRoomShadow = nullptr;
        SetRoomMaterial setRoomMaterial = nullptr;
        SetMeshLightmap setMeshLightmap = nullptr;
        SetLightmap setLightmap = nullptr;
        SetGIParams setGIParams = nullptr;
        GetGIView getGIView = nullptr;
        GetCopyStats getCopyStats = nullptr;
        SetRoomLights setRoomLights = nullptr;
        SetRoomAmbient setRoomAmbient = nullptr;
        GetBounceAverage getBounceAverage = nullptr;
        SetUnified setUnified = nullptr;
        SetBounceFeedback setBounceFeedback = nullptr;
        GetPassMs getPassMs = nullptr;
        SetGIThroughAlpha setGIThroughAlpha = nullptr;
        GetLightMaskView getLightMaskView = nullptr;
        SetMaterialColor setMaterialColor = nullptr;
        SetBounceMaterial setBounceMaterial = nullptr;
        SetLightProbes setLightProbes = nullptr;
        GetLightReach getLightReach = nullptr;
        SetMaterialEmission setMaterialEmission = nullptr;
        SetEmissionStrength setEmissionStrength = nullptr;
        SetSkin setSkin = nullptr;
        SetPalette setPalette = nullptr;
        GetSkinStats getSkinStats = nullptr;
        SetMaterialSurface setMaterialSurface = nullptr;
        GetReflectionView getReflectionView = nullptr;
        SetProbeVolume setProbeVolume = nullptr;
    };

    template <typename T>
    bool Bind(HMODULE module, const char* name, T& function)
    {
        function = reinterpret_cast<T>(reinterpret_cast<void*>(GetProcAddress(module, name)));
        if (!function)
            printf("missing export %s\n", name);
        return function != nullptr;
    }

    void DrainLog(const Api& api)
    {
        char line[1024];
        while (api.popLog(line, sizeof(line)) >= 0)
            printf("  [native] %s\n", line);
    }

    struct Pixel
    {
        int r, g, b, a;
        int Sum() const { return r + g + b; }
    };

    // one texel of an R8 texture behind a view (the occlusion texture)
    bool ReadR8(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11ShaderResourceView* view, int x, int y, int& value)
    {
        ComPtr<ID3D11Resource> resource;
        view->GetResource(&resource);
        ComPtr<ID3D11Texture2D> texture;
        if (FAILED(resource.As(&texture)))
            return false;
        D3D11_TEXTURE2D_DESC desc = {};
        texture->GetDesc(&desc);
        if (x < 0 || y < 0 || x >= static_cast<int>(desc.Width) || y >= static_cast<int>(desc.Height))
            return false;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.MiscFlags = 0;
        ComPtr<ID3D11Texture2D> staging;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &staging)))
            return false;
        context->CopyResource(staging.Get(), texture.Get());
        D3D11_MAPPED_SUBRESOURCE mapped = {};
        if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
            return false;
        value = static_cast<const unsigned char*>(mapped.pData)[static_cast<size_t>(y) * mapped.RowPitch + static_cast<size_t>(x)];
        context->Unmap(staging.Get(), 0);
        return true;
    }

    float HalfBits(uint16_t h)
    {
        const uint32_t sign = static_cast<uint32_t>(h & 0x8000u) << 16, exponent = (h >> 10) & 0x1Fu, mantissa = h & 0x3FFu;
        uint32_t bits = exponent == 0 ? sign : sign | ((exponent + 112u) << 23) | (mantissa << 13);
        float f;
        memcpy(&f, &bits, 4);
        return f;
    }

    // one texel of an RGBA16F texture behind a view (the indirect light)
    bool ReadRGBA16F(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11ShaderResourceView* view, int x, int y, float* rgba)
    {
        ComPtr<ID3D11Resource> resource;
        view->GetResource(&resource);
        ComPtr<ID3D11Texture2D> texture;
        if (FAILED(resource.As(&texture)))
            return false;
        D3D11_TEXTURE2D_DESC desc = {};
        texture->GetDesc(&desc);
        if (x < 0 || y < 0 || x >= static_cast<int>(desc.Width) || y >= static_cast<int>(desc.Height))
            return false;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.MiscFlags = 0;
        ComPtr<ID3D11Texture2D> staging;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &staging)))
            return false;
        context->CopyResource(staging.Get(), texture.Get());
        D3D11_MAPPED_SUBRESOURCE mapped = {};
        if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
            return false;
        const uint16_t* row = reinterpret_cast<const uint16_t*>(static_cast<const unsigned char*>(mapped.pData) + static_cast<size_t>(y) * mapped.RowPitch);
        for (int c = 0; c < 4; c++)
            rgba[c] = HalfBits(row[x * 4 + c]);
        context->Unmap(staging.Get(), 0);
        return true;
    }

    // 0.8.0: one texel of an RGBA8 texture behind a view (the lights' visibility)
    bool ReadRGBA8(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11ShaderResourceView* view, int x, int y, unsigned char* rgba)
    {
        ComPtr<ID3D11Resource> resource;
        view->GetResource(&resource);
        ComPtr<ID3D11Texture2D> texture;
        if (FAILED(resource.As(&texture)))
            return false;
        D3D11_TEXTURE2D_DESC desc = {};
        texture->GetDesc(&desc);
        if (x < 0 || y < 0 || x >= static_cast<int>(desc.Width) || y >= static_cast<int>(desc.Height))
            return false;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.MiscFlags = 0;
        ComPtr<ID3D11Texture2D> staging;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &staging)))
            return false;
        context->CopyResource(staging.Get(), texture.Get());
        D3D11_MAPPED_SUBRESOURCE mapped = {};
        if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
            return false;
        memcpy(rgba, static_cast<const unsigned char*>(mapped.pData) + static_cast<size_t>(y) * mapped.RowPitch + static_cast<size_t>(x) * 4, 4);
        context->Unmap(staging.Get(), 0);
        return true;
    }

    struct Reader
    {
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        ComPtr<ID3D11Texture2D> output, staging;
        D3D11_TEXTURE2D_DESC desc = {};

        bool Open(ID3D11ShaderResourceView* srv)
        {
            ComPtr<ID3D11Resource> resource;
            srv->GetResource(&resource);
            if (FAILED(resource.As(&output)))
                return false;
            output->GetDesc(&desc);
            D3D11_TEXTURE2D_DESC stagingDesc = desc;
            stagingDesc.Usage = D3D11_USAGE_STAGING;
            stagingDesc.BindFlags = 0;
            stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            stagingDesc.MiscFlags = 0;
            return SUCCEEDED(device->CreateTexture2D(&stagingDesc, nullptr, &staging));
        }

        // the whole image as RGBA8, rows top to bottom
        bool ReadAll(std::vector<unsigned char>& pixels)
        {
            context->CopyResource(staging.Get(), output.Get());
            D3D11_MAPPED_SUBRESOURCE mapped = {};
            if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
                return false;
            pixels.resize(static_cast<size_t>(desc.Width) * desc.Height * 4);
            for (UINT y = 0; y < desc.Height; y++)
                memcpy(&pixels[static_cast<size_t>(y) * desc.Width * 4], static_cast<const unsigned char*>(mapped.pData) + static_cast<size_t>(y) * mapped.RowPitch,
                       static_cast<size_t>(desc.Width) * 4);
            context->Unmap(staging.Get(), 0);
            return true;
        }

        // copies the output (after the GPU-side wait the bridge queued) and reads one pixel
        bool Read(int x, int y, Pixel& pixel)
        {
            if (x < 0 || y < 0 || x >= static_cast<int>(desc.Width) || y >= static_cast<int>(desc.Height))
                return false;
            context->CopyResource(staging.Get(), output.Get());
            D3D11_MAPPED_SUBRESOURCE mapped = {};
            if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
                return false;
            const auto* p = static_cast<const unsigned char*>(mapped.pData) + static_cast<size_t>(y) * mapped.RowPitch + static_cast<size_t>(x) * 4;
            pixel = Pixel{p[0], p[1], p[2], p[3]};
            context->Unmap(staging.Get(), 0);
            return true;
        }
    };

    // 24-bit BMP of linear RGBA images side by side, encoded to sRGB the way Unity's output would be, alpha composited
    // over a grey checkerboard (for looking at the badge)
    bool SaveStrip(const wchar_t* path, const std::vector<std::vector<unsigned char>>& images, int width, int height)
    {
        const int stripWidth = width * static_cast<int>(images.size());
        const int rowBytes = (stripWidth * 3 + 3) & ~3;
        std::vector<unsigned char> data(static_cast<size_t>(rowBytes) * height, 0);
        for (size_t i = 0; i < images.size(); i++)
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    const unsigned char* p = &images[i][(static_cast<size_t>(y) * width + x) * 4];
                    const float alpha = p[3] / 255.0f;
                    const float checker = ((x / 12 + y / 12) & 1) ? 0.30f : 0.22f;
                    unsigned char* out = &data[static_cast<size_t>(height - 1 - y) * rowBytes + (static_cast<size_t>(i) * width + x) * 3];
                    for (int c = 0; c < 3; c++)
                    {
                        const float linear = (p[c] / 255.0f) * alpha + checker * checker * (1.0f - alpha);
                        out[2 - c] = static_cast<unsigned char>(std::min(255.0f, std::pow(linear, 1.0f / 2.2f) * 255.0f + 0.5f));
                    }
                }
        BITMAPFILEHEADER file = {};
        BITMAPINFOHEADER info = {};
        info.biSize = sizeof(info);
        info.biWidth = stripWidth;
        info.biHeight = height;
        info.biPlanes = 1;
        info.biBitCount = 24;
        file.bfType = 0x4D42;
        file.bfOffBits = sizeof(file) + sizeof(info);
        file.bfSize = file.bfOffBits + static_cast<DWORD>(data.size());
        FILE* f = nullptr;
        if (_wfopen_s(&f, path, L"wb") != 0 || !f)
            return false;
        fwrite(&file, sizeof(file), 1, f);
        fwrite(&info, sizeof(info), 1, f);
        fwrite(data.data(), 1, data.size(), f);
        fclose(f);
        return true;
    }

    bool RunFrames(const Api& api, UnityRenderingEvent renderEvent, int count, float time)
    {
        for (int frame = 0; frame < count; frame++)
        {
            api.setTime(time + 0.1f * static_cast<float>(frame));
            renderEvent(2);
            DrainLog(api);
            if (api.getState() != 1)
            {
                printf("frame %d failed\n", frame);
                return false;
            }
        }
        return true;
    }

    // ---- 4x4 row-major matrices, built the way Unity's Camera does (OpenGL clip space: camera looks down -z, z -1..1)

    struct Matrix
    {
        float m[16];
    };

    Matrix Multiply(const Matrix& a, const Matrix& b)
    {
        Matrix r = {};
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
                for (int k = 0; k < 4; k++)
                    r.m[i * 4 + j] += a.m[i * 4 + k] * b.m[k * 4 + j];
        return r;
    }

    bool Invert(const Matrix& input, Matrix& output)
    {
        double a[4][8];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 8; j++)
                a[i][j] = j < 4 ? input.m[i * 4 + j] : (j - 4 == i ? 1.0 : 0.0);
        for (int column = 0; column < 4; column++)
        {
            int pivot = column;
            for (int row = column + 1; row < 4; row++)
                if (std::fabs(a[row][column]) > std::fabs(a[pivot][column]))
                    pivot = row;
            if (std::fabs(a[pivot][column]) < 1e-12)
                return false;
            for (int j = 0; j < 8; j++)
                std::swap(a[column][j], a[pivot][j]);
            const double scale = a[column][column];
            for (int j = 0; j < 8; j++)
                a[column][j] /= scale;
            for (int row = 0; row < 4; row++)
                if (row != column)
                {
                    const double factor = a[row][column];
                    for (int j = 0; j < 8; j++)
                        a[row][j] -= factor * a[column][j];
                }
        }
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
                output.m[i * 4 + j] = static_cast<float>(a[i][j + 4]);
        return true;
    }

    // worldToCamera: rows right, up, -forward (Unity camera space is right-handed, looking down -z)
    Matrix View(const float* position, const float* right, const float* up, const float* forward)
    {
        Matrix v = {};
        const float* axes[3] = {right, up, forward};
        for (int row = 0; row < 3; row++)
        {
            const float sign = row == 2 ? -1.0f : 1.0f;
            for (int i = 0; i < 3; i++)
                v.m[row * 4 + i] = sign * axes[row][i];
            v.m[row * 4 + 3] = -sign * (axes[row][0] * position[0] + axes[row][1] * position[1] + axes[row][2] * position[2]);
        }
        v.m[15] = 1.0f;
        return v;
    }

    Matrix Perspective(float verticalFovDegrees, float aspect, float nearPlane, float farPlane)
    {
        const float f = 1.0f / std::tan(verticalFovDegrees * 0.5f * 3.14159265f / 180.0f);
        Matrix p = {};
        p.m[0] = f / aspect;
        p.m[5] = f;
        p.m[10] = (farPlane + nearPlane) / (nearPlane - farPlane);
        p.m[11] = 2.0f * farPlane * nearPlane / (nearPlane - farPlane);
        p.m[14] = -1.0f;
        return p;
    }

    // Unity's GL.GetGPUProjectionMatrix(projection, false) on D3D11: reversed Z, depth 1 at the near plane, 0 at the far
    Matrix GpuProjection(const Matrix& gl)
    {
        Matrix p = gl;
        for (int column = 0; column < 4; column++)
            p.m[8 + column] = 0.5f * (gl.m[12 + column] - gl.m[8 + column]);
        return p;
    }

    void Apply(const Matrix& m, const float* v4, float* out4)
    {
        for (int row = 0; row < 4; row++)
            out4[row] = m.m[row * 4] * v4[0] + m.m[row * 4 + 1] * v4[1] + m.m[row * 4 + 2] * v4[2] + m.m[row * 4 + 3] * v4[3];
    }

    // The game's depth texture for the floor (y = 0, |x|,|z| <= 2) and the plate (y = 1, |x|,|z| <= 0.5): per texel the
    // nearest hit along the camera ray, stored as Unity stores depth on D3D11 (GPU projection, reversed Z; 0 = nothing).
    // bottomUp: texel row 0 is the bottom of the screen (the other storage order the bridge must detect by itself).
    std::vector<float> SceneDepth(const Matrix& invViewProj, const Matrix& gpuViewProj, int width, int height, bool bottomUp)
    {
        std::vector<float> depth(static_cast<size_t>(width) * height, 0.0f);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                const float ndcX = (x + 0.5f) / width * 2.0f - 1.0f;
                const float v = (y + 0.5f) / height * 2.0f - 1.0f;
                const float ndcY = bottomUp ? v : -v;
                float nearClip[4] = {ndcX, ndcY, -1.0f, 1.0f}, farClip[4] = {ndcX, ndcY, 1.0f, 1.0f}, n[4], f[4];
                Apply(invViewProj, nearClip, n);
                Apply(invViewProj, farClip, f);
                float origin[3], direction[3];
                for (int i = 0; i < 3; i++)
                {
                    origin[i] = n[i] / n[3];
                    direction[i] = f[i] / f[3] - origin[i];
                }
                float best = -1.0f;
                const float planes[2][2] = {{0.0f, 2.0f}, {1.0f, 0.5f}}; // height, half size
                for (const auto& plane : planes)
                {
                    if (std::fabs(direction[1]) < 1e-9f)
                        continue;
                    const float t = (plane[0] - origin[1]) / direction[1];
                    const float hx = origin[0] + direction[0] * t, hz = origin[2] + direction[2] * t;
                    if (t > 0.0f && std::fabs(hx) <= plane[1] && std::fabs(hz) <= plane[1] && (best < 0.0f || t < best))
                        best = t;
                }
                if (best < 0.0f)
                    continue;
                float world[4] = {origin[0] + direction[0] * best, origin[1] + direction[1] * best, origin[2] + direction[2] * best, 1.0f}, clip[4];
                Apply(gpuViewProj, world, clip);
                depth[static_cast<size_t>(y) * width + x] = clip[2] / clip[3];
            }
        return depth;
    }

    // ---- 2026-11-12: BC7 texture compression (native/TexCompress.h) on its own, for quality checks:
    //   BridgeTest.exe <dll> --bc7 <in.rgba> <width> <height> <out.rgba> [candidates] [mip]
    // in.rgba: raw RGBA8 rows, top first. The texture is made the way Unity makes Material Editor's render textures (RGBA8
    // typeless, a full mip chain from GenerateMips), compressed by the bridge, then decoded by the GPU's own BC7 sampler
    // (a compute shader Load) and written raw as out.rgba (mip `mip`, its own size). Prints the GPU time of the compression.
    // KKS_BRIDGETEST_WARP=1: on WARP; KKS_BRIDGETEST_DEBUG=1: the D3D11 debug layer, its messages printed.
    typedef void* (*TexCompressBegin)(void*, int, int, int*);
    typedef int (*TexCompressStats)(int*, double*);
    typedef UnityRenderingEventAndData (*GetRenderEventAndDataFunc2)();

    int Bc7Test(HMODULE module, int argc, wchar_t** argv)
    {
        if (argc < 7)
        {
            printf("usage: BridgeTest.exe <dll> --bc7 <in.rgba> <width> <height> <out.rgba> [candidates] [mip]\n");
            return 2;
        }
        auto begin = reinterpret_cast<TexCompressBegin>(GetProcAddress(module, "RTB_TexCompressBegin"));
        auto stats = reinterpret_cast<TexCompressStats>(GetProcAddress(module, "RTB_TexCompressStats"));
        auto eventFunc = reinterpret_cast<GetRenderEventAndDataFunc2>(GetProcAddress(module, "RTB_GetRenderEventAndDataFunc"));
        auto popLog = reinterpret_cast<int (*)(char*, int)>(GetProcAddress(module, "RTB_PopLog"));
        if (!begin || !stats || !eventFunc || !popLog)
        {
            printf("the DLL has no texture compression exports\n");
            return 2;
        }
        const UINT width = static_cast<UINT>(_wtoi(argv[4])), height = static_cast<UINT>(_wtoi(argv[5]));
        const int candidates = argc > 7 ? _wtoi(argv[7]) : 2;
        const UINT mip = argc > 8 ? static_cast<UINT>(_wtoi(argv[8])) : 0;
        std::vector<unsigned char> pixels(static_cast<size_t>(width) * height * 4);
        FILE* in = nullptr;
        if (_wfopen_s(&in, argv[3], L"rb") != 0 || !in || fread(pixels.data(), 1, pixels.size(), in) != pixels.size())
        {
            printf("cannot read %ux%u RGBA8 from %ls\n", width, height, argv[3]);
            if (in)
                fclose(in);
            return 2;
        }
        fclose(in);
        wchar_t flag[8] = {};
        const bool useWarp = GetEnvironmentVariableW(L"KKS_BRIDGETEST_WARP", flag, 8) > 0 && flag[0] == L'1';
        const bool debug = GetEnvironmentVariableW(L"KKS_BRIDGETEST_DEBUG", flag, 8) > 0 && flag[0] == L'1';
        const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        HRESULT hr = D3D11CreateDevice(nullptr, useWarp ? D3D_DRIVER_TYPE_WARP : D3D_DRIVER_TYPE_HARDWARE, nullptr, debug ? D3D11_CREATE_DEVICE_DEBUG : 0,
                                       levels, 2, D3D11_SDK_VERSION, &device, nullptr, &context);
        if (FAILED(hr))
        {
            printf("D3D11CreateDevice failed: 0x%08X\n", static_cast<unsigned>(hr));
            return 2;
        }
        ComPtr<ID3D11InfoQueue> queue;
        if (debug)
            device.As(&queue);
        auto printDebug = [&]() {
            if (!queue)
                return;
            for (UINT64 i = 0, n = queue->GetNumStoredMessages(); i < n; i++)
            {
                SIZE_T size = 0;
                queue->GetMessage(i, nullptr, &size);
                std::vector<char> buffer(size);
                auto* message = reinterpret_cast<D3D11_MESSAGE*>(buffer.data());
                if (SUCCEEDED(queue->GetMessage(i, message, &size)) && message->Severity <= D3D11_MESSAGE_SEVERITY_WARNING)
                    printf("  d3d11: %.*s\n", static_cast<int>(message->DescriptionByteLength), message->pDescription);
            }
            queue->ClearStoredMessages();
        };

        // the source: like Unity's ARGB32 render texture with mips (typeless, render target, generated mips)
        UINT mips = 1;
        while ((std::max(width, height) >> mips) > 0)
            mips++;
        D3D11_TEXTURE2D_DESC desc = {};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = mips;
        desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_R8G8B8A8_TYPELESS;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        desc.MiscFlags = D3D11_RESOURCE_MISC_GENERATE_MIPS;
        ComPtr<ID3D11Texture2D> source;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &source)))
            return 2;
        context->UpdateSubresource(source.Get(), 0, nullptr, pixels.data(), width * 4, 0);
        D3D11_SHADER_RESOURCE_VIEW_DESC view = {};
        view.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        view.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        view.Texture2D.MipLevels = mips;
        ComPtr<ID3D11ShaderResourceView> sourceView;
        if (FAILED(device->CreateShaderResourceView(source.Get(), &view, &sourceView)))
            return 2;
        // 2026-11-13: no GenerateMips here: Unity makes a render texture's mips after the compression event (the first check in
        // the game lost the hair to empty lower mips); the compressor has to make its own (decode mip 2 to see them)

        int id = 0;
        auto* bc7View = static_cast<ID3D11ShaderResourceView*>(begin(source.Get(), 0, candidates, &id));
        char line[1024];
        while (popLog(line, sizeof(line)) > 0)
            printf("  bridge: %s\n", line);
        if (!bc7View)
        {
            printf("RTB_TexCompressBegin refused the texture\n");
            return 1;
        }
        ComPtr<ID3D11Query> disjoint, t0, t1;
        D3D11_QUERY_DESC q = {D3D11_QUERY_TIMESTAMP_DISJOINT, 0};
        device->CreateQuery(&q, &disjoint);
        q.Query = D3D11_QUERY_TIMESTAMP;
        device->CreateQuery(&q, &t0);
        device->CreateQuery(&q, &t1);
        context->Begin(disjoint.Get());
        context->End(t0.Get());
        eventFunc()(300, reinterpret_cast<void*>(static_cast<intptr_t>(id))); // EventCompress, as Unity's render thread would
        context->End(t1.Get());
        context->End(disjoint.Get());
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj = {};
        while (context->GetData(disjoint.Get(), &dj, sizeof(dj), 0) == S_FALSE)
            Sleep(1);
        UINT64 a = 0, b = 0;
        while (context->GetData(t0.Get(), &a, sizeof(a), 0) == S_FALSE)
            Sleep(1);
        while (context->GetData(t1.Get(), &b, sizeof(b), 0) == S_FALSE)
            Sleep(1);
        const double ms = dj.Disjoint || dj.Frequency == 0 ? -1.0 : static_cast<double>(b - a) * 1000.0 / static_cast<double>(dj.Frequency);
        while (popLog(line, sizeof(line)) > 0)
            printf("  bridge: %s\n", line);
        printDebug();

        // decode mip `mip` with the GPU's BC7 sampler
        const char* hlsl =
            "Texture2D<float4> T : register(t0); RWTexture2D<unorm float4> O : register(u0); cbuffer P : register(b0) { uint M; uint3 pad; };\n"
            "[numthreads(8, 8, 1)] void main(uint3 i : SV_DispatchThreadID) { O[i.xy] = T.Load(int3(i.xy, M)); }\n";
        ComPtr<ID3DBlob> code, errors;
        if (FAILED(D3DCompile(hlsl, strlen(hlsl), "decode", nullptr, nullptr, "main", "cs_5_0", 0, 0, &code, &errors)))
        {
            printf("decode shader: %s\n", errors ? static_cast<const char*>(errors->GetBufferPointer()) : "?");
            return 2;
        }
        ComPtr<ID3D11ComputeShader> decode;
        device->CreateComputeShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &decode);
        const UINT mw = std::max(1u, width >> mip), mh = std::max(1u, height >> mip);
        D3D11_TEXTURE2D_DESC outDesc = {};
        outDesc.Width = mw;
        outDesc.Height = mh;
        outDesc.MipLevels = 1;
        outDesc.ArraySize = 1;
        outDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        outDesc.SampleDesc.Count = 1;
        outDesc.Usage = D3D11_USAGE_DEFAULT;
        outDesc.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        ComPtr<ID3D11Texture2D> decoded, staging;
        ComPtr<ID3D11UnorderedAccessView> decodedUav;
        device->CreateTexture2D(&outDesc, nullptr, &decoded);
        device->CreateUnorderedAccessView(decoded.Get(), nullptr, &decodedUav);
        outDesc.Usage = D3D11_USAGE_STAGING;
        outDesc.BindFlags = 0;
        outDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        device->CreateTexture2D(&outDesc, nullptr, &staging);
        D3D11_BUFFER_DESC cb = {16, D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER, 0, 0, 0};
        const UINT cbData[4] = {mip, 0, 0, 0};
        D3D11_SUBRESOURCE_DATA init = {cbData, 0, 0};
        ComPtr<ID3D11Buffer> params;
        device->CreateBuffer(&cb, &init, &params);
        context->CSSetShader(decode.Get(), nullptr, 0);
        context->CSSetShaderResources(0, 1, &bc7View);
        context->CSSetUnorderedAccessViews(0, 1, decodedUav.GetAddressOf(), nullptr);
        context->CSSetConstantBuffers(0, 1, params.GetAddressOf());
        context->Dispatch((mw + 7) / 8, (mh + 7) / 8, 1);
        context->CopyResource(staging.Get(), decoded.Get());
        D3D11_MAPPED_SUBRESOURCE mapped = {};
        if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
            return 2;
        std::vector<unsigned char> out(static_cast<size_t>(mw) * mh * 4);
        for (UINT y = 0; y < mh; y++)
            memcpy(out.data() + static_cast<size_t>(y) * mw * 4, static_cast<const unsigned char*>(mapped.pData) + static_cast<size_t>(y) * mapped.RowPitch, mw * 4);
        context->Unmap(staging.Get(), 0);
        printDebug();
        FILE* file = nullptr;
        if (_wfopen_s(&file, argv[6], L"wb") != 0 || !file)
            return 2;
        fwrite(out.data(), 1, out.size(), file);
        fclose(file);
        int counts[4] = {};
        double mb[2] = {};
        stats(counts, mb);
        printf("bc7 %ux%u, %u mips, candidates %d: GPU %.2f ms | encoded %d, failed %d, live %.1f MB (uncompressed %.1f MB) | mip %u %ux%u written\n",
               width, height, mips, candidates, ms, counts[0], counts[1], mb[0], mb[1], mip, mw, mh);
        return counts[1] == 0 && counts[0] == 1 ? 0 : 1;
    }

    // ---- 2026-11-13: the card image decoder (native/ImageDecode.h, RTB_ImageSize / RTB_ImageDecode) against references:
    //   python test/image_cases.py obj/image_cases
    //   BridgeTest.exe <dll> --image <folder> [threads] [repeats]
    // Every image in the folder with a <name>.ref (test/image_cases.py: PIL's decode, RGBA8 rows bottom-up, a tolerance) is
    // decoded and compared: size, the largest channel difference, the pixels that differ; one with a <name>.expect must be
    // refused with that result ("negative": any). Then the timing: the 2048 x 2048 ones decoded `repeats` times on this thread
    // (ms per decode), and every image twice at once on `threads` threads, the results compared with the first decode.
    typedef int (*ImageSizeFn)(const void*, int, int*, int*);
    typedef int (*ImageDecodeFn)(const void*, int, void*, long long);

    double NowMs()
    {
        LARGE_INTEGER t, f;
        QueryPerformanceCounter(&t);
        QueryPerformanceFrequency(&f);
        return static_cast<double>(t.QuadPart) * 1000.0 / static_cast<double>(f.QuadPart);
    }

    bool ReadWholeFile(const std::filesystem::path& path, std::vector<unsigned char>& bytes)
    {
        FILE* f = nullptr;
        if (_wfopen_s(&f, path.c_str(), L"rb") != 0 || !f)
            return false;
        fseek(f, 0, SEEK_END);
        const long length = ftell(f);
        fseek(f, 0, SEEK_SET);
        bytes.resize(length > 0 ? static_cast<size_t>(length) : 0);
        const bool ok = bytes.empty() || fread(bytes.data(), 1, bytes.size(), f) == bytes.size();
        fclose(f);
        return ok;
    }

    int ImageTest(HMODULE module, int argc, wchar_t** argv)
    {
        if (argc < 4)
        {
            printf("usage: BridgeTest.exe <dll> --image <folder> [threads] [repeats]\n");
            return 2;
        }
        auto size = reinterpret_cast<ImageSizeFn>(reinterpret_cast<void*>(GetProcAddress(module, "RTB_ImageSize")));
        auto decode = reinterpret_cast<ImageDecodeFn>(reinterpret_cast<void*>(GetProcAddress(module, "RTB_ImageDecode")));
        if (!size || !decode)
        {
            printf("the DLL has no image decoder exports\n");
            return 2;
        }
        const std::filesystem::path folder = argv[3];
        const int threads = argc > 4 ? std::max(1, _wtoi(argv[4])) : 8;
        const int repeats = argc > 5 ? std::max(1, _wtoi(argv[5])) : 5;
        struct Case
        {
            std::string name;
            std::vector<unsigned char> bytes, pixels;
            int width = 0, height = 0;
        };
        std::vector<Case> decoded;
        int failures = 0, checked = 0;
        std::vector<std::filesystem::path> files;
        for (const auto& entry : std::filesystem::directory_iterator(folder))
        {
            const std::wstring ext = entry.path().extension().wstring();
            if (ext != L".ref" && ext != L".expect")
                files.push_back(entry.path());
        }
        std::sort(files.begin(), files.end());
        for (const auto& path : files)
        {
            std::filesystem::path ref = path, expect = path;
            ref.replace_extension(L".ref");
            expect.replace_extension(L".expect");
            const bool hasRef = std::filesystem::exists(ref), hasExpect = std::filesystem::exists(expect);
            if (!hasRef && !hasExpect)
                continue;
            Case c;
            c.name = path.filename().string();
            if (!ReadWholeFile(path, c.bytes))
            {
                printf("FAIL %-36s unreadable\n", c.name.c_str());
                failures++;
                continue;
            }
            checked++;
            const double t0 = NowMs();
            int w = 0, h = 0;
            int result = size(c.bytes.data(), static_cast<int>(c.bytes.size()), &w, &h);
            std::vector<unsigned char> pixels;
            if (result == 0)
            {
                pixels.assign(static_cast<size_t>(w) * h * 4, 0);
                result = decode(c.bytes.data(), static_cast<int>(c.bytes.size()), pixels.data(), static_cast<long long>(pixels.size()));
            }
            const double ms = NowMs() - t0;
            if (hasExpect)
            {
                std::vector<unsigned char> text;
                ReadWholeFile(expect, text);
                const std::string want(text.begin(), text.end());
                const bool ok = want == "negative" ? result < 0 : result == atoi(want.c_str());
                printf("%s %-36s refused with %d (expected %s)\n", ok ? "ok  " : "FAIL", c.name.c_str(), result, want.c_str());
                failures += ok ? 0 : 1;
                continue;
            }
            std::vector<unsigned char> refBytes;
            ReadWholeFile(ref, refBytes);
            unsigned rw = 0, rh = 0, tolerance = 0;
            if (refBytes.size() >= 16)
            {
                memcpy(&rw, refBytes.data() + 4, 4);
                memcpy(&rh, refBytes.data() + 8, 4);
                memcpy(&tolerance, refBytes.data() + 12, 4);
            }
            if (result != 0 || static_cast<unsigned>(w) != rw || static_cast<unsigned>(h) != rh || refBytes.size() != 16 + static_cast<size_t>(rw) * rh * 4)
            {
                printf("FAIL %-36s result %d, %dx%d (reference %ux%u)\n", c.name.c_str(), result, w, h, rw, rh);
                failures++;
                continue;
            }
            int largest = 0;
            size_t differing = 0;
            double sum = 0.0;
            const unsigned char* expected = refBytes.data() + 16;
            for (size_t i = 0; i < pixels.size(); i += 4)
            {
                bool differs = false;
                for (size_t k = 0; k < 4; k++)
                {
                    const int d = std::abs(static_cast<int>(pixels[i + k]) - static_cast<int>(expected[i + k]));
                    largest = std::max(largest, d);
                    sum += d;
                    differs |= d != 0;
                }
                differing += differs ? 1 : 0;
            }
            const bool ok = largest <= static_cast<int>(tolerance);
            printf("%s %-36s %5dx%-5d %7.1f ms  largest difference %3d (tolerance %u), %zu of %zu pixels differ, mean %.4f\n", ok ? "ok  " : "FAIL",
                   c.name.c_str(), w, h, ms, largest, tolerance, differing, pixels.size() / 4, sum / static_cast<double>(pixels.size()));
            failures += ok ? 0 : 1;
            c.width = w;
            c.height = h;
            c.pixels = std::move(pixels);
            decoded.push_back(std::move(c));
        }
        // single-threaded timing of the 2048 x 2048 images (the first decode above joined COM and made the factory)
        printf("== one thread, %d decodes each (RTB_ImageSize + RTB_ImageDecode, the buffer reused)\n", repeats);
        for (const Case& c : decoded)
        {
            if (c.width != 2048 || c.height != 2048)
                continue;
            std::vector<unsigned char> out(c.pixels.size());
            double best = 1e30, total = 0.0;
            for (int r = 0; r < repeats; r++)
            {
                const double t0 = NowMs();
                int w = 0, h = 0;
                size(c.bytes.data(), static_cast<int>(c.bytes.size()), &w, &h);
                decode(c.bytes.data(), static_cast<int>(c.bytes.size()), out.data(), static_cast<long long>(out.size()));
                const double ms = NowMs() - t0;
                best = std::min(best, ms);
                total += ms;
            }
            printf("  %-36s %6.1f ms mean, %6.1f ms best (%.1f MB file)\n", c.name.c_str(), total / repeats, best, c.bytes.size() / 1048576.0);
        }
        // every decoded image twice, all at once on `threads` threads (each its own COM join), compared with the first decode
        const int rounds = 2;
        std::vector<int> mismatches(decoded.size(), 0);
        std::mutex lock;
        size_t next = 0;
        double workerMs = 0.0;
        const double t0 = NowMs();
        std::vector<std::thread> pool;
        for (int t = 0; t < threads; t++)
            pool.emplace_back([&] {
                double mine = 0.0;
                for (;;)
                {
                    size_t job;
                    {
                        std::lock_guard<std::mutex> guard(lock);
                        job = next++;
                    }
                    if (job >= decoded.size() * rounds)
                        break;
                    const Case& c = decoded[job % decoded.size()];
                    std::vector<unsigned char> out(c.pixels.size());
                    const double s = NowMs();
                    const int r = decode(c.bytes.data(), static_cast<int>(c.bytes.size()), out.data(), static_cast<long long>(out.size()));
                    mine += NowMs() - s;
                    if (r != 0 || out != c.pixels)
                    {
                        std::lock_guard<std::mutex> guard(lock);
                        mismatches[job % decoded.size()]++;
                    }
                }
                std::lock_guard<std::mutex> guard(lock);
                workerMs += mine;
            });
        for (auto& t : pool)
            t.join();
        const double wall = NowMs() - t0;
        int threadFailures = 0;
        for (size_t i = 0; i < decoded.size(); i++)
            if (mismatches[i])
            {
                printf("FAIL %-36s %d of %d decodes on %d threads differ\n", decoded[i].name.c_str(), mismatches[i], rounds, threads);
                threadFailures++;
            }
        printf("== %d threads: %zu decodes in %.0f ms wall, %.0f ms on the threads (%.1fx), %s\n", threads, decoded.size() * rounds, wall, workerMs,
               workerMs / std::max(wall, 1.0), threadFailures ? "results DIFFER" : "every result the same as on one thread");
        printf("== %d images checked, %d failed\n", checked, failures + threadFailures);
        return failures + threadFailures == 0 ? 0 : 1;
    }

    // 2026-11-12: the bridge starts on a thread of its own (EventInit returns at once, the state says "starting" = 0 until it
    // is done): wait for it as the game would, up to two minutes (a new build's first start compiles about 20 s)
    void WaitForStart(GetState getState)
    {
        for (int i = 0; i < 12000 && getState() == 0; i++)
            Sleep(10);
    }

    // world point -> pixel (row 0 = top), through the same view-projection the bridge gets the inverse of
    void Project(const Matrix& viewProj, const float* point, int width, int height, int& x, int& y)
    {
        float clip[4];
        for (int row = 0; row < 4; row++)
            clip[row] = viewProj.m[row * 4] * point[0] + viewProj.m[row * 4 + 1] * point[1] + viewProj.m[row * 4 + 2] * point[2] + viewProj.m[row * 4 + 3];
        const float ndcX = clip[0] / clip[3], ndcY = clip[1] / clip[3];
        x = static_cast<int>((ndcX + 1.0f) * 0.5f * static_cast<float>(width));
        y = static_cast<int>((1.0f - ndcY) * 0.5f * static_cast<float>(height));
    }
}

int wmain(int argc, wchar_t** argv)
{
    std::wstring dllPath = argc > 1 ? argv[1] : L"KKS_RTBridgeNative.dll";
    HMODULE module = LoadLibraryW(dllPath.c_str());
    if (!module)
    {
        printf("LoadLibrary failed: %lu\n", GetLastError());
        return 2;
    }
    if (argc > 2 && wcscmp(argv[2], L"--bc7") == 0)
        return Bc7Test(module, argc, argv);
    if (argc > 2 && wcscmp(argv[2], L"--image") == 0)
        return ImageTest(module, argc, argv); // 2026-11-13
    Api api;
    if (!Bind(module, "RTB_GetRenderEventFunc", api.getRenderEventFunc) || !Bind(module, "RTB_SetUnityTexture", api.setUnityTexture) ||
        !Bind(module, "RTB_SetOutputSize", api.setOutputSize) || !Bind(module, "RTB_SetTime", api.setTime) ||
        !Bind(module, "RTB_GetState", api.getState) || !Bind(module, "RTB_GetOutputSRV", api.getOutputSrv) ||
        !Bind(module, "RTB_GetGpuMs", api.getGpuMs) || !Bind(module, "RTB_GetBuildMs", api.getBuildMs) ||
        !Bind(module, "RTB_PopLog", api.popLog) || !Bind(module, "RTB_GetInfo", api.getInfo) || !Bind(module, "RTB_SetMesh", api.setMesh) ||
        !Bind(module, "RTB_RemoveMesh", api.removeMesh) || !Bind(module, "RTB_SetCamera", api.setCamera) ||
        !Bind(module, "RTB_SetLight", api.setLight) || !Bind(module, "RTB_SetViewParams", api.setViewParams) ||
        !Bind(module, "RTB_GetSceneStats", api.getSceneStats) || !Bind(module, "RTB_GetBadgeSRV", api.getBadgeSrv) ||
        !Bind(module, "RTB_GetRenderEventAndDataFunc", api.getRenderEventAndDataFunc) || !Bind(module, "RTB_CommitFrame", api.commitFrame) ||
        !Bind(module, "RTB_SetDepthSource", api.setDepthSource) || !Bind(module, "RTB_SetShadowParams", api.setShadowParams) ||
        !Bind(module, "RTB_GetShadowStats", api.getShadowStats) || !Bind(module, "RTB_ResetShadowOrientation", api.resetOrientation) ||
        !Bind(module, "RTB_GetShadowDebug", api.getShadowDebug) || !Bind(module, "RTB_SetMeshSurfaces", api.setMeshSurfaces) ||
        !Bind(module, "RTB_SetMaterial", api.setMaterial) || !Bind(module, "RTB_GetAlphaStats", api.getAlphaStats) ||
        !Bind(module, "RTB_SetAOParams", api.setAOParams) || !Bind(module, "RTB_GetAOView", api.getAOView) ||
        !Bind(module, "RTB_SetMeshKind", api.setMeshKind) || !Bind(module, "RTB_SetMeshFromGpu", api.setMeshFromGpu) ||
        !Bind(module, "RTB_GetRoomStats", api.getRoomStats) || !Bind(module, "RTB_SetRoomAO", api.setRoomAO) ||
        !Bind(module, "RTB_SetRoomShadow", api.setRoomShadow) || !Bind(module, "RTB_SetRoomMaterial", api.setRoomMaterial) ||
        !Bind(module, "RTB_SetMeshLightmap", api.setMeshLightmap) || !Bind(module, "RTB_SetLightmap", api.setLightmap) ||
        !Bind(module, "RTB_SetGIParams", api.setGIParams) || !Bind(module, "RTB_GetGIView", api.getGIView) ||
        !Bind(module, "RTB_GetCopyStats", api.getCopyStats) || !Bind(module, "RTB_SetRoomLights", api.setRoomLights) ||
        !Bind(module, "RTB_SetRoomAmbient", api.setRoomAmbient) || !Bind(module, "RTB_GetBounceAverage", api.getBounceAverage) ||
        !Bind(module, "RTB_SetUnified", api.setUnified) || !Bind(module, "RTB_SetBounceFeedback", api.setBounceFeedback) ||
        !Bind(module, "RTB_GetPassMs", api.getPassMs) || !Bind(module, "RTB_SetGIThroughAlpha", api.setGIThroughAlpha) || !Bind(module, "RTB_GetLightMaskView", api.getLightMaskView) ||
        !Bind(module, "RTB_SetMaterialColor", api.setMaterialColor) || !Bind(module, "RTB_SetBounceMaterial", api.setBounceMaterial) ||
        !Bind(module, "RTB_SetLightProbes", api.setLightProbes) || !Bind(module, "RTB_GetLightReach", api.getLightReach) ||
        !Bind(module, "RTB_SetMaterialEmission", api.setMaterialEmission) || !Bind(module, "RTB_SetEmissionStrength", api.setEmissionStrength) ||
        !Bind(module, "RTB_SetSkin", api.setSkin) || !Bind(module, "RTB_SetPalette", api.setPalette) || !Bind(module, "RTB_GetSkinStats", api.getSkinStats) ||
        !Bind(module, "RTB_SetMaterialSurface", api.setMaterialSurface) || !Bind(module, "RTB_GetReflectionView", api.getReflectionView) ||
        !Bind(module, "RTB_SetProbeVolume", api.setProbeVolume))
        return 2;

    // the "game": a plain hardware D3D11 device, feature level 11.1 like KKS's. 0.10.71: KKS_BRIDGETEST_WARP=1 makes it a WARP
    // device (Direct3D on the CPU; the bridge's D3D12 device follows the D3D11 device's adapter): the bridge tested without
    // the graphics card
    Reader reader;
    const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
    wchar_t warp[8] = {};
    const bool useWarp = GetEnvironmentVariableW(L"KKS_BRIDGETEST_WARP", warp, 8) > 0 && warp[0] == L'1';
    if (useWarp)
    {
        setvbuf(stdout, nullptr, _IONBF, 0); // slow: each line as it comes, also into a file
        printf("WARP (Direct3D on the CPU)\n");
    }
    HRESULT hr = D3D11CreateDevice(nullptr, useWarp ? D3D_DRIVER_TYPE_WARP : D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, levels, 2, D3D11_SDK_VERSION,
                                   &reader.device, nullptr, &reader.context);
    if (FAILED(hr))
    {
        printf("D3D11CreateDevice failed: 0x%08X\n", static_cast<unsigned>(hr));
        return 2;
    }
    D3D11_TEXTURE2D_DESC probeDesc = {};
    probeDesc.Width = 4;
    probeDesc.Height = 4;
    probeDesc.MipLevels = 1;
    probeDesc.ArraySize = 1;
    probeDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    probeDesc.SampleDesc.Count = 1;
    probeDesc.Usage = D3D11_USAGE_DEFAULT;
    probeDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> probe;
    if (FAILED(reader.device->CreateTexture2D(&probeDesc, nullptr, &probe)))
        return 2;

    const int width = 256, height = 144;
    UnityRenderingEvent renderEvent = api.getRenderEventFunc();
    api.setUnityTexture(probe.Get());
    api.setOutputSize(width, height);
    renderEvent(1); // init
    WaitForStart(api.getState);
    DrainLog(api);
    char info[512] = {};
    api.getInfo(info, sizeof(info));
    printf("state %d | %s\n", api.getState(), info);
    if (api.getState() != 1)
        return 1;
    auto* srv = static_cast<ID3D11ShaderResourceView*>(api.getOutputSrv());
    if (!srv || !reader.Open(srv))
    {
        printf("no readable output\n");
        return 1;
    }
    bool pass = true;

    // ---- 1. test triangle
    if (!RunFrames(api, renderEvent, 10, 0.0f))
        return 1;
    Pixel centre = {}, corner = {};
    reader.Read(width / 2, height / 2, centre);
    reader.Read(2, 2, corner);
    // stored as linear values (pow 2.2): background top (0.20, 0.28, 0.40) -> about (7, 15, 34)
    const bool cornerIsMiss = corner.b > corner.r && corner.a == 255;
    const bool centreIsHit = centre.r >= 8 && centre.g >= 4 && centre.b >= 4 && centre.r >= centre.b;
    printf("1 test triangle: centre (%d,%d,%d) corner (%d,%d,%d) | DispatchRays %.3f ms -> %s\n", centre.r, centre.g, centre.b, corner.r,
           corner.g, corner.b, api.getGpuMs(), cornerIsMiss && centreIsHit ? "ok" : "FAIL");
    pass = pass && cornerIsMiss && centreIsHit;

    // ---- 2. scene: floor + plate, light from straight above
    const float identity[12] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0};
    const float floorVertices[12] = {-2, 0, -2, 2, 0, -2, 2, 0, 2, -2, 0, 2};
    const float plateVertices[12] = {-0.5f, 1, -0.5f, 0.5f, 1, -0.5f, 0.5f, 1, 0.5f, -0.5f, 1, 0.5f};
    const int quad[6] = {0, 1, 2, 0, 2, 3};
    if (api.setMesh(1, floorVertices, 4, quad, 6, identity) != 0 || api.setMesh(2, plateVertices, 4, quad, 6, identity) != 0)
    {
        printf("2 SetMesh rejected valid meshes -> FAIL\n");
        return 1;
    }
    const float s = std::sqrt(0.5f);
    const float cameraPosition[3] = {0, 3, -3};
    const float right[3] = {1, 0, 0}, up[3] = {0, s, s}, forward[3] = {0, -s, s};
    const Matrix viewProj = Multiply(Perspective(60.0f, static_cast<float>(width) / static_cast<float>(height), 0.1f, 100.0f),
                                     View(cameraPosition, right, up, forward));
    Matrix inverse = {};
    if (!Invert(viewProj, inverse))
        return 1;
    api.setCamera(cameraPosition, inverse.m);
    api.setLight(0, 1, 0);
    api.setViewParams(0.35f, 60.0f);
    if (!RunFrames(api, renderEvent, 5, 0.0f))
        return 1;
    int meshes = 0, triangles = 0, builds = 0;
    api.getSceneStats(&meshes, &triangles, &builds);
    const float shadowPoint[3] = {0, 0, 0};    // under the plate, not hidden by it from this camera
    const float litPoint[3] = {1.5f, 0, 0};    // beside the plate
    int sx = 0, sy = 0, lx = 0, ly = 0;
    Project(viewProj, shadowPoint, width, height, sx, sy);
    Project(viewProj, litPoint, width, height, lx, ly);
    Pixel shadowed = {}, lit = {};
    const bool read = reader.Read(sx, sy, shadowed) && reader.Read(lx, ly, lit);
    const bool shadowOk = read && lit.Sum() > 60 && shadowed.Sum() * 3 < lit.Sum();
    printf("2 scene: %d meshes, %d triangles | shadow (%d,%d) = (%d,%d,%d), lit (%d,%d) = (%d,%d,%d) | builds %.3f ms, DispatchRays %.3f ms -> %s\n",
           meshes, triangles, sx, sy, shadowed.r, shadowed.g, shadowed.b, lx, ly, lit.r, lit.g, lit.b, api.getBuildMs(), api.getGpuMs(),
           meshes == 2 && shadowOk ? "ok" : "FAIL");
    pass = pass && meshes == 2 && shadowOk;

    // ---- badge: the prism in the middle (opaque, lit), transparent in the corner
    Reader badgeReader;
    badgeReader.device = reader.device;
    badgeReader.context = reader.context;
    auto* badgeSrv = static_cast<ID3D11ShaderResourceView*>(api.getBadgeSrv());
    Pixel badgeCentre = {}, badgeCorner = {};
    const bool badgeRead = badgeSrv && badgeReader.Open(badgeSrv) &&
                           badgeReader.Read(static_cast<int>(badgeReader.desc.Width / 2), static_cast<int>(badgeReader.desc.Height / 2), badgeCentre) &&
                           badgeReader.Read(1, 1, badgeCorner);
    const bool badgeOk = badgeRead && badgeCentre.a == 255 && badgeCentre.Sum() > 120 && badgeCorner.a < 8;
    printf("badge %ux%u: centre (%d,%d,%d,%d) corner alpha %d -> %s\n", badgeReader.desc.Width, badgeReader.desc.Height, badgeCentre.r,
           badgeCentre.g, badgeCentre.b, badgeCentre.a, badgeCorner.a, badgeOk ? "ok" : "FAIL");
    pass = pass && badgeOk;
    // a strip of badge frames over time, and the scene view, as pictures to look at (optional second argument: folder)
    if (badgeRead && argc > 2)
    {
        std::vector<std::vector<unsigned char>> frames;
        for (int i = 0; i < 6; i++)
        {
            if (!RunFrames(api, renderEvent, 1, 0.55f * static_cast<float>(i)))
                return 1;
            frames.emplace_back();
            badgeReader.ReadAll(frames.back());
        }
        std::wstring folder = argv[2];
        SaveStrip((folder + L"\\badge_strip.bmp").c_str(), frames, static_cast<int>(badgeReader.desc.Width), static_cast<int>(badgeReader.desc.Height));
        std::vector<std::vector<unsigned char>> scene(1);
        reader.ReadAll(scene[0]);
        SaveStrip((folder + L"\\scene.bmp").c_str(), scene, width, height);
        printf("pictures written to %ls\n", folder.c_str());
    }

    // ---- 4. milestone 3: the shadow mask from the game's depth, merged into Unity's screen-space shadow mask. Twice: depth
    // rows stored top-down, then bottom-up (the bridge has to notice the second by itself)
    {
        const int dw = 320, dh = 180;
        const Matrix glProj = Perspective(60.0f, static_cast<float>(dw) / static_cast<float>(dh), 0.1f, 100.0f);
        const Matrix view = View(cameraPosition, right, up, forward);
        const Matrix glViewProj = Multiply(glProj, view);
        const Matrix gpuViewProj = Multiply(GpuProjection(glProj), view);
        Matrix invGl = {}, invGpu = {};
        if (!Invert(glViewProj, invGl) || !Invert(gpuViewProj, invGpu))
            return 1;
        UnityRenderingEventAndData eventAndData = api.getRenderEventAndDataFunc();
        const float lightUp[3] = {0, 1, 0};
        api.setShadowParams(0.0015f, 1.0f, 0, 0);
        api.setAOParams(1, 2.0f, 16); // long enough to reach the plate 1 m above the floor
        int frame = 100;
        bool roundsOk = true;
        for (int round = 0; round < 2; round++)
        {
            const bool bottomUp = round == 1;
            api.resetOrientation();
            api.setMesh(1, floorVertices, 4, quad, 6, identity);
            api.setMesh(2, plateVertices, 4, quad, 6, identity);

            // "Unity's" depth copy (RFloat) and screen-space shadow mask (cleared to 1 = lit) for this pass
            std::vector<float> depth = SceneDepth(invGl, gpuViewProj, dw, dh, bottomUp);
            D3D11_TEXTURE2D_DESC depthDesc = {};
            depthDesc.Width = dw;
            depthDesc.Height = dh;
            depthDesc.MipLevels = 1;
            depthDesc.ArraySize = 1;
            // the second round like Unity's RenderTextureFormat.RFloat: R32_TYPELESS (0.3.0 refused that in game)
            depthDesc.Format = bottomUp ? DXGI_FORMAT_R32_TYPELESS : DXGI_FORMAT_R32_FLOAT;
            depthDesc.SampleDesc.Count = 1;
            depthDesc.Usage = D3D11_USAGE_DEFAULT;
            depthDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            D3D11_SUBRESOURCE_DATA depthData = {depth.data(), static_cast<UINT>(dw * sizeof(float)), 0};
            ComPtr<ID3D11Texture2D> depthTexture, maskTexture;
            ComPtr<ID3D11RenderTargetView> maskTarget;
            D3D11_TEXTURE2D_DESC maskDesc = depthDesc;
            maskDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            if (FAILED(reader.device->CreateTexture2D(&depthDesc, &depthData, &depthTexture)) ||
                FAILED(reader.device->CreateTexture2D(&maskDesc, nullptr, &maskTexture)) ||
                FAILED(reader.device->CreateRenderTargetView(maskTexture.Get(), nullptr, &maskTarget)))
                return 1;
            api.setDepthSource(depthTexture.Get(), dw, dh);

            const float white[4] = {1, 1, 1, 1};
            for (int i = 0; i < 6; i++, frame++)
            {
                api.setTime(0.1f * static_cast<float>(frame));
                if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                    return 1;
                eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame))); // after the depth texture
                reader.context->ClearRenderTargetView(maskTarget.Get(), white);
                ID3D11RenderTargetView* targets[] = {maskTarget.Get()};
                reader.context->OMSetRenderTargets(1, targets, nullptr);
                eventAndData(11, reinterpret_cast<void*>(static_cast<intptr_t>(frame))); // in the light's AfterScreenspaceMask
                DrainLog(api);
                if (api.getState() != 1)
                {
                    printf("4 frame %d failed\n", frame);
                    return 1;
                }
            }

            // read the merged mask: under the plate 0, beside it 1, background 1 (rows as stored)
            Reader maskReader;
            maskReader.device = reader.device;
            maskReader.context = reader.context;
            maskReader.output = maskTexture;
            maskReader.output->GetDesc(&maskReader.desc);
            D3D11_TEXTURE2D_DESC stagingDesc = maskReader.desc;
            stagingDesc.Usage = D3D11_USAGE_STAGING;
            stagingDesc.BindFlags = 0;
            stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (FAILED(reader.device->CreateTexture2D(&stagingDesc, nullptr, &maskReader.staging)))
                return 1;
            int shadowX = 0, shadowY = 0, litX = 0, litY = 0;
            Project(glViewProj, shadowPoint, dw, dh, shadowX, shadowY);
            Project(glViewProj, litPoint, dw, dh, litX, litY);
            if (bottomUp)
            {
                shadowY = dh - 1 - shadowY;
                litY = dh - 1 - litY;
            }
            Pixel underPlate = {}, besidePlate = {}, background = {};
            const bool maskRead = maskReader.Read(shadowX, shadowY, underPlate) && maskReader.Read(litX, litY, besidePlate) &&
                                  maskReader.Read(dw / 2, bottomUp ? dh - 2 : 1, background);
            int orientation = -2, composites = 0;
            unsigned agreeTop = 0, agreeBottom = 0, traces = 0, samples = 0;
            api.getShadowStats(&orientation, &agreeTop, &agreeBottom, &composites);
            api.getShadowDebug(&traces, &samples);
            // the depth-health rule the C# side uses: agreements a good share of the samples
            const bool healthy = samples > 0 && agreeTop + agreeBottom >= samples / 4;
            const bool ok = maskRead && underPlate.r < 20 && besidePlate.r > 235 && background.r > 235 && orientation == (bottomUp ? 1 : 0) && healthy;
            printf("4 shadow mask, depth %s rows %s: under the plate %d, beside %d, background %d | detected %s (agree top-down %u, bottom-up %u "
                   "of %u samples, %u traces), %d composites | GPU %.3f ms -> %s\n",
                   bottomUp ? "R32_TYPELESS" : "R32_FLOAT", bottomUp ? "bottom-up" : "top-down", underPlate.r, besidePlate.r, background.r,
                   orientation == 1 ? "bottom-up" : orientation == 0 ? "top-down" : "undecided", agreeTop, agreeBottom, samples, traces, composites,
                   api.getGpuMs(), ok ? "ok" : "FAIL");
            roundsOk = roundsOk && ok;

            // ---- 8. (0.6.0) ray-traced ambient occlusion from the same depth, half its size, rows as the depth's: the
            // floor under the plate is partly enclosed (about a fifth of the cosine-weighted hemisphere sees the plate),
            // the floor beside it open
            {
                int aoWidth = 0, aoHeight = 0, under = -1, beside = -1;
                unsigned aoTraces = 0;
                auto* aoView = static_cast<ID3D11ShaderResourceView*>(api.getAOView(&aoWidth, &aoHeight, &aoTraces));
                const bool aoOk = aoView && aoWidth == (dw + 1) / 2 && aoHeight == (dh + 1) / 2 && aoTraces > 0 &&
                                  ReadR8(reader.device.Get(), reader.context.Get(), aoView, shadowX / 2, shadowY / 2, under) &&
                                  ReadR8(reader.device.Get(), reader.context.Get(), aoView, litX / 2, litY / 2, beside) && under < 235 && beside > 240; // beside: 1.5 m from the plate, a few rays still reach it (245-246 by frame)
                printf("8 ambient occlusion %dx%d (%u traces): under the plate %d, beside %d -> %s\n", aoWidth, aoHeight, aoTraces, under, beside,
                       aoOk ? "ok" : "FAIL");
                roundsOk = roundsOk && aoOk;
            }

            // ---- 9. (0.6.1) the plate as room geometry: it no longer casts the key light's shadow, it still occludes
            if (!bottomUp)
            {
                const bool kindSet = api.setMeshKind(2, 1) == 0;
                for (int i = 0; i < 6; i++, frame++)
                {
                    if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                        return 1;
                    eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    reader.context->ClearRenderTargetView(maskTarget.Get(), white);
                    ID3D11RenderTargetView* targets[] = {maskTarget.Get()};
                    reader.context->OMSetRenderTargets(1, targets, nullptr);
                    eventAndData(11, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    DrainLog(api);
                }
                Pixel roomUnder = {};
                int aoWidth = 0, aoHeight = 0, aoUnder = -1;
                unsigned aoTraces = 0;
                auto* aoView = static_cast<ID3D11ShaderResourceView*>(api.getAOView(&aoWidth, &aoHeight, &aoTraces));
                const bool roomOk = kindSet && maskReader.Read(shadowX, shadowY, roomUnder) && roomUnder.r > 235 && aoView &&
                                    ReadR8(reader.device.Get(), reader.context.Get(), aoView, shadowX / 2, shadowY / 2, aoUnder) && aoUnder < 235;
                printf("9 plate as room geometry: shadow mask under it %d (lit), occlusion under it %d -> %s\n", roomUnder.r, aoUnder,
                       roomOk ? "ok" : "FAIL");
                roundsOk = roundsOk && roomOk;
                api.setMeshKind(2, 0);
            }

            // ---- 10. (0.6.3) a room mesh Unity keeps only on the GPU: the plate as Unity's own D3D11 buffers (20-byte vertices,
            // the position after 8 bytes of something else, 16-bit indices), read back by the bridge; the floor marked as room.
            // The plate then occludes (AO) without shadowing the key light, and the room composite darkens the image under it.
            if (!bottomUp)
            {
                float vertexData[20] = {};
                for (int v = 0; v < 4; v++)
                {
                    vertexData[v * 5 + 0] = 7.0f; // not the position
                    vertexData[v * 5 + 1] = -7.0f;
                    for (int c = 0; c < 3; c++)
                        vertexData[v * 5 + 2 + c] = plateVertices[v * 3 + c];
                }
                const uint16_t indexData[6] = {0, 1, 2, 0, 2, 3};
                D3D11_BUFFER_DESC vbDesc = {};
                vbDesc.ByteWidth = sizeof(vertexData);
                vbDesc.Usage = D3D11_USAGE_DEFAULT;
                vbDesc.BindFlags = D3D11_BIND_VERTEX_BUFFER;
                D3D11_BUFFER_DESC ibDesc = vbDesc;
                ibDesc.ByteWidth = sizeof(indexData);
                ibDesc.BindFlags = D3D11_BIND_INDEX_BUFFER;
                D3D11_SUBRESOURCE_DATA vbData = {vertexData, 0, 0}, ibData = {indexData, 0, 0};
                ComPtr<ID3D11Buffer> vb, ib;
                if (FAILED(reader.device->CreateBuffer(&vbDesc, &vbData, &vb)) || FAILED(reader.device->CreateBuffer(&ibDesc, &ibData, &ib)))
                    return 1;
                const int starts[1] = {0}, counts[1] = {6}, bases[1] = {0};
                api.removeMesh(2);
                api.setMeshKind(1, 1);
                const bool accepted = api.setMeshFromGpu(3, vb.Get(), ib.Get(), 20, 8, 0, 4, 0, starts, counts, bases, 1, identity) == 0;
                // "the camera's image" at BeforeForwardAlpha, white
                D3D11_TEXTURE2D_DESC imageDesc = maskDesc;
                ComPtr<ID3D11Texture2D> image;
                ComPtr<ID3D11RenderTargetView> imageTarget;
                if (FAILED(reader.device->CreateTexture2D(&imageDesc, nullptr, &image)) ||
                    FAILED(reader.device->CreateRenderTargetView(image.Get(), nullptr, &imageTarget)))
                    return 1;
                for (int i = 0; i < 8; i++, frame++)
                {
                    if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                        return 1;
                    eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    reader.context->ClearRenderTargetView(maskTarget.Get(), white);
                    ID3D11RenderTargetView* maskTargets[] = {maskTarget.Get()};
                    reader.context->OMSetRenderTargets(1, maskTargets, nullptr);
                    eventAndData(11, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    reader.context->ClearRenderTargetView(imageTarget.Get(), white);
                    ID3D11RenderTargetView* imageTargets[] = {imageTarget.Get()};
                    reader.context->OMSetRenderTargets(1, imageTargets, nullptr);
                    eventAndData(12, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    DrainLog(api);
                }
                unsigned readsDone = 0, readsFailed = 0, roomComposites = 0;
                api.getRoomStats(&readsDone, &readsFailed, &roomComposites);
                Pixel maskUnder = {};
                int aoWidth = 0, aoHeight = 0, aoUnder = -1;
                unsigned aoTraces = 0;
                auto* aoView = static_cast<ID3D11ShaderResourceView*>(api.getAOView(&aoWidth, &aoHeight, &aoTraces));
                Reader imageReader;
                imageReader.device = reader.device;
                imageReader.context = reader.context;
                imageReader.output = image;
                imageReader.output->GetDesc(&imageReader.desc);
                D3D11_TEXTURE2D_DESC imageStaging = imageReader.desc;
                imageStaging.Usage = D3D11_USAGE_STAGING;
                imageStaging.BindFlags = 0;
                imageStaging.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                if (FAILED(reader.device->CreateTexture2D(&imageStaging, nullptr, &imageReader.staging)))
                    return 1;
                Pixel imageUnder = {}, imageBeside = {};
                const bool gpuOk = accepted && readsDone >= 1 && readsFailed == 0 && roomComposites > 0 && maskReader.Read(shadowX, shadowY, maskUnder) &&
                                   maskUnder.r > 235 && aoView && ReadR8(reader.device.Get(), reader.context.Get(), aoView, shadowX / 2, shadowY / 2, aoUnder) &&
                                   aoUnder < 235 && imageReader.Read(shadowX, shadowY, imageUnder) && imageReader.Read(litX, litY, imageBeside) &&
                                   imageUnder.r < 232 && imageBeside.r > 245;
                printf("10 room mesh read from the GPU (%u read, %u failed): shadow mask under it %d, occlusion %d | room composite (%u): image under "
                       "it %d, beside %d -> %s\n",
                       readsDone, readsFailed, maskUnder.r, aoUnder, roomComposites, imageUnder.r, imageBeside.r, gpuOk ? "ok" : "FAIL");
                roundsOk = roundsOk && gpuOk;
                api.removeMesh(3);
                api.setMeshKind(1, 0);
                api.setMesh(2, plateVertices, 4, quad, 6, identity);

                // ---- 11. (0.6.4) the floor as room, the plate a character's: the plate's ray-traced shadow from the key light
                // darkens the floor in the image (occlusion off here, shadow strength 0.5); beside it nothing changes
                api.setMeshKind(1, 1);
                api.setRoomAO(0.0f);
                api.setRoomShadow(0.5f);
                for (int i = 0; i < 6; i++, frame++)
                {
                    if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                        return 1;
                    eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    reader.context->ClearRenderTargetView(imageTarget.Get(), white);
                    ID3D11RenderTargetView* imageTargets[] = {imageTarget.Get()};
                    reader.context->OMSetRenderTargets(1, imageTargets, nullptr);
                    eventAndData(12, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    DrainLog(api);
                }
                Pixel shadowUnder = {}, shadowBeside = {};
                const bool roomShadowOk = imageReader.Read(shadowX, shadowY, shadowUnder) && imageReader.Read(litX, litY, shadowBeside) &&
                                          shadowUnder.r > 100 && shadowUnder.r < 150 && shadowBeside.r > 245;
                printf("11 the plate's shadow on the floor as room (strength 0.5): image under it %d, beside %d -> %s\n", shadowUnder.r,
                       shadowBeside.r, roomShadowOk ? "ok" : "FAIL");
                roundsOk = roundsOk && roomShadowOk;
                api.setMeshKind(1, 0);
                api.setRoomAO(0.6f);

                // ---- 12. (0.6.6) indirect light: the plate as room with a red texture (no lightmap: its light is in its texture).
                // The floor under it gets red light from above (about a fifth of the hemisphere), beside it nearly only the
                // environment (grey). Then a lightmap of 0.5 on the plate: the red under it drops.
                D3D11_TEXTURE2D_DESC redDesc = {};
                redDesc.Width = redDesc.Height = 4;
                redDesc.MipLevels = redDesc.ArraySize = 1;
                redDesc.Format = DXGI_FORMAT_R8G8B8A8_TYPELESS;
                redDesc.SampleDesc.Count = 1;
                redDesc.Usage = D3D11_USAGE_DEFAULT;
                redDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                uint32_t redPixels[16];
                for (uint32_t& px : redPixels)
                    px = 0xFF0000FFu; // R 255, G 0, B 0, A 255
                D3D11_SUBRESOURCE_DATA redData = {redPixels, 16, 0};
                D3D11_TEXTURE2D_DESC lightDesc = redDesc;
                lightDesc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
                uint16_t lightPixels[64];
                for (int t = 0; t < 16; t++)
                {
                    lightPixels[t * 4 + 0] = lightPixels[t * 4 + 1] = lightPixels[t * 4 + 2] = 0x3800; // 0.5
                    lightPixels[t * 4 + 3] = 0x3C00;                                                   // 1
                }
                D3D11_SUBRESOURCE_DATA lightData = {lightPixels, 32, 0};
                ComPtr<ID3D11Texture2D> red, lightmap;
                if (FAILED(reader.device->CreateTexture2D(&redDesc, &redData, &red)) || FAILED(reader.device->CreateTexture2D(&lightDesc, &lightData, &lightmap)))
                    return 1;
                const float unitST[4] = {1, 1, 0, 0}, white4[4] = {1, 1, 1, 1};
                const float plateUv[8] = {0, 0, 1, 0, 1, 1, 0, 1};
                const int plateRange[2] = {0, 6}, plateMaterial[1] = {20};
                const bool giSetup = api.setRoomMaterial(20, red.Get(), 777, unitST, white4) == 0 && api.setMeshKind(2, 1) == 0 &&
                                     api.setMeshSurfaces(2, plateUv, 4, plateRange, plateMaterial, 1) == 0;
                api.setGIParams(1, 16, 5.0f, 0.25f, 0.3f, 0.3f, 0.3f);
                auto runGI = [&](int frames) {
                    for (int i = 0; i < frames; i++, frame++)
                    {
                        if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                            return false;
                        eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                        DrainLog(api);
                    }
                    return true;
                };
                if (!runGI(10))
                    return 1;
                int giWidth = 0, giHeight = 0;
                unsigned giTraces = 0, colorCopies = 0, lightmapCopies = 0, copyFailures = 0;
                auto* giView = static_cast<ID3D11ShaderResourceView*>(api.getGIView(&giWidth, &giHeight, &giTraces));
                float under[4] = {}, beside[4] = {}, under2[4] = {};
                const bool read1 = giView && ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, under) &&
                                   ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, litX / 2, litY / 2, beside);
                // the lightmap (0.5) on the plate
                const bool lightSet = api.setLightmap(0, lightmap.Get(), 888, 0, 1.0f, 1.0f) == 0 && api.setMeshLightmap(2, 0, unitST) == 0;
                if (!runGI(24))
                    return 1;
                const bool read2 = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, under2);
                api.getCopyStats(&colorCopies, &lightmapCopies, &copyFailures);
                const bool giOk = giSetup && lightSet && read1 && read2 && giTraces > 0 && colorCopies >= 1 && lightmapCopies >= 1 && copyFailures == 0 &&
                                  under[0] - under[1] > 0.10f && beside[0] - beside[1] < 0.08f && beside[1] > 0.2f && under2[0] < under[0] - 0.04f;
                printf("12 indirect light %dx%d (%u traces, %u colour / %u lightmap copies, %u failed): under the red plate (%.2f, %.2f, %.2f), "
                       "beside (%.2f, %.2f, %.2f), with a 0.5 lightmap under it (%.2f, %.2f, %.2f) -> %s\n",
                       giWidth, giHeight, giTraces, colorCopies, lightmapCopies, copyFailures, under[0], under[1], under[2], beside[0], beside[1],
                       beside[2], under2[0], under2[1], under2[2], giOk ? "ok" : "FAIL");
                roundsOk = roundsOk && giOk;

                // ---- 13. (0.7.1) the room lit by its own lights: no ambient, one point light. Below the red plate (between it and
                // the floor) it lights the plate's underside, which the floor under it sees: red there. Above the plate it lights
                // only the top, which the floor does not see: no red under it.
                api.setMeshLightmap(2, -1, unitST);
                const float black[3] = {0, 0, 0};
                api.setRoomAmbient(black, black, black, 0);
                float pointLight[16] = {0, 0.5f, 0, 2, 2, 2, 2, 3, 0, -1, 0, 0, 0, 1, 0, 0};
                const uint32_t allLayers = 0xFFFFFFFFu;
                memcpy(&pointLight[12], &allLayers, 4);
                api.setRoomLights(1, pointLight);
                float litBelow[4] = {}, litAbove[4] = {};
                if (!runGI(24))
                    return 1;
                const bool read3 = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, litBelow);
                float average[3] = {};
                const bool averaged = api.getBounceAverage(average) == 1 && average[0] + average[1] + average[2] > 0.0f;
                pointLight[1] = 1.5f;
                api.setRoomLights(1, pointLight);
                if (!runGI(24))
                    return 1;
                const bool read4 = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, litAbove);
                api.setRoomLights(0, nullptr);
                const bool lightsOk = read3 && read4 && averaged && litBelow[0] - litBelow[1] > 0.10f && litAbove[0] - litAbove[1] < 0.05f;
                printf("13 room lit by a point light: under the plate with the light below it (%.2f, %.2f, %.2f), above it (%.2f, %.2f, %.2f) | "
                       "room average (%.2f, %.2f, %.2f) -> %s\n",
                       litBelow[0], litBelow[1], litBelow[2], litAbove[0], litAbove[1], litAbove[2], average[0], average[1], average[2],
                       lightsOk ? "ok" : "FAIL");
                roundsOk = roundsOk && lightsOk;

                // ---- 14. (0.8.0) unified lighting, the lights' visibility: light 0 a point light above the plate (the room's:
                // blocked by everything), light 1 a key light straight down (blocked by characters only). The plate is the
                // room's here: under it light 0 is shadowed, light 1 lit; beside it both lit.
                float twoLights[32] = {0, 3, 0, 2, 2, 2, 2, 10, 0, -1, 0, 0, 0, 1, 5, 0,
                                       0, 1, 0, 1, 1, 1, 1, 10, 0, -1, 0, 0, 0, 1, 1, 0};
                memcpy(&twoLights[12], &allLayers, 4);
                memcpy(&twoLights[28], &allLayers, 4);
                api.setRoomLights(2, twoLights);
                api.setUnified(1, 0.6f, 1.0f, 0.0f);
                api.setBounceFeedback(1.0f); // the second bounce: from the plate's underside down to the lit floor
                if (!runGI(3))
                    return 1;
                int maskWidth = 0, maskHeight = 0;
                auto* lightMask = static_cast<ID3D11ShaderResourceView*>(api.getLightMaskView(&maskWidth, &maskHeight));
                unsigned char visUnder[4] = {}, visBeside[4] = {};
                const bool visRead = lightMask && ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, visUnder) &&
                                     ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, litX, litY, visBeside);
                float unifiedUnder[4] = {};
                if (!runGI(24))
                    return 1;
                const bool unifiedRead = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, unifiedUnder);
                // ---- 15. (0.8.1) a lamp inside its shade: a point light 5 cm above the plate (the room's). With Unity's shadow
                // near plane (0.2 m) the plate is too close to it to shadow the floor under it; with 2 cm it does.
                float lamp[16] = {0, 1.05f, 0, 2, 2, 2, 2, 10, 0, -1, 0, 0, 0, 1, 5, 0.2f};
                memcpy(&lamp[12], &allLayers, 4);
                api.setRoomLights(1, lamp);
                if (!runGI(2))
                    return 1;
                unsigned char nearUnder[4] = {}, tightUnder[4] = {};
                const bool nearRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, nearUnder);
                lamp[15] = 0.02f;
                api.setRoomLights(1, lamp);
                if (!runGI(2))
                    return 1;
                const bool tightRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, tightUnder);
                const bool nearOk = nearRead && tightRead && nearUnder[0] > 235 && tightUnder[0] < 20;
                printf("15 lamp in its shade: floor under the plate, near plane 0.2 m %d (lit), 2 cm %d (shadowed) -> %s\n", nearUnder[0], tightUnder[0],
                       nearOk ? "ok" : "FAIL");
                roundsOk = roundsOk && nearOk;

                // ---- 17. (0.8.6) the room's shell: the plate as the shell (kind 4), a light 2 m above it. Casting no shadow in
                // Unity (37: characters and what stands in the room) it passes the shell: the floor under the plate lit; a lamp
                // inside the room (229) is blocked by it; with the plate standing in the room (kind 1) the first is blocked too.
                float sun[16] = {0, 3, 0, 2, 2, 2, 2, 10, 0, -1, 0, 0, 0, 1, 37, 0};
                memcpy(&sun[12], &allLayers, 4);
                api.setMeshKind(2, 4);
                api.setRoomLights(1, sun);
                if (!runGI(2))
                    return 1;
                unsigned char shellSun[4] = {}, shellLamp[4] = {}, tableSun[4] = {};
                const bool sunRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, shellSun);
                sun[14] = 229;
                api.setRoomLights(1, sun);
                if (!runGI(2))
                    return 1;
                const bool lampRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, shellLamp);
                sun[14] = 37;
                api.setRoomLights(1, sun);
                api.setMeshKind(2, 1);
                if (!runGI(2))
                    return 1;
                const bool tableRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, tableSun);
                const bool shellOk = sunRead && lampRead && tableRead && shellSun[0] > 235 && shellLamp[0] < 20 && tableSun[0] < 20;
                printf("17 room shell: floor under the plate as shell, light casting no shadow %d (passes), lamp in the room %d (blocked); "
                       "plate in the room, light casting no shadow %d (blocked) -> %s\n",
                       shellSun[0], shellLamp[0], tableSun[0], shellOk ? "ok" : "FAIL");
                roundsOk = roundsOk && shellOk;

                // ---- 18. (0.8.6) a character's colour for the bounces: the plate as a character's mesh, a white main texture
                // and a colour mask all red (r = 1), _Color green. A point light below it lights its underside, which the floor
                // under it sees: green there with the real colours on, grey with them off.
                D3D11_TEXTURE2D_DESC whiteDesc = redDesc;
                uint32_t whitePixels[16];
                for (uint32_t& px : whitePixels)
                    px = 0xFFFFFFFFu;
                D3D11_SUBRESOURCE_DATA whiteData = {whitePixels, 16, 0};
                ComPtr<ID3D11Texture2D> whiteTexture;
                if (FAILED(reader.device->CreateTexture2D(&whiteDesc, &whiteData, &whiteTexture)))
                    return 1;
                const float colourParams[20] = {0, 1, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0};
                const int characterMaterial[1] = {21};
                unsigned colorsBefore = 0, colorsAfter = 0, lightmapsNow = 0, failuresBefore = 0, failuresAfter = 0;
                api.getCopyStats(&colorsBefore, &lightmapsNow, &failuresBefore);
                api.setMeshKind(2, 0);
                const bool colourSet = api.setMaterialColor(21, whiteTexture.Get(), red.Get(), 4242, colourParams) == 0 &&
                                       api.setMeshSurfaces(2, plateUv, 4, plateRange, characterMaterial, 1) == 0;
                float below[16] = {0, 0.5f, 0, 2, 2, 2, 2, 3, 0, -1, 0, 0, 0, 1, 5, 0};
                memcpy(&below[12], &allLayers, 4);
                api.setRoomLights(1, below);
                api.setBounceMaterial(1, 1.0f);
                float greenUnder[4] = {}, greyUnder[4] = {};
                if (!runGI(24))
                    return 1;
                const bool greenRead = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, greenUnder);
                api.getCopyStats(&colorsAfter, &lightmapsNow, &failuresAfter);
                api.setBounceMaterial(0, 1.0f);
                if (!runGI(24))
                    return 1;
                const bool greyRead = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, greyUnder);
                const bool colourOk = colourSet && greenRead && greyRead && colorsAfter > colorsBefore && failuresAfter == failuresBefore &&
                                      greenUnder[1] - greenUnder[0] > 0.05f && greenUnder[1] - greenUnder[2] > 0.05f &&
                                      std::fabs(greyUnder[0] - greyUnder[1]) < 0.05f;
                printf("18 character colour (white texture, mask red, _Color green; %u new colour copies): indirect under the plate "
                       "(%.2f, %.2f, %.2f), real colours off (%.2f, %.2f, %.2f) -> %s\n",
                       colorsAfter - colorsBefore, greenUnder[0], greenUnder[1], greenUnder[2], greyUnder[0], greyUnder[1], greyUnder[2],
                       colourOk ? "ok" : "FAIL");
                roundsOk = roundsOk && colourOk;
                api.setMaterialColor(21, nullptr, nullptr, 0, nullptr);

                // ---- 19. (0.8.7) a light's reach at the characters: a probe 30 cm above the floor under the plate does not see
                // a lamp above the plate (everything blocks it), one beside the plate does
                api.setMeshKind(2, 1);
                api.setMeshSurfaces(2, nullptr, 0, nullptr, nullptr, 0);
                float lampAbove[16] = {0, 3, 0, 2, 2, 2, 2, 10, 0, -1, 0, 0, 0, 1, 229, 0};
                memcpy(&lampAbove[12], &allLayers, 4);
                api.setRoomLights(1, lampAbove);
                const float probeUnder[3] = {shadowPoint[0], 0.3f, shadowPoint[2]}, probeBeside[3] = {litPoint[0], 0.3f, litPoint[2]};
                float reachUnder[8] = {}, reachBeside[8] = {};
                api.setLightProbes(1, probeUnder);
                if (!runGI(4))
                    return 1;
                api.getLightReach(reachUnder);
                api.setLightProbes(1, probeBeside);
                if (!runGI(4))
                    return 1;
                api.getLightReach(reachBeside);
                api.setLightProbes(0, nullptr);
                const bool reachOk = reachUnder[0] == 0.0f && reachBeside[0] == 1.0f;
                printf("19 light reach at a probe: under the plate %.2f (blocked), beside it %.2f (lit) -> %s\n", reachUnder[0], reachBeside[0],
                       reachOk ? "ok" : "FAIL");
                roundsOk = roundsOk && reachOk;

                // ---- 20. (0.8.8) a glowing surface lights its surroundings: the plate as the room's with a green glow (no
                // map), no lights at all: the floor under it gets green light from it; without the glow nothing
                api.setRoomLights(0, nullptr);
                api.setMeshSurfaces(2, plateUv, 4, plateRange, plateMaterial, 1);
                const float green3[3] = {0.0f, 1.5f, 0.0f}, none3[3] = {0.0f, 0.0f, 0.0f};
                api.setEmissionStrength(1.0f);
                const bool glowSet = api.setMaterialEmission(20, nullptr, 0, green3) == 0;
                float glowUnder[4] = {}, darkUnder[4] = {};
                if (!runGI(24))
                    return 1;
                const bool glowRead = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, glowUnder);
                api.setMaterialEmission(20, nullptr, 0, none3);
                if (!runGI(24))
                    return 1;
                const bool darkRead = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, darkUnder);
                const bool glowOk = glowSet && glowRead && darkRead && glowUnder[1] > 0.05f && glowUnder[1] > glowUnder[0] + 0.03f && darkUnder[1] < 0.02f;
                printf("20 glow lights the room: under a green-glowing plate, no lights (%.2f, %.2f, %.2f), glow off (%.2f, %.2f, %.2f) -> %s\n",
                       glowUnder[0], glowUnder[1], glowUnder[2], darkUnder[0], darkUnder[1], darkUnder[2], glowOk ? "ok" : "FAIL");
                roundsOk = roundsOk && glowOk;

                // ---- 21. (0.9.0) GPU skinning: the plate (a character's mesh) skinned to bone 1 of a two-bone palette, a lamp 2 m
                // above it. Bone 1 where the plate is: it shadows the floor under it; bone 1 moved 3 m along x: the floor there is
                // lit. The plate is posed on the GPU each time and its bottom level refitted after the first build.
                api.setMeshSurfaces(2, nullptr, 0, nullptr, nullptr, 0);
                api.setMeshKind(2, 0);
                float lampHigh[16] = {0, 3, 0, 2, 2, 2, 2, 10, 0, -1, 0, 0, 0, 1, 229, 0};
                memcpy(&lampHigh[12], &allLayers, 4);
                api.setRoomLights(1, lampHigh);
                const int skinSlots[16] = {1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0};
                const float skinWeights[16] = {1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0};
                const float bindposes[24] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0};
                const int boneOf[2] = {0, 1};
                const float poseHere[24] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0};
                const float poseMoved[24] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 3, 0, 1, 0, 0, 0, 0, 1, 0};
                const bool skinSet = api.setSkin(2, 77, skinSlots, skinWeights, 4, bindposes, boneOf, 2) == 0 && api.setPalette(77, poseHere, 2) == 0;
                // 0.10.71 made a skinned mesh's normals on worker threads, the mesh left out until they are back: 3 frames were
                // no longer enough (failing since, 2026-11-04). Frames until the plate shadows the floor, at most 120
                unsigned char skinHere[4] = {}, skinMoved[4] = {};
                bool hereRead = false;
                int framesToPose = 0;
                for (; framesToPose < 120; framesToPose++)
                {
                    if (!runGI(1))
                        return 1;
                    hereRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, skinHere);
                    if (hereRead && skinHere[0] < 20)
                        break;
                    Sleep(5);
                }
                if (!runGI(2)) // a settled frame or two (the shadow's history)
                    return 1;
                hereRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, skinHere);
                int skinnedNow = 0, refitsNow = 0;
                api.setPalette(77, poseMoved, 2);
                if (!runGI(1))
                    return 1;
                api.getSkinStats(&skinnedNow, &refitsNow);
                if (!runGI(2))
                    return 1;
                const bool movedRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, skinMoved);
                api.setSkin(2, 0, nullptr, nullptr, 0, nullptr, nullptr, 0);
                const bool skinOk = skinSet && hereRead && movedRead && skinHere[0] < 20 && skinMoved[0] > 235 && skinnedNow >= 1 && refitsNow >= 1;
                printf("21 GPU skinning: floor under the plate, bone where it is %d (shadowed, after %d frames), moved 3 m %d (lit) | posed %d, refitted %d -> %s\n",
                       skinHere[0], framesToPose + 1, skinMoved[0], skinnedNow, refitsNow, skinOk ? "ok" : "FAIL");
                roundsOk = roundsOk && skinOk;

                // ---- 22. (0.9.1) light through a surface: the plate as the room's, its material letting half the light through:
                // the floor under it gets about half of the lamp above
                api.setMeshKind(2, 1);
                api.setMeshSurfaces(2, plateUv, 4, plateRange, plateMaterial, 1);
                const bool halfSet = api.setMaterialSurface(20, 0.0f, 0.0f, 0.5f) == 0;
                if (!runGI(3))
                    return 1;
                unsigned char halfUnder[4] = {};
                const bool halfRead = ReadRGBA8(reader.device.Get(), reader.context.Get(), lightMask, shadowX, shadowY, halfUnder);
                api.setMaterialSurface(20, 0.0f, 0.0f, 0.0f);
                const bool halfOk = halfSet && halfRead && halfUnder[0] > 100 && halfUnder[0] < 156;
                printf("22 light through a surface letting half through: floor under the plate %d (about 128) -> %s\n", halfUnder[0], halfOk ? "ok" : "FAIL");
                roundsOk = roundsOk && halfOk;

                // ---- 23. (0.9.1) reflections: the floor as the room's with a smooth material (0.95), the plate above it glowing
                // green: the floor under the plate mirrors the glow; a matte floor (0.1, below the least smoothness) mirrors nothing
                const int floorMaterial[1] = {30};
                const bool mirrorSet = api.setRoomMaterial(30, nullptr, 0, unitST, white4) == 0 && api.setMaterialSurface(30, 0.95f, 0.0f, 0.0f) == 0 &&
                                       api.setMeshKind(1, 1) == 0 && api.setMeshSurfaces(1, plateUv, 4, plateRange, floorMaterial, 1) == 0 &&
                                       api.setMaterialEmission(20, nullptr, 0, green3) == 0;
                const float skyGreen[3] = {0.0f, 0.6f, 0.0f};
                api.setRoomAmbient(skyGreen, skyGreen, skyGreen, 0); // what a reflection ray that misses the plate sees
                if (!runGI(6))
                    return 1;
                int reflWidth = 0, reflHeight = 0;
                auto* reflView = static_cast<ID3D11ShaderResourceView*>(api.getReflectionView(&reflWidth, &reflHeight));
                float mirrored[4] = {}, matte[4] = {};
                const bool mirrorRead = reflView && ReadRGBA16F(reader.device.Get(), reader.context.Get(), reflView, shadowX / 2, shadowY / 2, mirrored);
                api.setMaterialSurface(30, 0.1f, 0.0f, 0.0f);
                if (!runGI(3))
                    return 1;
                const bool matteRead = reflView && ReadRGBA16F(reader.device.Get(), reader.context.Get(), reflView, shadowX / 2, shadowY / 2, matte);
                api.setMaterialEmission(20, nullptr, 0, none3);
                api.setRoomAmbient(black, black, black, 0);
                api.setMeshSurfaces(1, nullptr, 0, nullptr, nullptr, 0);
                api.setMeshKind(1, 0);
                api.setMeshSurfaces(2, nullptr, 0, nullptr, nullptr, 0);
                api.setMeshKind(2, 0);
                const bool mirrorOk = mirrorSet && mirrorRead && matteRead && mirrored[3] > 0.5f && mirrored[1] > 0.1f && mirrored[1] > mirrored[0] &&
                                      matte[3] < 0.5f;
                printf("23 reflections %dx%d: smooth floor under the glowing plate (%.2f, %.2f, %.2f, valid %.0f), matte floor valid %.0f -> %s\n",
                       reflWidth, reflHeight, mirrored[0], mirrored[1], mirrored[2], mirrored[3], matte[3], mirrorOk ? "ok" : "FAIL");
                roundsOk = roundsOk && mirrorOk;

                // ---- 24. (0.9.2) the probe volume: floor and red plate as the room's, a lamp between them. The floor under the
                // plate sees the plate's lit underside; with the probes that underside is also lit by the light the floor sends
                // back up (and so on): more light under the plate than with one bounce. The quads wound with their tops as
                // front faces (the test's quad faces down): a probe seeing mostly back faces is inside geometry, left out
                const int quadUp[6] = {0, 2, 1, 0, 3, 2};
                api.setMesh(1, floorVertices, 4, quadUp, 6, identity);
                api.setMesh(2, plateVertices, 4, quadUp, 6, identity);
                api.setMeshKind(1, 1);
                api.setMeshKind(2, 1);
                api.setMeshSurfaces(1, plateUv, 4, plateRange, floorMaterial, 1);
                api.setMeshSurfaces(2, plateUv, 4, plateRange, plateMaterial, 1);
                api.setMaterialSurface(30, 0.0f, 0.0f, 0.0f);
                float between[16] = {0, 0.5f, 0, 2, 2, 2, 2, 4, 0, -1, 0, 0, 0, 1, 229, 0};
                memcpy(&between[12], &allLayers, 4);
                api.setRoomLights(1, between);
                api.setBounceFeedback(0.0f); // one bounce only, without the probes
                api.setProbeVolume(0, 0.5f, -8, -2, -8, 0.9f);
                if (!runGI(30))
                    return 1;
                float oneBounce[4] = {}, everyBounce[4] = {};
                const bool oneRead = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, oneBounce);
                api.setBounceFeedback(1.0f);
                api.setProbeVolume(1, 0.5f, -8, -2, -8, 0.9f);
                if (!runGI(40))
                    return 1;
                const bool everyRead = ReadRGBA16F(reader.device.Get(), reader.context.Get(), giView, shadowX / 2, shadowY / 2, everyBounce);
                api.setProbeVolume(0, 0.5f, -8, -2, -8, 0.9f);
                api.setMeshSurfaces(1, nullptr, 0, nullptr, nullptr, 0);
                api.setMeshKind(1, 0);
                api.setMeshSurfaces(2, nullptr, 0, nullptr, nullptr, 0);
                api.setMeshKind(2, 0);
                api.setMesh(1, floorVertices, 4, quad, 6, identity);
                api.setMesh(2, plateVertices, 4, quad, 6, identity);
                const bool probesOk = oneRead && everyRead && everyBounce[0] > oneBounce[0] + 0.01f && everyBounce[0] < oneBounce[0] * 3.0f + 0.5f;
                printf("24 probe volume: under the plate, one bounce (%.2f, %.2f, %.2f), every bounce through the probes (%.2f, %.2f, %.2f) -> %s\n",
                       oneBounce[0], oneBounce[1], oneBounce[2], everyBounce[0], everyBounce[1], everyBounce[2], probesOk ? "ok" : "FAIL");
                roundsOk = roundsOk && probesOk;
                api.setRoomLights(0, nullptr);
                api.setUnified(0, 0.6f, 1.0f, 0.0f);
                api.setBounceFeedback(0.0f);
                api.setRoomLights(0, nullptr);
                const bool unifiedOk = visRead && unifiedRead && visUnder[0] < 20 && visUnder[1] > 235 && visBeside[0] > 235 && visBeside[1] > 235 &&
                                       unifiedUnder[0] > 0.0f && std::fabs(unifiedUnder[0] - unifiedUnder[1]) < 0.05f;
                printf("14 unified lighting %dx%d: under the plate light 0 %d (room's, blocked) light 1 %d (key, characters only), beside %d / %d | "
                       "indirect under it (%.2f, %.2f, %.2f), grey (one reflectance) -> %s\n",
                       maskWidth, maskHeight, visUnder[0], visUnder[1], visBeside[0], visBeside[1], unifiedUnder[0], unifiedUnder[1], unifiedUnder[2],
                       unifiedOk ? "ok" : "FAIL");
                roundsOk = roundsOk && unifiedOk;
                api.setMeshSurfaces(2, nullptr, 0, nullptr, nullptr, 0);
                api.setMeshLightmap(2, -1, unitST);
                api.setMeshKind(2, 0);
                api.setLightmap(0, nullptr, 0, 0, 1.0f, 1.0f);
            }

            // the preview's shadow-mask view: this frame's mask, dark under the plate, white beside it
            if (!bottomUp)
            {
                api.setShadowParams(0.0015f, 1.0f, 0, 2);
                if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                    return 1;
                eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                frame++;
                DrainLog(api);
                int px = 0, py = 0, qx = 0, qy = 0;
                Project(glViewProj, shadowPoint, width, height, px, py);
                Project(glViewProj, litPoint, width, height, qx, qy);
                Pixel viewUnder = {}, viewBeside = {};
                const bool viewOk = reader.Read(px, py, viewUnder) && reader.Read(qx, qy, viewBeside) && viewUnder.r < 60 && viewBeside.r > 200;
                printf("4 preview mask view: under the plate %d, beside %d -> %s\n", viewUnder.r, viewBeside.r, viewOk ? "ok" : "FAIL");
                roundsOk = roundsOk && viewOk;
                api.setShadowParams(0.0015f, 1.0f, 0, 0);
            }
            api.setDepthSource(nullptr, 0, 0);
            eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame))); // lets the bridge drop the depth resources
            DrainLog(api);
        }

        // "no shadows" mode: the composite clears Unity's mask to lit without any trace
        {
            D3D11_TEXTURE2D_DESC maskDesc = {};
            maskDesc.Width = dw;
            maskDesc.Height = dh;
            maskDesc.MipLevels = 1;
            maskDesc.ArraySize = 1;
            maskDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            maskDesc.SampleDesc.Count = 1;
            maskDesc.Usage = D3D11_USAGE_DEFAULT;
            maskDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            Reader maskReader;
            maskReader.device = reader.device;
            maskReader.context = reader.context;
            ComPtr<ID3D11RenderTargetView> maskTarget;
            D3D11_TEXTURE2D_DESC stagingDesc = maskDesc;
            stagingDesc.Usage = D3D11_USAGE_STAGING;
            stagingDesc.BindFlags = 0;
            stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (FAILED(reader.device->CreateTexture2D(&maskDesc, nullptr, &maskReader.output)) ||
                FAILED(reader.device->CreateRenderTargetView(maskReader.output.Get(), nullptr, &maskTarget)) ||
                FAILED(reader.device->CreateTexture2D(&stagingDesc, nullptr, &maskReader.staging)))
                return 1;
            maskReader.desc = maskDesc;
            api.setShadowParams(0.0015f, 1.0f, 2, 0);
            const float black[4] = {0, 0, 0, 0};
            reader.context->ClearRenderTargetView(maskTarget.Get(), black);
            ID3D11RenderTargetView* targets[] = {maskTarget.Get()};
            reader.context->OMSetRenderTargets(1, targets, nullptr);
            eventAndData(11, reinterpret_cast<void*>(static_cast<intptr_t>(++frame)));
            DrainLog(api);
            Pixel cleared = {};
            const bool ok = maskReader.Read(dw / 2, dh / 2, cleared) && cleared.r > 250;
            printf("4 no-shadows mode: mask cleared to %d -> %s\n", cleared.r, ok ? "ok" : "FAIL");
            roundsOk = roundsOk && ok;
            api.setShadowParams(0.0015f, 1.0f, 0, 0);

            // ---- 6. see-through parts: the plate's texture is transparent in one quadrant (u < 0.5 and v < 0.5, v 0 at
            // memory row 0 as Unity's textures are on D3D), a typeless RGBA texture like a Unity render texture. Light
            // must pass there only: one point under it lit, two under the solid quadrants beside it in shadow.
            const UINT texSize = 64;
            std::vector<uint32_t> texels(texSize * texSize);
            for (UINT y = 0; y < texSize; y++)
                for (UINT x = 0; x < texSize; x++)
                    texels[y * texSize + x] = (x < texSize / 2 && y < texSize / 2) ? 0x00FFFFFFu : 0xFFFFFFFFu;
            D3D11_TEXTURE2D_DESC texDesc = {};
            texDesc.Width = texDesc.Height = texSize;
            texDesc.MipLevels = 1;
            texDesc.ArraySize = 1;
            texDesc.Format = DXGI_FORMAT_R8G8B8A8_TYPELESS;
            texDesc.SampleDesc.Count = 1;
            texDesc.Usage = D3D11_USAGE_DEFAULT;
            texDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            D3D11_SUBRESOURCE_DATA texData = {texels.data(), texSize * 4, 0};
            ComPtr<ID3D11Texture2D> cutTexture;
            if (FAILED(reader.device->CreateTexture2D(&texDesc, &texData, &cutTexture)))
                return 1;
            const float plateUvs[8] = {0, 0, 1, 0, 1, 1, 0, 1}; // plate corners (-x -z), (+x -z), (+x +z), (-x +z): u = x + 0.5, v = z + 0.5
            const int plateRanges[2] = {0, 6};
            const int plateMaterials[1] = {10};
            const float st[4] = {1, 1, 0, 0};
            const bool set = api.setMaterial(10, cutTexture.Get(), 1234, 0.5f, 1.0f, st, 1, 0, 0.0f, 0.0f) == 0 &&
                             api.setMeshSurfaces(2, plateUvs, 4, plateRanges, plateMaterials, 1) == 0;
            // depth as the last round left the orientation: bottom-up
            std::vector<float> depth = SceneDepth(invGl, gpuViewProj, dw, dh, true);
            D3D11_TEXTURE2D_DESC depthDesc = maskDesc;
            depthDesc.Format = DXGI_FORMAT_R32_FLOAT;
            D3D11_SUBRESOURCE_DATA depthData = {depth.data(), static_cast<UINT>(dw * sizeof(float)), 0};
            ComPtr<ID3D11Texture2D> depthTexture;
            if (FAILED(reader.device->CreateTexture2D(&depthDesc, &depthData, &depthTexture)))
                return 1;
            api.setDepthSource(depthTexture.Get(), dw, dh);
            const float white[4] = {1, 1, 1, 1};
            for (int i = 0; i < 3; i++, frame++)
            {
                if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                    return 1;
                eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                reader.context->ClearRenderTargetView(maskTarget.Get(), white);
                reader.context->OMSetRenderTargets(1, targets, nullptr);
                eventAndData(11, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                DrainLog(api);
            }
            const float holePoint[3] = {-0.25f, 0, -0.25f}, solidV[3] = {-0.25f, 0, 0.25f}, solidU[3] = {0.25f, 0, -0.25f};
            const float* points[3] = {holePoint, solidV, solidU};
            Pixel values[3] = {};
            bool readOk = true;
            for (int i = 0; i < 3; i++)
            {
                int px = 0, py = 0;
                Project(glViewProj, points[i], dw, dh, px, py);
                readOk = readOk && maskReader.Read(px, dh - 1 - py, values[i]);
            }
            int alphaTextures = 0, alphaSurfaces = 0, alphaFailed = 0;
            api.getAlphaStats(&alphaTextures, &alphaSurfaces, &alphaFailed);
            const bool cutOk = set && readOk && values[0].r > 235 && values[1].r < 20 && values[2].r < 20 && alphaTextures == 1 && alphaSurfaces == 1 &&
                               alphaFailed == 0;
            printf("6 see-through quadrant: under the hole %d, under the solid quadrants %d / %d | %d alpha copies, %d cut-out surfaces, %d failed -> %s\n",
                   values[0].r, values[1].r, values[2].r, alphaTextures, alphaSurfaces, alphaFailed, cutOk ? "ok" : "FAIL");
            roundsOk = roundsOk && cutOk;

            // ---- 16. (0.8.3) benchmark: a "head of hair" (6000 see-through cards, mostly transparent like hair cards) over the
            // floor, unified lighting with two lights and the bounces; the occlusion / indirect step timed with the indirect
            // light's rays passing see-through parts and with them stopping at every card. Reported, not judged.
            {
                std::vector<uint32_t> hairTexels(texSize * texSize);
                for (UINT y = 0; y < texSize; y++)
                    for (UINT x = 0; x < texSize; x++)
                        hairTexels[y * texSize + x] = (x % 8) == 0 ? 0xFFFFFFFFu : 0x00FFFFFFu; // one column in eight solid
                D3D11_SUBRESOURCE_DATA hairData = {hairTexels.data(), texSize * 4, 0};
                ComPtr<ID3D11Texture2D> hairTexture;
                if (FAILED(reader.device->CreateTexture2D(&texDesc, &hairData, &hairTexture)))
                    return 1;
                const int cards = 6000;
                std::vector<float> hairVertices(static_cast<size_t>(cards) * 4 * 3), hairUvs(static_cast<size_t>(cards) * 4 * 2);
                std::vector<int> hairIndices(static_cast<size_t>(cards) * 6);
                uint32_t seed = 12345u;
                auto random = [&seed]() {
                    seed = seed * 1664525u + 1013904223u;
                    return static_cast<float>(seed >> 8) / 16777216.0f;
                };
                for (int c = 0; c < cards; c++)
                {
                    const float cx = random() * 1.6f - 0.8f, cy = 0.05f + random() * 1.4f, cz = random() * 1.6f - 0.8f;
                    const float angle = random() * 6.2831853f, tilt = random() * 0.6f - 0.3f;
                    const float ux = std::cos(angle) * 0.15f, uz = std::sin(angle) * 0.15f;
                    const float cardCorner[4][3] = {{cx - ux, cy - 0.25f, cz - uz + tilt * 0.1f}, {cx + ux, cy - 0.25f, cz + uz - tilt * 0.1f},
                                                {cx + ux, cy + 0.25f, cz + uz + tilt * 0.1f}, {cx - ux, cy + 0.25f, cz - uz - tilt * 0.1f}};
                    const float uv[4][2] = {{0, 0}, {1, 0}, {1, 1}, {0, 1}};
                    for (int k = 0; k < 4; k++)
                    {
                        for (int a = 0; a < 3; a++)
                            hairVertices[(static_cast<size_t>(c) * 4 + k) * 3 + a] = cardCorner[k][a];
                        hairUvs[(static_cast<size_t>(c) * 4 + k) * 2] = uv[k][0];
                        hairUvs[(static_cast<size_t>(c) * 4 + k) * 2 + 1] = uv[k][1];
                    }
                    const int base = c * 4;
                    const int quadIndices[6] = {base, base + 1, base + 2, base, base + 2, base + 3};
                    for (int k = 0; k < 6; k++)
                        hairIndices[static_cast<size_t>(c) * 6 + k] = quadIndices[k];
                }
                const int hairRange[2] = {0, cards * 6}, hairMaterial[1] = {11};
                const float identityTransform[12] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0};
                const bool hairSet = api.setMaterial(11, hairTexture.Get(), 4321, 0.5f, 1.0f, st, 1, 0, 0.0f, 0.0f) == 0 &&
                                     api.setMesh(50, hairVertices.data(), cards * 4, hairIndices.data(), cards * 6, identityTransform) == 0 &&
                                     api.setMeshSurfaces(50, hairUvs.data(), cards * 4, hairRange, hairMaterial, 1) == 0;
                uint32_t everyLayer = 0xFFFFFFFFu;
                float benchLights[32] = {0, 2.5f, 0, 2, 3, 3, 3, 8, 0, -1, 0, 0, 0, 1, 5, 0.2f,
                                         0.3f, 1, 0.2f, 1, 1, 1, 1, 10, 0, -1, 0, 0, 0, 1, 1, 0};
                memcpy(&benchLights[12], &everyLayer, 4);
                memcpy(&benchLights[28], &everyLayer, 4);
                api.setRoomLights(2, benchLights);
                api.setUnified(1, 0.6f, 1.0f, 0.0f);
                api.setBounceFeedback(1.0f);
                api.setAOParams(1, 0.35f, 6);
                api.setGIParams(1, 4, 12.0f, 0.25f, 0.0f, 0.0f, 0.0f);
                // at 1920 x 1080 (a quarter of the game's 4K: the step there is about four times this), several setups
                const int bw = 1920, bh = 1080;
                std::vector<float> benchDepth = SceneDepth(invGl, gpuViewProj, bw, bh, true);
                D3D11_TEXTURE2D_DESC benchDesc = depthDesc;
                benchDesc.Width = bw;
                benchDesc.Height = bh;
                D3D11_SUBRESOURCE_DATA benchData = {benchDepth.data(), static_cast<UINT>(bw * sizeof(float)), 0};
                ComPtr<ID3D11Texture2D> benchDepthTexture;
                if (FAILED(reader.device->CreateTexture2D(&benchDesc, &benchData, &benchDepthTexture)))
                    return 1;
                api.setDepthSource(benchDepthTexture.Get(), bw, bh);
                struct Setup
                {
                    const char* name;
                    int through, aoRays, giRays;
                    float bounce;
                    bool hair;
                };
                const Setup setups[] = {{"default (AO 6, indirect 4, second bounce, through see-through)", 1, 6, 4, 1.0f, true},
                                        {"indirect rays stopping at every card", 0, 6, 4, 1.0f, true},
                                        {"AO 1 ray", 1, 1, 4, 1.0f, true},
                                        {"no second bounce", 1, 6, 4, 0.0f, true},
                                        {"indirect 1 ray", 1, 6, 1, 1.0f, true},
                                        {"no hair", 1, 6, 4, 1.0f, false}};
                for (const Setup& setup : setups)
                {
                    if (!hairSet)
                        break;
                    if (!setup.hair)
                        api.removeMesh(50);
                    api.setGIThroughAlpha(setup.through);
                    api.setAOParams(1, 0.35f, setup.aoRays);
                    api.setGIParams(1, setup.giRays, 12.0f, 0.25f, 0.0f, 0.0f, 0.0f);
                    api.setBounceFeedback(setup.bounce);
                    float rays = 0.0f, shadowsMs = 0.0f, rest = 0.0f;
                    for (int i = 0; i < 14; i++, frame++)
                    {
                        if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                            return 1;
                        eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                        DrainLog(api);
                        float t[6] = {};
                        api.getPassMs(t);
                        if (i >= 6)
                        {
                            rays += t[1] + t[2];
                            shadowsMs += t[0];
                            rest += t[3] + t[4];
                        }
                    }
                    printf("16 benchmark %dx%d, %s: occlusion + indirect %.3f ms, shadows %.3f ms, history + filter %.3f ms\n", bw, bh, setup.name,
                           rays / 8.0f, shadowsMs / 8.0f, rest / 8.0f);
                }
                api.setDepthSource(depthTexture.Get(), dw, dh);
                api.setAOParams(1, 2.0f, 16);
                roundsOk = roundsOk && hairSet;
                api.setGIThroughAlpha(1);
                api.setUnified(0, 0.6f, 1.0f, 0.0f);
                api.setBounceFeedback(0.0f);
                api.setRoomLights(0, nullptr);
                api.removeMesh(50);
            }

            // ---- 7. Koikatsu's body mask (alpha source 1): the same quadrant has R = 0 (white elsewhere, alpha 0 does not
            // matter here). _alpha_a 1: hidden there (min(max(1 - 1, R), max(1 - b, G)) = R) -> light passes; _alpha_a 0:
            // the mask is off for that part -> solid again. A new key each time, as the C# side sends when a / b change.
            for (UINT y = 0; y < texSize; y++)
                for (UINT x = 0; x < texSize; x++)
                    texels[y * texSize + x] = (x < texSize / 2 && y < texSize / 2) ? 0x0000FF00u : 0x00FFFFFFu; // R 0 / G 255, alpha 0
            ComPtr<ID3D11Texture2D> maskTexture2;
            if (FAILED(reader.device->CreateTexture2D(&texDesc, &texData, &maskTexture2)))
                return 1;
            int maskValues[2] = {};
            for (int step = 0; step < 2; step++)
            {
                const float alphaA = step == 0 ? 1.0f : 0.0f;
                if (api.setMaterial(10, maskTexture2.Get(), 5678 + step, 0.5f, 1.0f, st, 1, 1, alphaA, 1.0f) != 0)
                    return 1;
                for (int i = 0; i < 2; i++, frame++)
                {
                    if (api.commitFrame(frame, cameraPosition, invGl.m, invGpu.m, lightUp) != 0)
                        return 1;
                    eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    reader.context->ClearRenderTargetView(maskTarget.Get(), white);
                    reader.context->OMSetRenderTargets(1, targets, nullptr);
                    eventAndData(11, reinterpret_cast<void*>(static_cast<intptr_t>(frame)));
                    DrainLog(api);
                }
                int px = 0, py = 0;
                Project(glViewProj, holePoint, dw, dh, px, py);
                Pixel value = {};
                maskReader.Read(px, dh - 1 - py, value);
                maskValues[step] = value.r;
            }
            const bool bodyMaskOk = maskValues[0] > 235 && maskValues[1] < 20;
            printf("7 body mask: hidden part (_alpha_a 1) lets light through %d, shown part (_alpha_a 0) shadows %d -> %s\n", maskValues[0], maskValues[1],
                   bodyMaskOk ? "ok" : "FAIL");
            roundsOk = roundsOk && bodyMaskOk;
            cutTexture.Reset();
            maskTexture2.Reset();
            api.setMeshSurfaces(2, nullptr, 0, nullptr, nullptr, 0);
            api.setDepthSource(nullptr, 0, 0);
            eventAndData(10, reinterpret_cast<void*>(static_cast<intptr_t>(frame++)));
            DrainLog(api);
        }
        pass = pass && roundsOk;
    }

    // ---- 3. validation, removal
    const int badIndices[3] = {0, 1, 9};
    const bool rejected = api.setMesh(3, floorVertices, 4, badIndices, 3, identity) == -1;
    api.removeMesh(1);
    api.removeMesh(2);
    api.removeMesh(3);
    if (!RunFrames(api, renderEvent, 4, 1.0f))
        return 1;
    api.getSceneStats(&meshes, &triangles, &builds);
    printf("3 bad index rejected: %s | after removal: %d meshes (test triangle) -> %s\n", rejected ? "yes" : "NO", meshes,
           rejected && meshes == 0 ? "ok" : "FAIL");
    pass = pass && rejected && meshes == 0;

    renderEvent(3); // shutdown
    DrainLog(api);
    // the game cancels a quit after Unity told the plugins it was quitting: the plugin initialises the bridge again
    renderEvent(1);
    WaitForStart(api.getState);
    DrainLog(api);
    const bool restarted = api.getState() == 1 && api.getOutputSrv() != nullptr && RunFrames(api, renderEvent, 3, 2.0f) && api.getState() == 1;
    printf("5 restart after a shutdown: state %d -> %s\n", api.getState(), restarted ? "ok" : "FAIL");
    pass = pass && restarted;
    renderEvent(3);
    DrainLog(api);
    printf(pass ? "PASS: D3D11 -> D3D12 DXR -> D3D11 works, scene meshes and ray-traced shadows work\n" : "FAIL\n");
    return pass ? 0 : 1;
}
