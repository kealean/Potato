// Runs of adjacent camera filters in one pass each, bit for bit. A single program that chooses its steps while it
// runs takes longer than the separate passes, so every run has its own. PackSpecial.py writes the passes. Their names are
// the letters of the filters and the way to round.
// First filters: H Sharpen, B VideoBloom, F Fisheye, A Chromatic_Aberration, X CompressionFX, O Blur_Focus.
// Others: S Sepia, G GrayScale, C Contrast, N Film_Grain, P Posterize, K Color_Noise, W the round or straight TV_WideScreen.
// Target 4.0 like the game's programs, and expressions in their order, so that a driver joins multiplications the same way.
Shader "Hidden/Potato/FilterJoin" {
    Properties {
        _MainTex ("", 2D) = "white" {}
        _MediumBloom ("", 2D) = "black" {}
        _LargeBloom ("", 2D) = "black" {}
    }
    SubShader {
        Cull Off
        ZWrite Off
        ZTest Always
        HLSLINCLUDE
#include "UnityCG.cginc"
Texture2D _MainTex, _MediumBloom, _LargeBloom;
SamplerState sampler_MainTex, sampler_MediumBloom, sampler_LargeBloom;
// As FilterFusion.Head writes them.
float4 _Head[2];
// Kind, value and time.
float4 _Steps[8];
// 1, 2^23, 2^23, -2^-13. The compiler must not know them, or it would leave the roundings out.
float4 _Exact;
#define TEX(uv) _MainTex.Sample(sampler_MainTex, uv)

// The colour that a later pass samples after v was written to an 8-bit image: the float nearest to r / 255. How GPUs convert v
// to r differs. FilterFusion picks the way that passes its test.
float4 Read(float4 r) {
    float4 z = max(r * 0.00392156862745098, _Exact.x - 1.0);
    return mad(mad(z, -255.0, r), 0.00392156862745098, z);
}
float4 Store0(float4 v) { return Read(floor(saturate(v) * 255.0 + 0.5)); }
// NVIDIA keeps 12 bits and rounds a half down. Adding 2^23 is faster than ceil.
float4 Store1(float4 v) { return Read((floor(saturate(v) * 4096.0) * (255.0 / 4096.0) + _Exact.w + _Exact.y) - _Exact.z); }
// AMD cuts it to a half float first.
float4 Store2(float4 v) { return Read(floor(asfloat(asuint(saturate(v)) & 0xffffe000u) * 255.0 + 0.5)); }

float4 H(float2 uv) {
    float value = _Head[0].y;
    float4 d = float2(_Head[0].z / _Head[1].x, 0.0).xyyx;
    float4 p = d + uv.xyxy, n = -d + uv.xyxy;
    float4 r = TEX(p.xy), t = TEX(p.zw), l = TEX(n.xy), b = TEX(n.zw), c = TEX(uv);
    float4 sum = t + (b + (r + (l + c)));
    sum = ((value * 9.0) * sum) * 0.200000003;
    float4 x = (value * 9.0 + 1.0) * c - sum;
    float4 low = min(t, min(b, min(r, min(l, c))));
    float4 high = max(t, max(b, max(r, max(l, c))));
    return min(high, max(x, low));
}

float4 B(float2 uv) {
    float4 a = _LargeBloom.Sample(sampler_LargeBloom, uv) * _Head[1] * _Head[0].y;
    float4 b = _MediumBloom.Sample(sampler_MediumBloom, uv) * _Head[1];
    a = b * _Head[0].x + a;
    b = TEX(uv);
    if (_Head[0].z == 0.0) return a + b;
    float4 c = a + b;
    return max(-b * a + c, b);
}

float4 F(float2 uv) {
    float2 d = uv - 0.5;
    float r = sqrt(dot(d, d)), amount = _Head[0].y - 0.5, power = 4.44289351 * amount;
    [branch] if (amount > 0.0) uv = normalize(d) * tan(r * power) * 0.5 / tan(0.5 * power) + 0.5;
    else if (amount < 0.0) uv = normalize(d) * atan(r * -power * 10.0) * 0.5 / atan(-power * 0.5 * 10.0) + 0.5;
    return float4(TEX(uv).xyz, 1.0);
}

float4 A(float2 uv) {
    float2 d = float2(_Head[0].y, 0.0);
    float4 c = TEX(uv);
    return float4(TEX(uv + d.xy).x, c.y, TEX(uv + d.yx).z, c.w);
}

float4 O(float2 uv) {
    float2 d = uv - (_Head[0].xy * 0.5 + 0.5);
    d = dot(d, d) * d;
    float3 sum = 0.0;
    [loop] for (float i = 0.0; i < _Head[0].w; i += 0.2) sum += _MainTex.SampleLevel(sampler_MainTex, d * (i / _Head[0].z) + uv, 0.0).xyz;
    return float4(sum / (_Head[0].w * 5.0), 1.0);
}

float Hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453123); }
float4 X(float2 uv) {
    float t = floor(_Head[0].x * 12.0);
    float a = Hash(floor(uv * float2(24.0, 19.0)) * 4.0 * t), b = Hash(floor(uv * float2(38.0, 14.0)) * 4.0 * t);
    float x = (b * b * b) * ((a * a * a) * _Head[0].y) * 0.02 * Hash(t * float2(2.0, 1.0));
    return float4(TEX(float2(x, 0.0) + uv).xyz, 1.0);
}

float3 Gray(float3 a, float s) { return s * (-a + dot(a, float3(0.222000003, 0.707000017, 0.0710000023))) + a; }
float4 S(float4 a, float4 s, float2 uv) { return float4(s.y * float3(0.437000006, 0.171000004, 0.0780000016) + Gray(a.xyz, s.y), 1.0); }
float4 G(float4 a, float4 s, float2 uv) { return float4(Gray(a.xyz, s.y), 1.0); }
float4 C(float4 a, float4 s, float2 uv) { return float4(s.y * (a.xyz + -0.5) + 0.5, 1.0); }
float4 P(float4 a, float4 s, float2 uv) { float k = 256.0 / s.y; return floor(a * k) / k; }
float4 N(float4 a, float4 s, float2 uv) {
    float2 k = uv + 4.0;
    float3 x = max(((k.y * k.x) * s.z) * float3(10.0, 0.769230783, 0.08130081), _Exact.x - 1.0);
    float2 z = -floor(x.yz) * float2(13.0, 123.0) + x.xx;
    z = z + 1.0;
    float g = max(z.y * z.x, -1e30 * _Exact.x);
    g = -floor(g * 100.0) * 0.00999999978 + g;
    return (g + -0.00499999989) * s.y + a;
}
float4 K(float4 a, float4 s, float2 uv) { return s.y * (-a + frac(sin(dot(uv, float2(12.9898, 78.233))) * 43758.5453)) + a; }
// The black border around a circle, above and below, or left and right.
float4 W(float4 a, float4 s, float2 uv) {
    float2 d = 0.5 - uv;
    d = s.w == 0.0 ? d : s.w == 1.0 ? d.yy : d.xx;
    float x = saturate(1.0 / -s.z * (sqrt(dot(d, d)) + -s.y));
    x = -(x * -2.0 + 3.0) * (x * x) + 1.0;
    return float4(x * -a.xyz + a.xyz, 1.0);
}

// Blur_Movie with a radius of 0. All of its 100 samples are the same one. The sums need every step to round like the game's,
// and a count that the compiler knows would let the driver shorten them.
float4 Movie(float2 uv) {
    float4 c = _MainTex.SampleLevel(sampler_MainTex, uv, 0.0), k = c * c, a = 0.0, b = 0.0;
    k = c * k;
    k = k * (_Head[0].x / _Head[1].y * 64.0) + 1.0;
    [loop] for (float i = 0.0; i < 100.0 * _Exact.x; i++) {
        a = c * k + a;
        b = b + k;
    }
    return a / b;
}
        ENDHLSL
        Pass {
            Name "Movie"
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 4.0
            float4 frag(v2f_img i) : SV_Target { return Movie(i.uv); }
            ENDHLSL
        }
PASSES
    }
}
