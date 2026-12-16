// KKS RT Bridge, 0.9.78: opacity micromaps (DXR 1.2) for cut-out geometry (leaves, hair cards, lace, fences).
//
// A cut-out triangle used to send every ray that met it to the any-hit shader, which samples the alpha copy and lets the ray
// on through the transparent part. An opacity micromap (OMM) splits the triangle into 4^level micro-triangles and says, for
// each, whether it is transparent (the hardware skips it), opaque (a hit, no shader) or unknown (the any-hit shader decides,
// as before). The states are baked here on the CPU, conservatively: a micro-triangle is transparent only when every texel
// the any-hit shader's bilinear sample could touch anywhere in it is below the material's cut-off, opaque only when every
// one is at or above it (and the surface lets no light through: those must still reach the any-hit shader, which multiplies
// their transmission into shadow rays). Everything else is unknown, so the pictures stay what the any-hit shader made them.
//
// Layout: the Khronos reference mapping from barycentrics to the micro-triangle's index on the space-filling curve
// (VK_EXT_opacity_micromap appendix; DXR 1.2 uses the same curve), 2 bits per micro-triangle (OC1 4-state). Triangles of
// one state throughout use the special indices (no data); identical micromaps within a mesh are stored once.
#pragma once

#include <d3d12.h>

#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

namespace omm
{
    constexpr uint32_t MaxLevel = 4;          // 256 micro-triangles, 64 bytes per micromap
    constexpr float TargetTexels = 8.0f;      // a micro-triangle's longest edge in texels, at most (up to MaxLevel)
    constexpr uint8_t StateTransparent = 0, StateOpaque = 1, StateUnknownTransparent = 2, StateUnknownOpaque = 3;

    // Khronos reference code (VK_EXT_opacity_micromap, "Reference Code"): u, v the barycentric weights of vertices 1 and 2
    inline uint32_t BarycentricsToIndex(float u, float v, uint32_t level)
    {
        u = u < 0.0f ? 0.0f : u > 1.0f ? 1.0f : u;
        v = v < 0.0f ? 0.0f : v > 1.0f ? 1.0f : v;
        const float fu = u * static_cast<float>(1u << level);
        const float fv = v * static_cast<float>(1u << level);
        uint32_t iu = static_cast<uint32_t>(fu);
        uint32_t iv = static_cast<uint32_t>(fv);
        const float uf = fu - static_cast<float>(iu);
        const float vf = fv - static_cast<float>(iv);
        if (iu >= (1u << level))
            iu = (1u << level) - 1u;
        if (iv >= (1u << level))
            iv = (1u << level) - 1u;
        const uint32_t iuv = iu + iv;
        if (iuv >= (1u << level))
            iu -= iuv - (1u << level) + 1u;
        uint32_t iw = ~(iu + iv);
        if (uf + vf >= 1.0f && iuv < (1u << level) - 1u)
            --iw;
        uint32_t b0 = ~(iu ^ iw);
        b0 &= ((1u << level) - 1u);
        const uint32_t t = (iu ^ iv) & b0;
        uint32_t f = t;
        f ^= f >> 1u;
        f ^= f >> 2u;
        f ^= f >> 4u;
        f ^= f >> 8u;
        uint32_t b1 = ((f ^ iu) & ~b0) | t;
        b0 = (b0 | (b0 << 8u)) & 0x00ff00ffu;
        b0 = (b0 | (b0 << 4u)) & 0x0f0f0f0fu;
        b0 = (b0 | (b0 << 2u)) & 0x33333333u;
        b0 = (b0 | (b0 << 1u)) & 0x55555555u;
        b1 = (b1 | (b1 << 8u)) & 0x00ff00ffu;
        b1 = (b1 | (b1 << 4u)) & 0x0f0f0f0fu;
        b1 = (b1 | (b1 << 2u)) & 0x33333333u;
        b1 = (b1 | (b1 << 1u)) & 0x55555555u;
        return b0 | (b1 << 1u);
    }

    // an alpha copy as the any-hit shader reads it (R8, row 0 = v 0), read back from the GPU once
    struct RawAlpha
    {
        std::vector<uint8_t> texels;
        uint32_t width = 0, height = 0;
    };

    // min / max of the alpha over 2^k x 2^k blocks: the range over any rectangle from a few cells (a superset: conservative)
    class AlphaPyramid
    {
    public:
        explicit AlphaPyramid(const RawAlpha& raw)
        {
            Level first;
            first.w = raw.width;
            first.h = raw.height;
            first.lo = raw.texels;
            first.hi = raw.texels;
            levels.push_back(std::move(first));
            while (levels.back().w > 1 || levels.back().h > 1)
            {
                const Level& prev = levels.back();
                Level next;
                next.w = (prev.w + 1) / 2;
                next.h = (prev.h + 1) / 2;
                next.lo.resize(static_cast<size_t>(next.w) * next.h);
                next.hi.resize(next.lo.size());
                for (uint32_t y = 0; y < next.h; y++)
                    for (uint32_t x = 0; x < next.w; x++)
                    {
                        uint8_t lo = 255, hi = 0;
                        for (uint32_t dy = 0; dy < 2; dy++)
                            for (uint32_t dx = 0; dx < 2; dx++)
                            {
                                const uint32_t sx = std::min(2 * x + dx, prev.w - 1), sy = std::min(2 * y + dy, prev.h - 1);
                                const size_t i = static_cast<size_t>(sy) * prev.w + sx;
                                lo = std::min(lo, prev.lo[i]);
                                hi = std::max(hi, prev.hi[i]);
                            }
                        next.lo[static_cast<size_t>(y) * next.w + x] = lo;
                        next.hi[static_cast<size_t>(y) * next.w + x] = hi;
                    }
                levels.push_back(std::move(next));
            }
        }

        uint32_t Width() const { return levels.front().w; }
        uint32_t Height() const { return levels.front().h; }

        // 2026-11-11: the alpha at texel (x, y) (the texture repeats)
        uint8_t At(int64_t x, int64_t y) const
        {
            const Level& l = levels.front();
            const int64_t w = static_cast<int64_t>(l.w), h = static_cast<int64_t>(l.h);
            if (w <= 0 || h <= 0)
                return 255;
            const int64_t sx = ((x % w) + w) % w, sy = ((y % h) + h) % h;
            return l.lo[static_cast<size_t>(sy * w + sx)];
        }
        size_t Bytes() const
        {
            size_t n = 0;
            for (const Level& l : levels)
                n += l.lo.size() * 2;
            return n;
        }

        // the alpha range over texels x0..x1, y0..y1 (inclusive, any integers: the texture repeats, as the sampler wraps)
        void Range(int64_t x0, int64_t y0, int64_t x1, int64_t y1, uint8_t& lo, uint8_t& hi) const
        {
            lo = 255;
            hi = 0;
            int64_t xs[4], ys[4];
            const int nx = Segments(x0, x1, Width(), xs), ny = Segments(y0, y1, Height(), ys);
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    RectRange(static_cast<uint32_t>(xs[2 * i]), static_cast<uint32_t>(ys[2 * j]), static_cast<uint32_t>(xs[2 * i + 1]),
                              static_cast<uint32_t>(ys[2 * j + 1]), lo, hi);
        }

    private:
        struct Level
        {
            uint32_t w = 0, h = 0;
            std::vector<uint8_t> lo, hi;
        };
        std::vector<Level> levels;

        // a span of a repeating axis as one or two spans inside 0..n-1
        static int Segments(int64_t a0, int64_t a1, uint32_t n, int64_t out[4])
        {
            if (a1 - a0 + 1 >= static_cast<int64_t>(n))
            {
                out[0] = 0;
                out[1] = n - 1;
                return 1;
            }
            const int64_t s = ((a0 % n) + n) % n;
            const int64_t e = s + (a1 - a0);
            if (e < static_cast<int64_t>(n))
            {
                out[0] = s;
                out[1] = e;
                return 1;
            }
            out[0] = s;
            out[1] = n - 1;
            out[2] = 0;
            out[3] = e - n;
            return 2;
        }

        void RectRange(uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1, uint8_t& lo, uint8_t& hi) const
        {
            size_t k = 0;
            while (k + 1 < levels.size() && ((x1 >> k) - (x0 >> k) > 1 || (y1 >> k) - (y0 >> k) > 1))
                k++;
            const Level& l = levels[k];
            for (uint32_t cy = y0 >> k; cy <= (y1 >> k) && cy < l.h; cy++)
                for (uint32_t cx = x0 >> k; cx <= (x1 >> k) && cx < l.w; cx++)
                {
                    const size_t i = static_cast<size_t>(cy) * l.w + cx;
                    lo = std::min(lo, l.lo[i]);
                    hi = std::max(hi, l.hi[i]);
                }
        }
    };

    struct SurfaceInput
    {
        uint32_t surface = 0; // its place in the mesh's submeshes
        uint32_t firstIndex = 0, indexCount = 0;
        std::shared_ptr<const RawAlpha> alpha;
        uint64_t alphaKey = 0;
        float cutoff = 0.5f, alphaScale = 1.0f;
        float st[4] = {1.0f, 1.0f, 0.0f, 0.0f};
        bool allowOpaque = true; // false: it lets light through (the any-hit shader must still see its opaque parts)
    };

    struct BakeJob
    {
        int meshId = 0;
        uint64_t key = 0;
        std::shared_ptr<const std::vector<uint32_t>> indices;
        std::shared_ptr<const std::vector<float>> uvs;
        uint32_t triangleCount = 0;
        uint32_t surfaceCount = 0;
        std::vector<SurfaceInput> surfaces;
    };

    struct BakeResult
    {
        int meshId = 0;
        uint64_t key = 0;
        std::vector<int32_t> indices;  // per triangle of the mesh: a micromap, or a special index (cut-out surfaces only)
        std::vector<uint8_t> data;     // the micromaps, each 4-byte aligned
        std::vector<D3D12_RAYTRACING_OPACITY_MICROMAP_DESC> descs;
        std::vector<D3D12_RAYTRACING_OPACITY_MICROMAP_HISTOGRAM_ENTRY> histogram;
        std::vector<uint8_t> surfaceUsed; // per submesh: 1 when it links to these micromaps
        uint32_t triangles = 0, transparent = 0, opaque = 0, unknown = 0, mixed = 0;
        uint64_t microTransparent = 0, microOpaque = 0, microUnknown = 0;
        double ms = 0.0;
    };

    // the micromaps of one mesh's cut-out submeshes
    inline void Bake(const BakeJob& job, const std::unordered_map<uint64_t, std::shared_ptr<const AlphaPyramid>>& pyramids, BakeResult& out)
    {
        const auto started = std::chrono::steady_clock::now();
        out.meshId = job.meshId;
        out.key = job.key;
        out.indices.assign(job.triangleCount, D3D12_RAYTRACING_OPACITY_MICROMAP_SPECIAL_INDEX_FULLY_UNKNOWN_OPAQUE);
        out.surfaceUsed.assign(job.surfaceCount, 0);
        const std::vector<uint32_t>& indices = *job.indices;
        const std::vector<float>& uvs = *job.uvs;
        const size_t vertexCount = uvs.size() / 2;
        uint32_t histogram[MaxLevel + 1] = {};
        std::unordered_map<uint64_t, std::vector<uint32_t>> seen; // content hash -> micromaps with it
        std::vector<uint8_t> states, packed;
        for (const SurfaceInput& s : job.surfaces)
        {
            auto pyramid = pyramids.find(s.alphaKey);
            if (pyramid == pyramids.end() || !pyramid->second || s.surface >= job.surfaceCount)
                continue;
            const AlphaPyramid& alpha = *pyramid->second;
            const float w = static_cast<float>(alpha.Width()), h = static_cast<float>(alpha.Height());
            out.surfaceUsed[s.surface] = 1;
            // the cut-off in texel values (alpha x scale < cutoff: let through), a hair of margin for the shader's rounding
            const float scale = s.alphaScale / 255.0f;
            for (uint32_t first = s.firstIndex; first + 2 < s.firstIndex + s.indexCount && first + 2 < indices.size(); first += 3)
            {
                const uint32_t triangle = first / 3;
                if (triangle >= job.triangleCount)
                    break;
                out.triangles++;
                const uint32_t corner[3] = {indices[first], indices[first + 1], indices[first + 2]};
                if (corner[0] >= vertexCount || corner[1] >= vertexCount || corner[2] >= vertexCount)
                {
                    out.unknown++;
                    continue;
                }
                // the corners in texel space (the shader: uv * st.xy + st.zw, scaled by the copy's size)
                double px[3], py[3];
                bool finite = true;
                for (int c = 0; c < 3; c++)
                {
                    px[c] = (static_cast<double>(uvs[corner[c] * 2]) * s.st[0] + s.st[2]) * w;
                    py[c] = (static_cast<double>(uvs[corner[c] * 2 + 1]) * s.st[1] + s.st[3]) * h;
                    finite = finite && std::isfinite(px[c]) && std::isfinite(py[c]) && std::fabs(px[c]) < 1e7 && std::fabs(py[c]) < 1e7;
                }
                if (!finite)
                {
                    out.unknown++;
                    continue;
                }
                double longest = 0.0;
                for (int c = 0; c < 3; c++)
                    longest = std::max(longest, std::hypot(px[(c + 1) % 3] - px[c], py[(c + 1) % 3] - py[c]));
                uint32_t level = 0;
                while (level < MaxLevel && longest / static_cast<double>(1u << level) > TargetTexels)
                    level++;
                const uint32_t n = 1u << level;
                states.assign(static_cast<size_t>(n) * n, StateUnknownOpaque);
                uint32_t counts[4] = {};
                // one micro-triangle: the texels its bilinear samples can reach (its bounding box, half a texel in, one out)
                auto classify = [&](double u0, double v0, double u1, double v1, double u2, double v2, float cu, float cv) {
                    const double bu[3] = {u0, u1, u2}, bv[3] = {v0, v1, v2};
                    double xmin = 1e30, xmax = -1e30, ymin = 1e30, ymax = -1e30;
                    for (int c = 0; c < 3; c++)
                    {
                        const double a = 1.0 - bu[c] - bv[c];
                        const double x = px[0] * a + px[1] * bu[c] + px[2] * bv[c];
                        const double y = py[0] * a + py[1] * bu[c] + py[2] * bv[c];
                        xmin = std::min(xmin, x);
                        xmax = std::max(xmax, x);
                        ymin = std::min(ymin, y);
                        ymax = std::max(ymax, y);
                    }
                    uint8_t lo = 0, hi = 255;
                    alpha.Range(static_cast<int64_t>(std::floor(xmin - 0.5)), static_cast<int64_t>(std::floor(ymin - 0.5)),
                                static_cast<int64_t>(std::floor(xmax - 0.5)) + 1, static_cast<int64_t>(std::floor(ymax - 0.5)) + 1, lo, hi);
                    uint8_t state = StateUnknownOpaque;
                    if (static_cast<float>(hi) * scale < s.cutoff - 1e-3f)
                        state = StateTransparent;
                    else if (s.allowOpaque && static_cast<float>(lo) * scale >= s.cutoff + 1e-3f)
                        state = StateOpaque;
                    else
                    {
                        // 2026-11-11 (the foliage LOD): an unknown one leans the way the alpha at its centre goes. Rays still
                        // call the any-hit shader on both kinds; only an instance forced to 2 states (far foliage) takes the
                        // lean as the answer: opaque or transparent, no shader
                        const double a = 1.0 - cu - cv;
                        const double x = px[0] * a + px[1] * cu + px[2] * cv, y = py[0] * a + py[1] * cu + py[2] * cv;
                        if (static_cast<float>(alpha.At(static_cast<int64_t>(std::floor(x)), static_cast<int64_t>(std::floor(y)))) * scale < s.cutoff)
                            state = StateUnknownTransparent;
                    }
                    const uint32_t index = BarycentricsToIndex(cu, cv, level);
                    if (index < states.size())
                        states[index] = state;
                    counts[state]++;
                };
                const double step = 1.0 / static_cast<double>(n);
                for (uint32_t j = 0; j < n; j++)
                    for (uint32_t i = 0; i + j < n; i++)
                    {
                        classify(i * step, j * step, (i + 1) * step, j * step, i * step, (j + 1) * step, static_cast<float>((i + 1.0 / 3.0) * step),
                                 static_cast<float>((j + 1.0 / 3.0) * step));
                        if (i + j + 1 < n)
                            classify((i + 1) * step, j * step, i * step, (j + 1) * step, (i + 1) * step, (j + 1) * step,
                                     static_cast<float>((i + 2.0 / 3.0) * step), static_cast<float>((j + 2.0 / 3.0) * step));
                    }
                out.microTransparent += counts[StateTransparent];
                out.microOpaque += counts[StateOpaque];
                out.microUnknown += counts[StateUnknownOpaque] + counts[StateUnknownTransparent];
                const uint32_t total = n * n;
                if (counts[StateTransparent] == total)
                {
                    out.indices[triangle] = D3D12_RAYTRACING_OPACITY_MICROMAP_SPECIAL_INDEX_FULLY_TRANSPARENT;
                    out.transparent++;
                    continue;
                }
                if (counts[StateOpaque] == total)
                {
                    out.indices[triangle] = D3D12_RAYTRACING_OPACITY_MICROMAP_SPECIAL_INDEX_FULLY_OPAQUE;
                    out.opaque++;
                    continue;
                }
                if (counts[StateUnknownOpaque] == total)
                {
                    out.indices[triangle] = D3D12_RAYTRACING_OPACITY_MICROMAP_SPECIAL_INDEX_FULLY_UNKNOWN_OPAQUE;
                    out.unknown++;
                    continue;
                }
                if (counts[StateUnknownTransparent] == total)
                {
                    out.indices[triangle] = D3D12_RAYTRACING_OPACITY_MICROMAP_SPECIAL_INDEX_FULLY_UNKNOWN_TRANSPARENT;
                    out.unknown++;
                    continue;
                }
                // 2 bits per micro-triangle, micro-triangle k in bits 2k, 2k + 1; padded to 4 bytes
                const size_t bytes = std::max<size_t>(4, ((static_cast<size_t>(total) * 2 + 7) / 8 + 3) / 4 * 4);
                packed.assign(bytes, 0);
                for (uint32_t k = 0; k < total; k++)
                    packed[k / 4] = static_cast<uint8_t>(packed[k / 4] | ((states[k] & 3u) << (2 * (k % 4))));
                uint64_t hash = 1469598103934665603ull ^ level;
                for (uint8_t byte : packed)
                    hash = (hash ^ byte) * 1099511628211ull;
                int32_t found = -1;
                auto same = seen.find(hash);
                if (same != seen.end())
                    for (uint32_t candidate : same->second)
                    {
                        const D3D12_RAYTRACING_OPACITY_MICROMAP_DESC& d = out.descs[candidate];
                        if (d.SubdivisionLevel == level && d.ByteOffset + bytes <= out.data.size() &&
                            memcmp(out.data.data() + d.ByteOffset, packed.data(), bytes) == 0)
                        {
                            found = static_cast<int32_t>(candidate);
                            break;
                        }
                    }
                if (found < 0)
                {
                    D3D12_RAYTRACING_OPACITY_MICROMAP_DESC d = {};
                    d.ByteOffset = static_cast<UINT>(out.data.size());
                    d.SubdivisionLevel = level;
                    d.Format = D3D12_RAYTRACING_OPACITY_MICROMAP_FORMAT_OC1_4_STATE;
                    out.data.insert(out.data.end(), packed.begin(), packed.end());
                    found = static_cast<int32_t>(out.descs.size());
                    out.descs.push_back(d);
                    seen[hash].push_back(static_cast<uint32_t>(found));
                    histogram[level]++;
                }
                out.indices[triangle] = found;
                out.mixed++;
            }
        }
        for (uint32_t level = 0; level <= MaxLevel; level++)
            if (histogram[level] > 0)
            {
                D3D12_RAYTRACING_OPACITY_MICROMAP_HISTOGRAM_ENTRY e = {};
                e.Count = histogram[level];
                e.SubdivisionLevel = level;
                e.Format = D3D12_RAYTRACING_OPACITY_MICROMAP_FORMAT_OC1_4_STATE;
                out.histogram.push_back(e);
            }
        out.ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - started).count();
    }

    // bakes are seconds of CPU for a forest, never on the render thread. 0.10.52: a few worker threads (half the cores, at most
    // six) instead of one: a group of six characters queued about 70 meshes of hair cards and lace, 2.3 s of baking one after
    // another, their rays went through the any-hit shader until the last was done
    class Baker
    {
    public:
        ~Baker()
        {
            {
                std::lock_guard<std::mutex> lock(mutex);
                stopping = true;
            }
            wake.notify_all();
            for (std::thread& worker : workers)
                if (worker.joinable())
                    worker.join();
        }

        // a newer job for the same mesh replaces a queued one
        void Submit(BakeJob job)
        {
            {
                std::lock_guard<std::mutex> lock(mutex);
                for (BakeJob& queued : queue)
                    if (queued.meshId == job.meshId)
                    {
                        queued = std::move(job);
                        return;
                    }
                queue.push_back(std::move(job));
                // one more worker while the queue is longer than the workers there are, up to the limit
                if (workers.size() < WorkerLimit() && queue.size() + static_cast<size_t>(busy) > workers.size())
                    workers.emplace_back([this] { Run(); });
            }
            wake.notify_one();
        }

        void TakeResults(std::vector<BakeResult>& out)
        {
            std::lock_guard<std::mutex> lock(mutex);
            for (BakeResult& r : done)
                out.push_back(std::move(r));
            done.clear();
        }

        size_t Queued()
        {
            std::lock_guard<std::mutex> lock(mutex);
            return queue.size() + static_cast<size_t>(busy);
        }

    private:
        std::mutex mutex;
        std::condition_variable wake;
        std::deque<BakeJob> queue;
        std::vector<BakeResult> done;
        std::vector<std::thread> workers;
        bool stopping = false;
        int busy = 0; // workers baking now
        // shared by the workers: the pyramids of the alpha copies seen (by texture key), at most 96 kept; a job takes the ones
        // it needs into a map of its own (a worker never reads this one while another adds to it)
        std::mutex pyramidMutex;
        std::unordered_map<uint64_t, std::shared_ptr<const AlphaPyramid>> pyramids;

        static size_t WorkerLimit()
        {
            const unsigned cores = std::thread::hardware_concurrency();
            return static_cast<size_t>(std::min(6u, std::max(1u, cores / 2u)));
        }

        void Run()
        {
            for (;;)
            {
                BakeJob job;
                {
                    std::unique_lock<std::mutex> lock(mutex);
                    wake.wait(lock, [this] { return stopping || !queue.empty(); });
                    if (stopping)
                        return;
                    job = std::move(queue.front());
                    queue.pop_front();
                    busy++;
                }
                std::unordered_map<uint64_t, std::shared_ptr<const AlphaPyramid>> mine;
                for (const SurfaceInput& s : job.surfaces)
                {
                    if (!s.alpha || s.alpha->width <= 0 || s.alpha->height <= 0 ||
                        s.alpha->texels.size() < static_cast<size_t>(s.alpha->width) * s.alpha->height || mine.count(s.alphaKey) != 0)
                        continue;
                    std::shared_ptr<const AlphaPyramid> pyramid;
                    {
                        std::lock_guard<std::mutex> lock(pyramidMutex);
                        auto found = pyramids.find(s.alphaKey);
                        if (found != pyramids.end())
                            pyramid = found->second;
                    }
                    if (!pyramid)
                    {
                        // built outside the lock (two workers may build the same one at once: the first kept)
                        pyramid = std::make_shared<const AlphaPyramid>(*s.alpha);
                        std::lock_guard<std::mutex> lock(pyramidMutex);
                        if (pyramids.size() > 96)
                            pyramids.clear();
                        pyramid = pyramids.emplace(s.alphaKey, pyramid).first->second;
                    }
                    mine.emplace(s.alphaKey, std::move(pyramid));
                }
                BakeResult result;
                result.meshId = job.meshId;
                result.key = job.key;
                if (job.indices && job.uvs)
                    Bake(job, mine, result);
                {
                    std::lock_guard<std::mutex> lock(mutex);
                    done.push_back(std::move(result));
                    busy--;
                }
            }
        }
    };
}
