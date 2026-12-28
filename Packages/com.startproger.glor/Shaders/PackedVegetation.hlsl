#ifndef GLOR_PACKED_VEGETATION_INCLUDED
#define GLOR_PACKED_VEGETATION_INCLUDED

#if defined(UNITY_PROCEDURAL_INSTANCING_ENABLED)

#include "InstanceLayout.hlsl"

StructuredBuffer<uint> _GlorVisibleInstances;
uint _GlorUseVisibleInstances;
int _GlorFirstInstance;
float4x4 _GlorFieldToWorld;
float4x4 _GlorWorldToField;
static float4x4 glorObjectToWorld;
static float4x4 glorWorldToObject;
static float4x4 glorPreviousObjectToWorld;
static float4x4 glorPreviousWorldToObject;
float2 _GlorWind;
float2 _GlorWindTime;

#if defined(GLOR_LOD_CROSSFADE)
    StructuredBuffer<float> _GlorLodAmounts;
    float _GlorLodRole;
    static float4 glorLodFade;
    #undef unity_LODFade
    #define unity_LODFade glorLodFade
    #ifndef LOD_FADE_CROSSFADE
        #define LOD_FADE_CROSSFADE 1
    #endif

    // Use the same screen mask in all URP passes without relying on a global dither texture.
    #if !defined(GLOR_HDRP)
        #define UNIVERSAL_PIPELINE_LODCROSSFADE_INCLUDED
        void LODFadeCrossFade(float4 positionCS)
        {
            uint2 pixel = (uint2)positionCS.xy;
            uint hash = pixel.x * 1597334677u ^ pixel.y * 3812015801u;
            hash ^= hash >> 16u;
            hash *= 2246822519u;
            float threshold = (float)(hash & 65535u) * (1.0 / 65536.0);
            float fade = unity_LODFade.x;
            clip(fade >= 0.0 ? fade - threshold : threshold + fade);
        }
    #endif
#endif

void GlorBendAroundBase(inout float4x4 toField, inout float4x4 fromField, float2 bend, float baseY)
{
    toField[0] += bend.x * toField[1];
    toField[2] += bend.y * toField[1];
    toField[0].w -= bend.x * baseY;
    toField[2].w -= bend.y * baseY;

    float4 shear = mul(fromField, float4(-bend.x, 0.0, -bend.y, 0.0));
    fromField[0].y += shear.x;
    fromField[2].y += shear.z;
    fromField[0].w -= shear.x * baseY;
    fromField[2].w -= shear.z * baseY;
}

void GlorSetup()
{
    uint index = _GlorFirstInstance + unity_InstanceID;
    if (_GlorUseVisibleInstances == 2)
        index = _GlorVisibleInstances[_GlorFirstInstance] + unity_InstanceID;
    if (_GlorUseVisibleInstances != 0)
        index = _GlorVisibleInstances[index];
    #if defined(GLOR_COMPACT_TRANSFORMS)
        GlorInstance instance = GlorDecodeCompactInstance(index);
    #elif defined(GLOR_QUANTIZED_INSTANCES)
        GlorInstance instance = GlorDecodeInstance(index);
    #else
        GlorInstance instance = _GlorInstances[index];
    #endif
    #if defined(GLOR_LOD_CROSSFADE) && defined(GLOR_QUANTIZED_INSTANCES)
        uint cellIndex = _GlorQuantizedInstances[index].z >> 14u;
        float amount = _GlorLodAmounts[cellIndex];
        float fade = (amount > 0.0 && amount < 1.0) ? (1.0 - amount) * _GlorLodRole : 1.0;
        glorLodFade = fade.xxxx;
    #endif

    float scale = (instance.scaleAndYaw & 255u) * (1.0 / 64.0);
    float angle = ((instance.scaleAndYaw >> 8) & 65535u) * (TWO_PI / 65536.0);
    float s, c;
    sincos(angle, s, c);

    float3 p = instance.position;
    float4x4 instanceToField = float4x4(
         c * scale, 0, s * scale, p.x,
         0, scale, 0, p.y,
        -s * scale, 0, c * scale, p.z,
         0, 0, 0, 1);

    float inverseScale = rcp(max(scale, 1.0 / 64.0));
    float3x3 inverseLinear = float3x3(c, 0, -s, 0, 1, 0, s, 0, c) * inverseScale;
    float3 translation = -mul(inverseLinear, p);
    float4x4 fieldToInstance = float4x4(
        float4(inverseLinear[0], translation.x),
        float4(inverseLinear[1], translation.y),
        float4(inverseLinear[2], translation.z),
        float4(0, 0, 0, 1));

    glorObjectToWorld = mul(_GlorFieldToWorld, instanceToField);
    glorWorldToObject = mul(fieldToInstance, _GlorWorldToField);
    glorPreviousObjectToWorld = glorObjectToWorld;
    glorPreviousWorldToObject = glorWorldToObject;
    if (_GlorWind.x > 0.0)
    {
        const float2 windDirection = float2(0.8, 0.6);
        float phase = dot(p.xz, float2(0.17, 0.11));
        float2 sway = sin(_GlorWindTime + phase) * _GlorWind.x;
        float baseY = p.y + scale * _GlorWind.y;
        float4x4 previousToField = instanceToField;
        float4x4 previousFromField = fieldToInstance;
        GlorBendAroundBase(instanceToField, fieldToInstance, windDirection * sway.x, baseY);
        GlorBendAroundBase(previousToField, previousFromField, windDirection * sway.y, baseY);
        glorObjectToWorld = mul(_GlorFieldToWorld, instanceToField);
        glorWorldToObject = mul(fieldToInstance, _GlorWorldToField);
        glorPreviousObjectToWorld = mul(_GlorFieldToWorld, previousToField);
        glorPreviousWorldToObject = mul(previousFromField, _GlorWorldToField);
    }
}

#undef UNITY_MATRIX_M
#undef UNITY_MATRIX_I_M
#undef UNITY_PREV_MATRIX_M
#undef UNITY_PREV_MATRIX_I_M
#if defined(GLOR_HDRP)
    #define UNITY_MATRIX_M ApplyCameraTranslationToMatrix(glorObjectToWorld)
    #define UNITY_MATRIX_I_M ApplyCameraTranslationToInverseMatrix(glorWorldToObject)
    #define UNITY_PREV_MATRIX_M ApplyCameraTranslationToMatrix(glorPreviousObjectToWorld)
    #define UNITY_PREV_MATRIX_I_M ApplyCameraTranslationToInverseMatrix(glorPreviousWorldToObject)
#else
    #define UNITY_MATRIX_M glorObjectToWorld
    #define UNITY_MATRIX_I_M glorWorldToObject
    #define UNITY_PREV_MATRIX_M glorPreviousObjectToWorld
    #define UNITY_PREV_MATRIX_I_M glorPreviousWorldToObject
#endif

#endif
#endif
