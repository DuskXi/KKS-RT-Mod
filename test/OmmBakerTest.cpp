// 0.10.52: the opacity micromap baker's worker pool (native/Omm.h) against baking one job after another on one thread.
// Synthetic cut-out meshes (a grid of triangles over random UVs) and alpha textures (discs and stripes, a few shared by
// several meshes so the workers share the pyramid cache), every job baked both ways; the results must be the same byte for
// byte. Build and run (x64 developer prompt, from the repository root; the DirectX headers as build.ps1 takes them):
//   cl /nologo /std:c++17 /EHsc /O2 /I third_party\DirectX-Headers\include\directx /I native test\OmmBakerTest.cpp
//      /Fe:obj\OmmBakerTest.exe /Fo:obj\ && obj\OmmBakerTest.exe
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include "Omm.h"

#include <chrono>
#include <cstdio>
#include <map>
#include <random>

namespace
{
    std::shared_ptr<const omm::RawAlpha> MakeAlpha(uint32_t seed, uint32_t size)
    {
        auto raw = std::make_shared<omm::RawAlpha>();
        raw->width = raw->height = size;
        raw->texels.resize(static_cast<size_t>(size) * size);
        std::mt19937 rng(seed);
        std::uniform_real_distribution<float> u(0.0f, 1.0f);
        const float cx = u(rng) * size, cy = u(rng) * size, r = (0.15f + 0.3f * u(rng)) * size, stripe = 4.0f + 28.0f * u(rng);
        for (uint32_t y = 0; y < size; y++)
            for (uint32_t x = 0; x < size; x++)
            {
                const float dx = x - cx, dy = y - cy;
                const bool disc = dx * dx + dy * dy < r * r;
                const bool band = std::fmod(static_cast<float>(x + y), stripe) < stripe * 0.5f;
                raw->texels[static_cast<size_t>(y) * size + x] = disc ? 255 : band ? 200 : 0;
            }
        return raw;
    }

    omm::BakeJob MakeJob(int meshId, uint32_t seed, const std::vector<std::shared_ptr<const omm::RawAlpha>>& alphas)
    {
        std::mt19937 rng(seed);
        std::uniform_real_distribution<float> u(0.0f, 1.0f);
        const uint32_t grid = 8 + seed % 24; // grid x grid quads
        auto uvs = std::make_shared<std::vector<float>>();
        auto indices = std::make_shared<std::vector<uint32_t>>();
        for (uint32_t y = 0; y <= grid; y++)
            for (uint32_t x = 0; x <= grid; x++)
            {
                uvs->push_back(static_cast<float>(x) / grid + 0.01f * u(rng));
                uvs->push_back(static_cast<float>(y) / grid + 0.01f * u(rng));
            }
        for (uint32_t y = 0; y < grid; y++)
            for (uint32_t x = 0; x < grid; x++)
            {
                const uint32_t a = y * (grid + 1) + x, b = a + 1, c = a + grid + 1, d = c + 1;
                indices->insert(indices->end(), {a, b, c, b, d, c});
            }
        omm::BakeJob job;
        job.meshId = meshId;
        job.key = 1000u + static_cast<uint64_t>(meshId);
        job.indices = indices;
        job.uvs = uvs;
        job.triangleCount = static_cast<uint32_t>(indices->size() / 3);
        // two submeshes, each with an alpha texture of the shared set
        job.surfaceCount = 2;
        const uint32_t half = (job.triangleCount / 2) * 3;
        for (uint32_t s = 0; s < 2; s++)
        {
            omm::SurfaceInput surface;
            surface.surface = s;
            surface.firstIndex = s == 0 ? 0 : half;
            surface.indexCount = s == 0 ? half : static_cast<uint32_t>(indices->size()) - half;
            const size_t pick = (seed + s * 7) % alphas.size();
            surface.alpha = alphas[pick];
            surface.alphaKey = 50000u + pick;
            surface.cutoff = 0.5f;
            surface.allowOpaque = s == 0;
            job.surfaces.push_back(surface);
        }
        return job;
    }

    bool Same(const omm::BakeResult& a, const omm::BakeResult& b)
    {
        if (a.indices != b.indices || a.data != b.data || a.surfaceUsed != b.surfaceUsed || a.descs.size() != b.descs.size() ||
            a.histogram.size() != b.histogram.size() || a.triangles != b.triangles || a.microUnknown != b.microUnknown)
            return false;
        return std::memcmp(a.descs.data(), b.descs.data(), a.descs.size() * sizeof(a.descs[0])) == 0 &&
               std::memcmp(a.histogram.data(), b.histogram.data(), a.histogram.size() * sizeof(a.histogram[0])) == 0;
    }
}

int main()
{
    std::vector<std::shared_ptr<const omm::RawAlpha>> alphas;
    for (uint32_t i = 0; i < 6; i++)
        alphas.push_back(MakeAlpha(17u + i * 31u, 256u + 256u * (i % 3)));
    const int jobs = 72;
    std::vector<omm::BakeJob> all;
    for (int i = 0; i < jobs; i++)
        all.push_back(MakeJob(i + 1, 991u + static_cast<uint32_t>(i) * 13u, alphas));

    // one thread, one job after another
    std::map<int, omm::BakeResult> single;
    const auto t0 = std::chrono::steady_clock::now();
    for (const omm::BakeJob& job : all)
    {
        std::unordered_map<uint64_t, std::shared_ptr<const omm::AlphaPyramid>> pyramids;
        for (const omm::SurfaceInput& s : job.surfaces)
            if (pyramids.count(s.alphaKey) == 0)
                pyramids.emplace(s.alphaKey, std::make_shared<const omm::AlphaPyramid>(*s.alpha));
        omm::BakeResult r;
        r.meshId = job.meshId;
        r.key = job.key;
        omm::Bake(job, pyramids, r);
        single[job.meshId] = std::move(r);
    }
    const double singleMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();

    // the pool
    std::map<int, omm::BakeResult> pooled;
    const auto t1 = std::chrono::steady_clock::now();
    {
        omm::Baker baker;
        for (const omm::BakeJob& job : all)
            baker.Submit(job);
        std::vector<omm::BakeResult> got;
        while (pooled.size() < all.size())
        {
            got.clear();
            baker.TakeResults(got);
            for (omm::BakeResult& r : got)
                pooled[r.meshId] = std::move(r);
            if (std::chrono::steady_clock::now() - t1 > std::chrono::seconds(60))
            {
                std::printf("FAIL: only %zu of %zu results after 60 s\n", pooled.size(), all.size());
                return 1;
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
    }
    const double pooledMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t1).count();

    int different = 0;
    uint64_t micromaps = 0;
    for (const auto& entry : single)
    {
        micromaps += entry.second.descs.size();
        if (!Same(entry.second, pooled[entry.first]))
            different++;
    }
    std::printf("%d jobs (%llu micromaps): one thread %.0f ms, pool of up to %u threads %.0f ms; %d results differ\n", jobs,
                static_cast<unsigned long long>(micromaps), singleMs, std::min(6u, std::max(1u, std::thread::hardware_concurrency() / 2u)),
                pooledMs, different);
    if (different != 0 || micromaps == 0)
    {
        std::printf("FAIL\n");
        return 1;
    }
    std::printf("OK\n");
    return 0;
}
