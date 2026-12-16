// BC7 encoder on the game's D3D11 device (cs_5_0; TexCompress.h): one thread per 4x4 block of one mip level of an RGBA8
// texture. Each block's 128 bits are written as one R32G32B32A32_UINT texel; the native side then copies that texture into
// the BC7 texture (CopySubresourceRegion between a block-compressed format and the uncompressed format of the same block
// size, D3D10.1 and later).
//
// Written from the format's specification (Microsoft, "BC7 Format"; Khronos Data Format Specification 1.3, section BC7):
// the bit layouts, the 2-subset partition and anchor tables, the interpolation weights. Modes tried:
//   6  one subset, RGBA 7 bits + a p-bit per endpoint, 4-bit indices (smooth areas, gradients)
//   5  one subset, RGB 7 bits and alpha 8 bits with their own 2-bit indices (alpha not following the colour)
//   1  two subsets, RGB 6 bits + a p-bit per subset, 3-bit indices (opaque blocks with an edge)
//   3  two subsets, RGB 7 bits + a p-bit per endpoint, 2-bit indices (opaque blocks with a hard two-colour edge)
//   7  two subsets, RGBA 5 bits + a p-bit per endpoint, 2-bit indices (cut-out edges)
// Not tried: modes 0 and 2 (three subsets) and 4. Anime card textures are mostly one or two colours plus a line per block,
// which the two-subset modes cover; the error of each mode decides (alpha error counts AlphaWeight times: an alpha that was
// 255 or 0 must stay so, materials are classified by it).
//
// Per subset: endpoints from the principal axis of the pixels (power iteration on the covariance), quantised with the
// mode's p-bits, indices by nearest palette entry, then least-squares endpoint refinement from those indices (two rounds).
// Two-subset partitions: all 64 rated by the scatter off each subset's principal line, the best Candidates encoded.
// The 16 indices of a block live packed 4 bits each in a uint2 (register pressure: arrays of 16 per call were too many).

Texture2D<float4> Source : register(t0);   // an UNORM view of the source (raw stored values, never sRGB-decoded)
RWTexture2D<uint4> Blocks : register(u0);  // one texel per block

cbuffer Bc7Params : register(b0)
{
    uint2 MipSize;     // texels of the source mip
    uint2 BlockCount;  // blocks of this mip (MipSize / 4 rounded up)
    uint Mip;          // the source mip level read
    uint Candidates;   // two-subset partitions fully encoded per mode (1 - 4)
    uint2 Unused;
};

// how much an alpha error counts against a colour error: an opaque block must stay exactly 255 (mode 6's p-bit would trade
// alpha 254 for a colour bit; materials are classified by alpha 1.0), a cut-out edge's 0 and 255 should stay put (a faint
// ghost where alpha was 0 shows on blended materials). Set per block in Bc7CS.
static float AlphaWeight;

// bit i = the subset of pixel i (i = 4 y + x)
static const uint Partition2[64] =
{
    0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80,
    0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
    0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE,
    0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
    0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A,
    0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
    0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C,
    0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22
};

// the anchor pixel of subset 1 (subset 0's is pixel 0): its index is stored without its top bit, which must be 0
static const uint Anchor2[64] =
{
    15, 15, 15, 15, 15, 15, 15, 15,
    15, 15, 15, 15, 15, 15, 15, 15,
    15,  2,  8,  2,  2,  8,  8, 15,
     2,  8,  2,  2,  8,  8,  2,  2,
    15, 15,  6,  8,  2,  8, 15, 15,
     2,  8,  2,  2,  2, 15, 15,  6,
     6,  2,  6,  8, 15, 15,  2,  2,
    15, 15, 15, 15, 15,  2,  2, 15
};

static const uint Weights2[4] = { 0, 21, 43, 64 };
static const uint Weights3[8] = { 0, 9, 18, 27, 37, 46, 55, 64 };
static const uint Weights4[16] = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

static int4 Px[16]; // the block's pixels, 0 - 255

uint Weight(uint bits, uint i)
{
    uint w = Weights4[i & 15];
    if (bits == 2)
        w = Weights2[i & 3];
    else if (bits == 3)
        w = Weights3[i & 7];
    return w;
}

bool InSubset(uint mask, uint s, uint i)
{
    return ((mask >> i) & 1) == s;
}

uint GetIndex(uint2 packed, uint i)
{
    return ((i < 8 ? packed.x : packed.y) >> ((i & 7) * 4)) & 15;
}

void SetIndex(inout uint2 packed, uint i, uint v)
{
    const uint shift = (i & 7) * 4;
    if (i < 8)
        packed.x = (packed.x & ~(15u << shift)) | (v << shift);
    else
        packed.y = (packed.y & ~(15u << shift)) | (v << shift);
}

// an n-bit stored value (the p-bit, if any, as its lowest bit) widened to 8 bits as the decoder does it
int Expand(int v, int n)
{
    return (v << (8 - n)) | (v >> (2 * n - 8));
}

// the stored c-bit component nearest to x with p-bit p (-1: none); returns the decoded value
int QuantizeChannel(float x, int c, int p, out int q)
{
    const int n = c + (p >= 0 ? 1 : 0);
    const float scaled = saturate(x / 255.0) * float((1 << n) - 1);
    const int guess = p >= 0 ? (int)floor((scaled - float(p)) * 0.5 + 0.5) : (int)floor(scaled + 0.5);
    int bestQ = 0;
    int bestV = 0;
    float bestE = 1e30;
    [unroll] for (int d = -1; d <= 1; d++)
    {
        const int qc = clamp(guess + d, 0, (1 << c) - 1);
        const int v = Expand(p >= 0 ? ((qc << 1) | p) : qc, n);
        const float e = abs(float(v) - x);
        if (e < bestE)
        {
            bestE = e;
            bestQ = qc;
            bestV = v;
        }
    }
    q = bestQ;
    return bestV;
}

int4 QuantizeEndpoint(float4 x, int c, int p, bool alpha, out int4 q, out float err)
{
    int4 v;
    v.r = QuantizeChannel(x.r, c, p, q.r);
    v.g = QuantizeChannel(x.g, c, p, q.g);
    v.b = QuantizeChannel(x.b, c, p, q.b);
    if (alpha)
        v.a = QuantizeChannel(x.a, c, p, q.a);
    else
    {
        v.a = 255;
        q.a = 0;
    }
    const float4 d = float4(v) - x;
    err = dot(d.rgb, d.rgb) + (alpha ? AlphaWeight * d.a * d.a : 0.0);
    return v;
}

// pbitMode: 0 none, 1 one p-bit shared by both endpoints, 2 one per endpoint
void QuantizePair(float4 lo, float4 hi, int c, int pbitMode, bool alpha, out int4 e0, out int4 e1, out int4 q0, out int4 q1,
                  out int p0, out int p1)
{
    int4 qa0, qa1, qb0, qb1;
    float ea0, ea1, eb0, eb1;
    // p-bit 0 / 1 (or no p-bit at all: the first pair)
    const int4 a0 = QuantizeEndpoint(lo, c, pbitMode == 0 ? -1 : 0, alpha, qa0, ea0);
    const int4 a1 = QuantizeEndpoint(hi, c, pbitMode == 0 ? -1 : 0, alpha, qa1, ea1);
    const int4 b0 = QuantizeEndpoint(lo, c, 1, alpha, qb0, eb0);
    const int4 b1 = QuantizeEndpoint(hi, c, 1, alpha, qb1, eb1);
    const bool shared1 = eb0 + eb1 < ea0 + ea1;
    const bool one0 = pbitMode == 0 ? false : (pbitMode == 1 ? shared1 : eb0 < ea0);
    const bool one1 = pbitMode == 0 ? false : (pbitMode == 1 ? shared1 : eb1 < ea1);
    e0 = one0 ? b0 : a0;
    q0 = one0 ? qb0 : qa0;
    p0 = one0 ? 1 : 0;
    e1 = one1 ? b1 : a1;
    q1 = one1 ? qb1 : qa1;
    p1 = one1 ? 1 : 0;
}

// the pixels' principal axis through their mean (alpha left out when the mode stores none), spanned to the extremes
void PrincipalEndpoints(uint mask, uint s, bool alpha, out float4 lo, out float4 hi)
{
    float4 sum = 0;
    float count = 0;
    float4x4 outer = 0;
    [loop] for (uint i = 0; i < 16; i++)
    {
        if (!InSubset(mask, s, i))
            continue;
        float4 x = float4(Px[i]);
        if (!alpha)
            x.a = 0;
        sum += x;
        count += 1;
        outer += float4x4(x * x.x, x * x.y, x * x.z, x * x.w);
    }
    const float4 mean = sum / max(count, 1.0);
    const float4x4 cov = outer - count * float4x4(mean * mean.x, mean * mean.y, mean * mean.z, mean * mean.w);
    // start from the covariance row of the widest channel: never at right angles to the principal axis
    float4 axis = cov[0];
    float widest = cov[0][0];
    [unroll] for (uint k = 1; k < 4; k++)
    {
        if (cov[k][k] > widest)
        {
            widest = cov[k][k];
            axis = cov[k];
        }
    }
    lo = mean;
    hi = mean;
    if (widest > 1e-2)
    {
        [loop] for (uint it = 0; it < 8; it++)
        {
            const float4 next = mul(cov, axis);
            const float len = length(next);
            if (len < 1e-6)
                break;
            axis = next / len;
        }
        axis = normalize(axis);
        float tmin = 1e30, tmax = -1e30;
        [loop] for (uint m = 0; m < 16; m++)
        {
            if (!InSubset(mask, s, m))
                continue;
            float4 d = float4(Px[m]) - mean;
            if (!alpha)
                d.a = 0;
            const float t = dot(d, axis);
            tmin = min(tmin, t);
            tmax = max(tmax, t);
        }
        lo = mean + axis * tmin;
        hi = mean + axis * tmax;
    }
    lo = clamp(lo, 0.0, 255.0);
    hi = clamp(hi, 0.0, 255.0);
    if (!alpha)
    {
        lo.a = 255;
        hi.a = 255;
    }
}

// each pixel of the subset to its nearest palette entry; returns the summed error
float AssignIndices(uint mask, uint s, int4 e0, int4 e1, uint bits, bool alpha, inout uint2 idx)
{
    const uint count = 1u << bits;
    float err = 0;
    [loop] for (uint i = 0; i < 16; i++)
    {
        if (!InSubset(mask, s, i))
            continue;
        float best = 1e30;
        uint bestJ = 0;
        [loop] for (uint k = 0; k < count; k++)
        {
            const uint w = Weight(bits, k);
            const int4 pal = int4((uint4(64 - w, 64 - w, 64 - w, 64 - w) * uint4(e0) + uint4(w, w, w, w) * uint4(e1) + 32u) >> 6);
            const float4 d = float4(pal - Px[i]);
            const float e = dot(d.rgb, d.rgb) + (alpha ? AlphaWeight * d.a * d.a : 0.0);
            if (e < best)
            {
                best = e;
                bestJ = k;
            }
        }
        SetIndex(idx, i, bestJ);
        err += best;
    }
    return err;
}

// least-squares endpoints for the subset's current indices
void Refine(uint mask, uint s, uint2 idx, uint bits, bool alpha, inout float4 lo, inout float4 hi)
{
    float a = 0, b = 0, c = 0;
    float4 r0 = 0, r1 = 0;
    [loop] for (uint i = 0; i < 16; i++)
    {
        if (!InSubset(mask, s, i))
            continue;
        const float w = float(Weight(bits, GetIndex(idx, i))) / 64.0;
        const float v = 1.0 - w;
        a += v * v;
        b += v * w;
        c += w * w;
        r0 += v * float4(Px[i]);
        r1 += w * float4(Px[i]);
    }
    const float det = a * c - b * b;
    if (abs(det) < 1e-4)
        return;
    lo = clamp((c * r0 - b * r1) / det, 0.0, 255.0);
    hi = clamp((a * r1 - b * r0) / det, 0.0, 255.0);
    if (!alpha)
    {
        lo.a = 255;
        hi.a = 255;
    }
}

// one subset of a mode: c bits per component, its p-bits, index bits; writes the subset's pixels' indices into idx
float FitSubset(uint mask, uint s, int c, int pbitMode, uint bits, bool alpha, out int4 q0, out int4 q1, out int p0, out int p1,
                inout uint2 idx)
{
    float4 lo, hi;
    PrincipalEndpoints(mask, s, alpha, lo, hi);
    float bestErr = 1e30;
    q0 = 0;
    q1 = 0;
    p0 = 0;
    p1 = 0;
    uint2 trial = idx;
    [loop] for (uint step = 0; step < 3; step++)
    {
        int4 e0, e1, a0, a1;
        int pp0, pp1;
        QuantizePair(lo, hi, c, pbitMode, alpha, e0, e1, a0, a1, pp0, pp1);
        const float err = AssignIndices(mask, s, e0, e1, bits, alpha, trial);
        if (err < bestErr)
        {
            bestErr = err;
            q0 = a0;
            q1 = a1;
            p0 = pp0;
            p1 = pp1;
            idx = trial;
        }
        if (bestErr <= 0.0)
            break;
        Refine(mask, s, trial, bits, alpha, lo, hi);
    }
    return bestErr;
}

// the anchor's index must have its top bit clear: otherwise swap the subset's endpoints and mirror its indices
void FixAnchor(uint mask, uint s, uint anchor, uint bits, inout int4 q0, inout int4 q1, inout int p0, inout int p1, inout uint2 idx)
{
    if (GetIndex(idx, anchor) < (1u << (bits - 1)))
        return;
    const int4 tq = q0;
    q0 = q1;
    q1 = tq;
    const int tp = p0;
    p0 = p1;
    p1 = tp;
    const uint top = (1u << bits) - 1;
    [loop] for (uint i = 0; i < 16; i++)
        if (InSubset(mask, s, i))
            SetIndex(idx, i, top - GetIndex(idx, i));
}

// appends value's low `bits` bits at bit `pos` of the block, least significant first
void Put(inout uint4 block, inout uint pos, uint value, uint bits)
{
    const uint w = pos >> 5;
    const uint o = pos & 31;
    const uint low = value << o;
    if (w == 0)
        block.x |= low;
    else if (w == 1)
        block.y |= low;
    else if (w == 2)
        block.z |= low;
    else
        block.w |= low;
    if (o + bits > 32)
    {
        const uint high = value >> (32 - o);
        if (w == 0)
            block.y |= high;
        else if (w == 1)
            block.z |= high;
        else
            block.w |= high;
    }
    pos += bits;
}

float EncodeMode6(out uint4 block)
{
    uint2 idx = 0;
    int4 q0, q1;
    int p0, p1;
    const float err = FitSubset(0, 0, 7, 2, 4, true, q0, q1, p0, p1, idx);
    FixAnchor(0, 0, 0, 4, q0, q1, p0, p1, idx);
    block = 0;
    uint pos = 0;
    Put(block, pos, 1u << 6, 7);
    [unroll] for (uint ch = 0; ch < 4; ch++)
    {
        Put(block, pos, uint(q0[ch]), 7);
        Put(block, pos, uint(q1[ch]), 7);
    }
    Put(block, pos, uint(p0), 1);
    Put(block, pos, uint(p1), 1);
    [loop] for (uint i = 0; i < 16; i++)
        Put(block, pos, GetIndex(idx, i), i == 0 ? 3 : 4);
    return err;
}

// alpha alone: 8-bit endpoints, 2-bit indices
float FitAlpha(out int a0, out int a1, out uint2 ai)
{
    float lo = 255, hi = 0;
    [loop] for (uint i = 0; i < 16; i++)
    {
        lo = min(lo, float(Px[i].a));
        hi = max(hi, float(Px[i].a));
    }
    float bestErr = 1e30;
    a0 = 0;
    a1 = 0;
    ai = 0;
    [loop] for (uint step = 0; step < 3; step++)
    {
        const int e0 = clamp((int)floor(lo + 0.5), 0, 255);
        const int e1 = clamp((int)floor(hi + 0.5), 0, 255);
        uint2 trial = 0;
        float err = 0;
        float a = 0, b = 0, c = 0, r0 = 0, r1 = 0;
        [loop] for (uint k = 0; k < 16; k++)
        {
            float best = 1e30;
            uint bestJ = 0;
            [unroll] for (uint m = 0; m < 4; m++)
            {
                const int pal = (int)(((64 - Weights2[m]) * uint(e0) + Weights2[m] * uint(e1) + 32) >> 6);
                const float d = float(pal - Px[k].a);
                if (d * d < best)
                {
                    best = d * d;
                    bestJ = m;
                }
            }
            SetIndex(trial, k, bestJ);
            err += best;
            const float w = float(Weights2[bestJ]) / 64.0;
            const float v = 1.0 - w;
            a += v * v;
            b += v * w;
            c += w * w;
            r0 += v * float(Px[k].a);
            r1 += w * float(Px[k].a);
        }
        if (err < bestErr)
        {
            bestErr = err;
            a0 = e0;
            a1 = e1;
            ai = trial;
        }
        const float det = a * c - b * b;
        if (bestErr <= 0.0 || abs(det) < 1e-4)
            break;
        lo = clamp((c * r0 - b * r1) / det, 0.0, 255.0);
        hi = clamp((a * r1 - b * r0) / det, 0.0, 255.0);
    }
    return bestErr;
}

float EncodeMode5(out uint4 block)
{
    uint2 ci = 0;
    int4 q0, q1;
    int p0, p1;
    float err = FitSubset(0, 0, 7, 0, 2, false, q0, q1, p0, p1, ci);
    FixAnchor(0, 0, 0, 2, q0, q1, p0, p1, ci);
    int a0, a1;
    uint2 ai;
    err += AlphaWeight * FitAlpha(a0, a1, ai);
    if (GetIndex(ai, 0) >= 2)
    {
        const int ta = a0;
        a0 = a1;
        a1 = ta;
        [loop] for (uint i = 0; i < 16; i++)
            SetIndex(ai, i, 3 - GetIndex(ai, i));
    }
    block = 0;
    uint pos = 0;
    Put(block, pos, 1u << 5, 6);
    Put(block, pos, 0, 2); // rotation: none
    [unroll] for (uint ch = 0; ch < 3; ch++)
    {
        Put(block, pos, uint(q0[ch]), 7);
        Put(block, pos, uint(q1[ch]), 7);
    }
    Put(block, pos, uint(a0), 8);
    Put(block, pos, uint(a1), 8);
    [loop] for (uint j = 0; j < 16; j++)
        Put(block, pos, GetIndex(ci, j), j == 0 ? 1 : 2);
    [loop] for (uint k = 0; k < 16; k++)
        Put(block, pos, GetIndex(ai, k), k == 0 ? 1 : 2);
    return err;
}

// modes 1, 3 (opaque) and 7 (with alpha) for one partition
float EncodeTwoSubsets(uint mode, uint part, out uint4 block)
{
    const int c = mode == 1 ? 6 : (mode == 3 ? 7 : 5);
    const int pbitMode = mode == 1 ? 1 : 2;
    const uint bits = mode == 1 ? 3 : 2;
    const bool alpha = mode == 7;
    const uint mask = Partition2[part];
    const uint anchor = Anchor2[part];
    uint2 idx = 0;
    int4 q0, q1, q2, q3;
    int p0, p1, p2, p3;
    float err = FitSubset(mask, 0, c, pbitMode, bits, alpha, q0, q1, p0, p1, idx);
    err += FitSubset(mask, 1, c, pbitMode, bits, alpha, q2, q3, p2, p3, idx);
    FixAnchor(mask, 0, 0, bits, q0, q1, p0, p1, idx);
    FixAnchor(mask, 1, anchor, bits, q2, q3, p2, p3, idx);
    block = 0;
    uint pos = 0;
    Put(block, pos, 1u << mode, mode + 1);
    Put(block, pos, part, 6);
    const uint channels = alpha ? 4 : 3;
    [loop] for (uint ch = 0; ch < channels; ch++)
    {
        Put(block, pos, uint(q0[ch]), uint(c));
        Put(block, pos, uint(q1[ch]), uint(c));
        Put(block, pos, uint(q2[ch]), uint(c));
        Put(block, pos, uint(q3[ch]), uint(c));
    }
    if (mode == 1)
    {
        Put(block, pos, uint(p0), 1);
        Put(block, pos, uint(p2), 1);
    }
    else
    {
        Put(block, pos, uint(p0), 1);
        Put(block, pos, uint(p1), 1);
        Put(block, pos, uint(p2), 1);
        Put(block, pos, uint(p3), 1);
    }
    [loop] for (uint i = 0; i < 16; i++)
        Put(block, pos, GetIndex(idx, i), (i == 0 || i == anchor) ? bits - 1 : bits);
    return err;
}

// the scatter of the pixels off each subset's principal line (trace minus the largest eigenvalue), summed
float PartitionEstimate(uint mask, bool alpha)
{
    float total = 0;
    [loop] for (uint s = 0; s < 2; s++)
    {
        float4 sum = 0;
        float n = 0;
        float4x4 outer = 0;
        [loop] for (uint i = 0; i < 16; i++)
        {
            if (!InSubset(mask, s, i))
                continue;
            float4 x = float4(Px[i]);
            if (!alpha)
                x.a = 0;
            sum += x;
            n += 1;
            outer += float4x4(x * x.x, x * x.y, x * x.z, x * x.w);
        }
        if (n < 2)
            continue;
        const float4 mean = sum / n;
        const float4x4 scatter = outer - n * float4x4(mean * mean.x, mean * mean.y, mean * mean.z, mean * mean.w);
        const float trace = scatter[0][0] + scatter[1][1] + scatter[2][2] + scatter[3][3];
        float4 axis = scatter[0];
        float widest = scatter[0][0];
        [unroll] for (uint k = 1; k < 4; k++)
        {
            if (scatter[k][k] > widest)
            {
                widest = scatter[k][k];
                axis = scatter[k];
            }
        }
        float lambda = 0;
        if (widest > 1e-2)
        {
            [unroll] for (uint it = 0; it < 4; it++)
            {
                const float4 next = mul(scatter, axis);
                const float len = length(next);
                if (len < 1e-6)
                    break;
                axis = next / len;
            }
            lambda = dot(axis, mul(scatter, axis)) / max(dot(axis, axis), 1e-6);
        }
        total += max(trace - lambda, 0.0);
    }
    return total;
}

[numthreads(8, 4, 1)]
void Bc7CS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= BlockCount.x || id.y >= BlockCount.y)
        return;
    bool opaque = true;
    [unroll] for (uint i = 0; i < 16; i++)
    {
        // texels past the mip's edge (mips under 4 x 4) repeat the last row / column: the decoder never shows them
        const uint x = min(id.x * 4 + (i & 3), MipSize.x - 1);
        const uint y = min(id.y * 4 + (i >> 2), MipSize.y - 1);
        Px[i] = int4(floor(saturate(Source.Load(int3(x, y, Mip))) * 255.0 + 0.5));
        opaque = opaque && Px[i].a == 255;
    }

    AlphaWeight = opaque ? 1000.0 : 16.0;
    uint4 best;
    float bestErr = EncodeMode6(best);
    // under one level per channel per pixel on average: as good as it gets
    if (bestErr > 48.0)
    {
        uint4 block;
        if (!opaque)
        {
            const float e5 = EncodeMode5(block);
            if (e5 < bestErr)
            {
                bestErr = e5;
                best = block;
            }
        }
        // the best few partitions by their estimate
        uint4 parts = 0;
        float4 rates = 1e30;
        const uint wanted = clamp(Candidates, 1u, 4u);
        [loop] for (uint p = 0; p < 64; p++)
        {
            float r = PartitionEstimate(Partition2[p], !opaque);
            uint pp = p;
            [unroll] for (uint k = 0; k < 4; k++)
            {
                if (k < wanted && r < rates[k])
                {
                    const float tr = rates[k];
                    const uint tp = parts[k];
                    rates[k] = r;
                    parts[k] = pp;
                    r = tr;
                    pp = tp;
                }
            }
        }
        // opaque: modes 1 and 3 for each candidate; with alpha: mode 7 (one call site: the encoder is inlined per call)
        const uint tries = wanted * (opaque ? 2 : 1);
        [loop] for (uint t = 0; t < tries; t++)
        {
            const uint which = opaque ? t >> 1 : t;
            if (rates[which] >= 1e29)
                break;
            const uint mode = opaque ? ((t & 1) == 0 ? 1u : 3u) : 7u;
            const float e = EncodeTwoSubsets(mode, parts[which], block);
            if (e < bestErr)
            {
                bestErr = e;
                best = block;
            }
        }
    }
    Blocks[id.xy] = best;
}
