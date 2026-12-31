// Avi Tools Shaded: the "Shaded" look of Avi Tools' Blender export, for VRChat (PC). Smooth light falloff, a soft
// specular shine (GGX), sheen along the edges of soft surfaces (fur, hair, cloth), two emission layers that glow
// regardless of light, and normal maps. Shared by AviTools/Shaded and AviTools/Shaded Transparent.
#ifndef AVI_SHADED_INCLUDED
#define AVI_SHADED_INCLUDED

#include "UnityPBSLighting.cginc"
#include "UnityStandardUtils.cginc"

sampler2D _MainTex; float4 _MainTex_ST;
fixed4 _Color;
half _Cutoff;
sampler2D _BumpMap; float4 _BumpMap_ST;
half _BumpScale;
half _Roughness, _Specular, _Sheen, _SheenRoughness;
sampler2D _EmissionMap; float4 _EmissionMap_ST;
sampler2D _EmissionMask; float4 _EmissionMask_ST;
half4 _EmissionColor;
sampler2D _EmissionMap2; float4 _EmissionMap2_ST;
sampler2D _EmissionMask2; float4 _EmissionMask2_ST;
half4 _EmissionColor2;

struct Input
{
    // Not named uv...: surface shaders read Input fields starting with "uv" as "the UV of the texture named after it".
    float2 aviTexcoord;
};

struct SurfaceOutputAvi
{
    fixed3 Albedo;
    fixed3 Normal;
    half3 Emission;
    half Alpha;
    half Roughness;
    half Specular;
    half Sheen;
    half SheenRoughness;
};

void AviVert(inout appdata_full v, out Input o)
{
    UNITY_INITIALIZE_OUTPUT(Input, o);
    o.aviTexcoord = v.texcoord.xy;
}

#define AVI_UV(uv, st) ((uv) * (st).xy + (st).zw)

void AviSurf(Input IN, inout SurfaceOutputAvi o)
{
    float2 uv = IN.aviTexcoord;
    fixed4 c = tex2D(_MainTex, AVI_UV(uv, _MainTex_ST)) * _Color;
#ifndef AVI_TRANSPARENT
    clip(c.a - _Cutoff);   // _Cutoff 0: opaque (nothing is below 0)
#endif
    o.Albedo = c.rgb;
    o.Alpha = c.a;
    o.Normal = UnpackScaleNormal(tex2D(_BumpMap, AVI_UV(uv, _BumpMap_ST)), _BumpScale);
    half3 e = tex2D(_EmissionMap, AVI_UV(uv, _EmissionMap_ST)).rgb * tex2D(_EmissionMask, AVI_UV(uv, _EmissionMask_ST)).r * _EmissionColor.rgb;
    e += tex2D(_EmissionMap2, AVI_UV(uv, _EmissionMap2_ST)).rgb * tex2D(_EmissionMask2, AVI_UV(uv, _EmissionMask2_ST)).r * _EmissionColor2.rgb;
    o.Emission = e;
    o.Roughness = _Roughness;
    o.Specular = _Specular;
    o.Sheen = _Sheen;
    o.SheenRoughness = _SheenRoughness;
}

inline void LightingAviShaded_GI(SurfaceOutputAvi s, UnityGIInput data, inout UnityGI gi)
{
    Unity_GlossyEnvironmentData g = UnityGlossyEnvironmentSetup(1.0 - s.Roughness, data.worldViewDir, s.Normal, half3(0.04, 0.04, 0.04));
    gi = UnityGlobalIllumination(data, 1.0, s.Normal, g);
}

inline half4 LightingAviShaded(SurfaceOutputAvi s, half3 viewDir, UnityGI gi)
{
    half3 n = normalize(s.Normal);
    half3 l = gi.light.dir;
    half3 v = normalize(viewDir);
    half3 h = normalize(l + v);
    half nl = saturate(dot(n, l));
    half nv = saturate(dot(n, v)) + 1e-4;
    half nh = saturate(dot(n, h));
    half lh = saturate(dot(l, h));

    // Soft specular shine (GGX, Schlick-GGX visibility, Schlick Fresnel), scaled by pi like Unity's Standard.
    half r = max(s.Roughness, 0.03);
    half a = r * r;
    half a2 = a * a;
    half d = nh * nh * (a2 - 1.0) + 1.0;
    half D = a2 / (UNITY_PI * d * d + 1e-5);
    half k = (r + 1.0) * (r + 1.0) / 8.0;
    half G = (nl / (nl * (1.0 - k) + k)) * (nv / (nv * (1.0 - k) + k));
    half f0 = 0.08 * s.Specular;
    half F = f0 + (1.0 - f0) * pow(1.0 - lh, 5.0);
    half spec = max(0.0, D * G * F / (4.0 * nl * nv + 1e-4) * UNITY_PI);

    // Sheen: a soft brightening towards the silhouette, wider when rougher, lit by light wrapping around the surface.
    half sheen = s.Sheen * pow(1.0 - saturate(nv), lerp(8.0, 1.5, s.SheenRoughness));
    half wrap = saturate(dot(n, l) * 0.5 + 0.5);

    half3 c = s.Albedo * (1.0 - f0) * gi.light.color * nl
            + gi.light.color * spec * nl
            + gi.light.color * sheen * wrap * 0.6;
    // Ambient light and reflections (forward base pass only; zero in the additional light passes).
    half fv = f0 + (1.0 - f0) * pow(1.0 - saturate(nv), 5.0);
    c += s.Albedo * gi.indirect.diffuse;
    c += gi.indirect.specular * fv * (1.0 - r);
    c += gi.indirect.diffuse * sheen * 0.6;
    return half4(c, s.Alpha);
}

// ---------------------------------------------------------------- outline (inverted hull)
float _OutlineWidth;
fixed4 _OutlineColor;

struct AviOutlineIn
{
    float4 vertex : POSITION;
    float3 normal : NORMAL;
    float2 uv : TEXCOORD0;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct AviOutlineV2F
{
    float4 pos : SV_POSITION;
    float2 uv : TEXCOORD0;
    UNITY_FOG_COORDS(1)
    UNITY_VERTEX_OUTPUT_STEREO
};

AviOutlineV2F AviOutlineVert(AviOutlineIn v)
{
    AviOutlineV2F o;
    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_INITIALIZE_OUTPUT(AviOutlineV2F, o);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
    float3 wp = mul(unity_ObjectToWorld, v.vertex).xyz;
    float3 wn = normalize(UnityObjectToWorldNormal(v.normal));
    wp += wn * _OutlineWidth;   // width in metres
    o.pos = UnityWorldToClipPos(wp);
    o.uv = AVI_UV(v.uv, _MainTex_ST);
    UNITY_TRANSFER_FOG(o, o.pos);
    return o;
}

fixed4 AviOutlineFrag(AviOutlineV2F i) : SV_Target
{
    clip(_OutlineWidth - 1e-6);   // no outline on this material
    if (_Cutoff > 0) clip(tex2D(_MainTex, i.uv).a * _Color.a - _Cutoff);   // cut-out parts have no outline
    fixed4 c = fixed4(_OutlineColor.rgb, 1.0);
    UNITY_APPLY_FOG(i.fogCoord, c);
    return c;
}

#endif
