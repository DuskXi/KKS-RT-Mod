//! When to re-plan the layout (relayout.RelayoutClock, relayout.py:668-726). A relayout costs milliseconds whatever it
//! finds, so it runs never before `every_min` frames since the last one, then as soon as the liquid may have moved
//! `travel` leaves of its finest level (sum of max speed x frame time) or the caller forces it, at the latest after
//! `every_max` frames. `share` is the running relayout wall time per simulated second; the physics' work budget is what
//! is left of the real-time target after it. `observe` calibrates the fixed cost per substep from the measured physics
//! time (follows a slower machine at once, a faster one slowly).

#[derive(Clone, Debug, PartialEq)]
pub struct RelayoutClock {
    pub every_min: u32,
    pub every_max: u32,
    pub travel: f64,
    pub smooth: f64,
    pub rise: f64,
    pub fall: f64,
    pub w_meas: Option<f64>,
    pub frames: u32,
    pub moved: f64,
    pub sim: f64,
    pub share: f64,
    pub n: u64,
}

impl Default for RelayoutClock {
    /// The reference defaults (= the pour script's --relayout-every 3, --relayout-max 15, --relayout-travel 1).
    fn default() -> Self {
        RelayoutClock::new(3, 15, 1.0)
    }
}

impl RelayoutClock {
    pub fn new(every_min: u32, every_max: u32, travel: f64) -> Self {
        Self::with_rates(every_min, every_max, travel, 0.3, 0.5, 0.1)
    }

    pub fn with_rates(every_min: u32, every_max: u32, travel: f64, smooth: f64, rise: f64, fall: f64) -> Self {
        let every_min = every_min.max(1);
        RelayoutClock {
            every_min,
            every_max: every_max.max(every_min).max(1),
            travel,
            smooth,
            rise,
            fall,
            w_meas: None,
            frames: 0,
            moved: 0.0,
            sim: 0.0,
            share: 0.0,
            n: 0,
        }
    }

    /// Once per frame after the physics; true: relayout now (then call `done`). `leaf`: 4 h_min (the finest leaf's
    /// edge). Accumulates even when it returns false; only `done` resets.
    pub fn due(&mut self, vmax: f64, frame_dt: f64, leaf: f64, force: bool) -> bool {
        self.frames += 1;
        self.sim += frame_dt;
        self.moved += vmax * frame_dt;
        if self.frames < self.every_min {
            return false;
        }
        force || self.frames >= self.every_max || self.moved >= self.travel * leaf
    }

    /// What the next `due` with these values would say, without counting the frame (ours: the game's worker asks a chunk
    /// ahead, so that the chunk before a relayout carries the relayout's data and the relayout needs no round trip)
    pub fn would_be_due(&self, vmax: f64, frame_dt: f64, leaf: f64, force: bool) -> bool {
        let frames = self.frames + 1;
        if frames < self.every_min {
            return false;
        }
        force || frames >= self.every_max || self.moved + vmax * frame_dt >= self.travel * leaf
    }

    /// Once per frame: the physics took `wall_s` for `n_sub` substeps of `n_particles` particles.
    pub fn observe(&mut self, wall_s: f64, n_sub: u32, n_particles: usize, throughput: f64) {
        if n_sub == 0 || wall_s <= 0.0 {
            return;
        }
        let w = (wall_s / n_sub as f64 * throughput - n_particles as f64).max(0.0);
        match self.w_meas {
            None => self.w_meas = Some(w),
            Some(m) => {
                let r = if w > m { self.rise } else { self.fall };
                self.w_meas = Some(m + r * (w - m));
            }
        }
    }

    /// Fixed cost per substep for the work model: the measured one once there is a measurement (at least 1e3).
    pub fn w_sub(&self, default: f64) -> f64 {
        match self.w_meas {
            None => default,
            Some(m) => m.max(1.0e3),
        }
    }

    /// After a relayout that took `wall_s`.
    pub fn done(&mut self, wall_s: f64) {
        if self.sim > 0.0 {
            let cur = wall_s / self.sim;
            self.share = if self.n == 0 { cur } else { (1.0 - self.smooth) * self.share + self.smooth * cur };
        }
        self.n += 1;
        self.frames = 0;
        self.moved = 0.0;
        self.sim = 0.0;
    }

    /// Particle-step equivalents per simulated second left for the physics at the target real-time factor.
    pub fn physics_budget(&self, throughput: f64, realtime: f64) -> f64 {
        throughput * (1.0 / realtime - self.share).max(0.5 / realtime)
    }
}
