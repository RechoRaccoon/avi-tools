// Avi Tools Shaded (VRChat PC): the realistic "Shaded" look of Avi Tools' Blender export. Made by the Avi Tools
// panel's "Convert to Shaded" button; the avatar's original materials are kept.
Shader "AviTools/Shaded"
{
    Properties
    {
        _Color ("Color", Color) = (1, 1, 1, 1)
        _MainTex ("Albedo", 2D) = "white" {}
        _Cutoff ("Alpha Cutoff (0 = opaque)", Range(0, 1)) = 0
        [Normal] _BumpMap ("Normal Map", 2D) = "bump" {}
        _BumpScale ("Normal Strength", Float) = 1
        _Roughness ("Roughness", Range(0.03, 1)) = 0.75
        _Specular ("Specular", Range(0, 1)) = 0.25
        _Sheen ("Sheen", Range(0, 1)) = 0.6
        _SheenRoughness ("Sheen Roughness", Range(0, 1)) = 0.45
        _EmissionMap ("Emission", 2D) = "white" {}
        _EmissionMask ("Emission Mask (R)", 2D) = "white" {}
        [HDR] _EmissionColor ("Emission Color", Color) = (0, 0, 0, 1)
        _EmissionMap2 ("Emission 2", 2D) = "white" {}
        _EmissionMask2 ("Emission 2 Mask (R)", 2D) = "white" {}
        [HDR] _EmissionColor2 ("Emission 2 Color", Color) = (0, 0, 0, 1)
        _OutlineWidth ("Outline Width (metres)", Range(0, 0.02)) = 0
        _OutlineColor ("Outline Color", Color) = (0, 0, 0, 1)
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry" "VRCFallback" = "ToonCutout" }
        Cull [_Cull]

        CGPROGRAM
        #pragma surface AviSurf AviShaded fullforwardshadows addshadow vertex:AviVert
        #pragma target 3.0
        #include "AviShaded.cginc"
        ENDCG

        Pass
        {
            Name "OUTLINE"
            Cull Front
            ZWrite On
            CGPROGRAM
            #pragma vertex AviOutlineVert
            #pragma fragment AviOutlineFrag
            #pragma multi_compile_fog
            #pragma multi_compile_instancing
            #pragma target 3.0
            #include "AviShaded.cginc"
            ENDCG
        }
    }
    FallBack "Legacy Shaders/Transparent/Cutout/VertexLit"
}
