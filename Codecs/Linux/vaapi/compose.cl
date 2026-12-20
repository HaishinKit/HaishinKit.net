// OpenCL 1.2. Each work item owns a whole 2x2 luma block and its UV pair.
// VA sharing exposes NV12 and P010 planes as R/RG UNORM8 and UNORM16.
float coverage(int2 p, int2 draw, int2 clip, float r)
{
    if (r <= 0) return 1;
    p += ((clip - draw) / 2) & ~1;
    if (any(p < 0) || any(p >= clip)) return 0;
    float2 d = r - (convert_float2(min(p, clip - 1 - p)) + 0.5f);
    return any(d <= 0) ? 1 : clamp(r + 0.5f - length(d), 0.f, 1.f);
}

#if HLG
typedef float4 Pixel;
constant float3 bt2020 = (float3)(0.2627f, 0.6780f, 0.0593f);
constant float a = 0.17883277f, b = 0.28466892f, c = 0.55991073f;

// Match hlg-compose.comp. Blend in BT.2020 display light at a 1000 nit peak.
float3 displayLight(float y, float2 uv, int format)
{
    float3 k = format == 2 ? bt2020 : format == 1
        ? (float3)(0.2126f, 0.7152f, 0.0722f) : (float3)(0.299f, 0.587f, 0.114f);
    if (format == 2) {
        y = (floor(round(y * 65535.f) / 64.f) - 64.f) / 876.f;
        uv = (floor(round(uv * 65535.f) / 64.f) - 512.f) / 896.f;
    } else {
        y = (round(y * 255.f) - 16.f) / 219.f;
        uv = (round(uv * 255.f) - 128.f) / 224.f;
    }
    float2 br = y + (2.f - 2.f * k.zx) * uv;
    float3 s = clamp((float3)(br.y, (y - dot(br, k.zx)) / k.y, br.x), 0.f, 1.f);
    if (format == 2) {
        float3 scene = select(s*s / 3.f, (exp((s-c) / a) + b) / 12.f, s > 0.5f);
        return scene * pow(dot(scene, bt2020), 0.2f);
    }
    float3 linear = format == 3
        ? select(s / 12.92f, pow((s + 0.055f) / 1.055f, (float3)(2.4f)), s > 0.04045f)
        : select(s / 4.5f, pow((s + 0.099f) / 1.099f, (float3)(1.f / 0.45f)), s >= 0.081f);
    return 0.203f * (linear.x * (float3)(0.627404f, 0.069097f, 0.016391f)
                   + linear.y * (float3)(0.329283f, 0.919540f, 0.088013f)
                   + linear.z * (float3)(0.043313f, 0.011363f, 0.895595f));
}

float3 signalHlg(float3 display)
{
    float luma = dot(display, bt2020);
    float3 scene = luma > 0 ? clamp(display / pow(luma, 0.2f / 1.2f), 0.f, 1.f) : (float3)(0);
    return select(sqrt(3.f * scene), a * log(max(12.f * scene - b, 1.e-6f)) + c, scene > 1.f/12.f);
}
#else
typedef uchar Pixel;
int blend(int base, int source, int opacity, int mask)
{
    int weight = (opacity * mask + 127) / 255;
    return (base * (255 - weight) + source * weight + 127) / 255;
}
#endif

kernel void composite(read_only image2d_t y, read_only image2d_t uv, global const uchar *alpha,
                      global Pixel *pixels, int4 source, int4 rect, int2 clip, float radius, int first)
{
    int2 start = (int2)(get_global_id(0), get_global_id(1)) * 2;
    int width = get_global_size(0) * 2;
    int2 pos = start - rect.xy;
    int inside = all(pos >= 0) && all(pos < rect.zw);
    if (!inside && !first) return;
    int total = 0;
    for (int i = 0; i < 4; ++i) {
        int2 delta = (int2)(i & 1, i >> 1);
        int offset = (start.y + delta.y) * width + start.x + delta.x;
#if HLG
        if (first) pixels[offset] = (float4)(0);
#else
        if (first) pixels[offset] = 16;
#endif
        if (!inside) continue;
        int2 location = (pos + delta) * source.xy / rect.zw;
        int mask = alpha ? alpha[location.y * source.x + location.x] : 255;
        // Round the combined alpha to eight bits before applying layer opacity,
        // as in the software, Metal and D3D11 compositors.
        int weight = (int)(mask * coverage(pos + delta, rect.zw, clip, radius) + 0.5f);
        float luma = read_imagef(y, location).x;
#if HLG
        float3 light = displayLight(luma, read_imagef(uv, location / 2).xy, source.w);
        pixels[offset] = (float4)(mix(pixels[offset].xyz, light, weight * source.z / 65025.f), 0);
#else
        total += weight;
        pixels[offset] = blend(pixels[offset], (int)round(luma * 255.f), source.z, weight);
#endif
    }
#if !HLG
    int index = (2 * get_global_size(1) + start.y / 2) * width + start.x;
    if (first) pixels[index] = pixels[index+1] = 128;
    if (inside) {
        int2 loc = pos * source.xy / rect.zw;
        int2 pair = convert_int2(round(read_imagef(uv, loc / 2).xy * 255.f));
        pixels[index] = blend(pixels[index], pair.x, source.z, (total + 2) / 4);
        pixels[index+1] = blend(pixels[index+1], pair.y, source.z, (total + 2) / 4);
    }
#endif
}

kernel void publish(global const Pixel *pixels, write_only image2d_t y, write_only image2d_t uv)
{
    int2 block = (int2)(get_global_id(0), get_global_id(1));
    int width = get_global_size(0) * 2;
    float3 sum = (float3)(0);
    for (int i = 0; i < 4; ++i) {
        int2 dest = block * 2 + (int2)(i & 1, i >> 1);
        int offset = dest.y * width + dest.x;
#if HLG
        float3 rgb = signalHlg(pixels[offset].xyz);
        sum += rgb;
        float code = round(clamp(64.f + 876.f * dot(rgb, bt2020), 64.f, 940.f)) * (64.f / 65535.f);
#else
        float code = pixels[offset] / 255.f;
#endif
        write_imagef(y, dest, (float4)(code, 0, 0, 0));
    }
#if HLG
    sum *= 0.25f;
    float2 cbcr = (sum.zx - dot(sum, bt2020)) / (2.f - 2.f * bt2020.zx);
    float2 pair = round(clamp(512.f + 896.f * cbcr, 64.f, 960.f)) * (64.f / 65535.f);
#else
    int index = (2 * get_global_size(1) + block.y) * width + block.x * 2;
    float2 pair = (float2)(pixels[index], pixels[index+1]) / 255.f;
#endif
    write_imagef(uv, block, (float4)(pair, 0, 0));
}
