// KKS RT Bridge, 2026-12-12: the dump of a GPU hang (a lost device), written at once on the render thread by the native side
// itself: the game has crashed inside d3d11.dll after a few device resets, before the plugin could write anything. A folder
// hang_<time> in the dumps' folder (RTB_SetHangDumpFolder):
//   hang.txt          why the device went, Windows' removal data in full (every unfinished command list, operation by operation,
//                     with the marks: frame and pass), the page fault, the video memory, the state
//   frames.csv        the last 256 frames: what each was built from, which passes it traced (HangProbe.h)
//   tlas_<frame>.csv  the top levels of the frames in flight: every instance, its mesh, transform, mask, bottom level
//   records_<frame>.csv   their geometry records (what the hit shaders read)
//   constants_<frame>.bin their constants (FrameConstants, floats)
//   meshes.csv        every mesh held: sizes, buffers, when its bottom level was made and built
// The plugin adds the settings, the scene, the meshes' names, the last minute's metrics and the log (Diagnostics/Dumps.cs).
// Included by RTBridge.cpp inside its namespace, after Bridge and LogDeviceRemoved's needs.
#pragma once

    std::mutex g_hangMutex;
    std::wstring g_hangRoot;   // where the folders go; empty: no dumps
    std::wstring g_hangFolder; // the last one written
    int g_hangDumps = 0;       // this process
    constexpr int MaxHangDumps = 30;

    const char* BreadcrumbName(int op)
    {
        static const char* names[] = {"SetMarker", "BeginEvent", "EndEvent", "DrawInstanced", "DrawIndexedInstanced", "ExecuteIndirect", "Dispatch",
            "CopyBufferRegion", "CopyTextureRegion", "CopyResource", "CopyTiles", "ResolveSubresource", "ClearRenderTargetView",
            "ClearUnorderedAccessView", "ClearDepthStencilView", "ResourceBarrier", "ExecuteBundle", "Present", "ResolveQueryData",
            "BeginSubmission", "EndSubmission", "DecodeFrame", "ProcessFrames", "AtomicCopyBufferUINT", "AtomicCopyBufferUINT64",
            "ResolveSubresourceRegion", "WriteBufferImmediate", "DecodeFrame1", "SetProtectedResourceSession", "DecodeFrame2", "ProcessFrames1",
            "BuildRaytracingAccelerationStructure", "EmitRaytracingAccelerationStructurePostbuildInfo", "CopyRaytracingAccelerationStructure",
            "DispatchRays", "InitializeMetaCommand", "ExecuteMetaCommand", "EstimateMotion", "ResolveMotionVectorHeap", "SetPipelineState1",
            "InitializeExtensionCommand", "ExecuteExtensionCommand", "DispatchMesh", "EncodeFrame", "ResolveEncoderOutputMetadata", "Barrier",
            "BeginCommandList", "DispatchGraph", "SetProgram"};
        return op >= 0 && op < static_cast<int>(std::size(names)) ? names[op] : "?";
    }

    FILE* HangFile(const std::wstring& folder, const wchar_t* name, const wchar_t* mode = L"w")
    {
        FILE* f = nullptr;
        _wfopen_s(&f, (folder + L"\\" + name).c_str(), mode);
        return f;
    }

    std::string HangPath(const std::wstring& path) // for the log (UTF-8)
    {
        char text[1024] = {};
        WideCharToMultiByte(CP_UTF8, 0, path.c_str(), -1, text, sizeof(text) - 1, nullptr, nullptr);
        return text;
    }

    UINT64 AddressOf(const ComPtr<ID3D12Resource>& r)
    {
        return r ? r->GetGPUVirtualAddress() : 0;
    }

    void HangWriteRemoval(Bridge& b, FILE* f)
    {
        ComPtr<ID3D12DeviceRemovedExtendedData1> dred;
        if (FAILED(b.dev12.As(&dred)))
        {
            fprintf(f, "no extended removal data (the device has no ID3D12DeviceRemovedExtendedData1)\n");
            return;
        }
        D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT1 crumbs = {};
        if (SUCCEEDED(dred->GetAutoBreadcrumbsOutput1(&crumbs)))
        {
            int lists = 0, finished = 0;
            // the unfinished trace lists, oldest first, are the newest submitted frames: which note each one is, believed only
            // when the list holds as many marks as the frame put in it
            std::vector<const FrameNote*> submitted; // oldest first
            for (UINT k = std::min(g_frameNoteCount, FrameNotes); k-- > 0;)
            {
                const FrameNote& n = g_frameNotes[(g_frameNoteCount - 1 - k) % FrameNotes];
                if (n.fence != 0)
                    submitted.push_back(&n);
            }
            const auto isTrace = [](const D3D12_AUTO_BREADCRUMB_NODE1* node) {
                for (UINT i = 0; i < node->BreadcrumbCount; i++)
                    if (node->pCommandHistory[i] == D3D12_AUTO_BREADCRUMB_OP_DISPATCHRAYS)
                        return true;
                return false;
            };
            size_t waiting = 0;
            for (const D3D12_AUTO_BREADCRUMB_NODE1* node = crumbs.pHeadAutoBreadcrumbNode; node; node = node->pNext)
                if ((node->pLastBreadcrumbValue ? *node->pLastBreadcrumbValue : 0) < node->BreadcrumbCount && isTrace(node))
                    waiting++;
            for (const D3D12_AUTO_BREADCRUMB_NODE1* node = crumbs.pHeadAutoBreadcrumbNode; node; node = node->pNext)
            {
                const UINT done = node->pLastBreadcrumbValue ? *node->pLastBreadcrumbValue : 0;
                lists++;
                if (done >= node->BreadcrumbCount)
                {
                    finished++;
                    continue;
                }
                std::map<UINT, std::wstring> marks;
                for (UINT i = 0; i < node->BreadcrumbContextsCount && node->pBreadcrumbContexts; i++)
                    if (node->pBreadcrumbContexts[i].pContextString)
                        marks[node->pBreadcrumbContexts[i].BreadcrumbIndex] = node->pBreadcrumbContexts[i].pContextString;
                if (isTrace(node) && waiting > 0)
                {
                    const FrameNote* note = waiting <= submitted.size() ? submitted[submitted.size() - waiting] : nullptr;
                    waiting--;
                    std::vector<UINT> places;
                    for (UINT i = 0; i < node->BreadcrumbCount; i++)
                        if (node->pCommandHistory[i] == D3D12_AUTO_BREADCRUMB_OP_SETMARKER)
                            places.push_back(i);
                    if (marks.empty() && note && note->marks.size() == places.size())
                        for (size_t i = 0; i < places.size(); i++)
                            marks[places[i]] = L"frame " + std::to_wstring(note->frame) + L" " +
                                               std::wstring(note->marks[i], note->marks[i] + strlen(note->marks[i]));
                    else if (marks.empty())
                        fprintf(f, "\n(the next list: %zu marks in it, %zu noted for the frame it should be: not named)\n", places.size(),
                                note ? note->marks.size() : static_cast<size_t>(0));
                }
                const auto next = marks.upper_bound(done);
                fprintf(f, "\ncommand list %d: %u of %u operations done%s; the last mark before the unfinished one: %ls\n", lists, done,
                        node->BreadcrumbCount, done == 0 ? " (not begun)" : "", next == marks.begin() ? L"none" : std::prev(next)->second.c_str());
                for (UINT i = 0; i < node->BreadcrumbCount; i++)
                {
                    const auto mark = marks.find(i);
                    fprintf(f, "  %s %4u %s%s%ls\n", i == done ? ">>>" : i < done ? "  ." : "   ", i, BreadcrumbName(static_cast<int>(node->pCommandHistory[i])),
                            mark != marks.end() ? "  # " : "", mark != marks.end() ? mark->second.c_str() : L"");
                }
            }
            fprintf(f, "\n%d command lists known, %d finished (not listed)\n", lists, finished);
        }
        D3D12_DRED_PAGE_FAULT_OUTPUT1 fault = {};
        if (SUCCEEDED(dred->GetPageFaultAllocationOutput1(&fault)))
        {
            fprintf(f, "page fault: %s 0x%llX\n", fault.PageFaultVA ? "at" : "none reported,", static_cast<unsigned long long>(fault.PageFaultVA));
            for (int which = 0; which < 2; which++)
            {
                int n = 0;
                for (const D3D12_DRED_ALLOCATION_NODE1* node = which == 0 ? fault.pHeadExistingAllocationNode : fault.pHeadRecentFreedAllocationNode;
                     node && n < 64; node = node->pNext, n++)
                    fprintf(f, "  %s: %s (type %d)\n", which == 0 ? "there now" : "freed recently", node->ObjectNameA ? node->ObjectNameA : "unnamed",
                            static_cast<int>(node->AllocationType));
            }
        }
    }

    void HangWriteFrames(FILE* f)
    {
        fprintf(f, "frame,fence,ms_before,cpu_ms,plugin_frame,scene,triangle,shadows,occlusion,meshes_sent,meshes_held,instances,scene_instances,records,"
                   "lights,builds,refits,skinned,deferred_meshes,deferred_copies,garbage,upscaler,camera_x,camera_y,camera_z,tlas,passes\n");
        const double now = NowMs();
        const UINT n = std::min(g_frameNoteCount, FrameNotes);
        for (UINT k = n; k-- > 0;)
        {
            const FrameNote& a = g_frameNotes[(g_frameNoteCount - 1 - k) % FrameNotes];
            fprintf(f, "%u,%llu,%.1f,%.2f,%d,%d,%d,%d,%d,%u,%u,%u,%u,%u,%u,%d,%d,%d,%d,%d,%u,%d,%.4f,%.4f,%.4f,0x%llX,", a.frame,
                    static_cast<unsigned long long>(a.fence), now - a.at, a.cpuMs, a.work, a.sceneMode, a.triangle, a.shadows, a.occlusion, a.meshesSent,
                    a.meshesHeld, a.instances, a.sceneInstances, a.records, a.lights, a.builds, a.refits, a.skinned, a.deferredMeshes, a.deferredCopies,
                    a.garbage, a.upscaler, a.camera[0], a.camera[1], a.camera[2], static_cast<unsigned long long>(a.tlas));
            for (size_t i = 0; i < a.passes.size(); i++)
                fprintf(f, "%s%s", i ? "|" : "", a.passes[i]);
            fprintf(f, "\n");
        }
    }

    // the buffers of the frames in flight: the CPU's own mapped upload memory, still there when the device is not
    void HangWriteSlots(Bridge& b, const std::wstring& folder)
    {
        for (UINT s = 0; s < FrameSlots; s++)
        {
            const SlotNote& note = g_slotNotes[s];
            wchar_t name[64];
            if (note.instances > 0 && b.instanceData[s] && note.instances <= b.instanceCapacity[s])
            {
                swprintf(name, 64, L"tlas_%u.csv", note.frame);
                if (FILE* f = HangFile(folder, name))
                {
                    fprintf(f, "n,mesh,record,mask,hit_group,flags,blas,m00,m01,m02,m03,m10,m11,m12,m13,m20,m21,m22,m23\n");
                    for (UINT i = 0; i < note.instances; i++)
                    {
                        const D3D12_RAYTRACING_INSTANCE_DESC d = b.instanceData[s][i];
                        fprintf(f, "%u,%d,%u,0x%X,%u,0x%X,0x%llX", i, i < note.ids.size() ? note.ids[i] : 0, static_cast<unsigned>(d.InstanceID),
                                static_cast<unsigned>(d.InstanceMask), static_cast<unsigned>(d.InstanceContributionToHitGroupIndex),
                                static_cast<unsigned>(d.Flags), static_cast<unsigned long long>(d.AccelerationStructure));
                        for (int r = 0; r < 3; r++)
                            for (int c = 0; c < 4; c++)
                                fprintf(f, ",%.6g", d.Transform[r][c]);
                        fprintf(f, "\n");
                    }
                    fclose(f);
                }
            }
            if (note.records > 0 && b.recordData[s] && note.records <= b.recordCapacity[s])
            {
                swprintf(name, 64, L"records_%u.csv", note.frame);
                if (FILE* f = HangFile(folder, name))
                {
                    fprintf(f, "n,texture,mesh_slot,first_index,cutoff,alpha_scale,colour_texture,lightmap,kind,emission_texture,smoothness,metallic,"
                               "transmission,flags\n");
                    for (UINT i = 0; i < note.records; i++)
                    {
                        const GeometryRecord g = b.recordData[s][i];
                        fprintf(f, "%u,%d,%d,%u,%.4g,%.4g,%d,%d,0x%X,%d,%.4g,%.4g,%.4g,0x%X\n", i, static_cast<int>(g.texture), static_cast<int>(g.meshSlot),
                                g.firstIndex, g.cutoff, g.alphaScale, static_cast<int>(g.colorTexture), static_cast<int>(g.lightmap), g.kind,
                                static_cast<int>(g.emissionTexture), g.smoothness, g.metallic, g.transmission, g.flags);
                    }
                    fclose(f);
                }
            }
            // a frame that wrote no record: what its buffer still holds from an earlier one (what a hit would have read)
            if (note.instances > 0 && note.records == 0 && b.recordData[s] && b.recordCapacity[s] > 0)
            {
                swprintf(name, 64, L"stale_records_%u.csv", note.frame);
                if (FILE* f = HangFile(folder, name))
                {
                    fprintf(f, "n,texture,mesh_slot,first_index,kind,flags\n");
                    for (UINT i = 0; i < std::min(b.recordCapacity[s], 8u); i++)
                    {
                        const GeometryRecord g = b.recordData[s][i];
                        fprintf(f, "%u,%d,%d,%u,0x%X,0x%X\n", i, static_cast<int>(g.texture), static_cast<int>(g.meshSlot), g.firstIndex, g.kind, g.flags);
                    }
                    fclose(f);
                }
            }
            if (note.frame > 0 && b.constantsData[s])
            {
                swprintf(name, 64, L"constants_%u.bin", note.frame);
                if (FILE* f = HangFile(folder, name, L"wb"))
                {
                    const std::vector<unsigned char> copy(b.constantsData[s], b.constantsData[s] + sizeof(FrameConstants));
                    fwrite(copy.data(), 1, copy.size(), f);
                    fclose(f);
                }
            }
        }
    }

    void HangWriteMeshes(Bridge& b, FILE* f)
    {
        fprintf(f, "mesh,vertices,indices,descriptor_slot,blas,blas_bytes,blas_made_frame,blas_built_frame,built,refits,full_builds,skinned,"
                   "skin_waits,has_positions,micromaps\n");
        for (const auto& entry : b.meshes)
        {
            const GpuMesh& m = entry.second;
            fprintf(f, "%d,%u,%u,%d,0x%llX,%llu,%u,%u,%d,%d,%d,%d,%d,%d,%d\n", entry.first, m.builtVertexCount, m.indexCount, static_cast<int>(m.descriptorSlot),
                    static_cast<unsigned long long>(AddressOf(m.blas)), static_cast<unsigned long long>(m.blasCapacity), m.blasMadeFrame, m.blasBuiltFrame,
                    m.built, m.refits, m.fullBuilds, m.builtSkinned, m.skinWaitFrames, m.hasPositions, m.builtOmmKey != 0);
        }
    }

    void HangWrite(Bridge& b, const char* what, const std::wstring& folder)
    {
        FILE* f = HangFile(folder, L"hang.txt");
        if (!f)
        {
            Log("hang dump: %s could not be written", HangPath(folder).c_str());
            return;
        }
        const HRESULT reason = b.dev12 ? b.dev12->GetDeviceRemovedReason() : E_FAIL;
        fprintf(f, "stopped in: %s\ndevice removed reason: 0x%08X%s\nframe being recorded: %u, fence values given out: %llu\n", what,
                static_cast<unsigned>(reason), reason == S_OK ? " (the device is still there)" : reason == DXGI_ERROR_DEVICE_HUNG ? " (hung)" : "",
                b.frameIndex, static_cast<unsigned long long>(b.fenceValue));
        for (UINT s = 0; s < FrameSlots; s++)
            fprintf(f, "frame slot %u: frame %u, fence %llu, %u instances, %u records\n", s, g_slotNotes[s].frame, static_cast<unsigned long long>(b.slotFence[s]),
                    g_slotNotes[s].instances, g_slotNotes[s].records);
        fprintf(f, "meshes %zu, garbage waiting %zu, mesh slots free %zu, texture slots free %zu, depth %ux%u, half %ux%u\n", b.meshes.size(), b.garbage.size(),
                b.freeMeshSlots.size(), b.freeTextureSlots.size(), b.depthWidth, b.depthHeight, b.aoWidth, b.aoHeight);
        fprintf(f, "top level 0x%llX, scratch 0x%llX, triangle 0x%llX, badge 0x%llX\n", static_cast<unsigned long long>(AddressOf(b.tlas)),
                static_cast<unsigned long long>(AddressOf(b.tlasScratch)), static_cast<unsigned long long>(AddressOf(b.testBlas)),
                static_cast<unsigned long long>(AddressOf(b.pyramidBlas)));
        fprintf(f, "upscaler asked for %d, status %d\n", g_upscaleBackend.load(), g_upscaleStatus.load());
        {
            std::lock_guard<std::mutex> lock(g_memoryMutex);
            DXGI_QUERY_VIDEO_MEMORY_INFO local = {};
            if (g_memoryAdapter && SUCCEEDED(g_memoryAdapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local)))
                fprintf(f, "video memory: %.2f GB of a %.2f GB budget\n", local.CurrentUsage / 1073741824.0, local.Budget / 1073741824.0);
        }
        fflush(f);
        // the buffers before the removal data: should reading that fault, these are there already
        if (FILE* frames = HangFile(folder, L"frames.csv"))
        {
            HangWriteFrames(frames);
            fclose(frames);
        }
        HangWriteSlots(b, folder);
        if (FILE* meshes = HangFile(folder, L"meshes.csv"))
        {
            HangWriteMeshes(b, meshes);
            fclose(meshes);
        }
        if (b.dev12)
            HangWriteRemoval(b, f);
        fclose(f);
    }

    void HangDump(Bridge& b, const char* what)
    {
        std::wstring folder;
        {
            std::lock_guard<std::mutex> lock(g_hangMutex);
            g_hangFolder.clear();
            if (g_hangRoot.empty() || g_hangDumps >= MaxHangDumps)
                return;
            SYSTEMTIME t;
            GetLocalTime(&t);
            wchar_t name[64];
            swprintf(name, 64, L"\\hang_%04u%02u%02u_%02u%02u%02u", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
            CreateDirectoryW(g_hangRoot.c_str(), nullptr);
            folder = g_hangRoot + name;
            if (!CreateDirectoryW(folder.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS)
            {
                Log("hang dump: the folder could not be made (error %lu)", GetLastError());
                return;
            }
            g_hangDumps++;
            g_hangFolder = folder;
        }
        const double started = NowMs();
        HangWrite(b, what, folder);
        Log("hang dump written in %.0f ms: %s", NowMs() - started, HangPath(folder).c_str());
    }

    // the dump must never be what stops the recovery: a fault inside it ends the dump alone
    void GuardedHangDump(Bridge* b, const char* what)
    {
        __try
        {
            HangDump(*b, what);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            OutputDebugStringA("KKS RT Bridge: the hang dump faulted\n");
        }
    }
