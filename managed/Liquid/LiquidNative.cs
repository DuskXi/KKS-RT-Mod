// KKS RT Bridge, the liquid line: the native liquid's exports (native/Liquid.h).
using System;
using System.Runtime.InteropServices;

namespace KKSRTBridge.Liquid
{
    internal static class LiquidNative
    {
        private const string Dll = "KKS_RTBridgeNative";

        // the GPU's counters (Liquid.hlsl), then substeps last frame, frames simulated, active
        internal const int CounterCount = 50;
        internal const int CAlive = 0, CEmitted = 1, CFree = 2, CAttached = 3, CPushed = 4, CInside = 5, CFloating = 6, CHits = 7,
            CAttachedNew = 8, CDetached = 9, CDied = 10, CMaxCell = 11, CDropped = 12, CCrossings = 13, CFastest = 14, CSource = 15,
            CDetachEdge = 16, CDetachPulled = 17, CDetachInside = 18, CTrailColumns = 19, CTrailNl = 20, CFilmGone = 21, CHandedOver = 22, CFreeTouching = 23,
            CDepositColumns = 24, CDepositRecedes = 25, CDepositResidue = 26, CDepositHeightUm = 27, CDepositSpeedMm = 28, CDepositTrailNl = 29,
            CDepositUnplaced = 30,
            CVolumeNl = 31, CDiedNl = 32, CFilmNl = 33, CSoakedNl = 34, CResidueNl = 35, CEvaporatedNl = 36,
            // (design section 48) where columns landed this frame: bodies and faces, characters' other parts, the room; the
            // fastest surface under an attached column (mm/s, raw) and its mesh (CSurfaceMesh)
            CLandBody = 37, CLandParts = 38, CLandRoom = 39, CSurfaceFastest = 40,
            // landed on a record flagged passed through (none should), on one the tables do not know; an example mesh (renderer
            // id) landed on in the room and among characters' other parts
            CLandPassed = 41, CLandUnknown = 42, CLandRoomMesh = 43, CLandPartsMesh = 44,
            // (design section 55) closed meshes taken as solid that the liquid's rays do not meet, and one of them
            CSolidUnseen = 45, CSolidUnseenMesh = 46,
            // (design section 60) columns that lost their surface; columns on a character's surface carried with it (its last
            // positions known) or left where they were (not known)
            CDetachLost = 47, CCarried = 48, CUncarried = 49,
            CSubsteps = CounterCount, CFrames = CounterCount + 1, CActive = CounterCount + 2, CBusy = CounterCount + 3, CVideoKB = CounterCount + 4,
            CSystemKB = CounterCount + 5, CFineAlive = CounterCount + 6, CFineSubsteps = CounterCount + 7, CTurbidType = CounterCount + 8,
            CSimTicks = CounterCount + 9, // the simulated time so far, 0.1 ms ticks (31 bits, wrapping)
            // the volume ledger, microlitres (design section 41): emitted so far, now in particles / films / soaked up /
            // dry residue, evaporated so far, lost so far (died, not emitted for want of room, films gone with the atlas)
            CVolEmitted = CounterCount + 10, CVolParticles = CounterCount + 11, CVolFilm = CounterCount + 12,
            CVolSoaked = CounterCount + 13, CVolResidue = CounterCount + 14, CVolEvaporated = CounterCount + 15,
            CVolLost = CounterCount + 16, CSurfaceMesh = CounterCount + 17;
        // and the times (ms): total, frame start, sort, solve, collisions, viscosity, debug, the wetness atlas, the fine layer
        internal const int StatCount = CounterCount + 18, MsCount = 13;
        internal const int MaxEmitters = 16, MaxBoxes = 8, MaxTypes = 16, MaxProfiles = 32;

        // [0] on, [1] capacity, [2] spacing (m), [3] substeps per second, [4] most substeps a frame, [5] solver iterations,
        // [6] viscosity iterations, [7] debug points (0 off, 1 by state, 2 by liquid type, + 4 the hidden ones too), [8] inside test length (m), [9] frames a contact is kept, [10] kill radius (m),
        // [11] kill height (m), [12] constraint relaxation, [13] Jacobi omega, [14] verify, [15] VRAM tier (0 high, 1 medium, 2 low),
        // [16] the wetness atlas on
        [DllImport(Dll)] internal static extern void RTB_LiquidSettings(float[] values, int count);
        // [0] density, [1] mu0, [2] mu-infinity, [3] Cross K, [4] Cross n, [5] surface tension, [6 - 9] unused,
        // [10 - 12] debug colour, [13] film channel (0 clear, 1 turbid), [14] evaporation (um/s),
        // [15] spacing (mm), [16] yield stress (Pa), [17] solids (non-volatile volume fraction)
        [DllImport(Dll)] internal static extern void RTB_LiquidSetType(int index, float[] values, int count);
        // [0] advancing angle (degrees), [1] receding, [2] capacity (L/m2), [3] sorptivity (mm/sqrt s), [4] dry rate (um/s), [5] porosity,
        // [6] spread anisotropy, [7] slip length (um)
        [DllImport(Dll)] internal static extern void RTB_LiquidSetWetting(int index, float[] values, int count);
        [DllImport(Dll)] internal static extern void RTB_LiquidSetMesh(int meshId, int flags, int profile);
        [DllImport(Dll)] internal static extern void RTB_LiquidSetMeshDensity(int meshId, float cover, float scale);
        // (2026-11-17) the meshes whose pose this frame is a jump, not motion (every frame; count 0: none)
        [DllImport(Dll)] internal static extern void RTB_LiquidSurfaceJumps(int[] meshIds, int count);
        [DllImport(Dll)] internal static extern int RTB_LiquidMeshRecords(int meshId);
        // diagnostics: the flags the native side holds for a mesh (bit 0 closed, bit 1 passed through), -1 none
        [DllImport(Dll)] internal static extern int RTB_LiquidMeshFlags(int meshId);
        // (design section 54) a picture of the liquid's world: asked for, read back when ready (RGBA8 texels, top row first;
        // 1 written, 0 not yet, -2 the array too small: its size given), the records it showed (8 ints each)
        [DllImport(Dll)] internal static extern int RTB_LiquidWorldRequest(float cx, float cy, float cz, float extent, float room, int cell);
        [DllImport(Dll)] internal static extern int RTB_LiquidWorldResult(out int width, out int height, [Out] uint[] texels, int capacity);
        [DllImport(Dll)] internal static extern int RTB_LiquidWorldRecords([Out] int[] records, int capacity); // records of it last frame (0: no collisions)
        [DllImport(Dll)] internal static extern void RTB_LiquidSetMaterial(int materialId, int profile);
        // emitters: 16 floats each (id, type, position, direction, rate L/s, speed m/s, spread degrees, velocity, 2 unused);
        // boxes: 6 floats each (min, max)
        [DllImport(Dll)] internal static extern int RTB_LiquidCommit(int frame, double time, int emitterCount, float[] emitters, int boxCount, float[] boxes);
        [DllImport(Dll)] internal static extern void RTB_LiquidClear();
        // (2026-11-18) everything back to a scene just entered: the clear's particles, the wetness atlas, the ledger, the clocks
        [DllImport(Dll)] internal static extern void RTB_LiquidReset();
        [DllImport(Dll)] internal static extern int RTB_LiquidGetStats(int[] counts, int countCapacity, float[] ms, int msCapacity);
        [DllImport(Dll)] internal static extern IntPtr RTB_LiquidGetDebugView(out int width, out int height);
        // P2: lights 0 - 3 for the liquid surface's shadow rays (12 floats each); the surface's two views and their size
        [DllImport(Dll)] internal static extern void RTB_LiquidLights(float[] values, int count);
        [DllImport(Dll)] internal static extern IntPtr RTB_LiquidGetSurface(out IntPtr second, out int width, out int height);
        // P1, the wetness atlas
        [DllImport(Dll)] internal static extern int RTB_LiquidDepositSurface(int meshId, float u0, float v0, float u1, float v1, float clearMicrometres,
                                                                             float turbidMicrometres);
        [DllImport(Dll)] internal static extern IntPtr RTB_LiquidGetAtlas(out int width, out int height, out int encoding, out int generation);
        // the liquid of each atlas texel's films (the atlas' size): R8G8_UNORM, the clear film's liquid type + 1 and the turbid
        // film's (x 255), 0 none; IntPtr.Zero while there is none (design section 50)
        [DllImport(Dll)] internal static extern IntPtr RTB_LiquidGetAtlasTypes();
        [DllImport(Dll)] internal static extern int RTB_LiquidGetRects(int[] ids, float[] st4, int[] uvSets, int capacity);
    }
}
