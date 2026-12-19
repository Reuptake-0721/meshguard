Shader "Hidden/MeshGuard/Diagnostic"
{
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass
        {
            Cull Back
            ZWrite On
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float _MeshGuardChannel;
            struct VertexInput { float4 vertex : POSITION; float3 normal : NORMAL; };
            struct FragmentInput
            {
                float4 position : SV_POSITION;
                float3 normal : TEXCOORD0;
                float eyeDepth : TEXCOORD1;
            };

            FragmentInput vert(VertexInput input)
            {
                FragmentInput output;
                output.position = UnityObjectToClipPos(input.vertex);
                output.normal = UnityObjectToWorldNormal(input.normal);
                output.eyeDepth = -UnityObjectToViewPos(input.vertex).z;
                return output;
            }

            float4 frag(FragmentInput input) : SV_Target
            {
                if (_MeshGuardChannel < 0.5)
                    return float4(normalize(input.normal) * 0.5 + 0.5, 1);
                if (_MeshGuardChannel < 1.5)
                {
                    float nearToFar = saturate((input.eyeDepth - _ProjectionParams.y)
                        / (_ProjectionParams.z - _ProjectionParams.y));
                    return float4((1 - nearToFar).xxx, 1);
                }
                return float4(0.48, 0.83, 1, 1);
            }
            ENDCG
        }
    }
}
