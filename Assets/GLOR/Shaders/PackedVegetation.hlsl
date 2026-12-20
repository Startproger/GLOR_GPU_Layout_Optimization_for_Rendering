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

void GlorSetup()
{
    uint index = _GlorFirstInstance + unity_InstanceID;
    if (_GlorUseVisibleInstances == 2)
        index = _GlorVisibleInstances[_GlorFirstInstance] + unity_InstanceID;
    if (_GlorUseVisibleInstances != 0)
        index = _GlorVisibleInstances[index];
    #if defined(GLOR_QUANTIZED_INSTANCES)
        GlorInstance instance = GlorDecodeInstance(index);
    #else
        GlorInstance instance = _GlorInstances[index];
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
}

#undef UNITY_MATRIX_M
#undef UNITY_MATRIX_I_M
#undef UNITY_PREV_MATRIX_M
#undef UNITY_PREV_MATRIX_I_M
#if defined(GLOR_HDRP)
    #define UNITY_MATRIX_M ApplyCameraTranslationToMatrix(glorObjectToWorld)
    #define UNITY_MATRIX_I_M ApplyCameraTranslationToInverseMatrix(glorWorldToObject)
    #define UNITY_PREV_MATRIX_M ApplyCameraTranslationToMatrix(glorObjectToWorld)
    #define UNITY_PREV_MATRIX_I_M ApplyCameraTranslationToInverseMatrix(glorWorldToObject)
#else
    #define UNITY_MATRIX_M glorObjectToWorld
    #define UNITY_MATRIX_I_M glorWorldToObject
    #define UNITY_PREV_MATRIX_M glorObjectToWorld
    #define UNITY_PREV_MATRIX_I_M glorWorldToObject
#endif

#endif
#endif
