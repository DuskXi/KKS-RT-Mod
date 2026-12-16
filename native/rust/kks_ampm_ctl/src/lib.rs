//! kks_ampm_ctl: the host side of the adaptive MPM liquid's space-time dynamic grid, ported from the Python
//! reference (mucus/fused/relayout.py, mucus/adaptive/{controller,layout,particles}.py; MIT, the project's own code):
//!
//! * [`field`]: tile-field operators: neighbourhood min / max, octree from a requirement, 2:1 balance, box means,
//!   the engine's flat-tile mask;
//! * [`controller`]: the budget controller (importance, droplet / thin-feature caps, threshold tracking, the work
//!   budget's floor search) = `TorchController(fast=True)`;
//! * [`clock`]: when to relayout, the physics budget left, the fixed-cost calibration (`RelayoutClock`);
//! * [`particles`], [`resample`]: particle state, APIC spin algebra, split / merge / consolidation / dust absorption
//!   (`resample`, `resample_local`), leaf-aligned seeding.
//!
//! Pure std, no unsafe, single-threaded and deterministic. Meant to run on a background thread at each relayout.

pub mod clock;
pub mod controller;
pub mod field;
pub mod particles;
pub mod resample;

pub use clock::RelayoutClock;
pub use controller::{Controller, ControllerOptions, ControllerSpec, CtrlProfile, FloorInfo, UpdateInfo, WorkInfo, WorkModel};
pub use field::{balance_21, balance_21_dense, box_mean, flat_tiles, is_balanced, is_octree, nbr_max, nbr_min, octree_from_required,
                pool_min, Dims, Lev, NotConverged};
pub use particles::{Particles, Totals, M3, V3};
pub use resample::{absorb_tiny, bin_groups, conservation, consolidate_level, merge_groups, merge_level, nominal_d,
                   resample, resample_local, seed_box_levels, split_into, Conservation, ResampleParams, ResampleStats,
                   TileLayout};
