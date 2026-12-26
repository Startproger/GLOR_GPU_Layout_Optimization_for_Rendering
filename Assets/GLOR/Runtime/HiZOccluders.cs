using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glor
{
    // Attach to a hierarchy of static, opaque meshes with an undeformed depth silhouette.
    public sealed class HiZOccluders : MonoBehaviour
    {
        private readonly struct Occluder
        {
            internal readonly MeshRenderer Renderer;
            internal readonly Mesh Mesh;
            internal readonly int Submesh;

            internal Occluder(MeshRenderer renderer, Mesh mesh, int submesh)
            {
                Renderer = renderer;
                Mesh = mesh;
                Submesh = submesh;
            }
        }

        private static readonly int ViewProjectionId = Shader.PropertyToID("_GlorOccluderViewProjection");
        private const float MaximumOccluderDistance = 150f;
        private readonly List<Occluder> occluders = new List<Occluder>();
        private readonly Plane[] planes = new Plane[6];
        private Camera frameCamera;
        private int frame = -1;
        private bool hasDepth;
        private Material material;
        private CommandBuffer commands;
        private RenderTexture depth;
        private HiZPyramid pyramid;

        internal long BufferBytes => depth != null && pyramid != null
            ? (long)depth.width * depth.height * sizeof(float) + (long)pyramid.Depths.count * sizeof(float) : 0;

        internal bool TryBuild(Camera camera, out HiZPyramid result, out Matrix4x4 viewProjection)
        {
            result = null;
            viewProjection = default;
            if (!isActiveAndEnabled || !Application.isPlaying || camera.cameraType != CameraType.Game ||
                camera.stereoEnabled || camera.allowDynamicResolution || camera.targetTexture != null ||
                camera.rect != new Rect(0f, 0f, 1f, 1f) ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
                return false;

            var view = camera.worldToCameraMatrix;
            var projection = GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, true);
            viewProjection = projection * view;
            if (frame == Time.frameCount && frameCamera == camera)
            {
                result = pyramid;
                return hasDepth;
            }

            frame = Time.frameCount;
            frameCamera = camera;
            hasDepth = false;
            if (!EnsureResources(camera.pixelWidth, camera.pixelHeight))
                return false;

            GeometryUtility.CalculateFrustumPlanes(camera.nonJitteredProjectionMatrix * view, planes);
            Vector3 eye = camera.transform.position;
            commands.Clear();
            commands.SetRenderTarget(depth);
            commands.ClearRenderTarget(true, false, Color.clear, 1f);
            commands.SetGlobalMatrix(ViewProjectionId, viewProjection);
            foreach (var occluder in occluders)
            {
                var renderer = occluder.Renderer;
                if (renderer == null || !renderer.enabled ||
                    (renderer.forceRenderingOff && !StaticObjectBatches.IsManagedRenderer(renderer)) ||
                    !renderer.gameObject.activeInHierarchy ||
                    (camera.cullingMask & (1 << renderer.gameObject.layer)) == 0)
                    continue;
                Bounds bounds = renderer.bounds;
                if (bounds.SqrDistance(eye) > MaximumOccluderDistance * MaximumOccluderDistance ||
                    !GeometryUtility.TestPlanesAABB(planes, bounds))
                    continue;

                commands.DrawMesh(occluder.Mesh, renderer.localToWorldMatrix, material, occluder.Submesh, 0);
                hasDepth = true;
            }

            if (!hasDepth)
                return false;

            pyramid.Record(commands, new RenderTargetIdentifier(depth),
                RenderTextureSubElement.Depth, SystemInfo.usesReversedZBuffer);
            Graphics.ExecuteCommandBuffer(commands);
            result = pyramid;
            return true;
        }

        private bool EnsureResources(int width, int height)
        {
            if (width <= 0 || height <= 0)
                return false;
            if (material == null)
            {
                var shader = Resources.Load<Shader>("GLOR/HiZOccluderDepth");
                if (shader == null || !shader.isSupported)
                    return false;

                foreach (var renderer in GetComponentsInChildren<MeshRenderer>())
                {
                    if (renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly ||
                        !renderer.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null)
                        continue;

                    var mesh = filter.sharedMesh;
                    var materials = renderer.sharedMaterials;
                    if (materials.Length != mesh.subMeshCount || renderer.localToWorldMatrix.determinant <= 0f)
                        continue;
                    for (int i = 0; i < materials.Length; i++)
                    {
                        if (IsOpaque(materials[i]) && mesh.GetTopology(i) == MeshTopology.Triangles)
                            occluders.Add(new Occluder(renderer, mesh, i));
                    }
                }
                material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                commands = new CommandBuffer { name = "GLOR Hi-Z opaque depth" };
            }

            if (occluders.Count == 0)
                return false;
            if (depth != null && depth.width == width && depth.height == height && depth.IsCreated())
                return true;

            ReleaseDepth();
            var reduction = Resources.Load<ComputeShader>("GLOR/HiZPyramid");
            if (reduction == null)
                return false;

            depth = new RenderTexture(width, height, 32, RenderTextureFormat.Depth)
            {
                name = "GLOR Hi-Z occluder depth", filterMode = FilterMode.Point,
                hideFlags = HideFlags.HideAndDontSave
            };
            if (!depth.Create())
            {
                ReleaseDepth();
                return false;
            }

            pyramid = new HiZPyramid(reduction, width, height);
            return true;
        }

        private static bool IsOpaque(Material material) =>
            material != null && material.renderQueue <= (int)RenderQueue.GeometryLast &&
            !material.IsKeywordEnabled("_ALPHATEST_ON") &&
            (!material.HasFloat("_AlphaClip") || material.GetFloat("_AlphaClip") == 0f) &&
            (!material.HasFloat("_AlphaCutoffEnable") || material.GetFloat("_AlphaCutoffEnable") == 0f) &&
            (!material.HasFloat("_Cull") || material.GetFloat("_Cull") != (float)CullMode.Front) &&
            (!material.HasFloat("_CullMode") || material.GetFloat("_CullMode") != (float)CullMode.Front);

        private void ReleaseDepth()
        {
            pyramid?.Dispose();
            pyramid = null;
            if (depth == null)
                return;
            depth.Release();
            Destroy(depth);
            depth = null;
        }

        private void OnDisable()
        {
            ReleaseDepth();
            commands?.Release();
            commands = null;
            if (material != null)
                Destroy(material);
            material = null;
            frame = -1;
            occluders.Clear();
        }
    }
}
