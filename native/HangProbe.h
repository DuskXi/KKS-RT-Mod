// KKS RT Bridge, 2026-12-12 (a probe for the hangs, dumped by itself, so a hang that really comes can be looked
// into): what the bridge did in its last frames, kept while it runs (render thread only, a few hundred bytes a frame) and
// written out by HangDump.h when the device is lost. The hang of 2026-11-13 - 12-12 took a month to find because the log could
// not say what the hung frame's rays could meet; here every frame says it. Included by RTBridge.cpp inside its namespace.
#pragma once

    struct FrameNote
    {
        UINT frame = 0;
        UINT64 fence = 0;        // the fence value its submission signals (0: never submitted)
        double at = 0.0;         // ms, NowMs
        double cpuMs = 0.0;      // recording and submission
        int work = -1;           // the plugin's frame
        bool sceneMode = false, triangle = false, shadows = false, occlusion = false;
        UINT meshesSent = 0, meshesHeld = 0, instances = 0, sceneInstances = 0, records = 0, lights = 0;
        int builds = 0, refits = 0, skinned = 0, deferredMeshes = 0, deferredCopies = 0;
        UINT garbage = 0;
        int upscaler = 0;
        float camera[3] = {};
        UINT64 tlas = 0;
        std::vector<const char*> passes; // the ray dispatches in order
        std::vector<const char*> marks;  // every mark in its command list in order (MarkList)
    };
    constexpr UINT FrameNotes = 256;
    FrameNote g_frameNotes[FrameNotes];
    UINT g_frameNoteCount = 0;
    // per frame slot: which frame its instance, record and constant buffers hold, and whose each instance is
    struct SlotNote
    {
        UINT frame = 0, instances = 0, records = 0;
        std::vector<int> ids;
    };
    SlotNote g_slotNotes[FrameSlots];

    FrameNote& NewFrameNote(UINT frame, int work)
    {
        FrameNote& n = g_frameNotes[g_frameNoteCount++ % FrameNotes];
        std::vector<const char*> passes, marks;
        passes.swap(n.passes); // their memory used again
        marks.swap(n.marks);
        passes.clear();
        marks.clear();
        n = FrameNote();
        n.passes.swap(passes);
        n.marks.swap(marks);
        n.frame = frame;
        n.work = work;
        n.at = NowMs();
        return n;
    }

    FrameNote* CurrentFrameNote()
    {
        return g_frameNoteCount > 0 ? &g_frameNotes[(g_frameNoteCount - 1) % FrameNotes] : nullptr;
    }

    void ForgetFrameNotes() // a new bridge counts its frames from 0 again
    {
        g_frameNoteCount = 0;
        for (SlotNote& s : g_slotNotes)
            s = SlotNote();
    }

    // a named mark in the command list, so the device-removed data says which frame and which pass did not finish. Windows gives
    // each mark's place back but, on this machine, not its text (DRED's breadcrumb contexts came back empty, 2026-12-12): the
    // frame's own list of its marks, in order, names them (HangDump.h)
    std::vector<const char*> g_traceMarks; // of the trace list being recorded; its frame's note takes them when it is submitted
    void MarkList(ID3D12GraphicsCommandList* list, UINT frame, const char* what)
    {
        wchar_t text[64];
        const int n = swprintf(text, 64, L"frame %u %hs", frame, what);
        if (n > 0)
            list->SetMarker(0, text, static_cast<UINT>((n + 1) * sizeof(wchar_t))); // 0: a UTF-16 string
    }
