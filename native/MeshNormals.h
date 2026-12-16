// KKS RT Bridge, 0.10.71: a mesh's smooth vertex normals (for the hit's normal), and the worker threads that make the first
// ones. A new map brings hundreds of meshes at once (an outdoor map about 800, a few million vertices); made on Unity's
// render thread they stopped the frame for hundreds of milliseconds (the seam groups cost about 0.14 us a vertex, measured
// on the CPU: 0.8 ms for 5,300 vertices, 15 ms for 83,000). Until a mesh's result is back it is traced with its triangles'
// own normals. Moved here from RTBridge.cpp (0.9.52 / 0.9.55) unchanged.
#pragma once

#include <algorithm>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

namespace meshnormals
{
    // 0.9.55: seams: which vertices share a position (a list of groups: size, then the members), found once per mesh
    // topology and kept (a character's baked face and hair change their vertices every frame, never which ones coincide)
    struct SeamGroups
    {
        std::vector<uint32_t> flat;
        size_t vertexCount = 0;
        bool made = false;
    };

    // 0.9.52: a room mesh's positions followed by its smooth vertex normals (both x y z per vertex, mesh space), for the hit's
// normal: rays met flat triangles, a chrome ball mirrored the world in facets. Each vertex sums the normals of its triangles
// (weighted by area, the triangles' own winding); vertices Unity split at a UV seam (same position, normals within 30
// degrees) are joined, those split at a hard edge stay apart. A normal left zero means: use the triangle's own.
inline std::vector<float> PositionsAndNormals(const std::vector<float>& v, const std::vector<uint32_t>& idx, SeamGroups* seams = nullptr)
{
    const size_t n = v.size() / 3;
    std::vector<float> out(v.begin(), v.begin() + static_cast<std::ptrdiff_t>(n * 3));
    out.resize(n * 6, 0.0f);
    float* normals = out.data() + n * 3;
    for (size_t t = 0; t + 2 < idx.size(); t += 3)
    {
        const uint32_t a = idx[t], b = idx[t + 1], c = idx[t + 2];
        if (a >= n || b >= n || c >= n)
            continue;
        const float e1[3] = {v[b * 3] - v[a * 3], v[b * 3 + 1] - v[a * 3 + 1], v[b * 3 + 2] - v[a * 3 + 2]};
        const float e2[3] = {v[c * 3] - v[a * 3], v[c * 3 + 1] - v[a * 3 + 1], v[c * 3 + 2] - v[a * 3 + 2]};
        const float f[3] = {e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]};
        for (uint32_t corner : {a, b, c})
            for (int k = 0; k < 3; k++)
                normals[corner * 3 + k] += f[k];
    }
    auto unit = [](float* p) {
        const float l = std::sqrt(p[0] * p[0] + p[1] * p[1] + p[2] * p[2]);
        if (l > 1e-20f && std::isfinite(l))
            for (int k = 0; k < 3; k++)
                p[k] /= l;
        else
            p[0] = p[1] = p[2] = 0.0f;
    };
    for (size_t i = 0; i < n; i++)
        unit(normals + i * 3);
    // the same position: join the normals that are close (a UV seam), keep the others (a hard edge)
    SeamGroups local;
    SeamGroups& groups = seams ? *seams : local;
    if (!groups.made || groups.vertexCount != n)
    {
        std::unordered_map<uint64_t, std::vector<uint32_t>> at;
        at.reserve(n);
        for (uint32_t i = 0; i < n; i++)
        {
            uint32_t bits[3];
            memcpy(bits, &v[i * 3], sizeof(bits));
            const uint64_t key = (static_cast<uint64_t>(bits[0]) * 0x9E3779B97F4A7C15ull) ^ (static_cast<uint64_t>(bits[1]) * 0xC2B2AE3D27D4EB4Full) ^
                                 (static_cast<uint64_t>(bits[2]) * 0x165667B19E3779F9ull);
            at[key].push_back(i);
        }
        groups.flat.clear();
        for (const auto& group : at)
        {
            // the members truly at one position (a hash collision is not)
            for (size_t a = 0; a < group.second.size(); a++)
            {
                const uint32_t i = group.second[a];
                std::vector<uint32_t> same;
                for (uint32_t j : group.second)
                    if (v[i * 3] == v[j * 3] && v[i * 3 + 1] == v[j * 3 + 1] && v[i * 3 + 2] == v[j * 3 + 2])
                        same.push_back(j);
                if (same.size() < 2 || same[0] != i)
                    continue; // alone, or listed already from its first member
                groups.flat.push_back(static_cast<uint32_t>(same.size()));
                groups.flat.insert(groups.flat.end(), same.begin(), same.end());
            }
        }
        groups.vertexCount = n;
        groups.made = true;
    }
    std::vector<float> joined(normals, normals + n * 3);
    for (size_t g = 0; g < groups.flat.size();)
    {
        const uint32_t size = groups.flat[g];
        const uint32_t* members = &groups.flat[g + 1];
        g += 1 + size;
        for (uint32_t a = 0; a < size; a++)
        {
            const uint32_t i = members[a];
            if (i >= n)
                continue;
            float sum[3] = {0.0f, 0.0f, 0.0f};
            for (uint32_t b2 = 0; b2 < size; b2++)
            {
                const uint32_t j = members[b2];
                if (j >= n)
                    continue;
                const float d = normals[i * 3] * normals[j * 3] + normals[i * 3 + 1] * normals[j * 3 + 1] + normals[i * 3 + 2] * normals[j * 3 + 2];
                if (d > 0.866f)
                    for (int k = 0; k < 3; k++)
                        sum[k] += normals[j * 3 + k];
            }
            memcpy(&joined[i * 3], sum, sizeof(sum));
            unit(&joined[i * 3]);
        }
    }
    memcpy(normals, joined.data(), joined.size() * sizeof(float));
    return out;
}

    // one mesh's first normals (or after its triangles changed), for a worker
    struct Job
    {
        int meshId = 0;
        uint64_t vertexVersion = 0, indexVersion = 0;
        std::shared_ptr<const std::vector<float>> vertices;
        std::shared_ptr<const std::vector<uint32_t>> indices;
    };

    // empty both: it could not be made (no memory); the mesh stays without smooth normals for these vertices
    struct Result
    {
        int meshId = 0;
        uint64_t vertexVersion = 0, indexVersion = 0;
        std::vector<float> both;
        SeamGroups seams;
    };

    // a few threads (a quarter of the cores, at most three: the game's own threads, Unity's jobs and the micromaps' bake run
    // at the same time), started as the queue grows
    class Worker
    {
    public:
        ~Worker()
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
        void Submit(Job job)
        {
            {
                std::lock_guard<std::mutex> lock(mutex);
                bool replaced = false;
                for (Job& queued : queue)
                    if (queued.meshId == job.meshId)
                    {
                        queued = std::move(job);
                        replaced = true;
                        break;
                    }
                if (!replaced)
                    queue.push_back(std::move(job));
                if (workers.size() < Limit() && queue.size() + static_cast<size_t>(busy) > workers.size())
                    workers.emplace_back([this] { Run(); });
            }
            wake.notify_one();
        }

        // the finished ones (a later result for a mesh replaces an earlier one)
        void TakeResults(std::unordered_map<int, Result>& out)
        {
            std::lock_guard<std::mutex> lock(mutex);
            for (Result& r : done)
                out[r.meshId] = std::move(r);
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
        std::deque<Job> queue;
        std::vector<Result> done;
        std::vector<std::thread> workers;
        bool stopping = false;
        int busy = 0;

        static size_t Limit()
        {
            const unsigned cores = std::thread::hardware_concurrency();
            return static_cast<size_t>(std::min(3u, std::max(1u, cores / 4u)));
        }

        void Run()
        {
            for (;;)
            {
                Job job;
                {
                    std::unique_lock<std::mutex> lock(mutex);
                    wake.wait(lock, [this] { return stopping || !queue.empty(); });
                    if (stopping)
                        return;
                    job = std::move(queue.front());
                    queue.pop_front();
                    busy++;
                }
                Result result;
                result.meshId = job.meshId;
                result.vertexVersion = job.vertexVersion;
                result.indexVersion = job.indexVersion;
                try
                {
                    if (job.vertices && job.indices)
                        result.both = PositionsAndNormals(*job.vertices, *job.indices, &result.seams);
                }
                catch (...)
                {
                    result.both.clear();
                    result.seams = SeamGroups();
                }
                std::lock_guard<std::mutex> lock(mutex);
                done.push_back(std::move(result));
                busy--;
            }
        }
    };
}
