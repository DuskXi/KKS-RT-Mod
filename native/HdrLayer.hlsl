// KKS RT Bridge, HDR output (docs/hdr): Unity's finished picture (with its interface) as the HDR10 signal of the output layer.
// D3D11, compiled offline with fxc by build.ps1, drawn with Composite.hlsl's full-screen triangle (native/HdrLayer.h).
// Sources: BT.709 to BT.2020 from ITU-R BT.2087; the PQ curve from SMPTE ST 2084 (ITU-R BT.2100).

Texture2D<float4> Finished : register(t0);    // the picture with the interface (linear light through an sRGB view)
Texture2D<float4> BeforeUi : register(t1);    // the same before the interface was drawn, with mips
Texture2D<float4> Mapped : register(t2);      // the HDR picture (CameraTonemap.shader, KKSU_HDR_MAP): 1 the paper white
Texture2D<float4> AfterCurve : register(t3);  // the SDR picture straight after its film curve, an eighth of the size it was drawn at
Texture2D<float4> AfterEffects : register(t4); // with super resolution: the SDR picture it was given (after the camera's effects), as coarse
Texture2D<float4> Region : register(t5);      // RegionPS: the passes' own input; at last x, y of the line from a pixel's light to its region's
SamplerState Smooth : register(s0);

cbuffer HdrParams : register(b0)
{
    float White;    // nits of 1.0: the interface and SDR pictures
    float Peak;     // the display's, nits
    uint Mode;      // 0 the picture, 1 the test pattern, 2 where the interface is, 3 the peak's calibration (Peak the level tried)
    uint Flags;     // 1 rows bottom first, 2 BeforeUi is there, 4 Mapped and AfterCurve are, 8 their rows run the other way,
                    // 16 AfterEffects is there, 32 Region is
    float2 Size;    // of the picture, pixels
    float Contrast; // about mid grey, 1 none
    float Depth;    // how many stops below it goes on
    float Wide;     // saturated colours towards Display P3
    float3 Pad;
};

cbuffer RegionPass : register(b1)
{
    int Step;       // 0 the picture's light, an eighth of the size; 1 - 4 the means across and down, twice
    int Radius;
    int2 Grid;
};

static const float3x3 Rec709To2020 = {{0.6274, 0.3293, 0.0433}, {0.0691, 0.9195, 0.0114}, {0.0164, 0.0880, 0.8956}};

float3 PqEncode(float3 nits)
{
    const float m1 = 2610.0 / 16384.0, m2 = 2523.0 / 32.0, c1 = 3424.0 / 4096.0, c2 = 2413.0 / 128.0, c3 = 2392.0 / 128.0;
    float3 y = pow(abs(saturate(nits / 10000.0)), m1);
    return pow(abs((c1 + c2 * y) / (1.0 + c3 * y)), m2);
}

// 8 x 4 cells, checked by tools/hdr/check_layer.py: two rows of greys in nits, the Rec.709 colours at 203, Display P3's
static const float Greys[16] = {0.0, 0.1, 1.0, 5.0, 10.0, 26.0, 80.0, 100.0, 203.0, 296.0, 400.0, 600.0, 1000.0, 1200.0, 4000.0, 10000.0};

float3 Pattern(float2 uv)
{
    uint2 cell = min(uint2(uv * float2(8.0, 4.0)), uint2(7, 3));
    float3 rgb = float3((cell.x >> 2) & 1, (cell.x >> 1) & 1, cell.x & 1); // black, blue, green, cyan, red, magenta, yellow, white
    if (cell.y == 3) // Display P3 to BT.709 (SMPTE EG 432-1, D65)
        rgb = mul(float3x3(1.2249, -0.2247, 0.0, -0.0420, 1.0419, 0.0, -0.0197, -0.0786, 1.0979), rgb);
    float3 nits = rgb * 203.0;
    if (cell.y < 2)
        nits = Greys[min(cell.y * 8 + cell.x, 15)].xxx;
    return nits;
}

// the peak's calibration (a bar, compared with white, as other games have it): a bar of the brightest the signal can
// say, squares of the level tried in it. The display shows both alike from its own peak up: the level at which the squares just
// vanish. Black round it and the bar under a tenth of the screen, so a display that dims large bright areas shows its real peak.
// Below it the controls (HdrOutput.cs draws them into the same place)
static const float4 Bar = {0.2, 0.30, 0.8, 0.44}, Controls = {0.2, 0.62, 0.8, 0.90}; // left, top, right, bottom of the screen

bool Within(float2 uv, float4 box)
{
    return all(uv >= box.xy) && all(uv < box.zw);
}

float3 Calibration(float2 uv, float3 shown)
{
    if (Within(uv, Controls))
        return shown * min(White, 203.0);
    if (!Within(uv, Bar))
        return 0.0;
    float2 at = (uv - Bar.xy) / (Bar.zw - Bar.xy);
    float side = 0.25 * (Bar.w - Bar.y) * Size.y; // half a square's, pixels
    float2 apart = abs(float2(frac(at.x * 5.0) - 0.5, at.y - 0.5)) * (Bar.zw - Bar.xy) * Size * float2(0.2, 1.0);
    return max(apart.x, apart.y) < side ? Peak.xxx : 10000.0;
}

static const float3 Luma = {0.2126, 0.7152, 0.0722};

// ---- the contrast about mid grey (the third round's "对比3"), by region in the shade (the sixth round's C)
// e: stops from mid grey. Plain, the shade was pressed two stops down for good and came out as black mush; lifting it took the
// contrast that curve is for. So a region's own level goes down with the rest of the midtones and, deeper, comes back to where the
// style's curve has it, while the detail within it keeps the full contrast. Nothing gets brighter than the SDR picture has it
// down there, black stays black. tools/hdr/mapping.py has the same steps

static const float Grey = 0.18;

float Stops(float3 y)
{
    return max(log2(max(dot(y, Luma), 1e-9) / Grey), -12.0);
}

float Above(float e) // up by at most half a stop on the way to white, back on the old line a stop and a half past it
{
    return e > 0.0 ? (Contrast - 1.0) * e * exp(-(e / 1.6) * (e / 1.6)) : 0.0;
}

float Below(float e) // Contrast times the stops down to about Depth of them, then in parallel
{
    return e < 0.0 ? (Contrast - 1.0) * Depth * tanh(e / Depth) : 0.0;
}

float3 Midtones(float3 y, float2 uv)
{
    float e = Stops(y);
    float more = Above(e) + Below(e);
    if (Flags & 32)
    {
        float2 ab = Region.SampleLevel(Smooth, uv, 0.0).xy;
        float region = ab.x * e + ab.y;
        float back = 1.0 - smoothstep(2.0, 7.0, -region);
        float own = Above(region) + Below(region) * back + (region < 0.0 ? (Contrast - 1.0) * (e - region) : 0.0);
        more = min(lerp(more, own, smoothstep(1.0, 2.5, -region)), Above(e));
    }
    return y * exp2(more);
}

// the light's large-scale part by a guided filter (He, Sun and Tang 2010: it keeps to edges, no halos), at an eighth of the size
float4 RegionPS(float4 position : SV_Position) : SV_Target
{
    int2 at = int2(position.xy);
    if (Step == 0)
    {
        // means over 8 x 8 pixels of the stops and their square
        float2 sum = 0.0;
        [loop]
        for (int k = 0; k < 64; k++)
        {
            float e = Stops(Mapped.Load(int3(min(at * 8 + int2(k & 7, k >> 3), int2(Size) - 1), 0)).rgb);
            sum += float2(e, e * e);
        }
        return float4(sum / 64.0, 0.0, 0.0);
    }
    float2 sum = 0.0;
    int2 along = (Step & 1) ? int2(1, 0) : int2(0, 1);
    [loop]
    for (int k = -Radius; k <= Radius; k++)
        sum += Region.Load(int3(clamp(at + along * k, int2(0, 0), Grid - 1), 0)).xy;
    sum /= 2.0 * Radius + 1.0;
    if (Step == 2)
    {
        float spread = max(sum.y - sum.x * sum.x, 0.0);
        float a = spread / (spread + 0.6);
        return float4(a, sum.x * (1.0 - a), 0.0, 0.0);
    }
    return float4(sum, 0.0, 0.0);
}

// saturated colours from Rec.709's primaries towards Display P3's (SMPTE EG 432-1), the more the more saturated
float3 Wider(float3 y)
{
    const float3x3 p3 = float3x3(1.2249, -0.2247, 0.0, -0.0420, 1.0419, 0.0, -0.0197, -0.0786, 1.0979);
    float m = max(max(y.r, max(y.g, y.b)), 1e-8);
    float s = saturate((m - min(y.r, min(y.g, y.b))) / m);
    return lerp(y, mul(p3, y), Wide * s * s);
}

// ITU-R BT.2390's EETF (the Hermite spline in PQ), from 10000 nits to the display's peak, black to black
float PqDecode(float signal)
{
    const float m1 = 2610.0 / 16384.0, m2 = 2523.0 / 32.0, c1 = 3424.0 / 4096.0, c2 = 2413.0 / 128.0, c3 = 2392.0 / 128.0;
    float e = pow(saturate(signal), 1.0 / m2);
    return 10000.0 * pow(abs(max(e - c1, 0.0) / (c2 - c3 * e)), 1.0 / m1);
}

float ToPeak(float nits)
{
    float end = PqEncode(Peak.xxx).x;
    float e = PqEncode(nits.xxx).x;
    float knee = 1.5 * end - 0.5;
    if (e < knee)
        return nits;
    float t = saturate((e - knee) / (1.0 - knee)), t2 = t * t, t3 = t2 * t;
    return PqDecode((2.0 * t3 - 3.0 * t2 + 1.0) * knee + (t3 - 2.0 * t2 + t) * (1.0 - knee) + (3.0 * t2 - 2.0 * t3) * end);
}

// the HDR picture with what the camera's later effects did to the SDR one (the vignette, the game's grading), as a smooth factor:
// means over 8 x 8 pixels, so the SDR picture's 8-bit steps stay out of it. With super resolution both are from before it, of one
// frame: the upscaled picture is steady and AfterCurve jumps with the jitter - their ratio put the flicker back that FSR had taken out
float3 Hdr(int2 pixel)
{
    int2 other = (Flags & 8) ? int2(pixel.x, int(Size.y) - 1 - pixel.y) : pixel;
    float2 uv = (float2(pixel) + 0.5) / Size, otherUv = (float2(other) + 0.5) / Size;
    float3 after = (Flags & 16) ? AfterEffects.SampleLevel(Smooth, otherUv, 0.0).rgb : BeforeUi.SampleLevel(Smooth, uv, 3.0).rgb;
    float3 curve = AfterCurve.SampleLevel(Smooth, otherUv, 0.0).rgb;
    // by channel: the game's grading warms skin (red up a tenth, blue hardly), which a factor of the brightness alone left out -
    // skin came out paler, the anime style's towards pink. Held near the brightness's own factor where a channel is nearly empty
    float whole = (dot(after, Luma) + 2e-4) / (dot(curve, Luma) + 2e-4);
    float3 ratio = clamp((after + 2e-4) / (curve + 2e-4), 0.75 * whole, 1.25 * whole);
    float3 nits = Wider(Midtones(max(Mapped.Load(int3(other, 0)).rgb, 0.0), otherUv)) * White * clamp(ratio, 0.0, 1.6);
    float top = max(max(nits.r, max(nits.g, nits.b)), 1e-6);
    return nits * (ToPeak(top) / top); // the brightest channel: the colour kept
}

// which way the HDR picture's rows run against the finished one's: the two pictures' difference as they are and turned over
float4 TurnedPS(float4 position : SV_Position) : SV_Target
{
    float2 apart = 0.0;
    [loop]
    for (int y = 0; y < 12; y++)
        [loop]
        for (int x = 0; x < 16; x++)
        {
            float2 uv = (float2(x, y) + 0.5) / float2(16.0, 12.0);
            float a = sqrt(saturate(dot(BeforeUi.SampleLevel(Smooth, uv, 3.0).rgb, Luma)));
            apart += abs(a - sqrt(saturate(float2(dot(AfterCurve.SampleLevel(Smooth, uv, 0.0).rgb, Luma),
                                                  dot(AfterCurve.SampleLevel(Smooth, float2(uv.x, 1.0 - uv.y), 0.0).rgb, Luma)))));
        }
    return float4(apart / 192.0, 0.0, 1.0);
}

float Dither(float2 p)
{
    float a = frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
    float b = frac(52.9829189 * frac(dot(p + float2(17.31, 41.7), float2(0.06711056, 0.00583715))));
    return a + b - 1.0;
}

float4 PSMain(float4 position : SV_Position) : SV_Target
{
    int2 pixel = int2(position.xy);
    if (Flags & 1)
        pixel.y = int(Size.y) - 1 - pixel.y;
    float3 nits;
    float dither = 0.0;
    if (Mode == 1)
        nits = Pattern(position.xy / Size);
    else if (Mode == 3)
        nits = Calibration(position.xy / Size, Finished.Load(int3(pixel, 0)).rgb);
    else
    {
        float3 shown = Finished.Load(int3(pixel, 0)).rgb;
        nits = shown * White;
        if (Flags & 2)
        {
            // where the interface (or anything else drawn after the camera) changed the pixel it is shown as it is, at the paper
            // white: by how much it changed, on the display's scale (its square root), from 2 to 14 of 255. All or nothing made
            // white specks round the minimap, whose nearly clear edge changes every other pixel by one code value
            float3 apart = abs(sqrt(shown) - sqrt(BeforeUi.Load(int3(pixel, 0)).rgb));
            float interface_ = smoothstep(2.0 / 255.0, 14.0 / 255.0, max(apart.r, max(apart.g, apart.b)));
            float3 under = (Flags & 4) ? Hdr(pixel) : nits;
            nits = lerp(Mode == 2 ? under * 0.1 : under, nits, interface_);
        }
        dither = Dither(position.xy) / 1023.0;
    }
    float3 signal = PqEncode(max(mul(Rec709To2020, nits), 0.0));
    return float4(saturate(signal + dither * (signal > 0.0)), 1.0);
}
