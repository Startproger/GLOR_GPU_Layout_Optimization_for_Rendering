using UnityEngine;

namespace Glor
{
    // A project-side asset keeps the package shaders referenced in Player builds.
    public sealed class GlorResourceCatalog : ScriptableObject
    {
        [SerializeField] private ComputeShader vegetationCull;
        [SerializeField] private ComputeShader hiZPyramid;
        [SerializeField] private Shader hiZOccluderDepth;

        private static GlorResourceCatalog instance;
        private static GlorResourceCatalog Current =>
            instance != null ? instance : instance = Resources.Load<GlorResourceCatalog>("GLOR/RuntimeResources");

        internal static ComputeShader VegetationCull => Current?.vegetationCull;
        internal static ComputeShader HiZPyramid => Current?.hiZPyramid;
        internal static Shader HiZOccluderDepth => Current?.hiZOccluderDepth;
    }
}
