// Avi Tools Quest bake: renders a texture (color, or a normal map unpacked to plain RGB) for Quest copies and detail measuring.
// Region coordinate t (0..1 over the region's content) samples the source at t * _ST.xy + _ST.zw, clamped at the
// region's padding so edges bleed outward instead of wrapping.
Shader "Hidden/AviTools/QuestBake"
{
    Properties
    {
        _MainTex ("", 2D) = "white" {}
        _MaskTex ("", 2D) = "white" {}
        _Color ("", Color) = (1, 1, 1, 1)
        _ST ("", Vector) = (1, 1, 0, 0)
        _MaskST ("", Vector) = (1, 1, 0, 0)
        _Pad ("", Vector) = (0, 0, 1, 1)
        _Scale ("", Float) = 1
    }
    CGINCLUDE
    #include "UnityCG.cginc"
    sampler2D _MainTex, _MaskTex;
    float4 _Color, _ST, _MaskST, _Pad;
    float _Scale;
    struct v2f { float4 pos : SV_POSITION; float2 t : TEXCOORD0; };
    v2f vert(float4 vertex : POSITION, float2 uv : TEXCOORD0)
    {
        v2f o;
        o.pos = UnityObjectToClipPos(vertex);
        o.t = lerp(_Pad.xy, _Pad.zw, uv);   // quad covers the padded region; t runs a little past 0..1 there
        return o;
    }
    float2 T(v2f i) { return saturate(i.t); }
    ENDCG
    SubShader
    {
        ZTest Always ZWrite Off Cull Off
        // 0: color = texture * tint (also used for emission: texture * mask * color)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target
            {
                float2 t = T(i);
                float4 c = tex2D(_MainTex, t * _ST.xy + _ST.zw) * _Color;
                c.rgb *= tex2D(_MaskTex, t * _MaskST.xy + _MaskST.zw).r;
                return float4(c.rgb, 1);
            }
            ENDCG
        }
        // 1: normal map, unpacked from whatever packing the platform uses, strength applied, stored as plain RGB
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target
            {
                float2 t = T(i);
                float4 p = tex2D(_MainTex, t * _ST.xy + _ST.zw);
                // Works for RGB, DXT5nm (AG) and BC5 (RG) packing: x is r*a, y is g.
                p.x *= p.w;
                float3 n;
                n.xy = (p.xy * 2 - 1) * _Scale;
                n.z = sqrt(1 - saturate(dot(n.xy, n.xy)));
                n = normalize(n);
                return float4(n * 0.5 + 0.5, 1);
            }
            ENDCG
        }
    }
}
