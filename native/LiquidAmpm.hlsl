// KKS RT Bridge, the liquid line: AMPM's passes (design section 85), one entry point per top-level loop of the reference's
// substep (mucus/fused/ampm.py, _substep_k / _cg_iter / _clear_k; the line numbers in the comments are that file's).
// Common definitions: LiquidAmpmCommon.hlsli. Every node pass: thread q of the grid-stride loop is node q & 63 of list
// entry q >> 6 (its slot); every particle pass runs to n_pad (whole 64-thread groups: the wave sums need every lane).

#include "LiquidAmpmCommon.hlsli"

// ================================================================ material and surface stress (ampm.py:1043-1148)
void GelReturn(float3x3 E, float G, float ty, float eta_p, float Jm, float dt, out float3x3 En, out float3x3 kirch, out float dgam)
{
    float3x3 ed = E - Trace(E) / 3.0f * Ident();
    float r_tr = sqrt(FrobSq(ed));
    dgam = 0.0f;
    float r_c = min(r_tr, sqrt(0.95f * Jm));
    float r = r_c;
    float g0 = 1.0f / (1.0f - r_c * r_c / Jm);
    if (2.0f * G * r_c * g0 > SQRT2 * ty)
    {
        float lo = 0.0f, hi = r_c;
        r = min(SQRT2 * ty / (2.0f * G), r_c);
        [unroll] for (int it = 0; it < 14; it++)
        {
            float gg = 1.0f / (1.0f - r * r / Jm);
            float hf = 2.0f * G * r * gg - SQRT2 * ty - 2.0f * eta_p * (r_c - r) / dt;
            float dh = 2.0f * G * (gg + 2.0f * r * r * gg * gg / Jm) + 2.0f * eta_p / dt;
            if (hf > 0.0f)
                hi = r;
            else
                lo = r;
            float rn = r - hf / dh;
            if (rn <= lo || rn >= hi)
                rn = 0.5f * (lo + hi);
            r = rn;
        }
        dgam = r_c - r;
    }
    En = ed * (r / max(r_tr, 1e-20f));
    float gg2 = 1.0f / (1.0f - r * r / Jm);
    kirch = 2.0f * G * gg2 * En;
}

// ours (2026-11-17, item (B)): a FENE-P polymer beside the solvent and the gel network - the dissolved and loosely
// bound proteins' extensional resistance, which holds a stretched thread and keeps an impact from shattering into droplets.
// Its conformation c (the identity at rest) is stretched by the velocity gradient over the step (upper-convected, the APIC C
// as the gel's strains take it) and relaxes towards rest over lambda against the springs' finite extensibility, Peterlin's
// closure f = 1 / (1 - tr c / L^2) (Bird, Dotson & Johnson 1980). Its Cauchy stress eta_p / lambda (f c - a I), a = 1 / (1 -
// 3 / L^2): none at rest. The relaxation implicit in c and in f together: f at the relaxed state, whose trace T solves
// T (1 + s / (1 - T / L^2)) = tr cs + 3 s a (s = dt / lambda; increasing in T on [0, L^2): one root, below L^2 whatever the
// stretch), a quadratic - T^2 / L^2 - T (1 + s + B / L^2) + B = 0, B the right side - in closed form. Stable whatever dt /
// lambda (the liquefied liquid's lambda is milliseconds, a step about one), and the stress and its f at the same state:
// (2026-11-17, its unit test) f taken at the stretched state before the relaxation, near the springs' limit (Wi 10, L^2
// 100) the steady extensional viscosity came out 28 % low - f = 1 / (1 - tr c / L^2) changes by a third for 2 % of tr c.
// Returns the stress; the new conformation in cn. The stress goes into the momentum explicitly, so its stiffness has a step
// limit of its own (FeneWave2, the step rule's)
float3x3 FeneStep(float3x3 c, float3x3 L, float dt, out float3x3 cn)
{
    float3x3 Id = Ident();
    float lam = max(s_fene.x, 1e-7f), etap = s_fene.y, L2 = max(s_fene.z, 3.5f);
    float a = 1.0f / (1.0f - 3.0f / L2);
    float3x3 F = Id + dt * L;
    float3x3 cs = mul(F, mul(c, transpose(F)));
    float s = dt / lam;
    float B = max(Trace(cs), 0.0f) + 3.0f * s * a;
    float q = 1.0f + s + B / L2;
    float T = 2.0f * B / (q + sqrt(max(q * q - 4.0f * B / L2, 0.0f)));
    float f = 1.0f / max(1.0f - T / L2, 1e-6f);
    cn = (cs + (s * a) * Id) / (1.0f + s * f);
    return (etap / lam) * (f * cn - a * Id);
}

// ours (2026-11-17): the polymer's tangent wave speed squared at conformation c (m^2/s^2, density rho): its stress's response
// to a strain, G (2 f T + 2 f^2 T^2 / L^2) (G = eta_p / lambda, T = tr c for c's largest eigenvalue; the stretch's own term
// and the Peterlin factor's, d f = f^2 d tr c / L^2) over rho - an elastic wave the explicit stress must not outrun: the
// step rule takes it with the particles' speed (Ampm::polymer_wave_from). The lambda sweep (2026-11-17): at 0.5 mm the
// hanging drop at lambda 50 ms blew up at f 6.5, tr c 0.85 L^2 - a tangent of 2e4 Pa, 4.5 m/s, a third of a cell a step at
// 158 us where 0.3 is the most; putting the tangent in the implicit viscosity instead blew up sooner (the cell-averaged
// viscosity leaves the modes the particle stress drives)
float FeneWave2(float3x3 c, float rho)
{
    float lam = max(s_fene.x, 1e-7f), L2 = max(s_fene.z, 3.5f);
    float T = max(Trace(c), 0.0f);
    float f = 1.0f / max(1.0f - T / L2, 1e-6f);
    return (s_fene.y / lam) * (2.0f * f * T + 2.0f * f * f * T * T / L2) / max(rho, 1.0f);
}

// Kirchhoff stress of particle p beyond pressure and solvent viscosity, and its Cross viscosity; advances Er, En, xi
float3x3 ParticleStress(uint p, int e, float h, float3 xp, int3 base, float3 fx, float3 w[3], float3x3 C, float J, float dt, out float mu)
{
    float3x3 Id = Ident();
    float3x3 tau = (float3x3)0;
    mu = s_phys.y;
    if (Flag(F_MAT))
    {
        float3x3 D = 0.5f * (C + transpose(C));
        float3x3 Dd = D - Trace(D) / 3.0f * Id;
        float3x3 Wk = 0.5f * (C - transpose(C));
        float gdot = sqrt(2.0f * FrobSq(Dd));
        mu = s_mat0.y + (s_mat0.x - s_mat0.y) / (1.0f + pow(max(s_mat0.z * gdot, 0.0f), s_mat0.w));
        float csv = PL(P_CSV, p);
        if (Flag(F_GELR) && csv > 0.0f)
        {
            float3x3 Er = PL9(P_ER, p);
            Er = Er + dt * (Dd + mul(Wk, Er) - mul(Er, Wk));
            float3x3 t_r;
            float dg_r;
            GelReturn(Er, s_mat1.y * csv, s_mat1.x * csv, s_mat1.z, s_mat2.z, dt, Er, t_r, dg_r);
            PS9(P_ER, p, Er);
            tau += t_r;
        }
        if (Flag(F_GELN))
        {
            float xi = PL(P_XI, p);
            float xn = xi;
            float3x3 En = PL9(P_EN, p);
            bool had = csv * xi > 1e-6f;
            if (had)
            {
                En = En + dt * (Dd + mul(Wk, En) - mul(En, Wk));
                if (Flag(F_LAMN))
                    En = En / (1.0f + dt / s_mat3.x);
                float ty = max(s_mat1.w - s_mat1.x, 0.0f) * csv * pow(xi, s_mat2.y);
                float3x3 t_n;
                float dg_n;
                GelReturn(En, s_mat2.x * csv * xi, ty, s_mat1.z, s_mat2.z, dt, En, t_n, dg_n);
                tau += t_n;
                xn = xi * exp(-s_mat2.w * dg_n);
            }
            // ours (2026-11-18: it looked like something thinner than semen; s_mat3.w = t_coag > 0): the network
            // forms - semen leaves as a liquid and sets to a gel on the skin within seconds (its coagulation; the rule pack's
            // coagulationTime), where the reference's particles are born with 0.8 of a whole network that the landing's shear
            // breaks for good (xi only fell): what was left ran off any slope as a liquid of 0.02 - 0.1 Pa s with under 1 Pa
            // of yield. d xi / dt = (1 - xi) / t_coag beside the damage: flowing, it stays a liquid; at rest it sets, and
            // sets again after it was sheared. The bonds that form are unstrained: the network's mean elastic strain falls
            // by the share they add
            if (s_mat3.w > 0.0f)
            {
                float xg = min(xn + dt * (1.0f - xn) / s_mat3.w, 1.0f);
                if (xg > 0.0f)
                    En *= xn / xg;
                xn = xg;
            }
            if (had || s_mat3.w > 0.0f)
            {
                PS9(P_EN, p, En);
                PS(P_XI, p, xn);
            }
        }
    }
    if (Flag(F_FENE))
    {
        float3x3 cn;
        float3x3 tp = FeneStep(PL6(P_CPOL, p), C, dt, cn);
        PS6(P_CPOL, p, cn);
        tau += J * tp;
    }
    if (Flag(F_CSS) && !Flag(F_CSSG))
    {
        float sc = 0.0f, ws = 0.0f;
        float cv[27];
        [unroll] for (int o = 0; o < 27; o++)
        {
            int3 oo = Off27(o);
            cv[o] = GL(Ref(e, base + oo + PAD), G_C);
            if (cv[o] >= 0.0f)
            {
                float wt = W27(w, oo);
                sc += wt * cv[o];
                ws += wt;
            }
        }
        float cm = sc / max(ws, 1e-6f);
        float3 dw[3];
        dw[0] = fx - 1.5f;
        dw[1] = -2.0f * (fx - 1.0f);
        dw[2] = fx - 0.5f;
        float3 gcp = 0;
        [unroll] for (int o2 = 0; o2 < 27; o2++)
        {
            int3 oo = Off27(o2);
            float c_ = cv[o2] < 0.0f ? cm : cv[o2];
            gcp += c_ * float3(dw[oo.x].x * w[oo.y].y * w[oo.z].z, w[oo.x].x * dw[oo.y].y * w[oo.z].z, w[oo.x].x * w[oo.y].y * dw[oo.z].z);
        }
        gcp /= h;
        float gate = 1.0f;
        if (s_st.w > s_st.z)
            gate = saturate((cm - s_st.z) / (s_st.w - s_st.z));
        if (Flag(F_CONTACT))
        {
            float hw = s_wall.y * h;
            [unroll] for (int a = 0; a < 3; a++)
            {
                float d_ = min(xp[a], s_hi[a] - xp[a]);
                if (d_ < hw)
                {
                    float dl = 2.0f / hw * (1.0f - max(d_, 0.0f) / hw);
                    float3x3 Pn = Id;
                    Pn[a][a] = 0.0f;
                    tau += gate * J * (-s_st.x * s_wall.x * dl) * Pn;
                }
            }
            if (Flag(F_SOLIDS))
            {
                // ours: the same layer on a solid, its normal for the face's, its surface's contact cosine
                float3 n;
                float cosw;
                float d_ = SolidPhi(xp, n, cosw);
                if (d_ < hw)
                {
                    float dl = 2.0f / hw * (1.0f - max(d_, 0.0f) / hw);
                    tau += gate * J * (-s_st.x * cosw * dl) * (Id - Outer(n, n));
                }
            }
        }
        float gn = length(gcp);
        if (gn > 1e-3f / h)
        {
            float3 nh = gcp / gn;
            tau += gate * J * s_st.y * gn * (Id - Outer(nh, nh));
        }
    }
    return tau;
}

// ================================================================ J-bar helpers (ampm.py:1318-1433)
float Bcdf(float t)
{
    float F = 0.0f;
    if (t >= 1.5f)
        F = 1.0f;
    else if (t >= 0.5f)
        F = 1.0f - (1.5f - t) * (1.5f - t) * (1.5f - t) / 6.0f;
    else if (t >= -0.5f)
        F = 1.0f / 6.0f + 0.75f * (t + 0.5f) - (t * t * t + 0.125f) / 3.0f;
    else if (t > -1.5f)
        F = (t + 1.5f) * (t + 1.5f) * (t + 1.5f) / 6.0f;
    return F;
}

// (J ratio, reference-volume fraction, colour) of the DOF node; -1: no evidence
void JbVals(int k, int3 I, out float r, out float f, out float c_)
{
    NodeRef n = Ref(k, I);
    float a_ = GLX(n, X_JV);
    float b_ = GLX(n, X_J0);
    r = b_ > 0.0f ? a_ / b_ : 1.0f;
    f = -1.0f;
    c_ = -1.0f;
    if (Flag(F_JD) || Flag(F_CSS))
    {
        float hk = Hk(k);
        float vref = GLX(n, X_JF);
        if (vref > 0.1f * hk * hk * hk)
        {
            f = b_ / vref;
            c_ = min(a_ / vref, 1.0f);
        }
    }
}

// jbs: the J-bar's volume rescale jb[0] / jb[1] (read by the caller where every lane is active)
float PJ(uint p, uint do_jb, float jbs)
{
    float J = 1.0f + PL(P_JM1, p);
    if (Flag(F_JBAR) && do_jb == 1)
    {
        J = J * jbs;
        if (Flag(F_JD))
        {
            float tg = PL(P_JDT, p);
            if (tg >= 0.0f)
                J = J * (1.0f - s_jbar.y) + tg;
        }
        PS(P_JM1, p, J - 1.0f);
    }
    return J;
}

float3x3 SecondMoment(int e, int3 base, float3 w[3])
{
    float h = Hk(e);
    float sh = 0.0f;
    [unroll] for (int o = 0; o < 27; o++)
    {
        int3 oo = Off27(o);
        if (GLI(Ref(e, base + oo + PAD), G_ACT) == 0)
            sh += W27(w, oo);
    }
    return 0.25f * h * h * (1.0f + 3.0f * sh) * Ident();
}

// ================================================================ semi-implicit cells (ampm.py:1174-1316)
static const int3 CORN8[8] = { int3(0, 0, 0), int3(0, 0, 1), int3(0, 1, 0), int3(0, 1, 1), int3(1, 0, 0), int3(1, 0, 1), int3(1, 1, 0), int3(1, 1, 1) };

float3 Sgn8(int c) { return (float3)(2 * CORN8[c] - 1); }

// the derivative of corner c's trilinear basis at Gauss point q (q = 4 xi + 2 yi + zi over (GP0, GP1))
float3 DN8(int q, int c)
{
    float x = (q & 4) ? GP1 : GP0;
    float y = (q & 2) ? GP1 : GP0;
    float z = (q & 1) ? GP1 : GP0;
    int3 a = CORN8[c];
    float bx = a.x ? x : 1.0f - x, by = a.y ? y : 1.0f - y, bz = a.z ? z : 1.0f - z;
    float sx = a.x ? 1.0f : -1.0f, sy = a.y ? 1.0f : -1.0f, sz = a.z ? 1.0f : -1.0f;
    return float3(sx * by * bz, bx * sy * bz, bx * by * sz);
}

void CellRhs(int k, int3 I, NodeRef n, float dt)
{
    float W = GLX(n, X_CW);
    if (W > 0.0f)
    {
        float inv_h = 1.0f / Hk(k);
        float Jc = W / max(GLX(n, X_CV0), 1e-30f);
        // (F_PRESS) the pressure is the projection's (AmpmPInit ...): no bulk term, no equation of state here
        float wK = Flag(F_PRESS) ? 0.0f : dt * dt * s_phys.x * Jc * W;
        float wmu = dt * s_phys.y * W;
        if (Flag(F_MAT))
            wmu = dt * GLX(n, X_CMU);
        float wp_ = Flag(F_PRESS) ? 0.0f : GLX(n, X_CP);
        float ds = (wK * 0.0625f + 2.0f * wmu * VISC_DIAG) * inv_h * inv_h;
        [unroll] for (int c = 0; c < 8; c++)
        {
            NodeRef nc = Ref(k, I + CORN8[c]);
            GAX3(nc, X_FP, (wp_ * 0.25f * inv_h) * Sgn8(c));
            GAX3(nc, X_DG, float3(ds, ds, ds));
        }
    }
}

// ================================================================ ours (2026-11-18, F_CSSG): the surface tension on the grid
// The reference's surface stress gamma |grad c| (I - n n^T) and its Young wall layer are sampled on the particles: only the
// part of the interface's band (the colour's fall from 1 to 0, some three cells wide) that lies inside the liquid counts
// (st_calib 1.8 makes up for the half outside a deep liquid). Where the liquid is thinner than a cell or two - every
// puddle's rim - what the particles catch of it falls with the thickness squared, the Young layer's push only with the
// thickness: the rim creeps out for ever, and the liquid ends as a film about 0.3 of a cell thick (a 0.49 mL drop at rest,
// the unmodified reference: 0.29 mm at 1 mm cells, 0.19 mm at 0.5 mm, where a puddle of 2.8 mm stands; the finer the
// grid, the thinner). Here the same stress integrated over all of space, the air's side of the band too: at each cell's
// centre grad c from its 8 corner colours (the trilinear gradient: the cells' own, as their pressure's), the stress, and
// its divergence to the corners, f_j = -V sigma grad N_j. Across any section of a surface the tension then sums to
// gamma times the colour's whole fall - gamma for a liquid a cell or two deep, whatever its particles cover, and a film
// thinner than that pulls itself back in rather than out. The Young layer: -gamma cos(theta) delta(d) (I - n n^T) times
// the cell's colour (the wall wetted there) within young_h cells of a wall - its divergence at the contact line gamma
// cos(theta) outwards, the surface's gamma inwards: the rim's whole balance gamma (1 - cos theta) at any resolution.
// A corner with no evidence of its colour (-1: inside a solid) takes the cell's mean (no gradient through a wall).
// Gathered by the node from its 8 cells (the 27 colours round it): no cell is left out where its own node is not listed.
// a cell's Young force (its centre d off a wall of normal wn, the colour's gradient g there) for its corner c: an equal
// share for each corner the wall leaves free (a cell and more off it; the wall's plane through the cell), none for a held one
float3 YoungShare(int c, float3 g, float3 wn, float d, float h, float hw, float cosw)
{
    if (dot(Sgn8(c), wn) * 0.5f * h + d < h)
        return 0; // this corner is the wall's
    float nfree = 0.0f;
    [unroll] for (int j = 0; j < 8; j++)
        nfree += dot(Sgn8(j), wn) * 0.5f * h + d >= h ? 1.0f : 0.0f;
    float dl = 2.0f / hw * (1.0f - max(d, 0.0f) / hw);
    float3 gt = g - wn * dot(g, wn);
    return (-s_st.x * cosw * dl * h * h * h / nfree) * gt;
}

float3 CssNode(int k, int3 I)
{
    float h = Hk(k);
    float cv[27];
    float lo = 2.0f, hi_ = -2.0f;
    [unroll] for (int o = 0; o < 27; o++)
    {
        cv[o] = GL(Ref(k, I + Off27(o) - 1), G_C);
        lo = min(lo, cv[o]);
        hi_ = max(hi_, cv[o]);
    }
    if (hi_ - lo < 1e-4f)
        return 0; // the same colour all round: a uniform stress, no force
    float3x3 Id = Ident();
    float3 f = 0;
    [loop] for (int c = 0; c < 8; c++)
    {
        int3 J = I - CORN8[c]; // the cell this node is corner c of
        float3 xc = NodeX(k, J) + 0.5f * h;
        if (any(xc <= 0.0f) || xc.x >= s_hi.x || xc.y >= s_hi.y || xc.z >= s_hi.z)
            continue;
        if (KMAX() > 0)
        {
            int3 t = clamp(((int3)floor(xc / H0())) >> 2, 0, s_ntiles.xyz - 1);
            if (LevTile(t) != k)
                continue; // not a cell of this level
        }
        float cc[8];
        float sc = 0.0f, sn = 0.0f;
        [unroll] for (int d = 0; d < 8; d++)
        {
            int3 q = CORN8[d] - CORN8[c] + 1; // in the 27
            cc[d] = cv[(q.x * 3 + q.y) * 3 + q.z];
            if (cc[d] >= 0.0f)
            {
                sc += cc[d];
                sn += 1.0f;
            }
        }
        if (sn == 0.0f || sc <= 0.0f)
            continue;
        float cm = sc / sn;
        float3 g = 0;
        [unroll] for (int d2 = 0; d2 < 8; d2++)
            g += (cc[d2] < 0.0f ? cm : cc[d2]) * Sgn8(d2);
        g *= 0.25f / h;
        float3x3 sig = (float3x3)0;
        float gn = length(g);
        if (gn > 1e-3f / h)
        {
            float3 nh = g / gn;
            sig += s_st.x * gn * (Id - Outer(nh, nh));
        }
        if (Flag(F_CONTACT))
        {
            // The Young layer as its force, -div of -gamma cos(theta) delta(d) c (I - n n^T): gamma cos(theta) delta(d) times
            // the colour's gradient along the wall, outwards at the contact line - given to the cell's corners the wall does
            // not hold (those a cell and more off it), in equal shares. As a stress its divergence went half and more to the
            // nodes within a cell of the wall, which a no-slip wall holds: a drop set to 30 - 110 degrees stood at 84 - 110
            // (0.5 mm cells, the sessile drop's exact footprint by Young-Laplace as the measure)
            float hw = s_wall.y * h;
            [unroll] for (int a = 0; a < 3; a++)
            {
                bool low = xc[a] < s_hi[a] - xc[a];
                float d_ = low ? xc[a] : s_hi[a] - xc[a];
                if (d_ < hw)
                {
                    float3 wn = 0;
                    wn[a] = low ? 1.0f : -1.0f;
                    f += YoungShare(c, g, wn, d_, h, hw, s_wall.x);
                }
            }
            if (Flag(F_SOLIDS))
            {
                float3 wn;
                float cosw;
                float d_ = SolidPhi(xc, wn, cosw);
                if (d_ < hw)
                    f += YoungShare(c, g, wn, d_, h, hw, cosw);
            }
        }
        f -= (0.25f * h * h) * mul(sig, Sgn8(c));
    }
    return f;
}

// ops(src) of cell I: its 8 corner forces into the cell's own planes (G_CF; zero for an empty cell), gathered by the
// corner nodes (GatherAp); returns the cell's part of src^T ops(src)
float CellOp(int k, int3 I, NodeRef n, uint src, float dt)
{
    float en = 0.0f;
    float W = GLX(n, X_CW);
    if (W <= 0.0f)
    {
        [unroll] for (int z = 0; z < 24; z++)
            GS(n, G_CF + z, 0.0f);
    }
    else
    {
        float inv_h = 1.0f / Hk(k);
        float Jc = W / max(GLX(n, X_CV0), 1e-30f);
        float wK = Flag(F_PRESS) ? 0.0f : dt * dt * s_phys.x * Jc * W;
        float wmu = dt * s_phys.y * W;
        if (Flag(F_MAT))
            wmu = dt * GLX(n, X_CMU);
        float3 Vm[8];
        NodeRef nc[8];
        float div = 0.0f;
        [unroll] for (int c = 0; c < 8; c++)
        {
            nc[c] = Ref(k, I + CORN8[c]);
            Vm[c] = GL3(nc[c], src);
            div += dot(Sgn8(c), Vm[c]);
        }
        float fK = wK * div * (0.0625f * inv_h * inv_h);
        float3 Fm[8];
        [unroll] for (int c2 = 0; c2 < 8; c2++)
            Fm[c2] = fK * Sgn8(c2);
        float3x3 Id = Ident();
        [loop] for (int q = 0; q < 8; q++)
        {
            float3x3 G = (float3x3)0;
            [unroll] for (int c3 = 0; c3 < 8; c3++)
                G += Outer(Vm[c3], DN8(q, c3));
            G *= inv_h;
            float3x3 Sm = 0.5f * (G + transpose(G));
            Sm -= Trace(Sm) / 3.0f * Id;
            float3x3 tau = (0.25f * wmu * inv_h) * Sm;
            [unroll] for (int c4 = 0; c4 < 8; c4++)
                Fm[c4] += mul(tau, DN8(q, c4));
        }
        [unroll] for (int c5 = 0; c5 < 8; c5++)
        {
            GS3(n, G_CF + 3 * c5, Fm[c5]);
            en += dot(Fm[c5], Vm[c5]);
        }
    }
    return en;
}

// the operator's result at node I: the corner forces of its 8 cells (it is corner c of the cell at I - corner c) and
// what hanging children pushed (G_AP)
float3 GatherAp(int k, int3 I, NodeRef n)
{
    float3 a = GL3(n, G_AP);
    [unroll] for (int c = 0; c < 8; c++)
        a += GL3(Ref(k, I - CORN8[c]), G_CF + 3 * c);
    return a;
}

// ================================================================ walls on the free components (ours: solids)
// hv: the held components' value (0 at the box's faces, a solid's velocity on a solid)
float3 FreeComponents(int k, int3 I, NodeRef n, float3 vs, float m, float dt, out float3 hv)
{
    float3 fr = float3(1, 1, 1);
    hv = 0;
    if (!Flag(F_WALLS))
        return fr;
    float3 xn = NodeX(k, I);
    float hk = Hk(k);
    float3 vpr = vs + (dt / m) * GLX3(n, X_FP);
    [unroll] for (int a = 0; a < 3; a++)
        if ((xn[a] < hk && vpr[a] < 0.0f) || (xn[a] > s_hi[a] - hk && vpr[a] > 0.0f))
            fr[a] = 0.0f;
    if (Flag(F_SOLIDS))
    {
        float phi = GL(n, G_PHI);
        if (phi < hk)
        {
            float3 nn = GL3(n, G_NRM);
            float3 vw = GL3(n, G_VW);
            // (F_ADHERE) a node leaving a wetted surface slowly enough for its hold is held as one coming in
            float sep = dot(vpr - vw, nn);
            if (sep < 0.0f || (sep > 0.0f && sep <= WallHold(n, hk, m, dt)))
            {
                // no slip: the node is held whole at the surface's velocity; with slip, the component along the normal's
                // largest axis only
                if (!Flag(F_WALLDRAG) || s_wall.z <= 0.0f)
                {
                    fr = 0.0f;
                    hv = vw;
                }
                else
                {
                    float3 an = abs(nn);
                    int a = an.x >= an.y && an.x >= an.z ? 0 : (an.y >= an.z ? 1 : 2);
                    fr[a] = 0.0f;
                    hv[a] = vw[a];
                }
            }
        }
    }
    return fr;
}

// momentum-exact final velocity of the DOF node I and the walls' impulse (ampm.py:1652-1674)
float3 Vfin(int k, int3 I, float dt, out float3 dw)
{
    NodeRef n = Ref(k, I);
    float m = GLX(n, X_M);
    float3 vn = 0;
    dw = 0;
    if (m > 0.0f)
    {
        // (2026-11-17, item D, F_MOMSHARE) the solve's x, the momentum the incomplete solve misses over the whole
        // system shared by mass (AmpmMomFix): v* + (dt F - A x) / m is x + r / m, its residual r over this node's own mass -
        // a light node (1.4 % of a full one, the game's 657283e: 3 m/s to -12.6 m/s in one finish) multiplies it by 70
        float hm = Hk(k);
        bool byShare = Flag(F_MOMSHARE) && (s_num.z <= 0.0f || m < s_num.z * s_phys.w * hm * hm * hm);
        if (byShare)
            vn = GL3(n, G_X) + float3(asfloat(g_meta.Load(ScalarAddr(S_FIX + 0, 0))), asfloat(g_meta.Load(ScalarAddr(S_FIX + 1, 0))),
                                      asfloat(g_meta.Load(ScalarAddr(S_FIX + 2, 0))));
        else
            vn = GL3(n, G_VS) + (dt * GLX3(n, X_FP) - GatherAp(k, I, n)) / m;
        if (Flag(F_WALLS))
        {
            float3 vb = WallVelocity(NodeX(k, I), Hk(k), vn, n, m, dt);
            dw = m * (vb - vn);
            vn = vb;
        }
    }
    return vn;
}

// ================================================================ passes
#define NODE_LOOP(bound)                                     \
    uint _n = (bound) * 64;                                  \
    for (uint q = tid.x; q < _n; q += GST())

#define PART_LOOP                                            \
    uint _np = Counter(C_NPAD);                              \
    for (uint p = tid.x; p < _np; p += GST())

bool Active(uint p) { return p < Counter(C_NPART) && PLI(P_ACTIVE, p) == 1; }

// a particle's record in io (load and export): 72 floats. 0 x, 3 v, 6 C, 15 J - 1, 16 V0, 17 m, 18 D, 27 W, 30 level, 31 kind,
// 32 M2, 41 csv, 42 xi, 43 Er, 52 En, 61 age, 62 leaf level (export), 63 active, 64 the polymer's c (xx yy zz xy xz yz), 70 - 71 -
#define RECORD_BYTES 288u

// ours (2026-11-14, the substep's fixed cost): the indirect dispatches' arguments (ExecuteIndirect, a slot of 12 bytes:
// groups, 1, 1). Each loop of a substep dispatches the groups its work has instead of GST's - the full grid-stride grid,
// 2048 groups for a few thousand nodes. A loop's stride stays GST: its groups never exceed GST's, so every unit is still
// one thread's (more units than GST: the stride)
RWByteAddressBuffer g_args : register(u8);
#define A_PART 0 // the particle loops (n_pad / 64)
#define A_ALL 1  // the node loops over the listed blocks
#define A_HALL 2 // the node loops over the hanging blocks
void PutGroups(uint slot, uint groups) { g_args.Store3(slot * 12, uint3(groups, 1, 1)); }
uint LoopGroups(uint units) { return min(units, GST() / 64); }

// serial: reduction slots (ampm.py:2265-2273); one group (the walls' impulse is never cleared here)
[numthreads(64, 1, 1)] void AmpmPrep(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x == 0)
    {
        uint n = Counter(C_NPART);
        g_meta.Store(CounterAddr(C_NPAD), (n + 63) / 64 * 64);
    }
    for (uint i = tid.x; i < S_WALL * SUB; i += 64)
        g_meta.Store(s_meta0.y + i * 4, 0);
    // (2026-11-17, D) the missing momentum's sums start again every substep
    for (uint j = tid.x; j < 4u * SUB; j += 64)
        g_meta.Store(s_meta0.y + (S_MOM * SUB + j) * 4, 0);
    // (2026-11-18, F_PRESS) the pressure CG's sums
    for (uint j2 = tid.x; j2 < 128u * SUB; j2 += 64)
        g_meta.Store(s_meta0.y + (S_PRZ * SUB + j2) * 4, 0);
}

// leaf levels and block lists (_p_touch; the J-bar deposit is its own pass: AmpmJbarDeposit)
[numthreads(64, 1, 1)] void AmpmTouch(uint3 tid : SV_DispatchThreadID)
{
    PART_LOOP
    {
        if (Active(p))
        {
            float3 xp = PL3(P_X, p);
            int3 t = TileOf(xp);
            int e = LevTile(t);
            int flat = TileFlat(t);
            PSI(P_LEV, p, e);
            PSI(P_FLAT, p, flat);
            int3 base;
            float3 fx;
            float3 w[3];
            BSpline((xp - Ok(e)) / Hk(e), base, fx, w);
            int3 lo = base + PAD, hi = base + 2 + PAD;
            TouchRange(e, lo, hi);
            if (flat == 0 && e < KMAX())
            {
                int3 plo, phi;
                [unroll] for (int a = 0; a < 3; a++)
                {
                    plo[a] = floordiv(lo[a] - PAD + 1, 2) + PAD;
                    phi[a] = floordiv(hi[a] - PAD + 1, 2) + 1 + PAD;
                }
                TouchRange(e + 1, plo, phi);
            }
        }
    }
}

// the J-bar sums sum N V0 J and sum N V0 (the reference does them inside _p_touch; a pool needs them after the lists)
[numthreads(64, 1, 1)] void AmpmJbarDeposit(uint3 tid : SV_DispatchThreadID)
{
    PART_LOOP
    {
        bool act = Active(p);
        int e = 0;
        float3 xp = 0.5f * H0();
        if (act)
        {
            e = PLI(P_LEV, p);
            xp = PL3(P_X, p);
        }
        int3 base;
        float3 fx;
        float3 w[3];
        BSpline((xp - Ok(e)) / Hk(e), base, fx, w);
        float v0 = 0.0f, vj = 0.0f;
        if (act)
        {
            v0 = PL(P_V0, p);
            vj = v0 * (1.0f + PL(P_JM1, p));
        }
        int3 kb = act ? base : int3(-1 - (int)WaveGetLaneIndex(), -1, -1);
        Seg s = WaveSeg(act ? e : -1, kb);
        [loop] for (int o = 0; o < 27; o++)
        {
            int3 oo = Off27(o);
            float wt = W27(w, oo);
            float qa = WaveSuffix(wt * vj, s);
            float qb = WaveSuffix(wt * v0, s);
            if (s.head == 1 && act)
            {
                NodeRef n = Ref(e, base + oo + PAD);
                GAX(n, X_JV, qa);
                GAX(n, X_J0, qb);
            }
        }
    }
}

// a kept block's node: the scatter sums to zero (all fixed-point planes but the J-bar's, which the grid pass clears) and
// the operator's pushed part
void ZeroNode(NodeRef n)
{
    [loop] for (uint xp = 0; xp < X_JV; xp++)
        g_grid.Store<int64_t>(XAddr(n, xp), 0);
    GS3(n, G_AP, 0);
}

// DOF mask, clear of kept blocks, J-bar ideal deposit and the hanging nodes' J-bar push (_mask_node, ampm.py:1784-1851)
[numthreads(64, 1, 1)] void AmpmMask(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        if (p_fresh == 0)
            ZeroNode(n);
        int s = (int)(1u << k);
        int3 r0, r1;
        [unroll] for (int a = 0; a < 3; a++)
        {
            int i = I[a] - PAD;
            int lo_t = clamp(floordiv(i * s - 3 * s + 1, 4), 0, s_ntiles[a] - 1);
            int hi_t = clamp(floordiv(i * s + 1, 4), 0, s_ntiles[a] - 1);
            r0[a] = lo_t;
            r1[a] = max((hi_t >> k) << k, lo_t);
        }
        int mx = 0;
        [unroll] for (int c = 0; c < 8; c++)
        {
            int3 T = int3(CORN8[c].x ? r1.x : r0.x, CORN8[c].y ? r1.y : r0.y, CORN8[c].z ? r1.z : r0.z);
            mx = max(mx, LevTile(T));
        }
        int act = 1;
        if (mx > k)
        {
            act = 0;
            Hang(k, I);
        }
        GSI(n, G_ACT, act);
        float3 xn = NodeX(k, I);
        float phi = FAR;
        if (Flag(F_SOLIDS))
        {
            // ours: the solid's distance and normal at the node, for the walls and the colour's evidence
            float3 nn, vw;
            float cosw;
            phi = SolidPhiV(xn, nn, cosw, vw);
            GS(n, G_PHI, phi);
            GS3(n, G_NRM, nn);
            GS3(n, G_VW, vw);
            GS(n, G_CW, cosw);
            // diagnostics (2026-11-17, both builds blew up in the game's finish with the thrusting loop): the solid surface's
            // speed the walls hand this node (WallVelocity), its most so far and the chunk it first passed 3 m/s - no body in
            // an H motion moves its skin that fast; the step rule does not look at it
            if (phi < Hk(k))
            {
                float sv = length(vw);
                uint o;
                g_meta.InterlockedMax(CounterAddr(C_WALLV), asuint(sv), o);
                if (sv > 3.0f)
                    g_meta.InterlockedCompareExchange(CounterAddr(C_WALLV_CHUNK), 0u, max(Counter(C_CHUNK), 1u), o);
            }
        }
        if (Flag(F_JBAR) && p_dojb == 1)
        {
            float vol = 0.0f;
            if (Flag(F_JD) || Flag(F_CSS))
            {
                float h = Hk(k);
                float gs = 4.0f * H0() * (float)((int)(1u << k));
                int3 glo, ghi;
                [unroll] for (int a2 = 0; a2 < 3; a2++)
                {
                    glo[a2] = max((int)floor((xn[a2] - 1.5f * h) / gs), 0);
                    ghi[a2] = min((int)floor((xn[a2] + 1.5f * h) / gs), (s_ntiles[a2] >> k) - 1);
                }
                [unroll] for (int c2 = 0; c2 < 8; c2++)
                {
                    int3 G = glo + CORN8[c2];
                    if (all(G <= ghi))
                    {
                        if (LevTile(G << k) == k)
                        {
                            float pr_ = 1.0f;
                            [unroll] for (int a3 = 0; a3 < 3; a3++)
                            {
                                float g0 = (float)G[a3] * gs;
                                pr_ *= Bcdf((g0 + gs - xn[a3]) / h) - Bcdf((g0 - xn[a3]) / h);
                            }
                            vol += pr_;
                        }
                    }
                }
                vol *= h * h * h;
                // ours: the part of the node's support outside a solid (half-space by the distance)
                if (Flag(F_SOLIDS) && phi < 1.5f * h)
                    vol *= Bcdf(phi / h);
            }
            if (act == 1)
            {
                if (vol != 0.0f)
                    GAX(n, X_JF, vol);
            }
            else
            {
                float a_ = GLX(n, X_JV);
                float b_ = GLX(n, X_J0);
                if (b_ != 0.0f || vol != 0.0f)
                {
                    [loop] for (int c3 = 0; c3 < 8; c3++)
                    {
                        int3 P;
                        float wp;
                        float3 d;
                        Parent(k, I, c3, P, wp, d);
                        if (Listed(k + 1, P))
                        {
                            NodeRef np = Ref(k + 1, P);
                            GAX(np, X_JV, wp * a_);
                            GAX(np, X_J0, wp * b_);
                            if (Flag(F_JD) || Flag(F_CSS))
                                GAX(np, X_JF, wp * vol);
                        }
                    }
                }
            }
        }
    }
}

// J ratio, fraction and colour on the nodes (_jb_node, ampm.py:1356-1382)
[numthreads(64, 1, 1)] void AmpmJbNode(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        if (GLI(n, G_ACT) == 1)
        {
            float r, f, c_;
            JbVals(k, I, r, f, c_);
            GS(n, G_JR, r);
            GS(n, G_JQ, f);
            if (Flag(F_CSS))
                GS(n, G_C, c_);
        }
        else
        {
            float r = 0.0f, f = 0.0f, cs = 0.0f, cw = 0.0f;
            [loop] for (int c = 0; c < 8; c++)
            {
                int3 P;
                float wp;
                float3 d;
                Parent(k, I, c, P, wp, d);
                float rP, fP, cP;
                JbVals(k + 1, P, rP, fP, cP);
                r += wp * rP;
                f += wp * fP;
                if (cP >= 0.0f)
                {
                    cs += wp * cP;
                    cw += wp;
                }
            }
            GS(n, G_JR, r);
            GS(n, G_JQ, f);
            if (Flag(F_CSS))
                GS(n, G_C, cw > 1e-6f ? cs / cw : -1.0f);
        }
    }
}

// the particles' J-bar blend and density-correction target (_p_jbar, ampm.py:1385-1418)
[numthreads(64, 1, 1)] void AmpmPJbar(uint3 tid : SV_DispatchThreadID)
{
    PART_LOOP
    {
        float ca = 0.0f, cb = 0.0f;
        if (Active(p))
        {
            int e = PLI(P_LEV, p);
            int3 base;
            float3 fx;
            float3 w[3];
            BSpline((PL3(P_X, p) - Ok(e)) / Hk(e), base, fx, w);
            float jb = 0.0f, phi = 0.0f, wsum = 0.0f, fmin = 1e9f;
            [unroll] for (int o = 0; o < 27; o++)
            {
                int3 oo = Off27(o);
                float wt = W27(w, oo);
                NodeRef n = Ref(e, base + oo + PAD);
                jb += wt * GL(n, G_JR);
                if (Flag(F_JD))
                {
                    float f = GL(n, G_JQ);
                    if (f >= 0.0f)
                    {
                        phi += wt * f;
                        wsum += wt;
                        fmin = min(fmin, f);
                    }
                }
            }
            float Jo = 1.0f + PL(P_JM1, p);
            float Jn = (1.0f - s_jbar.x) * Jo + s_jbar.x * jb;
            PS(P_JM1, p, Jn - 1.0f);
            ca = PL(P_V0, p) * Jo;
            cb = PL(P_V0, p) * Jn;
            if (Flag(F_JD))
            {
                float tg = -1.0f;
                if (wsum > 0.5f && fmin >= s_jbar.z && phi > 0.0f)
                    tg = s_jbar.y * wsum / phi;
                PS(P_JDT, p, tg);
            }
        }
        BSum(ca, S_JB + 0, p);
        BSum(cb, S_JB + 1, p);
    }
}

// P2G on the leaf lattices with the wave runs (_p2g_warp, ampm.py:1854-1939)
[numthreads(64, 1, 1)] void AmpmP2G(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    PART_LOOP
    {
        float jbs = 1.0f;
        if (Flag(F_JBAR) && p_dojb == 1)
            jbs = ScalarSum(S_JB + 0) / max(ScalarSum(S_JB + 1), 1e-30f);
        bool act = Active(p);
        int e = 0;
        float3 xp = 0.5f * H0();
        if (act)
        {
            e = PLI(P_LEV, p);
            xp = PL3(P_X, p);
        }
        float h = Hk(e);
        float3 xs = (xp - Ok(e)) / h;
        int3 base;
        float3 fx;
        float3 w[3];
        BSpline(xs, base, fx, w);
        int3 kb = act ? base : int3(-1 - (int)WaveGetLaneIndex(), -1, -1);
        Seg s = WaveSeg(act ? e : -1, kb);
        int flat = 1;
        float m = 0.0f;
        float3 mv = 0;
        float3x3 mC = (float3x3)0;
        float3x3 A = (float3x3)0;
        if (act)
        {
            float J = PJ(p, p_dojb, jbs);
            float pr = max(s_phys.x * (1.0f - J), s_phys.z);
            float3x3 C = PL9(P_C, p);
            float3x3 tau = (float3x3)0;
            float mu = s_phys.y;
            if (Flag(F_MAT) || Flag(F_CSS) || Flag(F_FENE))
                tau = ParticleStress(p, e, h, xp, base, fx, w, C, J, dt, mu);
            if (Flag(F_SEMI))
            {
                NodeRef nc = Ref(e, (int3)floor(xs) + PAD);
                float Vp = PL(P_V0, p) * J;
                GAX(nc, X_CW, Vp);
                GAX(nc, X_CV0, PL(P_V0, p));
                GAX(nc, X_CP, Vp * pr);
                if (Flag(F_MAT))
                    GAX(nc, X_CMU, Vp * mu);
            }
            flat = PLI(P_FLAT, p);
            float3x3 Dp = 0.25f * h * h * Ident();
            if (flat == 0)
                Dp = SecondMoment(e, base, w);
            float3 Wsp = PL3(P_W, p);
            if (Flag(F_RESPIN))
                Wsp = Respin(C, Wsp, PL9(P_D, p), Dp);
            PS9(P_D, p, Dp);
            m = PL(P_MASS, p);
            mv = m * PL3(P_V, p);
            mC = m * (C + Skew(Wsp));
            if (Flag(F_PFORCE))
            {
                if (!Flag(F_SEMI))
                {
                    float3x3 S = 0.5f * (C + transpose(C));
                    tau += J * (-pr * Ident() + 2.0f * mu * (S - Trace(S) / 3.0f * Ident()));
                }
                A = PL(P_V0, p) * mul(tau, Inverse(Dp));
            }
        }
        [loop] for (int o = 0; o < 27; o++)
        {
            int3 oo = Off27(o);
            float wt = W27(w, oo);
            float3 dpos = ((float3)oo - fx) * h;
            float3 qv = wt * (mv + mul(mC, dpos));
            float qx = WaveSuffix(qv.x, s);
            float qy = WaveSuffix(qv.y, s);
            float qz = WaveSuffix(qv.z, s);
            float qm = WaveSuffix(wt * m, s);
            float3 fo = 0;
            if (Flag(F_PFORCE))
            {
                fo = -wt * mul(A, dpos);
                fo = float3(WaveSuffix(fo.x, s), WaveSuffix(fo.y, s), WaveSuffix(fo.z, s));
            }
            if (act)
            {
                NodeRef n = Ref(e, base + oo + PAD);
                if (s.head == 1)
                {
                    GAX(n, X_M, qm);
                    GAX3(n, X_Q, float3(qx, qy, qz));
                    if (Flag(F_PFORCE))
                        GAX3(n, X_F, fo);
                }
                if (flat == 0 && GLI(n, G_ACT) == 0)
                {
                    GAX9(n, X_B, wt * mC);
                    if (Flag(F_PFORCE))
                        GAX9(n, X_MM, -wt * A);
                }
            }
        }
    }
}

// hanging nodes: mass, momentum (and force) with their packets to the parents (_push_node, ampm.py:2028-2045)
[numthreads(64, 1, 1)] void AmpmPush(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NHall())
    {
        int k;
        int3 I;
        NodeOf(Hgl(q >> 6), q & 63, k, I);
        NodeRef n = Ref(k, I);
        if (GLI(n, G_ACT) == 0)
        {
            float m = GLX(n, X_M);
            if (m != 0.0f)
            {
                float3 qv = GLX3(n, X_Q);
                float3x3 Bm = GLX9(n, X_B);
                float3 fv = 0;
                float3x3 Mm = (float3x3)0;
                if (Flag(F_PFORCE))
                {
                    fv = GLX3(n, X_F);
                    Mm = GLX9(n, X_MM);
                }
                [loop] for (int c = 0; c < 8; c++)
                {
                    int3 P;
                    float wp;
                    float3 d;
                    Parent(k, I, c, P, wp, d);
                    NodeRef np = Ref(k + 1, P);
                    GAX(np, X_M, wp * m);
                    GAX3(np, X_Q, wp * (qv + mul(Bm, d)));
                    if (Flag(F_PFORCE))
                        GAX3(np, X_F, wp * (fv + mul(Mm, d)));
                }
            }
        }
    }
}

// ours (2026-11-17, item B): a true node holding under s_num.x of a full node's mass (rho h^3) - a sparse cell's
// far corner: a jet thinner than its coarse cells, a splash, a film come into a coarse region - becomes a slave of its
// heaviest true neighbour on the same level holding at least that much: no degree of freedom of its own, its mass,
// momentum and explicit force moved to the master (AmpmSlaveMove), its velocity the master's, the cell forces it takes
// pushed to the master - the hanging nodes' path with one parent of weight 1, so the system is P^T A P as theirs, its
// sums kept by moving, not by any mass of its own. Such corners took the cell forces shared alike by the 8 with almost no
// inertia: the finish's (dt f - A x) / m took a level-2 node of 3e-10 kg (6e-7 of a full one) from 0.8 to 47 m/s, the
// particles carried it on in C, the next v* had it (the game's finish, 2026-11-17). Its master holds at least s_num.x of a
// full node: the residual's amplification at most 1 / s_num.x of a full node's. A candidate master holds the floor and is
// never made a slave in this pass (the decision reads masses only); none round it: the node stays its own (an isolated
// particle's middle node holds some 5 % of a full one)
// ours (2026-11-17, the start-of-job blow-up, F_SLAVENOPAR): node I of level k a parent of a hanging node of level k - 1
// holding mass (Parent's children of parent p along an axis are i = 2p - 3 .. 2p, unpadded). Such a parent stays a degree of
// freedom: a hanging node on a slave parent - the chain hanging node -> slave -> master - blew the game's finish up right
// after its first relayout, the first one with hanging nodes (the jets' fresh particles by the nozzle given 5 - 20 m/s,
// |C| in the thousands; ampm_ledge LIQUID_LEDGE_FINISH=1: 5 of 13 runs over 10 frame rates; no slaves 0 of 13, no slave
// tree 3 of 10, this rule 0 of 20). Which step of the chain disagrees is not pinned down: suspects are the moments (P2G
// writes X_B / X_MM on hanging nodes only, AmpmPush does not carry them on, the slave's move uses its own) and the hall
// kernels' single dispatch over all levels
bool HangParent(int k, int3 I)
{
    if (k == 0)
        return false;
    int3 c0 = 2 * (I - PAD) - 3 + PAD;
    [loop] for (int o = 0; o < 64; o++)
    {
        int3 C = c0 + int3(o >> 4, (o >> 2) & 3, o & 3);
        if (!InStorage(C))
            continue;
        NodeRef nc = Ref(k - 1, C);
        // (a listed hanging node without mass pushes nothing: a kept block's, 2026-11-17 18:15 - counted, near-massless
        // level-3 nodes of the coarse start stayed their own, 1e-12 kg at 10 m/s)
        if (nc.slot1 != EMPTY && GLI(nc, G_ACT) == 0 && GLX(nc, X_M) > 0.0f)
            return true;
    }
    return false;
}

[numthreads(64, 1, 1)] void AmpmSlaveMark(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        if (GLI(n, G_ACT) != 1)
            continue;
        // (2026-11-17, F_SLAVEGRAD) the slaves' claims on this node's mass start again (G_G + 2: a true node's scratch)
        GS(n, G_G + 2, 0.0f);
        float m = GLX(n, X_M);
        float hk = Hk(k);
        float fl = s_num.x * s_phys.w * hk * hk * hk;
        if (!(m > 0.0f && m < fl))
            continue;
        float best = 0.0f, heavy = m;
        int bo = -1, po = -1;
        [loop] for (int o = 0; o < 27; o++)
        {
            if (o == 13)
                continue;
            NodeRef nb = Ref(k, I + Off27(o) - 1);
            if (nb.slot1 == EMPTY || GLI(nb, G_ACT) != 1)
                continue;
            float mb = GLX(nb, X_M);
            if (mb >= fl && mb > best)
            {
                best = mb;
                bo = o;
            }
            if (mb > heavy)
            {
                heavy = mb;
                po = o;
            }
        }
        // isolated (no neighbour at the floor): the heaviest heavier neighbour, or none (a local maximum: a root, never a
        // slave) - for AmpmSlaveTree (G_G's first plane is a true node's scratch until the finish)
        if (bo < 0)
            GS(n, G_G, po >= 0 ? (float)OffCode(Off27(po) - 1) : -1.0f);
        if (bo >= 0 && !(Flag(F_SLAVENOPAR) && HangParent(k, I)))
        {
            GSI(n, G_ACT, 2 + OffCode(Off27(bo) - 1));
            // (its own operator accumulator clear: it was a true node's, the last solve's hanging pushes may be in it)
            GS3(n, G_AP, 0);
            Hang(k, I);
            uint o2;
            g_meta.InterlockedAdd(CounterAddr(C_SLAVES), 1u, o2);
        }
    }
}

// ours (2026-11-17: isolated sparse liquid): a sparse node with no neighbour at the floor - a droplet, a
// spray's sheet, all of it under 1 % of a full node - hangs on the local maximum its heavier neighbours lead to (pass 1's
// notes, two steps at most, the master within two nodes): a root (no heavier neighbour) is never a slave, a node at the
// floor never is, so a master is always a true degree of freedom; the races here only decide whether one is found. None
// within reach: the node stays its own (counted, C_SLAVES + 2). Left out, such nodes took up to 300 m/s in the game's
// finish and flung 835 particles out of the box (2026-11-17, dgb3)
bool TreeMaster(int k, int3 I, int3 o1, float fl, out int3 off)
{
    off = int3(0, 0, 0);
    int3 P = I + o1;
    NodeRef np = Ref(k, P);
    if (np.slot1 == EMPTY)
        return false;
    int ap = GLI(np, G_ACT);
    if (ap >= 2)
    {
        off = o1 + MasterOff(ap);
        return all(abs(off) <= 2);
    }
    if (ap != 1 || GLX(np, X_M) >= fl)
        return false;
    int pc = (int)GL(np, G_G);
    if (pc < 0)
    {
        off = o1;
        return true;
    }
    int3 o2 = o1 + MasterOff(pc + 2);
    if (any(abs(o2) > 2))
        return false;
    NodeRef n2 = Ref(k, I + o2);
    if (n2.slot1 == EMPTY)
        return false;
    int a2 = GLI(n2, G_ACT);
    if (a2 >= 2)
    {
        off = o2 + MasterOff(a2);
        return all(abs(off) <= 2);
    }
    if (a2 == 1 && GLX(n2, X_M) < fl && (int)GL(n2, G_G) < 0)
    {
        off = o2;
        return true;
    }
    return false;
}

[numthreads(64, 1, 1)] void AmpmSlaveTree(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        if (GLI(n, G_ACT) != 1)
            continue;
        float m = GLX(n, X_M);
        float hk = Hk(k);
        float fl = s_num.x * s_phys.w * hk * hk * hk;
        if (!(m > 0.0f && m < fl))
            continue;
        int pc = (int)GL(n, G_G);
        if (pc < 0)
            continue; // a root: its own
        if (Flag(F_SLAVENOPAR) && HangParent(k, I))
            continue;
        int3 off;
        uint o;
        if (TreeMaster(k, I, MasterOff(pc + 2), fl, off))
        {
            GSI(n, G_ACT, 2 + OffCode(off));
            GS3(n, G_AP, 0);
            Hang(k, I);
            g_meta.InterlockedAdd(CounterAddr(C_SLAVES), 1u, o);
            g_meta.InterlockedAdd(CounterAddr(C_SLAVES + 1), 1u, o);
        }
        else
            g_meta.InterlockedAdd(CounterAddr(C_SLAVES + 2), 1u, o);
    }
}

// ours (2026-11-17): the slaves' mass, momentum and explicit force to their masters (AmpmPush's form, one parent of weight 1)
// ours (2026-11-17, F_SLAVEGRAD): every slave's gradient terms as its master's neighbours allow (SlaveParents): an axis it is off
// its master by, with a true node beyond the master - central if the one on its own side is true too, else one-sided - and
// the mass its negative weight takes off that node, claimed (G_G + 2). Then (Decide) a term whose node would lose half its
// own mass or more to all the claims on it is dropped: every mass stays at least half its own, positive
[numthreads(64, 1, 1)] void AmpmSlaveClaim(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NHall())
    {
        int k;
        int3 I;
        NodeOf(Hgl(q >> 6), q & 63, k, I);
        NodeRef n = Ref(k, I);
        int act = GLI(n, G_ACT);
        if (act < 2)
            continue;
        int3 off = MasterOff(act);
        int3 m = I + off;
        float ms = max(GLX(n, X_M), 0.0f);
        uint code = 0u;
        [unroll] for (int a = 0; a < 3; a++)
        {
            if (off[a] == 0)
                continue;
            int3 e = int3(0, 0, 0);
            e[a] = off[a] > 0 ? 1 : -1;
            NodeRef nf = Ref(k, m + e), nn = Ref(k, m - e);
            bool tf = nf.slot1 != EMPTY && GLI(nf, G_ACT) == 1 && GLX(nf, X_M) > 0.0f;
            bool tn = nn.slot1 != EMPTY && GLI(nn, G_ACT) == 1 && GLX(nn, X_M) > 0.0f;
            if (!tf)
                continue;
            uint ca = tn ? 2u : 1u;
            // (diagnostics, s_num.w: 2 central terms only, 3 one-sided only)
            if (s_num.w > 1.5f && s_num.w < 2.5f && ca != 2u)
                continue;
            if (s_num.w > 2.5f)
                ca = 1u;
            GA(nf, G_G + 2, ms * (ca == 2u ? 0.5f : 1.0f) * (float)abs(off[a]));
            code |= ca << (2 * a);
        }
        // (diagnostics: s_num.w > 0.5 - every slave its master's alone through the same passes)
        GS(n, G_G + 1, s_num.w > 0.5f ? 0.0f : (float)code);
    }
}

[numthreads(64, 1, 1)] void AmpmSlaveDecide(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NHall())
    {
        int k;
        int3 I;
        NodeOf(Hgl(q >> 6), q & 63, k, I);
        NodeRef n = Ref(k, I);
        int act = GLI(n, G_ACT);
        if (act < 2)
            continue;
        int3 off = MasterOff(act);
        int3 m = I + off;
        uint code = (uint)GL(n, G_G + 1);
        uint kept = 0u, dropped = 0u;
        [unroll] for (int a = 0; a < 3; a++)
        {
            uint ca = (code >> (2 * a)) & 3u;
            if (ca == 0u)
                continue;
            int3 e = int3(0, 0, 0);
            e[a] = off[a] > 0 ? 1 : -1;
            NodeRef nf = Ref(k, m + e);
            if (GLX(nf, X_M) < 2.0f * GL(nf, G_G + 2))
            {
                code &= ~(3u << (2 * a));
                dropped++;
            }
            else
                kept++;
        }
        GS(n, G_G + 1, (float)code);
        uint o;
        if (kept > 0u)
            g_meta.InterlockedAdd(CounterAddr(C_SLAVEGRAD), kept, o);
        if (dropped > 0u)
            g_meta.InterlockedAdd(CounterAddr(C_SLAVEGRAD + 1), dropped, o);
    }
}

[numthreads(64, 1, 1)] void AmpmSlaveMove(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NHall())
    {
        int k;
        int3 I;
        NodeOf(Hgl(q >> 6), q & 63, k, I);
        NodeRef n = Ref(k, I);
        int act = GLI(n, G_ACT);
        if (act < 2)
            continue;
        int3 Ps[7];
        float Ws[7];
        int np = SlaveParents(k, I, act, Ps, Ws);
        float m = GLX(n, X_M);
        if (m != 0.0f)
        {
            float3 qv = GLX3(n, X_Q);
            float3x3 Bm = GLX9(n, X_B);
            // (F_SLAVEFL: the particles' own forces stay with the slave - its velocity gets them, AmpmFinish / AmpmPull)
            bool fmove = Flag(F_PFORCE) && !Flag(F_SLAVEFL);
            float3 fv = fmove ? GLX3(n, X_F) : float3(0, 0, 0);
            float3x3 Mm = fmove ? GLX9(n, X_MM) : (float3x3)0;
            [loop] for (int j = 0; j < np; j++)
            {
                NodeRef nj = Ref(k, Ps[j]);
                float3 d = (float3)(Ps[j] - I) * Hk(k);
                GAX(nj, X_M, Ws[j] * m);
                GAX3(nj, X_Q, Ws[j] * (qv + mul(Bm, d)));
                if (fmove)
                    GAX3(nj, X_F, Ws[j] * (fv + mul(Mm, d)));
            }
        }
    }
}

// ours (2026-11-17, item D, F_MOMSHARE): what the incomplete solve misses, summed over the true nodes - each one's
// m (v* - x) + dt F - A x - and their mass (S_MOM); then that momentum over that mass (AmpmMomFix, S_FIX), given to every
// node's x by Vfin: the system's momentum as the node-by-node finish's (sum m (x + R / M) = sum (m v* + dt F - A x)),
// no residual divided by a light node's own mass
[numthreads(64, 1, 1)] void AmpmMomSum(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float m = GLX(n, X_M);
        float3 r = 0;
        float hm = Hk(k);
        // (s_num.z > 0: only the light nodes - under that fraction of a full one - share among themselves; the others keep
        // their own residual over their own mass)
        bool light = s_num.z <= 0.0f || m < s_num.z * s_phys.w * hm * hm * hm;
        if (GLI(n, G_ACT) == 1 && m > 0.0f && light)
            r = m * (GL3(n, G_VS) - GL3(n, G_X)) + dt * GLX3(n, X_FP) - GatherAp(k, I, n);
        else
            m = 0.0f;
        BSum(r.x, S_MOM + 0, q);
        BSum(r.y, S_MOM + 1, q);
        BSum(r.z, S_MOM + 2, q);
        BSum(m, S_MOM + 3, q);
    }
}

// (one wave: ScalarSum reads a slot a lane - a single thread read only slot 0 of the 32, 2026-11-17's first try)
[numthreads(64, 1, 1)] void AmpmMomFix(uint3 tid : SV_DispatchThreadID)
{
    float mass = ScalarSum(S_MOM + 3);
    [unroll] for (int a = 0; a < 3; a++)
    {
        float f = ScalarSum(S_MOM + a);
        f = mass > 0.0f ? f / mass : 0.0f;
        if (tid.x == 0)
            g_meta.Store(ScalarAddr(S_FIX + a, 0), asuint(isfinite(f) ? f : 0.0f));
    }
}

// grid update on the true DOFs; semi-implicit: the cell's pressure force and Jacobi share (_grid_node, ampm.py:2061-2114)
[numthreads(64, 1, 1)] void AmpmGrid(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float m = GLX(n, X_M);
        float3 vn = 0, dw = 0;
        if (GLI(n, G_ACT) == 1)
        {
            float3 qn = GLX3(n, X_Q);
            float3 fg = Flag(F_PFORCE) ? GLX3(n, X_F) : float3(0, 0, 0);
            if (m > 0.0f)
            {
                float3 gm_ = m * s_grav.xyz;
                if (Flag(F_GZONE))
                {
                    float3 up = -normalize(s_grav.xyz);
                    if (dot(NodeX(k, I), up) > s_grav.w)
                        gm_ = 0;
                }
                vn = (qn + dt * (fg + gm_)) / m;
                if (Flag(F_WALLS) && !Flag(F_SEMI))
                {
                    float3 vb = WallVelocity(NodeX(k, I), Hk(k), vn, n, m, dt);
                    dw = m * (vb - vn);
                    vn = vb;
                }
            }
        }
        GS3(n, G_V, vn);
        if (Flag(F_SEMI))
        {
            GS3(n, G_VS, vn);
            CellRhs(k, I, n, dt);
            if (Flag(F_CSSG))
                GAX3(n, X_FP, CssNode(k, I));
        }
        if (Flag(F_JBAR))
        {
            GSX(n, X_JV, 0.0f);
            GSX(n, X_J0, 0.0f);
            GSX(n, X_JF, 0.0f);
        }
        if (Flag(F_WALLS) && !Flag(F_SEMI))
        {
            BSum(dw.x, S_WALL + 0, q);
            BSum(dw.y, S_WALL + 1, q);
            BSum(dw.z, S_WALL + 2, q);
        }
    }
}

// explicit: velocity and affine moment of the hanging nodes from their parents (_pull_node, ampm.py:2117-2128)
[numthreads(64, 1, 1)] void AmpmPull(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NHall())
    {
        int k;
        int3 I;
        NodeOf(Hgl(q >> 6), q & 63, k, I);
        NodeRef n = Ref(k, I);
        int act = GLI(n, G_ACT);
        if (act == 0)
        {
            float3 vh = 0;
            float3x3 Gh = (float3x3)0;
            [loop] for (int c = 0; c < 8; c++)
            {
                int3 P;
                float wp;
                float3 d;
                Parent(k, I, c, P, wp, d);
                int3 Q[7];
                float Wq[7];
                int nq = ExpandEff(k + 1, P, Q, Wq);
                [loop] for (int j = 0; j < nq; j++)
                {
                    float3 vJ = GL3(Ref(k + 1, Q[j]), G_V);
                    vh += wp * Wq[j] * vJ;
                    Gh += wp * Wq[j] * Outer(vJ, Flag(F_SLAVEGRAD) ? d + (float3)(Q[j] - P) * Hk(k + 1) : d);
                }
            }
            GS3(n, G_V, vh);
            GS9(n, G_G, Gh);
        }
        else if (act >= 2)
        {
            int3 Ps[7];
            float Ws[7];
            int np = SlaveParents(k, I, act, Ps, Ws);
            float3 vs = 0;
            float3x3 Gs = (float3x3)0;
            [loop] for (int j = 0; j < np; j++)
            {
                float3 vj = GL3(Ref(k, Ps[j]), G_V);
                vs += Ws[j] * vj;
                Gs += Ws[j] * Outer(vj, (float3)(Ps[j] - I) * Hk(k));
            }
            if (Flag(F_SLAVEFL) && Flag(F_PFORCE))
                vs += p_dt * GLX3(n, X_F) / max(GLX(n, X_M), 1e-30f);
            GS3(n, G_V, vs);
            GS9(n, G_G, Gs);
        }
    }
}

// hanging nodes: explicit pressure force (weights a) and Jacobi share (a^2) to the parents (_push_rhs_node)
[numthreads(64, 1, 1)] void AmpmPushRhs(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NHall())
    {
        int k;
        int3 I;
        NodeOf(Hgl(q >> 6), q & 63, k, I);
        NodeRef n = Ref(k, I);
        int act = GLI(n, G_ACT);
        if (act == 0)
        {
            float3 fv = GLX3(n, X_FP);
            float3 dv = GLX3(n, X_DG);
            if (dv.x != 0.0f)
            {
                [loop] for (int c = 0; c < 8; c++)
                {
                    int3 P;
                    float wp;
                    float3 d;
                    Parent(k, I, c, P, wp, d);
                    int3 Q[7];
                    float Wq[7];
                    int nq = ExpandEff(k + 1, P, Q, Wq);
                    [loop] for (int j = 0; j < nq; j++)
                    {
                        NodeRef np = Ref(k + 1, Q[j]);
                        float w = wp * Wq[j];
                        GAX3(np, X_FP, w * fv);
                        GAX3(np, X_DG, w * w * dv);
                    }
                }
                GSX3(n, X_FP, 0);
                GSX3(n, X_DG, 0);
            }
        }
        else if (act >= 2)
        {
            float3 fv = GLX3(n, X_FP);
            float3 dv = GLX3(n, X_DG);
            if (dv.x != 0.0f)
            {
                int3 Ps[7];
                float Ws[7];
                int np = SlaveParents(k, I, act, Ps, Ws);
                [loop] for (int j = 0; j < np; j++)
                {
                    NodeRef nj = Ref(k, Ps[j]);
                    GAX3(nj, X_FP, Ws[j] * fv);
                    GAX3(nj, X_DG, Ws[j] * Ws[j] * dv);
                }
                GSX3(n, X_FP, 0);
                GSX3(n, X_DG, 0);
            }
        }
    }
}

// ours: the indirect arguments as the substep's lists stand (one thread). p_idx 0, after the prep: the particle loops';
// 1, after the touch pass listed the blocks: the node loops'; 2, after the mask hung its nodes: the hanging-node loops'
// (a CG that stopped at convergence was tried and dropped, design section 85: its gates cost more than they saved)
[numthreads(64, 1, 1)] void AmpmArgs(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x != 0)
        return;
    if (p_idx == 0)
        PutGroups(A_PART, LoopGroups(Counter(C_NPAD) / 64));
    else if (p_idx == 1)
        PutGroups(A_ALL, LoopGroups(NAll()));
    else
        PutGroups(A_HALL, LoopGroups(NHall()));
}

// free components, Jacobi diagonal, x0 (_free_node, ampm.py:1437-1459)
[numthreads(64, 1, 1)] void AmpmFree(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float m = GLX(n, X_M);
        float3 vs = GL3(n, G_VS);
        float3 fr = 0, hv = 0;
        if (GLI(n, G_ACT) == 1 && m > 0.0f)
        {
            fr = FreeComponents(k, I, n, vs, m, dt, hv);
            GS3(n, G_DGF, GLX3(n, X_DG) + float3(m, m, m));
        }
        else
            GS3(n, G_DGF, float3(1, 1, 1));
        GS3(n, G_FREE, fr);
        GS3(n, G_X, fr * vs + (1.0f - fr) * hv);
    }
}

// the operator's three passes (_apply, ampm.py:1282-1315): pull src to the hanging nodes, the cells, push gAp
[numthreads(64, 1, 1)] void AmpmPull3(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NHall())
    {
        int k;
        int3 I;
        NodeOf(Hgl(q >> 6), q & 63, k, I);
        NodeRef n = Ref(k, I);
        int act = GLI(n, G_ACT);
        if (act == 0)
        {
            float3 vh = 0;
            [loop] for (int c = 0; c < 8; c++)
            {
                int3 P;
                float wp;
                float3 d;
                Parent(k, I, c, P, wp, d);
                int3 Q[7];
                float Wq[7];
                int nq = ExpandEff(k + 1, P, Q, Wq);
                [loop] for (int j = 0; j < nq; j++)
                    vh += wp * Wq[j] * GL3(Ref(k + 1, Q[j]), p_src);
            }
            GS3(n, p_src, vh);
        }
        else if (act >= 2)
        {
            int3 Ps[7];
            float Ws[7];
            int np = SlaveParents(k, I, act, Ps, Ws);
            float3 vs = 0;
            [loop] for (int j = 0; j < np; j++)
                vs += Ws[j] * GL3(Ref(k, Ps[j]), p_src);
            GS3(n, p_src, vs);
        }
    }
}

[numthreads(64, 1, 1)] void AmpmCellOp(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float en = CellOp(k, I, n, p_src, dt);
        if (p_red == 1)
            BSum(en, S_DC + p_idx, q);
    }
}

[numthreads(64, 1, 1)] void AmpmPush3(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NHall())
    {
        int k;
        int3 I;
        NodeOf(Hgl(q >> 6), q & 63, k, I);
        NodeRef n = Ref(k, I);
        int act = GLI(n, G_ACT);
        if (act == 0)
        {
            float3 val = GatherAp(k, I, n);
            if (dot(val, val) != 0.0f)
            {
                [loop] for (int c = 0; c < 8; c++)
                {
                    int3 P;
                    float wp;
                    float3 d;
                    Parent(k, I, c, P, wp, d);
                    int3 Q[7];
                    float Wq[7];
                    int nq = ExpandEff(k + 1, P, Q, Wq);
                    [loop] for (int j = 0; j < nq; j++)
                        GA3(Ref(k + 1, Q[j]), G_AP, wp * Wq[j] * val);
                }
            }
        }
        else if (act >= 2)
        {
            float3 val = GatherAp(k, I, n);
            if (dot(val, val) != 0.0f)
            {
                int3 Ps[7];
                float Ws[7];
                int np = SlaveParents(k, I, act, Ps, Ws);
                [loop] for (int j = 0; j < np; j++)
                    GA3(Ref(k, Ps[j]), G_AP, Ws[j] * val);
            }
        }
    }
}

// r0 = b - A x0, z0 = M^-1 r0, p = s = 0 (pipelined) / p0 = z0 (classic); clears gAp (_r0_node, ampm.py:1462-1484)
[numthreads(64, 1, 1)] void AmpmR0(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float3 fr = GL3(n, G_FREE);
        float3 r = 0;
        float cm = 0.0f;
        float3 dg = GL3(n, G_DGF);
        if (GLI(n, G_ACT) == 1)
        {
            float m = GLX(n, X_M);
            float3 b = m * GL3(n, G_VS) + dt * GLX3(n, X_FP);
            r = fr * (b - m * GL3(n, G_X) - GatherAp(k, I, n));
            float3 u = r / dg;
            cm = m * dot(u, u);
            GS3(n, G_AP, 0);
        }
        float3 z = r / dg;
        GS3(n, G_R, r);
        GS3(n, G_Z, z);
        if (Flag(F_PIPE))
        {
            GS3(n, G_P, 0);
            GS3(n, G_S, 0);
        }
        else
            GS3(n, G_P, z);
        BSum(dot(r, z), S_RZ + 0, q);
        if (Flag(F_PIPE))
            BSum(cm, S_PAP + 0, q);
    }
}

// pipelined (Chronopoulos-Gear) PCG iteration p_it (_pcg_node, ampm.py:1546-1582)
[numthreads(64, 1, 1)] void AmpmPcgNode(uint3 tid : SV_DispatchThreadID)
{
    int it = (int)p_it;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float cg = 0.0f, cm = 0.0f;
        // the iteration's scalars, where every lane is active (the same values on every wave)
        float g_i = ScalarSum(S_RZ + it);
        float d_i = ScalarSum(S_PAP + it) + ScalarSum(S_DC + it);
        float al = 0.0f, be = 0.0f;
        if (it == 0)
        {
            if (d_i > 1e-30f)
                al = g_i / d_i;
        }
        else
        {
            float g_p = ScalarSum(S_RZ + it - 1);
            float a_p = ScalarOne(S_AL + it - 1);
            if (g_p > 1e-30f && a_p > 0.0f)
            {
                be = g_i / g_p;
                float den = d_i - be * g_i / a_p;
                if (den > 1e-30f)
                    al = g_i / den;
            }
        }
        if (q == 0)
            g_meta.Store(ScalarAddr(S_AL + it, 0), asuint(al));
        if (GLI(n, G_ACT) == 1)
        {
            float m = GLX(n, X_M);
            float3 u_ = GL3(n, G_Z);
            float3 wv = GL3(n, G_FREE) * (m * u_ + GatherAp(k, I, n));
            GS3(n, G_AP, 0);
            float3 pv = u_ + be * GL3(n, G_P);
            float3 sv = wv + be * GL3(n, G_S);
            GS3(n, G_P, pv);
            GS3(n, G_S, sv);
            GS3(n, G_X, GL3(n, G_X) + al * pv);
            float3 r = GL3(n, G_R) - al * sv;
            float3 un = r / GL3(n, G_DGF);
            GS3(n, G_R, r);
            GS3(n, G_Z, un);
            cg = dot(r, un);
            cm = m * dot(un, un);
        }
        BSum(cg, S_RZ + it + 1, q);
        BSum(cm, S_PAP + it + 1, q);
    }
}

// ================================================================ ours (2026-11-18, A, F_PRESS): the pressure projection
// The liquid's pressure solved for apart from the viscous solve (item (i): a pressure Poisson system, as the
// liquid MPM / FLIP solvers do; the bulk modulus of the penalty form was a numerical stand-in, the real liquid is all but
// incompressible). The viscous, yield and gel solve runs as before without the bulk term (CellRhs, CellOp: wK 0, no
// equation of state); then on its x the cells' p (one scalar a cell, kept at its lower corner node) from
//   S p = B x - W d*,   S = B diag(fr / m) B^T,   B: a cell's divergence over its liquid, W g_c (g_c = sgn(c) / (4 h)),
//   d* = -beta (J_c - 1) / dt: the divergence that takes back beta of the cell's liquid's drift from its particles'
//   rest volume in the step (s_press.x; 1: all of it - velocity made out of drift is energy put in),
// the velocity x - diag(fr / m) B^T p handed to the finish as a force (X_FP -= B^T p / dt). B^T at a hanging corner goes
// to its parents (AmpmPush3) and the corner's velocity comes from them (AmpmPull3): S stays symmetric. Momentum: a cell's
// g_c sum to zero. Jacobi-preconditioned CG for now (the multigrid preconditioner over AMPM's levels next).

// S's diagonal at cell I: W^2 / (16 h^2) sum over its true corners of (fr.x + fr.y + fr.z) / m
float PDiag(int k, int3 I, float W)
{
    float inv_h = 1.0f / Hk(k);
    float s = 0.0f;
    [unroll] for (int c = 0; c < 8; c++)
    {
        NodeRef nc = Ref(k, I + CORN8[c]);
        if (GLI(nc, G_ACT) == 1)
        {
            float m = GLX(nc, X_M);
            if (m > 0.0f)
            {
                float3 fr = GL3(nc, G_FREE);
                s += (fr.x + fr.y + fr.z) / m;
            }
        }
    }
    return W * W * 0.0625f * inv_h * inv_h * s;
}

// the right side (x on every corner: AmpmPull3 of G_X before), p 0, r, the preconditioner; G_AP cleared
[numthreads(64, 1, 1)] void AmpmPInit(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float W = GLX(n, X_CW);
        float r = 0.0f, dg = 0.0f;
        // a cell fuller than s_press.y of its volume holds the liquid's volume; a sparser one is the free surface's, its
        // pressure the air's (0): its corners' little mass took the whole correction and flung its particles
        if (W > s_press.y * Hk(k) * Hk(k) * Hk(k))
        {
            float div = 0.0f;
            [unroll] for (int c = 0; c < 8; c++)
                div += dot(Sgn8(c), GL3(Ref(k, I + CORN8[c]), G_X));
            div *= 0.25f / Hk(k);
            float Jc = W / max(GLX(n, X_CV0), 1e-30f);
            r = W * (div + s_press.x * (Jc - 1.0f) / dt);
            dg = PDiag(k, I, W);
        }
        GS(n, G_PP, 0.0f);
        GS(n, G_PR, r);
        GS(n, G_PDG, dg);
        GS(n, G_PD, 0.0f);
        GS3(n, G_AP, 0);
        BSum(dg > 0.0f ? r * r / dg : 0.0f, S_PRZ, q);
    }
}

// p_idx 0: the direction d = z + beta d (iteration p_it), its B^T into the cell's corner forces; 1: p's (the final force)
[numthreads(64, 1, 1)] void AmpmPScatter(uint3 tid : SV_DispatchThreadID)
{
    int it = (int)p_it;
    bool fin = p_idx == 1u;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float be = 0.0f;
        if (!fin && it > 0)
        {
            float g_i = ScalarSum(S_PRZ + it);
            float g_p = ScalarSum(S_PRZ + it - 1);
            be = g_p > 1e-30f ? g_i / g_p : 0.0f;
        }
        float W = GLX(n, X_CW);
        float val;
        if (fin)
            val = GL(n, G_PP);
        else
        {
            float dg = GL(n, G_PDG);
            val = (dg > 0.0f ? GL(n, G_PR) / dg : 0.0f) + be * GL(n, G_PD);
            GS(n, G_PD, val);
        }
        float s = W > s_press.y * Hk(k) * Hk(k) * Hk(k) ? W * 0.25f / Hk(k) * val : 0.0f;
        [unroll] for (int c = 0; c < 8; c++)
            GS3(n, G_CF + 3 * c, s * Sgn8(c));
    }
}

// at the true nodes the gathered B^T (with what the hanging corners pushed): p_idx 0 diag(fr / m) of it into G_PU (the
// hanging ones from their parents after: AmpmPull3); 1 the final force, X_FP -= B^T p / dt. G_AP cleared everywhere
[numthreads(64, 1, 1)] void AmpmPNode(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    bool fin = p_idx == 1u;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        if (GLI(n, G_ACT) == 1)
        {
            float3 f = GatherAp(k, I, n);
            float m = GLX(n, X_M);
            if (fin)
                GAX3(n, X_FP, -f / dt);
            else
                GS3(n, G_PU, m > 0.0f ? GL3(n, G_FREE) * f / m : float3(0, 0, 0));
        }
        GS3(n, G_AP, 0);
    }
}

// S d at each cell (G_PU on every corner) and d.Sd
[numthreads(64, 1, 1)] void AmpmPDiv(uint3 tid : SV_DispatchThreadID)
{
    int it = (int)p_it;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float W = GLX(n, X_CW);
        float sd = 0.0f;
        if (W > s_press.y * Hk(k) * Hk(k) * Hk(k))
        {
            float div = 0.0f;
            [unroll] for (int c = 0; c < 8; c++)
                div += dot(Sgn8(c), GL3(Ref(k, I + CORN8[c]), G_PU));
            sd = W * 0.25f / Hk(k) * div;
            // (s_press.z) the pressure-jump stabilisation of the trilinear-velocity / cell-pressure pair (Q1-P0 is not
            // inf-sup stable: checkerboard pressures, hourglass velocities - with the projection alone the finish blew up
            // 1 - 4 of 4 at every drift share): delta sqrt(dg_c dg_nb) / 6 times the jump to each face neighbour of the level,
            // symmetric and positive
            if (s_press.z > 0.0f)
            {
                float dc = GL(n, G_PD), gc = GL(n, G_PDG);
                [unroll] for (int a = 0; a < 6; a++)
                {
                    int3 e = int3(a == 0 ? 1 : (a == 1 ? -1 : 0), a == 2 ? 1 : (a == 3 ? -1 : 0), a == 4 ? 1 : (a == 5 ? -1 : 0));
                    NodeRef nb = Ref(k, I + e);
                    float gn = GL(nb, G_PDG);
                    if (gn > 0.0f && gc > 0.0f)
                        sd += s_press.z * sqrt(gc * gn) / 6.0f * (dc - GL(nb, G_PD));
                }
            }
        }
        GS(n, G_PSD, sd);
        BSum(GL(n, G_PD) * sd, S_PDS + it, q);
    }
}

// p += alpha d, r -= alpha S d, r.z
[numthreads(64, 1, 1)] void AmpmPUpdate(uint3 tid : SV_DispatchThreadID)
{
    int it = (int)p_it;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float g_i = ScalarSum(S_PRZ + it);
        float d_i = ScalarSum(S_PDS + it);
        float al = d_i > 1e-30f ? g_i / d_i : 0.0f;
        float rz = 0.0f;
        if (GLX(n, X_CW) > s_press.y * Hk(k) * Hk(k) * Hk(k))
        {
            GS(n, G_PP, GL(n, G_PP) + al * GL(n, G_PD));
            float r = GL(n, G_PR) - al * GL(n, G_PSD);
            GS(n, G_PR, r);
            float dg = GL(n, G_PDG);
            rz = dg > 0.0f ? r * r / dg : 0.0f;
        }
        BSum(rz, S_PRZ + it + 1, q);
    }
}

// the final velocity on the DOFs; hanging nodes: velocity and affine moment from their parents' (_finish_node)
[numthreads(64, 1, 1)] void AmpmFinish(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    NODE_LOOP(NAll())
    {
        int k;
        int3 I;
        NodeRef n = ListNode(q, k, I);
        float3 dw = 0;
        int act = GLI(n, G_ACT);
        if (act == 1)
        {
            float3 vn = Vfin(k, I, dt, dw);
            GS3(n, G_V, vn);
            // diagnostics (2026-11-17, C_LIGHT): the finish's residual over the mass on light true nodes, and on the others
            {
                float mh = GLX(n, X_M), hh = Hk(k);
                float full = s_phys.w * hh * hh * hh;
                float res = length(vn - GL3(n, G_X));
                uint o;
                if (mh >= 0.01f * full && mh < 0.05f * full)
                {
                    g_meta.InterlockedAdd(CounterAddr(C_LIGHT), 1u, o);
                    g_meta.InterlockedMax(CounterAddr(C_LIGHT + 1), asuint(min(length(GL3(n, G_X)), 3.0e38f)), o);
                    g_meta.InterlockedMax(CounterAddr(C_LIGHT + 2), asuint(min(res, 3.0e38f)), o);
                }
                else if (mh >= 0.05f * full)
                    g_meta.InterlockedMax(CounterAddr(C_LIGHT + 3), asuint(min(res, 3.0e38f)), o);
            }
            // diagnostics (2026-11-17, C_SPARSE): a true node under 1 % of a full node's mass - its count, what the solve gave it
            {
                float mh = GLX(n, X_M), hh = Hk(k);
                if (mh > 0.0f && mh < 0.01f * s_phys.w * hh * hh * hh)
                {
                    uint o;
                    g_meta.InterlockedAdd(CounterAddr(C_SPARSE), 1u, o);
                    g_meta.InterlockedMax(CounterAddr(C_SPARSE + 1), asuint(min(length(GL3(n, G_X)), 3.0e38f)), o);
                    g_meta.InterlockedMax(CounterAddr(C_SPARSE + 2), asuint(min(length(GL3(n, G_VS)), 3.0e38f)), o);
                    g_meta.InterlockedMax(CounterAddr(C_SPARSE + 3), asuint(min(length(vn), 3.0e38f)), o);
                }
            }
            // diagnostics (2026-11-17): the first node the solve finished over 15 m/s, and what it came in with (C_FAST_NODE)
            if (!all(isfinite(vn)) || dot(vn, vn) > (s_solid.z > 0.0f ? s_solid.z : 225.0f))
            {
                uint was;
                g_meta.InterlockedCompareExchange(CounterAddr(C_FAST_NODE), 0u, max(Counter(C_CHUNK), 1u), was);
                if (was == 0u)
                {
                    float3 xw = NodeX(k, I);
                    float3 vs = GL3(n, G_VS);
                    g_meta.Store(CounterAddr(C_FAST_NODE + 1), p_idx);
                    g_meta.Store(CounterAddr(C_FAST_NODE + 2), (uint)k);
                    [unroll] for (int a = 0; a < 3; a++)
                    {
                        g_meta.Store(CounterAddr(C_FAST_NODE + 3 + a), asuint(s_world[a] + xw[a]));
                        g_meta.Store(CounterAddr(C_FAST_NODE + 6 + a), asuint(vn[a]));
                        g_meta.Store(CounterAddr(C_FAST_NODE + 9 + a), asuint(vs[a]));
                    }
                    g_meta.Store(CounterAddr(C_FAST_NODE + 12), asuint(GLX(n, X_M)));
                    g_meta.Store(CounterAddr(C_FAST_NODE + 13), Counter(C_HELD));
                    // what the finish made of it: the solve's x, A x / m, dt F / m; the neighbours' largest |x|
                    float mf = max(GLX(n, X_M), 1e-30f);
                    float3 xf = GL3(n, G_X);
                    float3 apf = GatherAp(k, I, n) / mf;
                    float3 fpf = dt * GLX3(n, X_FP) / mf;
                    float nbx = 0.0f;
                    [loop] for (int o27 = 0; o27 < 27; o27++)
                    {
                        int3 oo = Off27(o27);
                        if (all(oo == 0))
                            continue;
                        NodeRef nb = Ref(k, I + oo);
                        if (nb.slot1 != 0u && GLI(nb, G_ACT) == 1)
                            nbx = max(nbx, length(GL3(nb, G_X)));
                    }
                    [unroll] for (int a2 = 0; a2 < 3; a2++)
                    {
                        g_meta.Store(CounterAddr(C_FAST_X + a2), asuint(xf[a2]));
                        g_meta.Store(CounterAddr(C_FAST_X + 3 + a2), asuint(apf[a2]));
                        g_meta.Store(CounterAddr(C_FAST_X + 6 + a2), asuint(fpf[a2]));
                    }
                    g_meta.Store(CounterAddr(C_FAST_X + 9), asuint(nbx));
                }
            }
        }
        else if (act == 0)
        {
            float3 vh = 0;
            float3x3 Gh = (float3x3)0;
            [loop] for (int c = 0; c < 8; c++)
            {
                int3 P;
                float wp;
                float3 d;
                Parent(k, I, c, P, wp, d);
                int3 Q[7];
                float Wq[7];
                int nq = ExpandEff(k + 1, P, Q, Wq);
                [loop] for (int j = 0; j < nq; j++)
                {
                    float3 dwp;
                    float3 vJ = Vfin(k + 1, Q[j], dt, dwp);
                    vh += wp * Wq[j] * vJ;
                    Gh += wp * Wq[j] * Outer(vJ, Flag(F_SLAVEGRAD) ? d + (float3)(Q[j] - P) * Hk(k + 1) : d);
                }
            }
            GS3(n, G_V, vh);
            GS9(n, G_G, Gh);
        }
        else
        {
            // a slave: its master's velocity (its own Vfin, the walls at the master), the gradient as a hanging node's.
            // (2026-11-17, the polymer under B, s_num.y) The hanging node's gradient term with one parent at an offset does not
            // vanish for a uniform field (a hanging node's parents' offsets sum to zero, one master's do not): a particle by a
            // slave read a velocity gradient v_m d^T D^-1 out of mere motion. 1: no such term (the slave's velocity at its own
            // place: none of the master's gradient either); 2: the master's velocity carried on to the slave by the master's
            // own gradient (central differences over its true neighbours, one-sided where it has one)
            int3 off = MasterOff(act);
            float3 dwm;
            float3 vm = Vfin(k, I + off, dt, dwm);
            if (Flag(F_SLAVEGRAD))
            {
                // the prolongation the solve used (SlaveParents): its parents' final velocities by its weights, the gradient
                // term as a hanging node's (it vanishes for a uniform motion: the weights reproduce position)
                int3 Ps[7];
                float Ws[7];
                int np = SlaveParents(k, I, act, Ps, Ws);
                float3 vs = 0;
                float3x3 Gs = (float3x3)0;
                [loop] for (int j = 0; j < np; j++)
                {
                    float3 dwj;
                    float3 vj = Vfin(k, Ps[j], dt, dwj);
                    vs += Ws[j] * vj;
                    Gs += Ws[j] * Outer(vj, (float3)(Ps[j] - I) * Hk(k));
                }
                GS3(n, G_V, vs);
                GS9(n, G_G, Gs);
                continue;
            }
            if (s_num.y > 1.5f)
            {
                float hk = Hk(k);
                float3 vs = vm;
                [unroll] for (int a = 0; a < 3; a++)
                {
                    if (off[a] == 0)
                        continue;
                    int3 e = int3(0, 0, 0);
                    e[a] = 1;
                    NodeRef np = Ref(k, I + off + e), nq = Ref(k, I + off - e);
                    bool hp = np.slot1 != 0u && GLI(np, G_ACT) == 1 && GLX(np, X_M) > 0.0f;
                    bool hq = nq.slot1 != 0u && GLI(nq, G_ACT) == 1 && GLX(nq, X_M) > 0.0f;
                    float3 dw2, g = 0;
                    if (hp && hq)
                        g = (Vfin(k, I + off + e, dt, dw2) - Vfin(k, I + off - e, dt, dw2)) / (2.0f * hk);
                    else if (hp)
                        g = (Vfin(k, I + off + e, dt, dw2) - vm) / hk;
                    else if (hq)
                        g = (vm - Vfin(k, I + off - e, dt, dw2)) / hk;
                    vs -= g * ((float)off[a] * hk); // the slave sits at -off from its master
                }
                vm = vs;
            }
            // (F_SLAVEFL: the particles' own forces on the slave, kept here: their impulse through its own mass)
            float3 vf = vm;
            if (Flag(F_SLAVEFL) && Flag(F_PFORCE))
                vf += dt * GLX3(n, X_F) / max(GLX(n, X_M), 1e-30f);
            GS3(n, G_V, vf);
            GS9(n, G_G, s_num.y > 0.5f ? (float3x3)0 : Outer(vm, (float3)off * Hk(k)));
        }
        if (Flag(F_WALLS))
        {
            BSum(dw.x, S_WALL + 0, q);
            BSum(dw.y, S_WALL + 1, q);
            BSum(dw.z, S_WALL + 2, q);
        }
    }
}

// G2P and advection (_g2p, ampm.py:2131-2206)
[numthreads(64, 1, 1)] void AmpmG2P(uint3 tid : SV_DispatchThreadID)
{
    float dt = p_dt;
    PART_LOOP
    {
        if (!Active(p))
            continue;
        float eps = s_geo.z;
        int e = PLI(P_LEV, p);
        float h = Hk(e);
        float3 x = PL3(P_X, p);
        float3 xs = (x - Ok(e)) / h;
        float jm1 = PL(P_JM1, p);
        if (Flag(F_SEMI))
        {
            int3 cI = (int3)floor(xs) + PAD;
            float div = 0.0f;
            [unroll] for (int c = 0; c < 8; c++)
                div += dot(Sgn8(c), GL3(Ref(e, cI + CORN8[c]), G_X));
            jm1 = (1.0f + jm1) * (1.0f + dt * div * 0.25f / h) - 1.0f;
        }
        int flat = PLI(P_FLAT, p);
        int3 base;
        float3 fx;
        float3 w[3];
        BSpline(xs, base, fx, w);
        float3 vp = 0;
        float3x3 Bp = (float3x3)0;
        [loop] for (int o = 0; o < 27; o++)
        {
            int3 oo = Off27(o);
            float wt = W27(w, oo);
            float3 dpos = ((float3)oo - fx) * h;
            NodeRef n = Ref(e, base + oo + PAD);
            float3 vj = GL3(n, G_V);
            vp += wt * vj;
            Bp += wt * Outer(vj, dpos);
            if (flat == 0 && GLI(n, G_ACT) != 1)
                Bp += wt * GL9(n, G_G);
        }
        float3x3 C = mul(Bp, Inverse(PL9(P_D, p)));
        // diagnostics (2026-11-17): the first particle the grid hands a speed over 15 m/s or a non-finite one, and what it
        // carried in (C_FAST_FIRST)
        if (!all(isfinite(vp)) || dot(vp, vp) > (s_solid.z > 0.0f ? s_solid.z : 225.0f))
        {
            uint was;
            g_meta.InterlockedCompareExchange(CounterAddr(C_FAST_FIRST), 0u, max(Counter(C_CHUNK), 1u), was);
            if (was == 0u)
            {
                float3 ffn;
                float ffc;
                float3 vold = PL3(P_V, p);
                g_meta.Store(CounterAddr(C_FAST_FIRST + 1), p_idx);
                [unroll] for (int a = 0; a < 3; a++)
                {
                    g_meta.Store(CounterAddr(C_FAST_FIRST + 2 + a), asuint(s_world[a] + x[a]));
                    g_meta.Store(CounterAddr(C_FAST_FIRST + 5 + a), asuint(vp[a]));
                    g_meta.Store(CounterAddr(C_FAST_FIRST + 8 + a), asuint(vold[a]));
                }
                g_meta.Store(CounterAddr(C_FAST_FIRST + 11), (uint)e);
                g_meta.Store(CounterAddr(C_FAST_FIRST + 12), asuint(jm1));
                g_meta.Store(CounterAddr(C_FAST_FIRST + 13), asuint(sqrt(FrobSq(C))));
                g_meta.Store(CounterAddr(C_FAST_FIRST + 14), asuint(Flag(F_SOLIDS) ? SolidPhi(x, ffn, ffc) : 1.0f));
                g_meta.Store(CounterAddr(C_FAST_FIRST + 15), asuint(PL(P_AGE, p)));
                g_meta.Store(CounterAddr(C_FAST_FIRST + 16), asuint(Trace(PL9(P_D, p)) / (h * h)));
                g_meta.Store(CounterAddr(C_FAST_FIRST + 17), (uint)flat);
            }
        }
        if (!Flag(F_SEMI))
            jm1 = (1.0f + jm1) * (1.0f + dt * Trace(C)) - 1.0f;
        PS(P_JM1, p, jm1);
        float3 vx = vp;
        if (Flag(F_Q1))
        {
            int3 cI0 = (int3)floor(xs);
            float3 fr_ = xs - (float3)cI0;
            vx = 0;
            [unroll] for (int c2 = 0; c2 < 8; c2++)
            {
                int3 a = CORN8[c2];
                float wq = (a.x ? fr_.x : 1.0f - fr_.x) * (a.y ? fr_.y : 1.0f - fr_.y) * (a.z ? fr_.z : 1.0f - fr_.z);
                vx += wq * GL3(Ref(e, cI0 + PAD + a), G_X);
            }
        }
        float3 xn = x + dt * vx;
        // ours, the fail-safe: a tile without a brick has no solid data - unknown, not air. The bridge makes a brick for
        // every block asked for, empty ones too (their distance the reach), so a tile without one was not asked for in the
        // request these bricks answer: left out of the requests' room (Request stamps those), or reached since by liquid
        // faster than its seeds' dilation and look-ahead. A particle bound there holds where it is until its bricks come:
        // its own tile is a seed of the next request.
        // (2026-11-13, the game's own finish, 24 mL from 40 emitters: the tiles over the cap, taken for air - the liquid fell
        // through the floor; held then only if stamped. 2026-11-14, the game's finish again, 10 mL: coarse particles (level 3,
        // 9 mm a substep) went on into tiles no request had reached, under the floor, and sank through the floor's band
        // there unseen; when bricks came they were past its 4 cm, where the room reads free space (under a table), and fell
        // to the box's bottom)
        if (Flag(F_SOLIDS))
        {
            int3 htz = TileOf(clamp(xn, eps, s_hi.xyz - eps));
            if (g_solid.Load(s_solid1.x + (uint)TileIndex(htz) * 4) == 0u)
            {
                // where it is, with the motion it had (stopped dead it hung in mid-air until its bricks came, then fell
                // from rest and dragged the jet back through the transfer: the review, 2026-11-14)
                xn = x;
                vp = PL3(P_V, p);
                C = PL9(P_C, p);
                uint held;
                g_meta.InterlockedAdd(CounterAddr(C_HELD), 1, held);
            }
        }
        xn = clamp(xn, eps, s_hi.xyz - eps);
        if (Flag(F_SOLIDS))
        {
            // ours: a particle that ended inside a solid goes back out. Along its normal by the distance in one step when
            // that ends outside (or still in the same solid's way out: the next step goes on), but never farther than half
            // the bricks' reach (2.5 h of the coarsest level, the room's sheets' band under them): a push can never jump a
            // floor's band, it ends in it and meets the floor's own normal. When it ends in another
            // solid - the normal there against this one: squeezed between two, a drop under her hips on the floor - it goes
            // out at the side the two open to (their normals' sum), at most half its cell a step, and stays when they are
            // flat against each other; when it ends where no solid is known (no brick: read as free space, but past a
            // solid's band it is that solid's inside as likely), half its cell along the normal.
            // (2026-11-14, the game's own finish with the thrusting loop: her hips, their bricks a frame behind, came over a
            // drop on the floor and pushed it out of them by their whole depth in one step, 9.4 cm down past the floor's
            // 4 cm band into space without bricks - it fell for good. Half a cell a step for every push stopped that but
            // could not keep up with a 2.6 m/s spurt into the floor at level 0, 1 mm a step: it sank through the band. With the
            // whole distance again, a drop 13 cm inside her hips went 8.5 cm down through the floor in one step, to the band's
            // bottom: the reach's end reads as a surface there, its normal down with the push.)
            float3 nn;
            float cosw;
            float phi = SolidPhi(xn, nn, cosw);
            float run = PL(P_PUSH, p);
            if (phi < 0.0f)
            {
                float out_ = min(eps - phi, 1.25f * Hk(KMAX()));
                float3 xt = clamp(xn + out_ * nn, eps, s_hi.xyz - eps);
                float3 n2;
                float c2;
                float phi2 = SolidPhi(xt, n2, c2);
                uint o;
                if (phi2 < 0.5f * FAR && (phi2 >= 0.0f || dot(n2, nn) > 0.0f))
                    xn = xt;
                else
                {
                    float3 side = phi2 < 0.5f * FAR ? nn + n2 : nn;
                    float sl = length(side);
                    if (sl > 0.25f)
                        xn = clamp(xn + min(out_, 0.5f * h) * side / sl, eps, s_hi.xyz - eps);
                    g_meta.InterlockedAdd(CounterAddr(C_SQUEEZED), 1, o);
                }
                g_meta.InterlockedAdd(CounterAddr(C_PUSHED), 1, o);
                run += 1.0f;
                g_meta.InterlockedMax(CounterAddr(C_PUSHRUN), (uint)run, o);
                if (run == (float)(PUSH_RUN_LONG + 1))
                    g_meta.InterlockedAdd(CounterAddr(C_PUSHLONG), 1, o);
            }
            else
                run = 0.0f;
            PS(P_PUSH, p, run);
        }
        // diagnostics (LIQUID_AMPM_LEAK_Y: s_req.z the world height, s_req.w on): the first particle this engine to cross it
        // downwards - its chunk (C_LEAK, set once), heights before and after, where, its vertical velocity, the solid's
        // distance where it ended, its level and the solid's distance where it was (C_LEAK + 1 - 8)
        if (s_req.w > 0.5f)
        {
            float yOld = s_world.y + x.y, yNew = s_world.y + xn.y;
            if (yOld >= s_req.z && yNew < s_req.z)
            {
                uint was;
                g_meta.InterlockedCompareExchange(CounterAddr(C_LEAK), 0u, max(Counter(C_CHUNK), 1u), was);
                if (was == 0u)
                {
                    float3 ln;
                    float lc;
                    float lphi = Flag(F_SOLIDS) ? SolidPhi(xn, ln, lc) : 0.0f;
                    g_meta.Store(CounterAddr(C_LEAK + 1), asuint(yOld));
                    g_meta.Store(CounterAddr(C_LEAK + 2), asuint(yNew));
                    g_meta.Store(CounterAddr(C_LEAK + 3), asuint(s_world.x + xn.x));
                    g_meta.Store(CounterAddr(C_LEAK + 4), asuint(s_world.z + xn.z));
                    g_meta.Store(CounterAddr(C_LEAK + 5), asuint(vp.y));
                    g_meta.Store(CounterAddr(C_LEAK + 6), asuint(lphi));
                    g_meta.Store(CounterAddr(C_LEAK + 7), (uint)e);
                    g_meta.Store(CounterAddr(C_LEAK + 8), asuint(Flag(F_SOLIDS) ? SolidPhi(x, ln, lc) : 0.0f));
                }
            }
        }
        // ours: gone past the box's margin (the box is no wall in the game) or under the kill height
        bool gone = false, low = false;
        if (s_req.y > 0.0f)
            gone = any(xn < s_req.y) || any(xn > s_hi.xyz - s_req.y);
        if (s_world.w > -1e29f && dot(s_world.xyz + xn, -normalize(s_grav.xyz)) < s_world.w)
            low = true;
        if (gone || low)
        {
            PSI(P_ACTIVE, p, 0);
            uint o;
            g_meta.InterlockedAdd(CounterAddr(C_KILLED), 1, o);
            g_meta.InterlockedAdd(CounterAddr(low ? C_GONE_LOW : C_GONE_MARGIN), 1, o);
            // (2026-11-17) past the faces: the box's own limit (it follows the liquid). Slow - a spreading edge, a heap the
            // face cuts through, not a drop flung off - the liquid goes on as the films of the surface it is on: kept for the
            // bridge (C_LEFT, the snapshot carries it), its volume counted as handed over. Within a cell of a solid, the film
            // there (along the solid's normal); farther (a heap's upper part, a slow drop) where it falls to (the bridge traces
            // its path under gravity from its velocity). The speed: under 0.5 m/s - the jets and the splash land at 1 m/s and
            // more, a gravity-driven film of a few millimetres at the shear-thinned viscosity flows at some 0.4 m/s at most
            // (rho g h^2 / (3 mu)). Faster: flung, counted as gone (C_GONE_WHY)
            if (!low)
            {
                float vol = PL(P_V0, p) * (1.0f + jm1);
                float3 ln;
                float lc;
                float3 lvw;
                float lphi = Flag(F_SOLIDS) ? SolidPhiV(x, ln, lc, lvw) : FAR;
                if (length(vp) < 0.5f)
                {
                    bool on = lphi < h;
                    uint slot;
                    g_meta.InterlockedAdd(CounterAddr(C_LEFT), 1u, slot);
                    uint b = s_meta2.z + (slot % LEFT_CAP) * 32u;
                    g_meta.Store4(b, asuint(float4(s_world.xyz + x, vol)));
                    g_meta.Store4(b + 16u, uint4(asuint(on ? ln : vp), ((uint)PLI(P_KIND, p) & 0x7fffu) | (on ? 0u : 0x8000u)));
                    if (!on)
                        g_meta.InterlockedAdd(CounterAddr(C_GONE_WHY + 1), (uint)min(vol * 1.0e12f, 4.0e9f), o);
                    if (slot == 0u)
                        g_meta.Store3(CounterAddr(C_LEFT_FIRST), asuint(s_world.xyz + x));
                    g_meta.InterlockedAdd(CounterAddr(C_GONE_FILM), (uint)min(vol * 1.0e12f, 4.0e9f), o);
                }
                else
                {
                    g_meta.InterlockedAdd(CounterAddr(C_GONE_VOL), (uint)min(vol * 1.0e12f, 4.0e9f), o);
                    g_meta.InterlockedAdd(CounterAddr(C_GONE_WHY), (uint)min(vol * 1.0e12f, 4.0e9f), o);
                }
            }
            uint was;
            g_meta.InterlockedCompareExchange(CounterAddr(C_GONE_FIRST), 0u, max(Counter(C_CHUNK), 1u), was);
            if (was == 0u)
            {
                float3 gn;
                float gc;
                float gphi = Flag(F_SOLIDS) ? SolidPhi(x, gn, gc) : 0.0f;
                [unroll] for (int a = 0; a < 3; a++)
                {
                    g_meta.Store(CounterAddr(C_GONE_FIRST + 1 + a), asuint(s_world[a] + xn[a]));
                    g_meta.Store(CounterAddr(C_GONE_FIRST + 4 + a), asuint(vp[a]));
                }
                g_meta.Store(CounterAddr(C_GONE_FIRST + 7), asuint(gphi));
            }
        }
        PS3(P_X, p, xn);
        PS3(P_V, p, vp);
        PS9(P_C, p, C);
        PS3(P_W, p, 0);
        float3x3 Fp = Ident() + dt * C;
        PS9(P_M2, p, mul(mul(Fp, PL9(P_M2, p)), transpose(Fp)));
    }
}

// ---------------------------------------------------------------- rebuild of the block lists (_clear_k): free slots go
// back zero (the pool's invariant), the map entries empty, the masks and the counters cleared (three passes in order)
[numthreads(64, 1, 1)] void AmpmClearPool(uint3 tid : SV_DispatchThreadID)
{
    NODE_LOOP(NAll())
    {
        uint g = q >> 6, c = q & 63;
        [loop] for (uint plane = 0; plane < GRID_PLANES; plane++)
            g_grid.Store(((plane * CAP() + g) * 64 + c) * 4, 0);
        [loop] for (uint xp = 0; xp < FIX_PLANES; xp++)
            g_grid.Store2(s_meta2.y + (((xp * CAP()) + g) * 64 + c) * 8, uint2(0, 0));
        if (c == 0)
        {
            int4 e = Gbl(g);
            g_meta.Store(s_meta0.z + ((uint)e.x * (uint)s_ntiles.w + BlockLinear(e.yzw)) * 4, 0);
        }
    }
}

[numthreads(64, 1, 1)] void AmpmClearMasks(uint3 tid : SV_DispatchThreadID)
{
    uint words = (uint)(KMAX() + 1) * (uint)s_nb.w;
    for (uint i = tid.x; i < words; i += GST())
    {
        g_meta.Store(s_meta0.w + i * 4, 0);
        g_meta.Store(s_meta1.x + i * 4, 0);
    }
}

[numthreads(1, 1, 1)] void AmpmClearCounters(uint3 tid : SV_DispatchThreadID)
{
    g_meta.Store(CounterAddr(C_NALL), 0);
    g_meta.Store(CounterAddr(C_NHALL), 0);
    for (uint k = 0; k < 8; k++)
    {
        g_meta.Store(CounterAddr(C_NBLK + k), 0);
        g_meta.Store(CounterAddr(C_BLKOVF + k), 0);
    }
}

// ---------------------------------------------------------------- particles in and out
// max |v|^2 of the particles (_max_speed); the host clears the slot first
[numthreads(64, 1, 1)] void AmpmMaxSpeed(uint3 tid : SV_DispatchThreadID)
{
    PART_LOOP
    {
        float v2 = 0.0f;
        float w2 = 0.0f;
        if (Active(p))
        {
            float3 v = PL3(P_V, p);
            v2 = dot(v, v);
            if (Flag(F_FENE))
                w2 = FeneWave2(PL6(P_CPOL, p), PL(P_MASS, p) / max(PL(P_V0, p), 1e-30f));
        }
        float mx = WaveActiveMax(v2);
        float mw = WaveActiveMax(w2);
        if (WaveIsFirstLane() && mx > 0.0f)
        {
            uint o;
            g_meta.InterlockedMax(CounterAddr(C_VMAX), asuint(mx), o);
        }
        if (WaveIsFirstLane() && mw > 0.0f)
        {
            uint o;
            g_meta.InterlockedMax(CounterAddr(C_FENE_C2), asuint(mw), o);
        }
    }
}

// particles in (load_particles / add_particles): p_n full records from g_io written at p_idx.. (72 floats each: x 0-2,
// v 3-5, C 6-14, J - 1 15, V0 16, mass 17, D 18-26, W 27-29, lam 30 (int), kind 31 (int), M2 32-40, csv 41, xi 42,
// Er 43-51, En 52-60, age 61, -, -, the polymer's c 64-69, -, -); n_part becomes p_idx + p_n (a full load: p_idx = 0; append: the current count)
float IoF(uint b, uint i) { return asfloat(g_io.Load(b + i * 4)); }
float3 IoF3(uint b, uint i) { return float3(IoF(b, i), IoF(b, i + 1), IoF(b, i + 2)); }
float3x3 IoF9(uint b, uint i)
{
    float3x3 m;
    [unroll] for (int r = 0; r < 3; r++)
        m[r] = IoF3(b, i + 3 * r);
    return m;
}

[numthreads(64, 1, 1)] void AmpmLoad(uint3 tid : SV_DispatchThreadID)
{
    for (uint i = tid.x; i < p_n; i += GST())
    {
        uint p = p_idx + i;
        if (p >= s_cap.w)
            break;
        uint b = i * RECORD_BYTES;
        PS3(P_X, p, IoF3(b, 0));
        PS3(P_V, p, IoF3(b, 3));
        PS9(P_C, p, IoF9(b, 6));
        PS(P_JM1, p, IoF(b, 15));
        PS(P_V0, p, IoF(b, 16));
        PS(P_MASS, p, IoF(b, 17));
        PS9(P_D, p, IoF9(b, 18));
        PS3(P_W, p, IoF3(b, 27));
        PSI(P_LAM, p, asint(IoF(b, 30)));
        PSI(P_KIND, p, asint(IoF(b, 31)));
        PS9(P_M2, p, IoF9(b, 32));
        PS(P_CSV, p, IoF(b, 41));
        PS(P_XI, p, IoF(b, 42));
        PS9(P_ER, p, IoF9(b, 43));
        PS9(P_EN, p, IoF9(b, 52));
        PS(P_AGE, p, IoF(b, 61));
        PS6(P_CPOL, p, float3x3(IoF(b, 64), IoF(b, 67), IoF(b, 68), IoF(b, 67), IoF(b, 65), IoF(b, 69), IoF(b, 68), IoF(b, 69), IoF(b, 66)));
        PS(P_PUSH, p, 0.0f);
        PSI(P_ACTIVE, p, 1);
        PSI(P_LEV, p, 0);
        PSI(P_FLAT, p, 1);
        PS(P_JDT, p, -1.0f);
    }
    if (tid.x == 0)
        g_meta.Store(CounterAddr(C_NPART), min(p_idx + p_n, s_cap.w));
}

// slots from n_part to the capacity inactive (after a full load that shrank the set)
[numthreads(64, 1, 1)] void AmpmDeactivate(uint3 tid : SV_DispatchThreadID)
{
    uint n = Counter(C_NPART);
    for (uint p = n + tid.x; p < s_cap.w; p += GST())
        PSI(P_ACTIVE, p, 0);
}

// the particles out into g_io, the same 64-float records (62: the leaf level, 63: active; both as ints)
void IoS(uint b, uint i, float v) { g_io.Store(b + i * 4, asuint(v)); }
void IoS3(uint b, uint i, float3 v)
{
    [unroll] for (int a = 0; a < 3; a++)
        IoS(b, i + a, v[a]);
}
void IoS9(uint b, uint i, float3x3 m)
{
    [unroll] for (int r = 0; r < 3; r++)
        IoS3(b, i + 3 * r, m[r]);
}

[numthreads(64, 1, 1)] void AmpmExport(uint3 tid : SV_DispatchThreadID)
{
    uint n = Counter(C_NPART);
    for (uint p = tid.x; p < n; p += GST())
    {
        uint b = p * RECORD_BYTES;
        IoS3(b, 0, PL3(P_X, p));
        IoS3(b, 3, PL3(P_V, p));
        IoS9(b, 6, PL9(P_C, p));
        IoS(b, 15, PL(P_JM1, p));
        IoS(b, 16, PL(P_V0, p));
        IoS(b, 17, PL(P_MASS, p));
        IoS9(b, 18, PL9(P_D, p));
        IoS3(b, 27, PL3(P_W, p));
        IoS(b, 30, asfloat(PLI(P_LAM, p)));
        IoS(b, 31, asfloat(PLI(P_KIND, p)));
        IoS9(b, 32, PL9(P_M2, p));
        IoS(b, 41, PL(P_CSV, p));
        IoS(b, 42, PL(P_XI, p));
        IoS9(b, 43, PL9(P_ER, p));
        IoS9(b, 52, PL9(P_EN, p));
        IoS(b, 61, PL(P_AGE, p));
        IoS(b, 62, asfloat(PLI(P_LEV, p)));
        IoS(b, 63, asfloat(PLI(P_ACTIVE, p)));
        float3x3 cp = PL6(P_CPOL, p);
        IoS3(b, 64, float3(cp[0][0], cp[1][1], cp[2][2]));
        IoS3(b, 67, float3(cp[0][1], cp[0][2], cp[1][2]));
    }
}

// ---------------------------------------------------------------- host pokes: p_n words between g_io (from 0) and the meta
// buffer (from byte p_idx): the layout, the counters (the big buffers never leave the unordered-access state)
[numthreads(64, 1, 1)] void AmpmCopyIn(uint3 tid : SV_DispatchThreadID)
{
    for (uint i = tid.x; i < p_n; i += GST())
        g_meta.Store(p_idx + i * 4, g_io.Load(i * 4));
}

[numthreads(64, 1, 1)] void AmpmCopyOut(uint3 tid : SV_DispatchThreadID)
{
    for (uint i = tid.x; i < p_n; i += GST())
        g_io.Store(i * 4, g_meta.Load(p_idx + i * 4));
}

// ---------------------------------------------------------------- particle sort (sort_particles, ampm.py:625-685): by the
// slot of the B-spline base node's block and the node in it (runs of equal base become contiguous: the wave sums of the
// P2G merge them; neighbours in space become neighbours in memory). A counting sort over CAP * 64 + 1 bins (the last:
// particles without a listed block); after the lists are built, every few substeps; the two particle buffers swap.
uint SortBins() { return s_sort.w; }

[numthreads(64, 1, 1)] void AmpmSortClear(uint3 tid : SV_DispatchThreadID)
{
    for (uint i = tid.x; i < SortBins(); i += GST())
        g_sort.Store(i * 4, 0);
}

[numthreads(64, 1, 1)] void AmpmSortCount(uint3 tid : SV_DispatchThreadID)
{
    uint n = Counter(C_NPART);
    for (uint p = tid.x; p < n; p += GST())
    {
        uint key = SortBins() - 1;
        if (PLI(P_ACTIVE, p) == 1)
        {
            int e = PLI(P_LEV, p);
            int3 I = (int3)floor((PL3(P_X, p) - Ok(e)) / Hk(e) - 0.5f) + PAD;
            uint s1 = SlotOf(e, I);
            if (s1 != EMPTY)
                key = (s1 - 1) * 64 + LocalOf(I);
        }
        uint rank;
        g_sort.InterlockedAdd(key * 4, 1, rank);
        g_sort.Store(s_sort.y + p * 4, key);
        g_sort.Store(s_sort.z + p * 4, rank);
    }
}

// exclusive scan of the bins: 1024 a group (16 a thread), the groups' totals, then added back
groupshared uint gs_scan[64];

uint ScanGroup(uint lid, uint s)
{
    gs_scan[lid] = s;
    GroupMemoryBarrierWithGroupSync();
    [unroll] for (uint off = 1; off < 64; off <<= 1)
    {
        uint t = lid >= off ? gs_scan[lid - off] : 0;
        GroupMemoryBarrierWithGroupSync();
        gs_scan[lid] += t;
        GroupMemoryBarrierWithGroupSync();
    }
    return gs_scan[lid] - s; // exclusive
}

[numthreads(64, 1, 1)] void AmpmScanLocal(uint3 gid : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    uint base = gid.x * 1024 + lid.x * 16;
    uint v[16];
    uint s = 0;
    [unroll] for (uint i = 0; i < 16; i++)
    {
        uint b = base + i;
        uint c = b < SortBins() ? g_sort.Load(b * 4) : 0;
        v[i] = s;
        s += c;
    }
    uint ex = ScanGroup(lid.x, s);
    [unroll] for (uint i2 = 0; i2 < 16; i2++)
    {
        uint b = base + i2;
        if (b < SortBins())
            g_sort.Store(b * 4, v[i2] + ex);
    }
    if (lid.x == 63)
        g_sort.Store(s_sort.x + gid.x * 4, ex + s);
}

[numthreads(64, 1, 1)] void AmpmScanSums(uint3 lid : SV_GroupThreadID)
{
    uint groups = (SortBins() + 1023) / 1024;
    uint base = lid.x * 16;
    uint v[16];
    uint s = 0;
    [unroll] for (uint i = 0; i < 16; i++)
    {
        uint b = base + i;
        uint c = b < groups ? g_sort.Load(s_sort.x + b * 4) : 0;
        v[i] = s;
        s += c;
    }
    uint ex = ScanGroup(lid.x, s);
    [unroll] for (uint i2 = 0; i2 < 16; i2++)
    {
        uint b = base + i2;
        if (b < groups)
            g_sort.Store(s_sort.x + b * 4, v[i2] + ex);
    }
}

[numthreads(64, 1, 1)] void AmpmScanAdd(uint3 gid : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    uint add = g_sort.Load(s_sort.x + gid.x * 4);
    [unroll] for (uint i = 0; i < 16; i++)
    {
        uint b = gid.x * 1024 + lid.x * 16 + i;
        if (b < SortBins())
            g_sort.Store(b * 4, g_sort.Load(b * 4) + add);
    }
}

// every particle's planes to its place in the other buffer
[numthreads(64, 1, 1)] void AmpmSortScatter(uint3 tid : SV_DispatchThreadID)
{
    uint n = Counter(C_NPART);
    for (uint p = tid.x; p < n; p += GST())
    {
        uint key = g_sort.Load(s_sort.y + p * 4);
        uint dst = g_sort.Load(key * 4) + g_sort.Load(s_sort.z + p * 4);
        [loop] for (uint plane = 0; plane < PART_PLANES; plane++)
            g_part2.Store(PAddr(plane, dst), g_part.Load(PAddr(plane, p)));
    }
}

// ---------------------------------------------------------------- the game's side (ours): the tiles that want solid bricks
// and the render snapshot, at the end of a chunk. Requests: every tile with particles (seeds) and the tiles within p_n
// tiles of a seed (the liquid can get there before the next bricks: the host picks p_n from the speed and the lag)
uint ReqFlagAddr(uint t) { return s_req1.x + t * 4; }
uint ReqSeedAddr(uint i) { return s_req1.y + i * 4; }
uint ReqAddr(uint i) { return s_req1.z + i * 4; }

// the last chunk's flags back to zero (through its lists)
[numthreads(64, 1, 1)] void AmpmReqReset(uint3 tid : SV_DispatchThreadID)
{
    uint n1 = min(Counter(C_REQ1), (uint)s_req.x), n2 = min(Counter(C_REQ), (uint)s_req.x);
    for (uint i = tid.x; i < n1; i += GST())
        g_meta.Store(ReqFlagAddr(g_meta.Load(ReqSeedAddr(i))), 0);
    for (uint j = tid.x; j < n2; j += GST())
        g_meta.Store(ReqFlagAddr(g_meta.Load(ReqAddr(j)) & 0x0FFFFFFFu), 0); // (the block's tile; its level in 28 - 31)
}

[numthreads(1, 1, 1)] void AmpmReqZero(uint3 tid : SV_DispatchThreadID)
{
    g_meta.Store(CounterAddr(C_CHUNK), Counter(C_CHUNK) + 1);
    g_meta.Store(CounterAddr(C_REQ1), 0);
    g_meta.Store(CounterAddr(C_REQ), 0);
    g_meta.Store(CounterAddr(C_SNAP), 0);
    g_meta.Store(CounterAddr(C_LOWEST), asuint(1.0e30f));
    g_meta.Store2(CounterAddr(C_VOLUME), uint2(0, 0));
}

// a tile asked for (once): the block of its level it lies in (AmpmBlockOrigin; the block's first tile flagged, listed with
// the level in bits 28 - 31): one brick at that level's cell covers the block
void Request(int3 tz)
{
    if (any(tz < 0) || any(tz >= s_ntiles.xyz))
        return;
    uint k = AmpmBlockLevel(tz);
    uint t = (uint)TileIndex(AmpmBlockOrigin(tz, k));
    uint old;
    g_meta.InterlockedOr(ReqFlagAddr(t), 2u, old);
    if ((old & 2u) == 0)
    {
        uint i;
        g_meta.InterlockedAdd(CounterAddr(C_REQ), 1, i);
        if (i < (uint)s_req.x)
            g_meta.Store(ReqAddr(i), t | (k << 28));
        else
        {
            // past the list: unflagged again (AmpmReqReset only reaches the listed; flagged, it was never asked for again),
            // and stamped with this chunk: no solid data for it, the advection holds what goes there (the fail-safe)
            g_meta.InterlockedAnd(ReqFlagAddr(t), 0xFDu, old);
            g_meta.InterlockedOr(ReqFlagAddr(t), (Counter(C_CHUNK) & 0xFFFFFFu) << 8, old);
        }
    }
}

// a seed: a tile the liquid is in or goes through, with the coarsest leaf level of its particles (flag bits 4 - 7: the
// level + 1). full (flag bit 2): dilated over the whole stencil and wall band (AmpmReqDilate) - where the liquid is, where
// its way meets a solid, where it lands; a tile it only passes through in the air, a tile round (2026-11-13, the game's
// own finish, 24 mL from some 40 emitters: every point of every way dilated 13^3 tiles asked for up to 1.9 million a chunk
// against room for 32768; the tiles left out had no solid, their particles went through the floor, and their ways - meeting
// no solid there - ran on and asked for more)
void Seed(int3 tz, int e, bool full)
{
    if (any(tz < 0) || any(tz >= s_ntiles.xyz))
        return;
    uint t = (uint)TileIndex(tz);
    uint old;
    g_meta.InterlockedOr(ReqFlagAddr(t), 1u | (full ? 4u : 0u) | ((uint)(e + 1) << 4), old);
    if ((old & 1u) == 0)
    {
        uint i;
        g_meta.InterlockedAdd(CounterAddr(C_REQ1), 1, i);
        if (i < (uint)s_req.x)
            g_meta.Store(ReqSeedAddr(i), t);
        else
        {
            // past the list: not a seed (its flags back, as Request), and stamped as Request does: no solid data for it
            g_meta.InterlockedAnd(ReqFlagAddr(t), 0x0Au, old);
            g_meta.InterlockedOr(ReqFlagAddr(t), (Counter(C_CHUNK) & 0xFFFFFFu) << 8, old);
        }
    }
}

// the seeds: each particle's tile (p_n 1), then the tiles on its way within the lag p_dt (s) (p_n 2: a jet asks ahead of
// itself). Two passes so that the list has every particle's own tile before any tile ahead: past the list's end (14 mL in
// the game, 2026-11-13) what goes is the look-ahead, never where the liquid is.
// Its way: the ballistic path, as the emitters' seeds (AmpmReqEmit). At its velocity alone the sweep left out the fall: the
// liquid that leaves a body's edge nearly at rest falls 0.44 m in a 0.3 s lag, and found a floor no brick had been asked
// for (the game, 2026-11-13). The path ends in a solid the bricks already show: a particle lying on a body asks for the
// few tiles down to it, not for a column through it
[numthreads(64, 1, 1)] void AmpmReqMark(uint3 tid : SV_DispatchThreadID)
{
    PART_LOOP
    {
        if (!Active(p))
            continue;
        float3 x = PL3(P_X, p);
        int e = clamp(PLI(P_LEV, p), 0, KMAX());
        if (p_n == 1u)
        {
            Seed(TileOf(x), e, true);
            continue;
        }
        float3 v = PL3(P_V, p);
        float3 g = s_grav.xyz;
        float way = length(v) * p_dt + 0.5f * length(g) * p_dt * p_dt;
        uint steps = min((uint)ceil(way / (4.0f * H0())), 64u);
        for (uint k = 1; k <= steps; k++)
        {
            float t = p_dt * (float)k / (float)steps;
            float3 y = clamp(x + v * t + 0.5f * g * t * t, 0.0f, s_hi.xyz);
            float3 n;
            float cosw;
            bool meets = SolidPhi(y, n, cosw) < 0.0f;
            Seed(TileOf(y), e, meets);
            if (meets)
                break;
        }
        // Where it lands if it leaves its support near here: the bricks round it (its tile and eight around, as far as it
        // moves sideways in the lag, two tiles at least) say how far down from their middle the first surface is (the
        // bridge's drop, word 504); a landing farther than the dilation reaches is seeded. A particle on a body's top asks
        // so for the floor below the edge before it runs over it: off an edge it falls 10 - 15 cm in about 0.14 s, faster
        // than bricks from a seed taken as it falls come (0.1 - 0.3 s in the game). Particles only, never the bricks
        // themselves: a landing's own bricks would keep asking for it after the liquid has gone
        float gl = length(g);
        if (gl < 1e-6f || !Flag(F_SOLIDS))
            continue;
        float3 up = -g / gl;
        float3 side = v - dot(v, up) * up;
        float tile = 4.0f * H0();
        float around = max(2.0f * tile, length(side) * p_dt);
        float3 a1 = abs(up.y) < 0.9f ? normalize(cross(up, float3(0, 1, 0))) : normalize(cross(up, float3(1, 0, 0)));
        float3 a2 = cross(up, a1);
        for (uint d = 0; d < 9u; d++)
        {
            float ang = 0.785398163f * (float)d;
            float3 y = clamp(x + (d == 8u ? 0.0f : around) * (cos(ang) * a1 + sin(ang) * a2), 0.0f, s_hi.xyz);
            int3 ty = TileOf(y);
            uint b1 = g_solid.Load(s_solid1.x + TileIndex(ty) * 4);
            if (b1 == 0)
                continue;
            uint bw = (b1 - 1) * BRICK_WORDS;
            float drop = asfloat(g_solid.Load(s_solid1.y + (bw + 504) * 4));
            if (!(drop > 2.0f * tile))
                continue; // none, or near enough for the seeds' own dilation
            // from its brick's middle (word 505 its level, 506 its block's first tile)
            uint bk = min(g_solid.Load(s_solid1.y + (bw + 505) * 4), 3u);
            uint bo = g_solid.Load(s_solid1.y + (bw + 506) * 4);
            int3 boz = int3((int)(bo / (uint)(s_ntiles.y * s_ntiles.z)), (int)((bo / (uint)s_ntiles.z) % (uint)s_ntiles.y), (int)(bo % (uint)s_ntiles.z));
            float3 land = clamp(((float3)(boz * 4) + 2.0f * (float)(1u << bk)) * H0() - up * drop, 0.0f, s_hi.xyz);
            int3 tl = TileOf(land);
            Seed(tl, clamp(LevTile(tl), 0, KMAX()), true);
        }
    }
}

// ours: the emitters' paths (the host's list in io, 32 bytes each: the nozzle in the box, -, its velocity, -), seeded along
// their ballistic path for the lag p_dt at the level the layout has there: bricks along a jet before its liquid gets there
// (the host holds a new jet back until bricks from these seeds are in; its particles then seed their own way on). The path
// ends in a solid the bricks already show, as the particles' (AmpmReqMark): on through the body it went on to the floor
// under her, and with every seed dilated 13^3 tiles a jet onto her belly asked for 18980 tiles (the game, 2026-11-13). One
// thread a path, its points in order
[numthreads(64, 1, 1)] void AmpmReqEmit(uint3 tid : SV_DispatchThreadID)
{
    const uint per = 128u;
    for (uint i = tid.x; i < p_n; i += GST())
    {
        float3 x0 = asfloat(g_io.Load3(i * 32u));
        float3 v = asfloat(g_io.Load3(i * 32u + 16u));
        for (uint k = 0u; k < per; k++)
        {
            float t = p_dt * (float)k / (float)(per - 1u);
            float3 x = x0 + v * t + 0.5f * s_grav.xyz * t * t;
            if (any(x < 0.0f) || any(x > s_hi.xyz))
                break;
            int3 tz = TileOf(x);
            float3 n;
            float cosw;
            bool meets = SolidPhi(x, n, cosw) < 0.0f;
            // the nozzle's tile and where the jet meets a solid in full, the way between a tile round
            Seed(tz, clamp(LevTile(tz), 0, KMAX()), meets || k == 0u);
            if (meets)
                break;
        }
    }
}

// the requests: round each seed as far as the stencil and the wall band of the next coarser level reach (2.5 h, and a
// tile; a relayout can make the leaf a level coarser before bricks from these requests arrive). One thread per seed and
// offset of the widest reach (p_n: its radius in tiles)
[numthreads(64, 1, 1)] void AmpmReqDilate(uint3 tid : SV_DispatchThreadID)
{
    int rmax = (int)p_n;
    int side = 2 * rmax + 1;
    uint per = (uint)(side * side * side);
    uint n1 = min(Counter(C_REQ1), (uint)s_req.x);
    for (uint q = tid.x; q < n1 * per; q += GST())
    {
        uint t = g_meta.Load(ReqSeedAddr(q / per));
        uint flags = g_meta.Load(ReqFlagAddr(t));
        int e = (int)((flags >> 4) & 15u) - 1;
        int ec = min(e + 1, KMAX());
        // a seed in full the next coarser level's stencil and wall band (2.5 h) and a tile; one the liquid only passes through,
        // a tile round (Seed). (2026-11-13: 1.5 h instead let the game's own finish through the floor with no request over
        // the room - the 2.5 h is the margin the liquid moves on before its bricks come, not only the walls' band)
        int r = (flags & 4u) != 0u ? (int)ceil(2.5f * (float)(1u << (uint)ec) / 4.0f) + 1 : 1;
        uint o = q % per;
        int3 dd = int3((int)(o / (uint)(side * side)), (int)((o / (uint)side) % (uint)side), (int)(o % (uint)side)) - rmax;
        if (any(abs(dd) > r))
            continue;
        int3 tz = int3((int)(t / (uint)(s_ntiles.y * s_ntiles.z)), (int)((t / (uint)s_ntiles.z) % (uint)s_ntiles.y), (int)(t % (uint)s_ntiles.z));
        Request(tz + dd);
    }
}

// the snapshot: a 256-byte header (particles, requests, the most requests, -, the origin, h0, the tiles), the requested
// tiles, then the active particles (32 bytes each: world position, the radius of a sphere of its volume, the velocity the
// drawing moves it on by (the solid's it lies on), kind)
[numthreads(64, 1, 1)] void AmpmSnapshot(uint3 tid : SV_DispatchThreadID)
{
    uint maxr = (uint)s_req.x;
    uint nreq = min(Counter(C_REQ), maxr);
    uint partAt = (256 + maxr * 4 + 15) / 16 * 16;
    for (uint j = tid.x; j < nreq; j += GST())
        g_snap.Store(256 + j * 4, g_meta.Load(ReqAddr(j)));
    uint n = Counter(C_NPART);
    for (uint p = tid.x; p < n; p += GST())
    {
        if (PLI(P_ACTIVE, p) != 1)
            continue;
        uint i;
        g_meta.InterlockedAdd(CounterAddr(C_SNAP), 1, i);
        float vol = max(PL(P_V0, p) * (1.0f + PL(P_JM1, p)), 0.0f);
        float r = pow(vol * 0.2387324f, 1.0f / 3.0f); // (3 V / (4 pi))^(1/3)
        // where it is drawn (2026-11-18: the film looked like flour): a particle finer than its leaf level (under 0.31
        // of the cell, a full cell's particle: LiquidAmpmSplat) lies wherever it drifted within its cell - up to a cell off the
        // solid the solver holds it against at the cell's resolution only. Drawn there, a sheet on her side stood out past her
        // outline against the futon far behind, taken for liquid in the air (white puffs with dark rims beside her waist,
        // renders 20261118_150243), and the sheets' fronts rose a centimetre off the skin. Within 1.5 cells (a quadratic
        // B-spline's reach) of a solid it is drawn on it: its own radius out along the distance's gradient (from inside, out).
        // The snapshot is the drawing's only (the bridge's surface); the lowest particle below and the engine keep its place
        float3 xd = PL3(P_X, p);
        float hl = H0() * (float)(1u << (uint)clamp(PLI(P_LEV, p), 0, 3));
        // the velocity the drawing moves it on by from the snapshot's time to the frame's (LiquidAmpmSplat: up to 0.1 s; the
        // simulation runs behind the game's clock, the body is drawn where it is now). (2026-11-18: it looked as if
        // there were an explosion, particles apart in the air) It was the particle's own velocity: right for a body in
        // steady motion, wrong wherever the velocity changes within that time - a jet's particles reaching the skin at 1.5 m/s
        // stop within millimetres, and each was drawn up to 13 cm on along the skin or past it (a fan of dots round every
        // landing the simulation does not have: its liquid there is one body, LIQUID_AMPM_DUMP), a jet in the air pulled apart
        // by its particles' differences in speed. What the drawing has to make up for is the solid's motion, not the liquid's:
        // liquid lying on a moving body must stay on the body as drawn. So the velocity of the solid it lies on or near (the
        // bricks' surface velocity; whole within three of its level's cells, none past six), and liquid in flight as the
        // simulation has it, that much late
        float3 vd = 0;
        if (Flag(F_SOLIDS))
        {
            float3 sn, sv;
            float sc;
            float phi = SolidPhiV(xd, sn, sc, sv);
            vd = sv * saturate(2.0f - phi / (3.0f * hl));
            if (r < 0.31f * hl && phi < 1.5f * hl)
                xd += sn * (r - phi);
        }
        g_snap.Store4(partAt + i * 32, asuint(float4(s_world.xyz + xd, r)));
        // its kind, and its level in bits 8 - 11 (for diagnostics: the bridge sizes its kernel by its volume, LiquidAmpmSplat)
        uint kindLevel = (uint)PLI(P_KIND, p) | ((uint)clamp(PLI(P_LEV, p), 0, 15) << 8);
        g_snap.Store4(partAt + i * 32 + 16, uint4(asuint(vd), kindLevel));
        // the lowest particle (its height in the box along -gravity: the checks see whether a floor holds)
        float up = max(dot(PL3(P_X, p), -normalize(s_grav.xyz)), 0.0f);
        uint o;
        g_meta.InterlockedMin(CounterAddr(C_LOWEST), asuint(up), o);
        g_meta.InterlockedAdd64(CounterAddr(C_VOLUME), (int64_t)round(clamp(vol * (9.2e12f / (64.0f * H0() * H0() * H0())), 0.0f, 9.0e18f)));
    }
    // (2026-11-17) the liquid past the faces handed to the films: the ring as it is (the header gives the count so far)
    uint nl = min(Counter(C_LEFT), LEFT_CAP);
    for (uint q2 = tid.x; q2 < nl; q2 += GST())
    {
        g_snap.Store4(s_meta2.w + q2 * 32u, g_meta.Load4(s_meta2.z + q2 * 32u));
        g_snap.Store4(s_meta2.w + q2 * 32u + 16u, g_meta.Load4(s_meta2.z + q2 * 32u + 16u));
    }
}

// the header, after the particles (one thread)
[numthreads(1, 1, 1)] void AmpmSnapshotHeader(uint3 tid : SV_DispatchThreadID)
{
    g_snap.Store4(0, uint4(Counter(C_SNAP), min(Counter(C_REQ), (uint)s_req.x), (uint)s_req.x, Counter(C_KILLED)));
    g_snap.Store4(16, asuint(float4(s_world.xyz, H0())));
    // (2026-11-17) the leftovers for the films: how many so far (entry i at ring place i % LEFT_CAP), where the ring starts
    g_snap.Store2(48, uint2(Counter(C_LEFT), s_meta2.w));
    g_snap.Store4(32, uint4((uint)s_ntiles.x, (uint)s_ntiles.y, (uint)s_ntiles.z, Counter(C_NPART)));
}

// ---------------------------------------------------------------- tile statistics for the layout controller (tile_stats,
// ampm.py:580-617): into g_io per tile the liquid's volume (64-bit fixed point, 2^63 / 1e6 for a tile's volume a million
// times over), its fastest particle (float bits), its particles; the misplaced particles counted (C_MISPLACED)
float TileVolumeScale() { return 9.2e12f / (64.0f * H0() * H0() * H0()); }

[numthreads(64, 1, 1)] void AmpmTileStatsClear(uint3 tid : SV_DispatchThreadID)
{
    uint n = (uint)(s_ntiles.x * s_ntiles.y * s_ntiles.z);
    for (uint t = tid.x; t < n; t += GST())
    {
        g_io.Store2(t * 8, uint2(0, 0));
        g_io.Store(n * 8 + t * 4, 0);
        g_io.Store(n * 12 + t * 4, 0);
        g_io.Store(n * 16 + t * 4, 0);
        g_io.Store(n * 20 + t * 4, 0);
    }
    if (tid.x == 0)
        g_meta.Store(CounterAddr(C_MISPLACED), 0);
}

[numthreads(64, 1, 1)] void AmpmTileStats(uint3 tid : SV_DispatchThreadID)
{
    uint n = (uint)(s_ntiles.x * s_ntiles.y * s_ntiles.z);
    PART_LOOP
    {
        if (!Active(p))
            continue;
        int3 tc = TileOf(PL3(P_X, p));
        uint t = (uint)TileIndex(tc);
        float vol = PL(P_V0, p) * (1.0f + PL(P_JM1, p));
        g_io.InterlockedAdd64(t * 8, (int64_t)round(clamp(vol * TileVolumeScale(), 0.0f, 9.0e18f)));
        uint o;
        g_io.InterlockedMax(n * 8 + t * 4, asuint(length(PL3(P_V, p))), o);
        g_io.InterlockedAdd(n * 12 + t * 4, 1, o);
        // ours (2026-11-14): the particles within a cell of a solid (their own level's), the controller's wall films: a
        // layer on a wall thinner than the cell slid off as if without friction at 8 mm (the 0.25 mm reference stopped it
        // where 2 mm cells did), and the controller weighed a film on her skin as any free surface. Also those that reach
        // one along their way within p_dt (s: until the layout after this one can land), sampled at five points of it - the
        // buffer an adaptive grid keeps round a feature for the steps between regrids (Berger & Colella 1989): refined only
        // once it lay there, the spurt had landed and slid on the coarse cells and the split particles kept sliding (the
        // 0.25 mm reference's spurt, 14.5 mm off where the 2 mm cells from the start were 0.3 mm off)
        if (Flag(F_SOLIDS))
        {
            float3 wn;
            float wc;
            float hk = Hk(clamp(PLI(P_LEV, p), 0, KMAX()));
            float3 x = PL3(P_X, p);
            float3 v = PL3(P_V, p);
            bool reaches = false;
            [loop] for (int si = 0; si <= 4 && !reaches; si++)
                reaches = SolidPhi(x + v * (p_dt * 0.25f * (float)si), wn, wc) < hk;
            if (reaches)
                g_io.InterlockedAdd(n * 16 + t * 4, 1, o);
        }
        // ours (2026-11-14, item (ii)): the tiles this particle reaches before the layout after this one can land
        // (p_dt: that time; x + v t + g t^2 / 2, sampled half a finest tile apart), marked for the controller: 1 liquid to be,
        // 2 a wall film to be (within a cell of a solid there). An adaptive grid keeps its fine cells a buffer ahead of what
        // moves (Berger & Colella 1989, the buffer zone round the flagged cells for the steps between regrids); without it
        // the 0.25 mm reference's spurt flew into the coarse tiles between two relayouts and landed as 8 - 16 mm liquid
        // (273 - 351 of its particles misplaced; 1.8 - 5.6 mm off with every tile it lay in at 2 mm)
        if (p_dt > 0.0f)
        {
            float3 wn2;
            float wc2;
            float hk2 = Hk(clamp(PLI(P_LEV, p), 0, KMAX()));
            float3 x2 = PL3(P_X, p);
            float3 v2 = PL3(P_V, p);
            float span = length(v2) * p_dt + 0.5f * length(s_grav.xyz) * p_dt * p_dt;
            uint ns = (uint)clamp(ceil(span / (2.0f * H0())), 1.0f, 64.0f);
            [loop] for (uint sj = 1; sj <= ns; sj++)
            {
                float tau = p_dt * (float)sj / (float)ns;
                float3 y = x2 + v2 * tau + 0.5f * s_grav.xyz * (tau * tau);
                if (any(y < 0.0f) || any(y >= s_hi.xyz))
                    break;
                uint t2 = (uint)TileIndex(TileOf(y));
                uint mark = (Flag(F_SOLIDS) && SolidPhi(y, wn2, wc2) < hk2) ? 2u : 1u;
                g_io.InterlockedMax(n * 20 + t2 * 4, mark, o);
            }
        }
        int e = LevTile(tc);
        int lam = PLI(P_LAM, p);
        uint kf = g_meta.Load(s_req1.w + t * 4);
        if (lam > e || (lam < e && kf == 0))
            g_meta.InterlockedAdd(CounterAddr(C_MISPLACED), 1, o);
    }
}

// ours (2026-11-17): the polymer's constitutive step alone, for its unit test (tests/gpu/ampm_fene.rs): every particle's
// conformation advanced p_idx steps of p_dt under its own C held as the velocity gradient (a homogeneous flow), the stress
// of the last step written to io (9 floats a particle)
[numthreads(64, 1, 1)] void AmpmFeneProbe(uint3 tid : SV_DispatchThreadID)
{
    uint n = Counter(C_NPART);
    for (uint p = tid.x; p < n; p += GST())
    {
        float3x3 c = PL6(P_CPOL, p);
        float3x3 L = PL9(P_C, p);
        float3x3 tp = (float3x3)0;
        for (uint s = 0; s < p_idx; s++)
        {
            float3x3 cn;
            tp = FeneStep(c, L, p_dt, cn);
            c = cn;
        }
        PS6(P_CPOL, p, c);
        IoS9(p * 36, 0, tp);
    }
}
