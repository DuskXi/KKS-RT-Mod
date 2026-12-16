//! Compiles native/Liquid.hlsl with dxc, one DXIL blob per kernel (cs_6_5, the same arguments build.ps1 used for the C++
//! host), embedded through $OUT_DIR/shaders.rs.
//!
//! dxc must be the bridge's own: build.ps1 hands its choice over in KKS_DXC (the newest Windows SDK whose x64 folder has
//! dxc.exe and dxil.dll: dxil.dll signs the DXIL, and D3D12 refuses unsigned shaders). Run on its own (cargo test), this
//! looks for the same one the same way, and fails when there is none. Never a dxc from PATH.

use std::path::{Path, PathBuf};
use std::process::Command;

/// In the order of system::Kernel (keep in step).
const KERNELS: [&str; 78] = [
    "LiquidFrameBegin",
    "LiquidFrameStart",
    "LiquidClearCells",
    "LiquidEmit",
    "LiquidPredict",
    "LiquidScanBlocks",
    "LiquidScanSums",
    "LiquidScanAdd",
    "LiquidScatter",
    "LiquidLambda",
    "LiquidDelta",
    "LiquidFinish",
    "LiquidDensity",
    "LiquidForces",
    "LiquidViscosity",
    "LiquidApply",
    "LiquidDebugClear",
    "LiquidDebugSplat",
    "LiquidDebugResolve",
    "LiquidWorldView",
    "LiquidWorldSplat",
    "LiquidSolidProbe",
    "LiquidDepositClear",
    "LiquidDepositWeights",
    "LiquidDeposit",
    "LiquidDepositApply",
    "LiquidHandover",
    "LiquidSurfaceDeposit",
    "LiquidAtlasUpdate",
    "LiquidAtlasClear",
    "LiquidAtlasGutter",
    "LiquidWalls",
    "LiquidTileWetClear",
    "LiquidTileList",
    "LiquidFilmArgs",
    "LiquidFilmLoad",
    "LiquidFilmPressure",
    "LiquidFilmFaces",
    "LiquidFilmLimit",
    "LiquidFilmApply",
    "LiquidFilmStore",
    "LiquidFilmDropSum",
    "LiquidFilmDrops",
    "LiquidFilmSeams",
    "LiquidSpawn",
    "LiquidSpawnDone",
    // P2: the liquid's surface
    "LiquidSurfaceClear",
    "LiquidSurfaceSplat",
    "LiquidSurfaceResolve",
    "LiquidSurfaceFilter",
    "LiquidSurfaceShade",
    // section 18: the attached layer's forces
    "LiquidLayer",
    // section 22: its capillary pressure
    "LiquidLayerCurvature",
    // section 64: the surface tension
    "LiquidSurfaceTension",
    // section 75: the MPM solver (LiquidMpm.hlsli)
    "MpmReset",
    "MpmEpoch",
    "MpmMark",
    "MpmDilate",
    "MpmAlloc",
    "MpmLists",
    "MpmSolid",
    "MpmClear",
    "MpmP2G",
    "MpmGridVelocity",
    "MpmFractionExtend",
    "MpmFractionGradient",
    "MpmNormals",
    "MpmGridForce",
    "MpmG2P",
    "MpmEmit",
    "MpmArgs",
    "MpmFilm",
    // section 85: AMPM's part in the bridge's frame (LiquidAmpmBridge.hlsli)
    "LiquidAmpmBrickClear",
    "LiquidAmpmBricks",
    "LiquidAmpmSplat",
    "LiquidAmpmLeftovers",
    "LiquidAmpmLeftoversDone",
    "LiquidAmpmMotionProbe",
];

/// (design section 85) AMPM, the adaptive MPM (native/LiquidAmpm.hlsl), in the order of ampm::K (keep in step)
const AMPM_KERNELS: [&str; 57] = [
    "AmpmPrep",
    "AmpmTouch",
    "AmpmJbarDeposit",
    "AmpmMask",
    "AmpmJbNode",
    "AmpmPJbar",
    "AmpmP2G",
    "AmpmPush",
    "AmpmGrid",
    "AmpmPull",
    "AmpmPushRhs",
    "AmpmFree",
    "AmpmPull3",
    "AmpmCellOp",
    "AmpmPush3",
    "AmpmR0",
    "AmpmPcgNode",
    "AmpmFinish",
    "AmpmG2P",
    "AmpmClearPool",
    "AmpmClearMasks",
    "AmpmClearCounters",
    "AmpmMaxSpeed",
    "AmpmLoad",
    "AmpmDeactivate",
    "AmpmExport",
    "AmpmCopyIn",
    "AmpmCopyOut",
    "AmpmSortClear",
    "AmpmSortCount",
    "AmpmScanLocal",
    "AmpmScanSums",
    "AmpmScanAdd",
    "AmpmSortScatter",
    "AmpmReqReset",
    "AmpmReqZero",
    "AmpmReqMark",
    "AmpmReqDilate",
    "AmpmSnapshot",
    "AmpmSnapshotHeader",
    "AmpmTileStatsClear",
    "AmpmTileStats",
    "AmpmReqEmit",
    // ours (2026-11-14): the indirect dispatches' arguments
    "AmpmArgs",
    // ours (2026-11-17): the FENE-P polymer's step alone (its unit test)
    "AmpmFeneProbe",
    // ours (2026-11-17): the sparse nodes made slaves of their neighbours (B)
    "AmpmSlaveMark",
    "AmpmSlaveMove",
    "AmpmSlaveTree",
    "AmpmMomSum",
    "AmpmMomFix",
    "AmpmSlaveClaim",
    "AmpmSlaveDecide",
    "AmpmPInit",
    "AmpmPScatter",
    "AmpmPNode",
    "AmpmPDiv",
    "AmpmPUpdate",
];

/// P1b: the geometry map's rasterization (a graphics pipeline): (entry, profile, the generated constant's name)
const RASTER: [(&str, &str, &str); 2] = [("LiquidGeomVS", "vs_6_5", "GEOM_VS"), ("LiquidGeomPS", "ps_6_5", "GEOM_PS")];

fn find_dxc() -> PathBuf {
    if let Some(p) = std::env::var_os("KKS_DXC") {
        let dxc = PathBuf::from(p);
        let signer = dxc.with_file_name("dxil.dll");
        if !dxc.is_file() || !signer.is_file() {
            panic!("KKS_DXC = {}: no dxc.exe with dxil.dll next to it", dxc.display());
        }
        return dxc;
    }
    // as build.ps1: the newest SDK version folder (by name) whose x64 folder has both
    let root = Path::new(r"C:\Program Files (x86)\Windows Kits\10\bin");
    let mut versions: Vec<PathBuf> = std::fs::read_dir(root).map(|d| d.flatten().map(|e| e.path()).filter(|p| p.is_dir()).collect()).unwrap_or_default();
    versions.sort();
    for v in versions.iter().rev() {
        let dxc = v.join("x64").join("dxc.exe");
        if dxc.is_file() && v.join("x64").join("dxil.dll").is_file() {
            return dxc;
        }
    }
    panic!("no Windows SDK with dxc.exe and dxil.dll under {} (build.ps1 sets KKS_DXC; a dxc from PATH is not used)", root.display());
}

/// The test programs carry version information like any Windows program (the Windows SDK's rc.exe, next to dxc); linked
/// into the tests only (the static library's DLL gets its own from the bridge's build)
fn version_resource(out: &Path, dxc: &Path) {
    let rc = dxc.with_file_name("rc.exe");
    if !rc.is_file() {
        println!("cargo:warning=no rc.exe next to {}: the test programs have no version information", dxc.display());
        return;
    }
    let version = std::env::var("CARGO_PKG_VERSION").unwrap_or_else(|_| "0.0.0".into());
    let numbers: Vec<u32> = version.split('.').map(|n| n.parse().unwrap_or(0)).chain(std::iter::repeat(0)).take(4).collect();
    let comma = numbers.iter().map(|n| n.to_string()).collect::<Vec<_>>().join(",");
    let text = format!(
        "1 VERSIONINFO\nFILEVERSION {comma}\nPRODUCTVERSION {comma}\nFILEOS 0x40004\nFILETYPE 0x1\nBEGIN\n  BLOCK \"StringFileInfo\"\n  BEGIN\n    \
         BLOCK \"040904B0\"\n    BEGIN\n      VALUE \"CompanyName\", \"KKS RT Bridge\"\n      VALUE \"ProductName\", \"KKS RT Bridge\"\n      \
         VALUE \"FileDescription\", \"KKS RT Bridge liquid host: checks on WARP (development only)\"\n      VALUE \"FileVersion\", \"{version}\"\n      \
         VALUE \"ProductVersion\", \"{version}\"\n      VALUE \"LegalCopyright\", \"MIT License\"\n    END\n  END\n  BLOCK \"VarFileInfo\"\n  BEGIN\n    \
         VALUE \"Translation\", 0x409, 1200\n  END\nEND\n"
    );
    let source = out.join("tests.rc");
    let res = out.join("tests.res");
    std::fs::write(&source, text).unwrap();
    match Command::new(&rc).arg("/nologo").arg("/fo").arg(&res).arg(&source).output() {
        Ok(o) if o.status.success() => println!("cargo:rustc-link-arg-tests={}", res.display()),
        Ok(o) => println!("cargo:warning=rc.exe failed: {}", String::from_utf8_lossy(&o.stdout).trim()),
        Err(e) => println!("cargo:warning=could not run rc.exe: {e}"),
    }
}

fn main() {
    let manifest = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").unwrap());
    let source = manifest.join("../../Liquid.hlsl").canonicalize().expect("native/Liquid.hlsl");
    // without the verbatim prefix canonicalize gives (\\?\C:\...): dxc finds no #include next to such a path
    let source = PathBuf::from(source.to_string_lossy().trim_start_matches(r"\\?\").to_string());
    let out = PathBuf::from(std::env::var("OUT_DIR").unwrap());
    println!("cargo:rerun-if-changed={}", source.display());
    println!("cargo:rerun-if-changed={}", source.with_file_name("LiquidMpm.hlsli").display());
    println!("cargo:rerun-if-changed={}", source.with_file_name("LiquidAmpmBridge.hlsli").display());
    let ampm = source.with_file_name("LiquidAmpm.hlsl");
    println!("cargo:rerun-if-changed={}", ampm.display());
    println!("cargo:rerun-if-changed={}", source.with_file_name("LiquidAmpmCommon.hlsli").display());
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-env-changed=KKS_DXC");
    let dxc = find_dxc();
    version_resource(&out, &dxc);
    // the shaders in parallel (dxc is single-threaded; one by one they take most of a minute)
    let jobs: Vec<(&str, &str, &PathBuf)> = KERNELS
        .iter()
        .map(|k| (*k, "cs_6_5", &source))
        .chain(RASTER.iter().map(|r| (r.0, r.1, &source)))
        .chain(AMPM_KERNELS.iter().map(|k| (*k, "cs_6_6", &ampm)))
        .collect();
    let mut results: Vec<(String, Result<PathBuf, String>)> = std::thread::scope(|scope| {
        let handles: Vec<_> = jobs
            .iter()
            .map(|&(kernel, profile, source)| {
                let (dxc, out) = (&dxc, &out);
                scope.spawn(move || {
                    let file = out.join(format!("{kernel}.dxil"));
                    let result = Command::new(dxc)
                        .args(["-T", profile, "-E", kernel, "-O3", "-WX"])
                        .arg("-Fo")
                        .arg(&file)
                        .arg(source)
                        .output();
                    let r = match result {
                        Ok(o) if o.status.success() => Ok(file),
                        Ok(o) => Err(format!("{}{}", String::from_utf8_lossy(&o.stdout), String::from_utf8_lossy(&o.stderr))),
                        Err(e) => Err(format!("could not run {}: {e}", dxc.display())),
                    };
                    (kernel.to_string(), r)
                })
            })
            .collect();
        handles.into_iter().map(|h| h.join().unwrap()).collect()
    });
    let ampm_results = results.split_off(KERNELS.len() + RASTER.len());
    let raster = results.split_off(KERNELS.len());
    let mut rs = String::from("// generated by build.rs from native/Liquid.hlsl and native/LiquidAmpm.hlsl\n");
    rs.push_str(&format!("pub const AMPM_KERNELS: [&str; {}] = {:?};\n", AMPM_KERNELS.len(), AMPM_KERNELS));
    rs.push_str(&format!("pub static AMPM_BLOBS: [&[u8]; {}] = [\n", AMPM_KERNELS.len()));
    for (kernel, r) in ampm_results {
        match r {
            Ok(file) => rs.push_str(&format!("    include_bytes!({:?}),\n", file.to_string_lossy())),
            Err(e) => panic!("dxc failed for {kernel}:\n{e}"),
        }
    }
    rs.push_str("];\n");
    for ((name, r), (_, _, constant)) in raster.into_iter().zip(RASTER) {
        match r {
            Ok(file) => rs.push_str(&format!("pub static {constant}: &[u8] = include_bytes!({:?});\n", file.to_string_lossy())),
            Err(e) => panic!("dxc failed for {name}:\n{e}"),
        }
    }
    rs.push_str(&format!("pub const KERNELS: [&str; {}] = {:?};\n", KERNELS.len(), KERNELS));
    rs.push_str(&format!("pub static BLOBS: [&[u8]; {}] = [\n", KERNELS.len()));
    for (kernel, r) in results {
        match r {
            Ok(file) => rs.push_str(&format!("    include_bytes!({:?}),\n", file.to_string_lossy())),
            Err(e) => panic!("dxc failed for {kernel}:\n{e}"),
        }
    }
    rs.push_str("];\n");
    std::fs::write(out.join("shaders.rs"), rs).unwrap();
}
