Shader "Hidden/GLOR/HiZOccluderDepth"
{
    SubShader
    {
        Pass
        {
            Cull Back
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"

            float4x4 _GlorOccluderViewProjection;

            float4 Vert(float4 position : POSITION) : SV_POSITION
            {
                return mul(_GlorOccluderViewProjection, mul(unity_ObjectToWorld, position));
            }

            void Frag() {}
            ENDHLSL
        }
    }
}
