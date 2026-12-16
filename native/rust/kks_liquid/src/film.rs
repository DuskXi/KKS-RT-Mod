//! A liquid's steady film on a wall (design section 59). The attached layer's columns are films a few millimetres thick:
//! how fast one runs for the stress on its wall is fixed by its liquid's own law. Across a steady film of height H the shear
//! stress falls linearly from tau_w at the wall to 0 at its surface, so its velocity profile, and its mean speed, follow
//! from the law's shear rate at each stress (Rabinowitsch-Mooney, for a film):
//!
//!   u_mean = b g_w + H F(g_w),  F(g_w) = (1 / tau_w^2) integral_0^tau_w tau g(tau) dtau = g_w / 2 - J(g_w) / (2 tau_w^2),
//!   J(g) = integral_0^g tau(g')^2 dg',  g_w the wall's shear rate, tau_w = tau(g_w), b the Navier slip length.
//!
//! F depends on the law only, not on H: one table per liquid (shear rate -> wall stress, F) serves every column. For a
//! Newtonian liquid F = g_w / 3 and u_mean = tau_w (H + 3 b) / (3 mu): the Nusselt film the layer had. A yield-stress
//! liquid's film has a plug riding on a sheared layer under it (Buckingham-Reiner): where the layer took the yield stress
//! as a Coulomb friction on its mean speed, the plug's film ran 1.8 times too fast (Bingham, 20 degrees, 2 mm), semen's 4.
//!
//! The law is the shaders' (CrossViscosity + YieldViscosity): Cross mu_inf + (mu0 - mu_inf) / (1 + (K g)^n), plus
//! Papanastasiou's regularised yield stress tau_y (1 - e^(-m g)) / g, plus a gel's elastic network (design section 62) at
//! its steady state in shear: the upper-convected Maxwell stress G lambda g, capped at the network's breaking stress (a
//! column carries no stress tensor; reaching that steady state takes the network a few relaxation times).

use crate::state::LiquidType;

/// Papanastasiou's regularisation m (s): the shaders' YieldRegularisation
pub const YIELD_REGULARISATION: f64 = 100.0;
/// The table's wall shear rates: 10^FILM_FIRST .. 10^(FILM_FIRST + (FILM_ENTRIES - 1) / FILM_PER_DECADE) /s (1e-7 to 8e5),
/// twelve a decade. Just over a yield stress the stress hardly grows with the rate (tau_y + mu g: d ln tau / d ln g ~ 0.2), so
/// the rate read back from the stress magnifies the table's error five times: four a decade were 2.9 % off there, six 2.4,
/// twelve 0.6 (the error falls with the square of the spacing)
pub const FILM_ENTRIES: usize = 156;
pub const FILM_PER_DECADE: usize = 12;
pub const FILM_FIRST: f64 = -7.0;
/// Two entries (wall stress, F) a float4
pub const FILM_ROWS: usize = FILM_ENTRIES / 2;

/// A liquid's flow law as the shaders apply it
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Law {
    pub mu0: f64,
    pub mu_inf: f64,
    pub time: f64,
    pub exponent: f64,
    pub yield_stress: f64,
    pub network_viscosity: f64, // G lambda, Pa s (0: no network; a network that does not relax: 1e9)
    pub breaking_stress: f64,   // Pa (0: it never breaks)
}

impl Law {
    /// The law of a liquid type, clamped as the frame constants are (System::fill_types)
    pub fn of(t: &LiquidType) -> Law {
        Law {
            mu0: f64::from(t.mu0.max(1e-6)),
            mu_inf: f64::from(t.mu_inf.max(1e-6)),
            time: f64::from(t.shear_time.max(0.0)),
            exponent: f64::from(t.shear_exponent.clamp(0.0, 4.0)),
            yield_stress: f64::from(t.yield_stress.max(0.0)),
            network_viscosity: if t.shear_modulus > 0.0 {
                if t.relaxation_time > 0.0 { f64::from(t.shear_modulus) * f64::from(t.relaxation_time) } else { 1e9 }
            } else {
                0.0
            },
            breaking_stress: f64::from(t.breaking_stress.max(0.0)),
        }
    }

    /// The viscosity (Pa s) at shear rate g (1/s): the shaders' YieldViscosity
    pub fn viscosity(&self, g: f64) -> f64 {
        let cross = if self.time <= 0.0 {
            self.mu0
        } else {
            self.mu_inf + (self.mu0 - self.mu_inf) / (1.0 + (self.time * g).max(0.0).powf(self.exponent.max(1e-3)))
        };
        if self.yield_stress <= 0.0 {
            return cross;
        }
        let m = YIELD_REGULARISATION;
        let plastic = if g * m > 1e-3 { self.yield_stress * (1.0 - (-m * g).exp()) / g } else { self.yield_stress * m };
        cross + plastic
    }

    /// The shear stress (Pa) at shear rate g: the viscous one and the elastic network's in steady shear
    pub fn stress(&self, g: f64) -> f64 {
        let mut network = self.network_viscosity * g;
        if self.breaking_stress > 0.0 {
            network = network.min(self.breaking_stress);
        }
        self.viscosity(g) * g + network
    }

    /// The shear rate (1/s) at shear stress tau (Pa): bisection on the logarithm (the stress grows with the rate)
    pub fn rate(&self, tau: f64) -> f64 {
        if tau <= 0.0 {
            return 0.0;
        }
        let (mut lo, mut hi) = (-16.0f64, 9.0f64);
        for _ in 0..64 {
            let mid = 0.5 * (lo + hi);
            if self.stress(10f64.powf(mid)) < tau {
                lo = mid;
            } else {
                hi = mid;
            }
        }
        10f64.powf(0.5 * (lo + hi))
    }

    /// integral of tau(g)^2 dg from a to b: Simpson's rule on ln g
    fn stress_squared(&self, a: f64, b: f64) -> f64 {
        let n = 64;
        let (la, lb) = (a.ln(), b.ln());
        let step = (lb - la) / n as f64;
        let f = |l: f64| {
            let g = l.exp();
            let t = self.stress(g);
            t * t * g
        };
        let mut sum = f(la) + f(lb);
        for i in 1..n {
            sum += f(la + step * i as f64) * if i % 2 == 1 { 4.0 } else { 2.0 };
        }
        sum * step / 3.0
    }
}

/// The wall shear rate of table entry k
pub fn table_rate(k: usize) -> f64 {
    10f64.powf(FILM_FIRST + k as f64 / FILM_PER_DECADE as f64)
}

/// The law's film table: per entry k (wall shear rate table_rate(k)) its wall stress (Pa) and F (m/s per m of film),
/// two entries a row: (tau_2j, F_2j, tau_2j+1, F_2j+1)
pub fn table(law: &Law) -> [[f32; 4]; FILM_ROWS] {
    // J from three decades under the first entry, where the liquid is Newtonian at its viscosity there
    let mut g = 10f64.powf(FILM_FIRST - 3.0);
    let eta = law.stress(g) / g;
    let mut j = eta * eta * g * g * g / 3.0;
    let mut out = [[0.0f32; 4]; FILM_ROWS];
    let mut last = 0.0f64;
    for k in 0..FILM_ENTRIES {
        let next = table_rate(k);
        j += law.stress_squared(g, next);
        g = next;
        // the stress grows with the rate (a law whose stress fell would have no single steady film: kept level)
        let tau = law.stress(g).max(last * (1.0 + 1e-9));
        last = tau;
        let f = (g / 2.0 - j / (2.0 * tau * tau)).max(g * 1e-9);
        out[k / 2][(k % 2) * 2] = tau as f32;
        out[k / 2][(k % 2) * 2 + 1] = f as f32;
    }
    out
}

/// The law's table, made once (the frame's constants ask for every liquid's each frame)
pub fn table_cached(law: &Law) -> [[f32; 4]; FILM_ROWS] {
    static CACHE: std::sync::Mutex<Vec<(Law, [[f32; 4]; FILM_ROWS])>> = std::sync::Mutex::new(Vec::new());
    let mut cache = CACHE.lock().unwrap_or_else(|e| e.into_inner());
    if let Some((_, t)) = cache.iter().find(|(l, _)| l == law) {
        return *t;
    }
    let t = table(law);
    if cache.len() >= 64 {
        cache.remove(0);
    }
    cache.push((*law, t));
    t
}

/// Entry k of a table: (wall stress, F)
pub fn entry(t: &[[f32; 4]; FILM_ROWS], k: usize) -> (f64, f64) {
    let r = t[k / 2];
    if k % 2 == 0 { (f64::from(r[0]), f64::from(r[1])) } else { (f64::from(r[2]), f64::from(r[3])) }
}

/// The film's mean speed (m/s) and its derivative by the wall stress (m/s per Pa) from a table, as the shaders read it
/// (FilmSteady): height h (m), slip b (m), wall stress tau_w (Pa)
pub fn table_speed(t: &[[f32; 4]; FILM_ROWS], h: f64, slip: f64, tau_w: f64) -> (f64, f64) {
    let speed_at = |k: usize| -> (f64, f64) {
        let (tau, f) = entry(t, k);
        (tau, slip * table_rate(k) + h * f)
    };
    let (t0, u0) = speed_at(0);
    if tau_w <= t0 {
        // under the table: the liquid at rest is Newtonian (its stress grows in proportion to its rate)
        let d = u0 / t0.max(1e-30);
        return (d * tau_w.max(0.0), d);
    }
    let (mut lo, mut hi) = (0usize, FILM_ENTRIES - 1);
    if tau_w >= speed_at(hi).0 {
        lo = hi - 1;
    } else {
        while hi - lo > 1 {
            let mid = (lo + hi) / 2;
            if speed_at(mid).0 <= tau_w {
                lo = mid;
            } else {
                hi = mid;
            }
        }
    }
    let ((ta, ua), (tb, ub)) = (speed_at(lo), speed_at(hi));
    // a power law between the two entries (straight in log-log): u = ua (tau / ta)^s
    let s = (ub / ua).ln() / (tb / ta).ln();
    let speed = ua * (tau_w / ta).powf(s);
    (speed, s * speed / tau_w)
}

/// The film's mean speed (m/s) by integrating its velocity profile across the height (independent of the table: the
/// checks' reference): height h (m), slip b (m), wall stress tau_w (Pa)
pub fn mean_speed(law: &Law, h: f64, slip: f64, tau_w: f64) -> f64 {
    let n = 400;
    let dz = h / n as f64;
    let mut u = slip * law.rate(tau_w);
    let mut sum = 0.0;
    for i in 0..n {
        // the rate at the slice's middle (the stress falls linearly to 0 at the surface)
        let rate = law.rate(tau_w * (1.0 - (i as f64 + 0.5) / n as f64));
        sum += u + 0.5 * rate * dz;
        u += rate * dz;
    }
    sum / n as f64
}
