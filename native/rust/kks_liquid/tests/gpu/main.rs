//! The liquid host's GPU checks with the debug layer, one after the other in one plain program: no test harness, so
//! nothing in it starts processes (the harness brings process spawning in, which made an anti-virus' cloud heuristic take
//! the program for a dropper). `cargo test` runs it; a failed check panics, and the exit code fails the run.
//! On WARP (Direct3D 12 in software, on the CPU: the graphics card is never touched) unless LIQUID_ADAPTER=hardware (the
//! graphics card) or =integrated (the integrated GPU: it needs inline ray tracing). Diagnostics: LIQUID_GBV=1 (GPU-based
//! validation), LIQUID_VEH=1 (CPU exceptions as raised: WARP's faults in the shaders it runs), LIQUID_TRACE (film.rs).
//!   floor: water from an emitter lands on a floor and stays there; no debug layer error; the ledger back to 0
//!   film: films on a vertical mesh run down, hang on skin, and too much of them becomes drops (particles)
//!   surface: the liquid's surface for Unity keeps the liquid's volume; its shadow rays find what is in a light's way
//!   puddle (asked for, on the graphics card): 30 mL of water on a floor is one puddle; two drops that touch become one
//!   incline (asked for): the attached layer's columns run as steady films of their own liquid (design section 59)
//!   ooze (asked for, on the graphics card): a slow ooze from inside a body clings to it (design section 60)
//!   drop (asked for): a weightless drop rings at Rayleigh's frequency, damps at Lamb's rate, ends round (section 63)
//!   gel (asked for): a drop with a gel's elastic network stays whole and gains no energy in flight (design section 62)
//!   scene (asked for, on the graphics card): an exported scene, a shot at it, drawn into 2560 x 1440 frames (section 69)

mod common;
mod crease;
mod drop;
mod edge;
mod film;
mod floor;
mod gel;
mod impact;
mod incline;
mod nozzle;
mod ooze;
mod puddle;
mod scene;
mod spread;
mod jet;
mod seam;
mod soak;
mod sweep;
mod body;
mod surface;
mod view;
mod ampm;
mod ampm_floor;
mod ampm_body;
mod ampm_ledge;
mod ampm_hires;
mod ampm_fene;

fn main() {
    // one after the other: there is one liquid system per process. LIQUID_ONLY=floor,film,surface: only those
    let only = std::env::var("LIQUID_ONLY").unwrap_or_default();
    let run = |name: &str| only.is_empty() || only.split(',').any(|s| s.trim() == name);
    if only.split(",").any(|s| s.trim() == "ampm") {
        println!("---- ampm");
        ampm::golden();
        ampm::invariants();
        ampm::production();
    }
    if only.split(",").any(|s| s.trim() == "ampm_solid") {
        println!("---- ampm_solid");
        ampm::solid_floor();
    }
    if only.split(",").any(|s| s.trim() == "ampm_body") {
        println!("---- ampm_body");
        ampm_body::ampm_body();
    }
    if only.split(",").any(|s| s.trim() == "ampm_ledge") {
        println!("---- ampm_ledge");
        ampm_ledge::ampm_ledge();
    }
    if only.split(",").any(|s| s.trim() == "ampm_hires") {
        println!("---- ampm_hires");
        ampm_hires::ampm_hires();
    }
    if only.split(",").any(|s| s.trim() == "ampm_fene") {
        println!("---- ampm_fene");
        ampm_fene::ampm_fene();
    }
    if only.split(",").any(|s| s.trim() == "ampm_floor") {
        println!("---- ampm_floor");
        ampm_floor::ampm_floor();
    }
    if run("floor") {
        println!("---- floor");
        floor::liquid_on_warp();
    }
    if run("film") {
        println!("---- film");
        film::films_run_down_and_hang();
    }
    if run("seam") {
        println!("---- seam");
        seam::film_stays_on_the_islands();
    }
    if run("nozzle") {
        println!("---- nozzle");
        nozzle::a_jet_from_inside_its_nozzle();
    }
    if run("pressed") {
        println!("---- pressed");
        nozzle::a_body_pressed_into_the_floor();
    }
    if run("soak") {
        println!("---- soak");
        soak::semen_stands_on_cotton();
    }
    if run("sweep") {
        println!("---- sweep");
        sweep::a_plate_through_a_falling_column();
    }
    if run("surface") {
        println!("---- surface");
        surface::surface_keeps_the_volume();
    }
    // heavy (tens of thousands of fine particles): only when asked for, on the graphics card (LIQUID_ADAPTER=hardware)
    if only.split(',').any(|s| s.trim() == "body") {
        println!("---- body");
        body::shot_at_a_body();
    }
    if only.split(',').any(|s| s.trim() == "puddle") {
        println!("---- puddle");
        puddle::puddles();
    }
    if only.split(',').any(|s| s.trim() == "semen") {
        println!("---- semen");
        body::semen_on_a_body();
    }
    if only.split(',').any(|s| s.trim() == "impact") {
        println!("---- impact");
        impact::a_jet_up_onto_a_slope();
    }
    if only.split(',').any(|s| s.trim() == "crease") {
        println!("---- crease");
        crease::semen_in_a_crease();
    }
    if only.split(',').any(|s| s.trim() == "jet") {
        println!("---- jet");
        jet::a_jet_breaks_up();
    }
    if only.split(',').any(|s| s.trim() == "spread") {
        println!("---- spread");
        spread::liquid_spreads_on_a_floor();
    }
    if only.split(',').any(|s| s.trim() == "drop") {
        println!("---- drop");
        drop::a_weightless_drop_rings();
    }
    if only.split(',').any(|s| s.trim() == "gel") {
        println!("---- gel");
        gel::a_gel_drop_stays_whole();
    }
    if only.split(',').any(|s| s.trim() == "ooze") {
        println!("---- ooze");
        ooze::a_slow_ooze_clings();
    }
    if only.split(',').any(|s| s.trim() == "incline") {
        println!("---- incline");
        incline::film_table_matches_its_profile();
        incline::films_on_an_incline();
    }
    if only.split(',').any(|s| s.trim() == "edge") {
        println!("---- edge");
        edge::a_lump_on_a_moving_edge();
    }
    if only.split(',').any(|s| s.trim() == "perf") {
        println!("---- perf");
        body::perf();
    }
    if only.split(',').any(|s| s.trim() == "scene") {
        println!("---- scene");
        scene::run();
    }
    let gbv = common::GBV_ERRORS.load(std::sync::atomic::Ordering::Relaxed);
    if gbv > 0 {
        println!("GPU-based validation: {gbv} messages (see [d3d12] above)");
    }
    println!("gpu checks passed");
}
