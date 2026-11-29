// Avi Tools armature display: vertex-colored, always on top, alpha blended.
Shader "Hidden/AviTools/Bones"
{
    SubShader
    {
        Tags { "Queue" = "Overlay" }
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest Always
            Cull Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            struct v2f { float4 pos : SV_POSITION; float4 color : COLOR; };

            v2f vert(float4 vertex : POSITION, float4 color : COLOR)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(vertex);
                o.color = color;
                return o;
            }

            float4 frag(v2f i) : SV_Target { return i.color; }
            ENDCG
        }
    }
}
