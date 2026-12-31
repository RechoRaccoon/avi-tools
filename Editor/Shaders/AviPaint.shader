// Avi Tools painting passes. Editor only: never part of an uploaded avatar.
// Color textures are sRGB render textures; every pass works on gamma-space values (like image editors do)
// and converts with the exact sRGB curve, so untouched pixels survive any number of round trips unchanged.
Shader "Hidden/AviTools/Paint"
{
    Properties
    {
        _MainTex ("", 2D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    Texture2D _MainTex;
    float4 _MainTex_TexelSize;
    SamplerState sampler_point_clamp;
    SamplerState sampler_linear_clamp;

    float _AviLinear;   // 1 when the project uses linear color space (sRGB textures are decoded on read)

    float3 ToGamma(float3 c)
    {
        if (_AviLinear < 0.5) return c;
        c = max(c, 0.0);
        return lerp(c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - 0.055, step(0.0031308, c));
    }

    float3 ToLinear(float3 c)
    {
        if (_AviLinear < 0.5) return c;
        return lerp(c / 12.92, pow((c + 0.055) / 1.055, 2.4), step(0.04045, c));
    }

    float4 LoadColor(Texture2D t, float2 uv)
    {
        float4 c = t.SampleLevel(sampler_point_clamp, uv, 0);
        return float4(ToGamma(c.rgb), c.a);
    }

    float4 StoreColor(float4 c) { return float4(ToLinear(saturate(c.rgb)), saturate(c.a)); }

    float LoadMask(Texture2D t, float2 uv) { return t.SampleLevel(sampler_point_clamp, uv, 0).r; }

    // Texture coordinate -> clip position such that the texel written is the one a sample at uv reads, on every API.
    float4 UVToClip(float2 uv)
    {
        float4 c = float4(uv * 2.0 - 1.0, 0.5, 1.0);
        #if UNITY_UV_STARTS_AT_TOP
        c.y = -c.y;
        #endif
        return c;
    }

    float _Hardness;

    float Falloff(float d)
    {
        float soft = max(1.0 - _Hardness, 0.02);
        float t = saturate((1.0 - d) / soft);
        return t * t * (3.0 - 2.0 * t);
    }

    // ---------------------------------------------------------------- 3D brush segments
    // The mesh is drawn at its UVs while its posed world position is interpolated, so the brush is evaluated
    // on the surface itself: no seams, no stretching across UV islands.
    struct appdata_mesh { float4 vertex : POSITION; float3 normal : NORMAL; float2 uv : TEXCOORD0; };
    struct v2f_mesh { float4 pos : SV_POSITION; float3 wpos : TEXCOORD0; float3 wnrm : TEXCOORD1; };

    v2f_mesh vert_mesh(appdata_mesh v)
    {
        v2f_mesh o;
        o.pos = UVToClip(v.uv);
        o.wpos = mul(unity_ObjectToWorld, float4(v.vertex.xyz, 1.0)).xyz;
        o.wnrm = UnityObjectToWorldNormal(v.normal);
        return o;
    }

    float4 _SegA[16];      // xyz: segment start (world)
    float4 _SegB[16];      // xyz: segment end (world)
    float _SegCount;
    float _Radius;         // world units
    float3 _CamPos;
    float3 _CamFwd;
    float _Ortho;
    float4x4 _DepthVP;     // camera view-projection (GL convention)
    float4x4 _DepthV;
    Texture2D _DepthTex;
    float _PixelAngle;

    float SegDist(float3 p, float3 a, float3 b)
    {
        float3 pa = p - a, ba = b - a;
        float h = saturate(dot(pa, ba) / max(dot(ba, ba), 1e-12));
        return length(pa - ba * h);
    }

    // The brush is a sphere (a capsule along the stroke) around the surface point under the pointer, so its
    // footprint follows the surface: the same world size whatever the angle or distance it is seen from.
    float4 frag_seg3d(v2f_mesh i) : SV_Target
    {
        float3 p = i.wpos;
        float cov = 0.0;
        int n = (int)_SegCount;
        for (int k = 0; k < n; k++)
            cov = max(cov, Falloff(SegDist(p, _SegA[k].xyz, _SegB[k].xyz) / _Radius));
        if (cov <= 0.0) return 0;

        float4 c = mul(_DepthVP, float4(p, 1.0));
        if (c.w <= 1e-5) return 0;
        float2 ndc = c.xy / c.w;
        float eye = _Ortho > 0.5 ? -mul(_DepthV, float4(p, 1.0)).z : c.w;

        // Only surfaces the camera actually sees get paint: nothing leaks through to the far side or under clothes.
        float2 s = ndc * 0.5 + 0.5;
        if (s.x < 0.0 || s.y < 0.0 || s.x > 1.0 || s.y > 1.0) return 0;
        float3 f = _Ortho > 0.5 ? _CamFwd : normalize(p - _CamPos);
        float ndv = abs(dot(normalize(i.wnrm), f));
        float stored = _DepthTex.SampleLevel(sampler_point_clamp, s, 0).r;
        float pixel = _Ortho > 0.5 ? _PixelAngle : eye * _PixelAngle;
        if (eye > stored + 2.0 * pixel / max(ndv, 0.2) + 0.0002) return 0;

        return cov * smoothstep(0.0, 0.08, ndv);
    }

    // ---------------------------------------------------------------- coverage bounds (undo rectangles)
    float4 _Block;   // xy: source texels per output texel, zw: source size
    float4 frag_reduce(v2f_img i) : SV_Target
    {
        float2 start = floor(i.uv * ceil(_Block.zw / _Block.xy)) * _Block.xy;
        float m = 0.0;
        for (int y = 0; y < 16; y++)
        {
            if (y >= _Block.y) break;
            for (int x = 0; x < 16; x++)
            {
                if (x >= _Block.x) break;
                m = max(m, LoadMask(_MainTex, (start + float2(x, y) + 0.5) / _Block.zw));
            }
        }
        return m;
    }

    // ---------------------------------------------------------------- 2D brush segment (texture view)
    struct appdata_quad { float4 vertex : POSITION; };
    struct v2f_quad { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float2 local : TEXCOORD1; };

    float4 _Rect;      // uv-space rectangle the unit quad covers: xy = min, zw = size
    float4 _Seg2D;     // texels: xy = start, zw = end
    float4 _TexSize;   // xy = size in texels

    v2f_quad vert_quad(appdata_quad v)
    {
        v2f_quad o;
        o.uv = _Rect.xy + v.vertex.xy * _Rect.zw;
        o.local = v.vertex.xy;
        o.pos = UVToClip(o.uv);
        return o;
    }

    float4 frag_seg2d(v2f_quad i) : SV_Target
    {
        float2 p = i.uv * _TexSize.xy;
        float2 pa = p - _Seg2D.xy;
        float2 ba = _Seg2D.zw - _Seg2D.xy;
        float h = saturate(dot(pa, ba) / max(dot(ba, ba), 1e-8));
        return Falloff(length(pa - ba * h) / _Radius);
    }

    // ---------------------------------------------------------------- triangles drawn straight at their UVs
    struct appdata_uv { float4 vertex : POSITION; };
    struct v2f_uv { float4 pos : SV_POSITION; };

    v2f_uv vert_uv(appdata_uv v)
    {
        v2f_uv o;
        o.pos = UVToClip(v.vertex.xy);
        return o;
    }

    float4 _Color;
    float4 frag_solid(v2f_uv i) : SV_Target { return 1; }
    float4 frag_wire(v2f_uv i) : SV_Target { return _Color; }

    // ---------------------------------------------------------------- coverage clean-up
    Texture2D _CoverTex;   // 1 inside the material's UV triangles
    Texture2D _SelTex;     // polygon selection mask
    float _UseSel;

    // Paint is evaluated per texel inside triangles; texels just outside (the gutter that mipmapping and
    // filtering read) take the strongest neighbour, so seams never show a hairline.
    float4 frag_dilate(v2f_img i) : SV_Target
    {
        float c = LoadMask(_MainTex, i.uv);
        if (LoadMask(_CoverTex, i.uv) < 0.5)
        {
            float2 t = _MainTex_TexelSize.xy;
            for (int y = -3; y <= 3; y++)
                for (int x = -3; x <= 3; x++)
                    c = max(c, LoadMask(_MainTex, i.uv + float2(x, y) * t));
        }
        if (_UseSel > 0.5) c *= LoadMask(_SelTex, i.uv);
        return c;
    }

    // ---------------------------------------------------------------- layers
    Texture2D _LayerTex;
    Texture2D _StrokeTex;
    float4 _StrokeColor;   // gamma
    float _StrokeOpacity;
    float _StrokeMode;     // 0 none, 1 paint, 2 erase
    float _Opacity;
    float _Mode;           // blend mode

    float4 WithStroke(float4 l, float2 uv)
    {
        if (_StrokeMode < 0.5) return l;
        float cov = LoadMask(_StrokeTex, uv) * _StrokeOpacity;
        if (_StrokeMode < 1.5)
        {
            float a = cov + l.a * (1.0 - cov);
            float3 rgb = a > 1e-5 ? (_StrokeColor.rgb * cov + l.rgb * l.a * (1.0 - cov)) / a : _StrokeColor.rgb;
            return float4(rgb, a);
        }
        l.a *= 1.0 - cov;
        return l;
    }

    // Blend modes in gamma space, numbered like the Avatar Painter's (PaintEngine maps LayerBlend to these).
    float BlendLum(float3 c) { return dot(c, float3(0.3, 0.59, 0.11)); }

    float3 ClipColor(float3 c)
    {
        float l = BlendLum(c);
        float n = min(c.r, min(c.g, c.b));
        float x = max(c.r, max(c.g, c.b));
        if (n < 0.0) c = l + (c - l) * l / max(l - n, 1e-5);
        if (x > 1.0) c = l + (c - l) * (1.0 - l) / max(x - l, 1e-5);
        return c;
    }

    float3 SetLum(float3 c, float l) { return ClipColor(c + (l - BlendLum(c))); }
    float SatOf(float3 c) { return max(c.r, max(c.g, c.b)) - min(c.r, min(c.g, c.b)); }

    float3 SetSat(float3 c, float s)
    {
        float mx = max(c.r, max(c.g, c.b));
        float mn = min(c.r, min(c.g, c.b));
        float range = mx - mn;
        if (range <= 1e-5) return float3(0, 0, 0);
        return (c - mn) * s / range;
    }

    float3 HardLight(float3 b, float3 s) { return lerp(2.0 * b * s, 1.0 - 2.0 * (1.0 - b) * (1.0 - s), step(0.5, s)); }

    float3 BlendColor(float3 b, float3 s)
    {
        int mode = (int)(_Mode + 0.5);
        if (mode == 1) return b * s;
        if (mode == 2) return 1.0 - (1.0 - b) * (1.0 - s);
        if (mode == 3) return HardLight(s, b);
        if (mode == 4)
        {
            float3 d = lerp(((16.0 * b - 12.0) * b + 4.0) * b, sqrt(b), step(0.25, b));
            return lerp(b - (1.0 - 2.0 * s) * b * (1.0 - b), b + (2.0 * s - 1.0) * (d - b), step(0.5, s));
        }
        if (mode == 5) return HardLight(b, s);
        if (mode == 6) return min(b, s);
        if (mode == 7) return max(b, s);
        if (mode == 8)
        {
            float3 r = min(1.0, b / max(1.0 - s, 1e-5));
            r = lerp(r, 0.0, step(b, 0.0));
            return lerp(r, 1.0, step(1.0, s) * step(1e-5, b));
        }
        if (mode == 9)
        {
            float3 r = 1.0 - min(1.0, (1.0 - b) / max(s, 1e-5));
            r = lerp(r, 0.0, step(s, 0.0));
            return lerp(r, 1.0, step(1.0, b));
        }
        if (mode == 10) return min(1.0, b + s);
        if (mode == 11) return max(0.0, b - s);
        if (mode == 12) return abs(b - s);
        if (mode == 13) return SetLum(SetSat(s, SatOf(b)), BlendLum(b));
        if (mode == 14) return SetLum(SetSat(b, SatOf(s)), BlendLum(b));
        if (mode == 15) return SetLum(s, BlendLum(b));
        if (mode == 16) return SetLum(b, BlendLum(s));
        if (mode == 17)
        {
            float3 t = b * float3(2, 2, 2) + float3(-1, -1, 0);
            float3 u = s * float3(-2, -2, 2) + float3(1, 1, -1);
            float3 r = t * dot(t, u) / max(t.z, 1e-4) - u;
            return normalize(r) * 0.5 + 0.5;
        }
        return s;
    }

    Texture2D _LayerMaskTex;
    float _UseLayerMask;

    float4 frag_composite(v2f_img i) : SV_Target
    {
        float4 b = LoadColor(_MainTex, i.uv);
        float4 s = WithStroke(LoadColor(_LayerTex, i.uv), i.uv);
        s.a *= _Opacity;
        if (_UseLayerMask > 0.5) s.a *= LoadMask(_LayerMaskTex, i.uv);
        float3 mixed = saturate(BlendColor(b.rgb, s.rgb));
        float a = s.a + b.a * (1.0 - s.a);
        float3 c = s.a * (1.0 - b.a) * s.rgb + s.a * b.a * mixed + (1.0 - s.a) * b.a * b.rgb;
        return StoreColor(float4(a > 1e-5 ? c / a : 0.0, a));
    }

    float4 frag_apply(v2f_img i) : SV_Target { return StoreColor(WithStroke(LoadColor(_MainTex, i.uv), i.uv)); }

    float4 frag_copy(v2f_img i) : SV_Target { return _MainTex.SampleLevel(sampler_point_clamp, i.uv, 0); }

    // Source texture -> layer. sRGB textures are already decoded by the sampler; plain data textures are not.
    float _SrcIsData;
    float4 frag_source(v2f_img i) : SV_Target
    {
        float4 c = _MainTex.SampleLevel(sampler_linear_clamp, i.uv, 0);
        if (_SrcIsData > 0.5) c.rgb = ToLinear(c.rgb);
        return c;
    }

    // ---------------------------------------------------------------- scene depth for occlusion
    struct v2f_depth { float4 pos : SV_POSITION; float eye : TEXCOORD0; };
    v2f_depth vert_depth(appdata_base v)
    {
        v2f_depth o;
        float3 w = mul(unity_ObjectToWorld, float4(v.vertex.xyz, 1.0)).xyz;
        o.pos = mul(UNITY_MATRIX_VP, float4(w, 1.0));
        o.eye = -mul(UNITY_MATRIX_V, float4(w, 1.0)).z;
        return o;
    }
    float4 frag_depth(v2f_depth i) : SV_Target { return i.eye; }

    // ---------------------------------------------------------------- region copies (undo)
    float4 frag_copy_region(v2f_img i) : SV_Target
    {
        return _MainTex.SampleLevel(sampler_point_clamp, _Rect.xy + i.uv * _Rect.zw, 0);
    }

    float4 frag_paste_region(v2f_quad i) : SV_Target
    {
        return _MainTex.SampleLevel(sampler_point_clamp, i.local, 0);
    }

    // ---------------------------------------------------------------- texture view selection shading
    float4 frag_seldim(v2f_img i) : SV_Target
    {
        return float4(0, 0, 0, (1.0 - LoadMask(_MainTex, i.uv)) * 0.62);
    }

    // ---------------------------------------------------------------- texture view UV wireframe
    // _MainTex holds the line coverage; the lines turn dark over light texels and light over dark ones.
    Texture2D _BgTex;
    SamplerState sampler_trilinear_clamp;
    float4 frag_wireshow(v2f_img i) : SV_Target
    {
        float m = _MainTex.Sample(sampler_trilinear_clamp, i.uv).a;
        float4 b = _BgTex.Sample(sampler_trilinear_clamp, i.uv);
        float l = dot(ToGamma(b.rgb), float3(0.299, 0.587, 0.114));
        l = lerp(0.75, l, saturate(b.a));   // see-through texels show the light checkerboard
        float dark = smoothstep(0.4, 0.6, l);
        return float4(lerp(1.0, 0.0, dark).xxx, m * lerp(0.38, 0.5, dark));
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass // 0 Seg3D
        {
            BlendOp Max
            Blend One One
            CGPROGRAM
            #pragma vertex vert_mesh
            #pragma fragment frag_seg3d
            #pragma target 4.5
            ENDCG
        }
        Pass // 1 Seg2D
        {
            BlendOp Max
            Blend One One
            CGPROGRAM
            #pragma vertex vert_quad
            #pragma fragment frag_seg2d
            #pragma target 4.5
            ENDCG
        }
        Pass // 2 Solid
        {
            BlendOp Max
            Blend One One
            CGPROGRAM
            #pragma vertex vert_uv
            #pragma fragment frag_solid
            #pragma target 4.5
            ENDCG
        }
        Pass // 3 Dilate
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_dilate
            #pragma target 4.5
            ENDCG
        }
        Pass // 4 Composite
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_composite
            #pragma target 4.5
            ENDCG
        }
        Pass // 5 Apply
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_apply
            #pragma target 4.5
            ENDCG
        }
        Pass // 6 Copy
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_copy
            #pragma target 4.5
            ENDCG
        }
        Pass // 7 Source
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_source
            #pragma target 4.5
            ENDCG
        }
        Pass // 8 Depth
        {
            ZWrite On ZTest LEqual
            CGPROGRAM
            #pragma vertex vert_depth
            #pragma fragment frag_depth
            #pragma target 4.5
            ENDCG
        }
        Pass // 9 CopyRegion
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_copy_region
            #pragma target 4.5
            ENDCG
        }
        Pass // 10 PasteRegion
        {
            CGPROGRAM
            #pragma vertex vert_quad
            #pragma fragment frag_paste_region
            #pragma target 4.5
            ENDCG
        }
        Pass // 11 Wire
        {
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert_uv
            #pragma fragment frag_wire
            #pragma target 4.5
            ENDCG
        }
        Pass // 12 SelDim
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_seldim
            #pragma target 4.5
            ENDCG
        }
        Pass // 13 Reduce
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_reduce
            #pragma target 4.5
            ENDCG
        }
        Pass // 14 WireShow
        {
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag_wireshow
            #pragma target 4.5
            ENDCG
        }
    }
    Fallback Off
}
