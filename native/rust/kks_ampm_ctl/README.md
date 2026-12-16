# kks_ampm_ctl

Host side of the adaptive MPM liquid's space-time dynamic grid, in pure Rust (std only, no `unsafe`, single-threaded,
deterministic): the budget controller that decides each finest tile's level, the particle split / merge that follows
a new layout, and the relayout clock. Ported from the Python reference (the user's own code, MIT) in
`<笔记目录>/liquid_offline/ampm_ref/src/ampm_d3d12/reference`; the spec is `05_动态网格控制器与重采样.md`, the frame loop
`06_帧循环与场景.md`, the production parameters `08_参数与验收.md` §3.

Tile fields are flat `Vec`s over `ntiles = [nx, ny, nz]` finest tiles (4 x 4 x 4 level-0 cells each), index
`(tx * ny + ty) * nz + tz` (numpy C order). Level fields are `i32` in the API (`i8` inside).

## What maps to what

| Rust | Reference |
|---|---|
| `field::nbr_min`, `nbr_max`, `pool_min` | `mucus/fused/relayout.py:35-74` (`_min3`, `nbr_min`, `nbr_max`, `pool_min`) |
| `field::octree_from_required`, `balance_21` (block-sparse rounds), `balance_21_dense` | `relayout.py:77-105` (= `mucus/adaptive/layout.py:120-138`) |
| `field::is_octree`, `is_balanced` | `mucus/adaptive/layout.py:141-146` |
| `field::box_mean`, `box_mean_replicate` | `relayout.py:108-110`, `relayout.py:294` |
| `field::flat_tiles` | `mucus/fused/ampm.py:371-390` (`AMPM._flat_tiles`) |
| `ControllerSpec` (`new` = defaults, `pour()` = budget 60,000 + hard pins) | `mucus/adaptive/controller.py:34-47`, `scripts/ampm_pour.py:224` |
| `WorkModel` (`new` = defaults, `pour()` = the pour script's) | `relayout.py:114-144`, `ampm_pour.py:221-223` |
| `ControllerOptions` (`pour()`: drop_cells 4, relax_pins, keep_fine) | `TorchController.__init__` `relayout.py:151-214`, `ampm_pour.py:224-226` |
| `Controller::tile_stats` | `relayout.py:220-237` |
| `Controller` importance / droplet caps (private) | `relayout.py:239-303` |
| `Controller` layouts, estimates, work, quality, deficit, threshold search (private) | `relayout.py:305-481` |
| `Controller::update_from`, `update_stats`, `update` | `relayout.py:483-602`, `348-357`, `339-346` |
| `Controller::work_of_layout` | `relayout.py:359-383` (single rate) |
| `Controller::take_profile` (`CtrlProfile`) | (new: where an update's time went) |
| `RelayoutClock` | `relayout.py:668-726` |
| `particles::{spin, skew, solve_w, respin, default_m2}`, `Particles`, `Particles::make`, `totals` | `mucus/adaptive/particles.py` |
| `TileLayout` | `relayout.py:733-786` |
| `nominal_d`, `split_into`, `bin_groups`, `merge_groups` | `relayout.py:811-881` |
| `merge_level`, `absorb_tiny` (+ nearest host), `consolidate_level` | `relayout.py:884-967` |
| `resample`, `resample_local`, `ResampleParams`, `ResampleStats` | `relayout.py:970-1029` |
| `conservation` | the `check=True` statistics of `relayout.py:977-1010` |
| `seed_box_levels` | `relayout.py:1033-1061` |

Production configuration (pour, `08` §3): `Controller::pour(h0, K, ntiles, Some(&pin), WorkModel::pour(7e7, 1.2, c, 30.0, K))`
(fast controller, float32, `floor_every` 8, `theta_step` 1/16), `RelayoutClock::default()` (3 / 15 frames, travel 1),
`resample_local(p, &lay, 2, 0.5)` each relayout and `resample(p, &lay, ResampleParams::default())` every 10th. Per
relayout, as `ampm_pour.py:340-346` does: `ctrl.work.budget = clock.physics_budget(throughput, realtime)`,
`ctrl.work.w_sub = clock.w_sub(ctrl.work.w_sub)`; release the nozzle pins with `ctrl.set_pins(None)` when the pour
ends; pass `info.keep_fine` to `TileLayout::new` and to the engine's tile statistics.

## Deviations

* Only the FAST controller (`TorchController(fast=True)`, what both scripts run) is ported; not the float64 reference
  mode, not multirate (`WorkModel::multirate` must be false), not flight (`flight_zones`, `resample_grounded`'s
  balls), not `warm_up` (nothing to warm up). `update_from` with no work model (particle budget only) and the general
  work test (`w_node != 0`) are ported.
* Float32 elementwise operations follow torch's CPU roundings exactly (scalar operands rounded to float32 first,
  `1 / x` as reciprocal, `x ** 3` as `x * x * x`, avg_pool3d's summation order x-outer / z-inner); the fixtures check
  importance, fill, depth, caps, layouts bit for bit. Three known differences, all below the decisions' resolution:
  `log2` and `pow(., 1/3)` are correctly rounded here (torch uses MKL / SLEEF: a last-bit difference on ~0.1 % / ~2 % of
  the inputs; they only matter when a value sits within one float32 ulp of an integer level); sums are accumulated in
  double where torch uses its float32 cascade sum (~1e-7 relative), which can flip a budget test only when a layout's
  estimate or cost lies within that of the limit.
* Detached-drop labels are `i32` (the reference keeps them in float32, exact up to 2^24 tiles). `drop_diameter()` is
  computed on liquid tiles only (the reference also fills the empty tiles with the diameter of 1e-30 m^3).
* `quality` uses a radix selection on the float32 bit pattern instead of a full sort (same value). `nearest_host`
  searches the 27 bins with a sorted key array like the reference (`torch.searchsorted`), ties by host index.
* Same results, less work (all checked against the fixtures): the 2:1 balance runs the reference's Jacobi rounds
  block-sparse (blocks aligned to multiples of 2^K; a round recomputes only blocks next to a block that changed in the
  previous round, and skips uniform blocks whose neighbours are at most one level finer; `balance_21_dense` is the
  literal iteration, the timing check compares both on 1M-tile fields); the threshold -> levels step visits only the
  liquid tiles and the empty tiles within `air_margin` of them; the detached-drop label sweeps run on the liquid's
  bounding box grown by one tile; the surface distance is a BFS limited to the reference's max(ntiles) + 1 sweeps.
* The resampling stages compact the particle arrays in place (`Particles::retain`) instead of selecting and
  concatenating copies; the order of the particles is the reference's.
* Resampling 3x3 algebra (matrix products, `solve_w`, the inverse of the merge's second moment) is written out with
  partial-pivoting elimination; torch uses LAPACK / MKL. Results agree to ~1e-15 relative (fixtures: 1e-12 normalized
  for x, v, m, V0, J; 1e-10 for C, D, W, M2, aux).
* `ControllerSpec::air_margin` is a `usize` radius; pins are levels (`-1` none) instead of a float tensor.

Reference behaviour kept on purpose (05 §17.1 and a few more): hysteresis can go below the floor; the tracked search
takes `hi` without testing it; the theta cache key ignores `ok` vs `ok_finer`; the work model's dt looks at liquid
tiles only; small pools count as drops; `update_stats` / `update` estimate kappa with the PREVIOUS update's caps and the
NEW particle counts; in fast mode the budget test computes dt in double while the candidate cost (`work`, the
over-slack limit, the "far under budget" test) uses torch's float32 `work_of`, so a layout can pass the test and report
a cost above the budget by ~1e-7 relative.

## Checks

The fixtures come from the reference itself: `<笔记目录>/liquid_offline/ampm_ref/ctl_scripts/gen_fixtures.py` (numpy + torch,
CPU, one thread; never writes into `reference/`) writes `<笔记目录>/liquid_offline/ampm_ref/ctl_fixtures/*.kctf`:

    set PYTHONDONTWRITEBYTECODE=1
    %APPDATA%\uv\python\cpython-3.11.11-windows-x86_64-none\python.exe -I ctl_scripts\gen_fixtures.py ^
        src\ampm_d3d12\reference ctl_fixtures                             (numpy 2.3.5, torch 2.9.1+cpu; ~1 min, 85 MB)
    ...\python.exe -I ctl_scripts\show_fixture.py ctl_fixtures\ctrl_pour.kctf      (per-step summary of a scenario)

The check program (`tests/fixtures/main.rs`, `harness = false`: a plain `main`, no test harness) compares:

* `fields`: octree, 2:1 balance, flat tiles, `is_octree` / `is_balanced`, neighbourhood min / max, both box means and
  `pool_min` bit for bit on 18 fields (K 0..4);
* `clock`: 300 frames of `observe` / `due` / `done` / `w_sub` / `physics_budget`;
* `seed`: `seed_box_levels` bit for bit;
* `resample`: 9 cases (full and local, K 2 and 3, two materials, gel aux, keep_fine, consolidation, dust, a split /
  merge round trip): counts, statistics, every field, conservation at `08` §4.3 (dm < 1e-9 M, dP < 1e-9 + 1e-7 M,
  dV < 1e-9 V) and at the reference test's own thresholds (1e-12, angular momentum 1e-11);
* `ctrl`: five controller scenarios replayed step by step (`pour`: the pour script's controller over 45 relayouts with
  pins released, budget cuts and recoveries; `dam`: the ladder's, K 4; `nowork`; `drops`: general work test; `particles`:
  `update` from particles): layouts, keep_fine, importance, fill, depth, caps, drop / thin masks, evaluations per
  update, thresholds (exact), floors and their candidates, estimate / kappa / cost (1e-5 relative), every layout an
  octree with 2:1 balance;
* `timing`: the pour configuration on 1,048,576 tiles (K 4; an adversarial scene with 300 drops scattered over the
  whole tank, and a dam break), the phase profile (`Controller::take_profile`), sparse vs dense 2:1 balance, and the
  resampling of the seeded particles (gel aux 20).

Result (2026-11-13, laptop, single thread, below normal priority while other builds ran): 3125 checks, 0 failed. All
97 controller updates give the reference's layouts, keep_fine masks, importance (bit for bit), caps, thresholds (exact
doubles), layout-evaluation counts and floor decisions; log2 importance differs in the last bit on ~70 tile updates
without effect. Resampling: positions etc. within 1.4e-16, C / D / W / M2 / aux within 4e-13 (normalized), dm / M and
dV / V < 1e-14, dL / L < 3e-15.

| 1,048,576 tiles, K 4 | first update (full floor search) | later updates (median / max) |
|---|---|---|
| 205k liquid tiles, drops all over the tank, pinned nozzle | 580 ms (54 layout evaluations) | 78 / 103 ms (importance 35, layouts 28, the rest 15) |
| dam break, 170k liquid tiles | 91 ms | 45 / 64 ms |
| empty tank (first plan, pins only) | 27 ms | |

Pour fixture (6,144 tiles): 0.7 ms per update. `flat_tiles` at 1M tiles 11 ms. Resampling 54k particles (gel aux) onto
the next 1M-tile layout: `resample_local` 9-15 ms (17k misplaced: 1.5k splits, 2k merges), full `resample` 11-18 ms,
`resample_local` with nothing to do 0.4-0.8 ms.

Build and run (Kaspersky flags fresh test executables: build sparingly, run a copy from `obj\check`, below normal
priority):

    cd native/rust
    cargo test --release --offline --locked -p kks_ampm_ctl --no-run
    copy ..\..\obj\rust\release\deps\fixtures-*.exe ..\..\obj\check\ampm_ctl_fixtures.exe
    start /belownormal /wait /b ..\..\obj\check\ampm_ctl_fixtures.exe     (AMPM_CTL_ONLY=ctrl,resample: a subset;
                                                                           AMPM_CTL_FIXTURES: another fixture folder)
