using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glor
{
    // The source hierarchies are static while this component owns their renderers.
    [DisallowMultipleComponent]
    public sealed class StaticObjectBatches : MonoBehaviour
    {
        private const int InstancesPerDraw = 511;
        private const float CellSize = 96f;

        [SerializeField] private Transform[] sourceRoots = Array.Empty<Transform>();

        private readonly struct RenderKey : IEquatable<RenderKey>
        {
            internal readonly Mesh Mesh;
            internal readonly Material Material;
            internal readonly int Submesh;
            internal readonly int Layer;
            internal readonly uint RenderingLayer;
            internal readonly ShadowCastingMode Shadows;
            internal readonly bool ReceiveShadows;
            internal readonly LightProbeUsage LightProbes;
            internal readonly ReflectionProbeUsage ReflectionProbes;
            internal readonly int Priority;
            private readonly Vector2Int cell;

            internal RenderKey(Mesh mesh, Material material, int submesh, MeshRenderer renderer)
            {
                Mesh = mesh;
                Material = material;
                Submesh = submesh;
                Layer = renderer.gameObject.layer;
                RenderingLayer = renderer.renderingLayerMask;
                Shadows = renderer.shadowCastingMode;
                ReceiveShadows = renderer.receiveShadows;
                LightProbes = renderer.lightProbeUsage;
                ReflectionProbes = renderer.reflectionProbeUsage;
                Priority = renderer.rendererPriority;
                Vector3 center = renderer.bounds.center;
                cell = new Vector2Int(Mathf.FloorToInt(center.x / CellSize), Mathf.FloorToInt(center.z / CellSize));
            }

            public bool Equals(RenderKey other) =>
                Mesh == other.Mesh && Material == other.Material && Submesh == other.Submesh &&
                Layer == other.Layer && RenderingLayer == other.RenderingLayer && Shadows == other.Shadows &&
                ReceiveShadows == other.ReceiveShadows && LightProbes == other.LightProbes &&
                ReflectionProbes == other.ReflectionProbes && Priority == other.Priority && cell == other.cell;

            public override bool Equals(object obj) => obj is RenderKey other && Equals(other);

            public override int GetHashCode()
            {
                var hash = new HashCode();
                hash.Add(Mesh);
                hash.Add(Material);
                hash.Add(Submesh);
                hash.Add(Layer);
                hash.Add(RenderingLayer);
                hash.Add(Shadows);
                hash.Add(ReceiveShadows);
                hash.Add(LightProbes);
                hash.Add(ReflectionProbes);
                hash.Add(Priority);
                hash.Add(cell);
                return hash.ToHashCode();
            }
        }

        private sealed class Group
        {
            internal readonly List<Matrix4x4> Matrices = new List<Matrix4x4>();
            internal readonly List<Bounds> Bounds = new List<Bounds>();
        }

        private sealed class Batch
        {
            internal Mesh Mesh;
            internal int Submesh;
            internal RenderParams Parameters;
            internal Matrix4x4[] Matrices;
        }

        private static readonly HashSet<MeshRenderer> OwnedRenderers = new HashSet<MeshRenderer>();
        private readonly List<MeshRenderer> owned = new List<MeshRenderer>();
        private readonly List<Batch> batches = new List<Batch>();
        private readonly Dictionary<Material, Material> instancedMaterials = new Dictionary<Material, Material>();
        private bool initialized;

        public int RendererCount => owned.Count;
        public int BatchCount => batches.Count;
        public long MatrixBytes { get; private set; }

        internal static bool IsManagedRenderer(MeshRenderer renderer) => OwnedRenderers.Contains(renderer);

        public int CountRenderersIn(Transform root)
        {
            int count = 0;
            foreach (var renderer in owned)
                if (renderer != null && renderer.transform.IsChildOf(root))
                    count++;
            return count;
        }

        public void SetSourceRoots(params Transform[] roots)
        {
            Release();
            sourceRoots = roots ?? Array.Empty<Transform>();
        }

        private void LateUpdate()
        {
            if (VegetationField.Mode is not (VegetationField.RenderMode.Glor09 or VegetationField.RenderMode.Glor091 or VegetationField.RenderMode.Glor092 or VegetationField.RenderMode.Glor093 or VegetationField.RenderMode.Glor094 or VegetationField.RenderMode.Glor095 or VegetationField.RenderMode.Glor10) || !SystemInfo.supportsInstancing)
            {
                if (initialized)
                    Release();
                return;
            }

            try
            {
                if (!initialized)
                    Build();

                foreach (var batch in batches)
                    Graphics.RenderMeshInstanced(batch.Parameters, batch.Mesh, batch.Submesh, batch.Matrices);
            }
            catch (Exception exception)
            {
                Release();
                enabled = false;
                Debug.LogException(exception, this);
            }
        }

        private void Build()
        {
            var groups = new Dictionary<RenderKey, Group>();
            var seen = new HashSet<MeshRenderer>();
            var probes = new List<ReflectionProbeBlendInfo>();
            foreach (var root in sourceRoots)
            {
                if (root == null || root.gameObject.scene != gameObject.scene)
                    continue;
                foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>())
                {
                    if (!seen.Add(renderer) || !TryGetSource(renderer, probes, out var mesh, out var materials, out var matrix))
                        continue;

                    owned.Add(renderer);
                    for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
                    {
                        var key = new RenderKey(mesh, materials[submesh], submesh, renderer);
                        if (!groups.TryGetValue(key, out var group))
                        {
                            group = new Group();
                            groups.Add(key, group);
                        }
                        group.Matrices.Add(matrix);
                        group.Bounds.Add(renderer.bounds);
                    }
                }
            }

            foreach (var pair in groups)
            {
                var key = pair.Key;
                var group = pair.Value;
                if (!instancedMaterials.TryGetValue(key.Material, out var material))
                {
                    material = new Material(key.Material) { enableInstancing = true, hideFlags = HideFlags.HideAndDontSave };
                    instancedMaterials.Add(key.Material, material);
                }

                for (int first = 0; first < group.Matrices.Count; first += InstancesPerDraw)
                {
                    int count = Math.Min(InstancesPerDraw, group.Matrices.Count - first);
                    var matrices = new Matrix4x4[count];
                    group.Matrices.CopyTo(first, matrices, 0, count);
                    Bounds bounds = group.Bounds[first];
                    for (int i = first + 1; i < first + count; i++)
                        bounds.Encapsulate(group.Bounds[i]);

                    batches.Add(new Batch
                    {
                        Mesh = key.Mesh, Submesh = key.Submesh, Matrices = matrices,
                        Parameters = new RenderParams(material)
                        {
                            worldBounds = bounds, layer = key.Layer, renderingLayerMask = key.RenderingLayer,
                            shadowCastingMode = key.Shadows, receiveShadows = key.ReceiveShadows,
                            lightProbeUsage = key.LightProbes, reflectionProbeUsage = key.ReflectionProbes,
                            motionVectorMode = MotionVectorGenerationMode.Camera, rendererPriority = key.Priority
                        }
                    });
                    MatrixBytes += (long)count * 16 * sizeof(float);
                }
            }

            foreach (var renderer in owned)
            {
                OwnedRenderers.Add(renderer);
                renderer.forceRenderingOff = true;
            }
            initialized = true;
        }

        private static bool TryGetSource(MeshRenderer renderer, List<ReflectionProbeBlendInfo> probes,
            out Mesh mesh, out Material[] materials, out Matrix4x4 matrix)
        {
            mesh = null;
            materials = null;
            matrix = default;
            if (!renderer.enabled || renderer.forceRenderingOff || renderer.isPartOfStaticBatch ||
                renderer.HasPropertyBlock() || renderer.additionalVertexStreams != null ||
                renderer.lightmapIndex >= 0 && renderer.lightmapIndex < 65534 ||
                renderer.realtimeLightmapIndex >= 0 && renderer.realtimeLightmapIndex < 65534 ||
                (renderer.lightProbeUsage is not LightProbeUsage.Off and not LightProbeUsage.BlendProbes) || renderer.probeAnchor != null)
                return false;

            var lod = renderer.GetComponentInParent<LODGroup>();
            if (lod != null && lod.enabled)
                return false;
            if (renderer.lightProbeUsage != LightProbeUsage.Off && LightmapSettings.lightProbes != null &&
                LightmapSettings.lightProbes.count > 0)
                return false;
            if (renderer.reflectionProbeUsage != ReflectionProbeUsage.Off)
            {
                probes.Clear();
                renderer.GetClosestReflectionProbes(probes);
                foreach (var probe in probes)
                    if (probe.probe != null && probe.weight > 0f)
                        return false;
            }

            if (!renderer.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null)
                return false;
            mesh = filter.sharedMesh;
            materials = renderer.sharedMaterials;
            matrix = renderer.localToWorldMatrix;
            if (materials.Length != mesh.subMeshCount || !(matrix.determinant > 0f))
                return false;

            foreach (var material in materials)
            {
                if (material == null || material.renderQueue > (int)RenderQueue.GeometryLast ||
                    material.shader == null || !material.shader.isSupported ||
                    (material.shader.name != "Universal Render Pipeline/Lit" && material.shader.name != "HDRP/Lit"))
                    return false;
            }
            return true;
        }

        private void OnDisable() => Release();

        private void Release()
        {
            foreach (var renderer in owned)
            {
                if (OwnedRenderers.Remove(renderer) && renderer != null)
                    renderer.forceRenderingOff = false;
            }
            owned.Clear();
            batches.Clear();
            foreach (var material in instancedMaterials.Values)
                Destroy(material);
            instancedMaterials.Clear();
            MatrixBytes = 0;
            initialized = false;
        }
    }
}
