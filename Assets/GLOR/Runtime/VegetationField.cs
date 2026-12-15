using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glor
{
    public sealed class VegetationField : MonoBehaviour
    {
        public const int FormatMagic = 0x524F4C47;
        private const int InstancesPerDraw = 511;
        private const int CellsPerRegion = 32;

        [Serializable]
        public struct Species
        {
            public Mesh nearMesh;
            public Mesh farMesh;
            public Material material;
            public float lodDistance;
            public float viewDistance;
        }

        [SerializeField] private TextAsset data;
        [SerializeField] private Species[] species;
        [SerializeField] private float shadowDistance = 14f;
        [SerializeField, Range(0.1f, 1f)] private float density = 1f;
        [SerializeField, Range(0.25f, 2f)] private float range = 1f;

        private struct Cell
        {
            public int species;
            public int first;
            public int count;
            public Bounds bounds;
        }

        private struct Region
        {
            public int start;
            public int end;
            public Bounds bounds;
        }

        private readonly Plane[] planes = new Plane[6];
        private Cell[] cells;
        private Region[] regions;
        private NativeArray<Matrix4x4> transforms;
        private float maxDistance;

        public TextAsset Data => data;
        public int PointCount => transforms.IsCreated ? transforms.Length : 0;
        public int SubmittedInstances { get; private set; }
        public int SubmittedDraws { get; private set; }

        public void Configure(TextAsset source, Species[] types, float shadows, float fieldDensity, float fieldRange)
        {
            data = source;
            species = types;
            shadowDistance = shadows;
            density = fieldDensity;
            range = fieldRange;
        }

        private void LateUpdate()
        {
            Camera camera = Camera.main;
            if (camera != null)
                Submit(camera);
        }

        private void OnDisable() => Release();

        public void Release()
        {
            if (transforms.IsCreated)
                transforms.Dispose();
            transforms = default;
            cells = null;
            regions = null;
        }

        private void Load()
        {
            var words = data.GetData<int>();
            if (words.Length < 3 || words[0] != FormatMagic || words[1] <= 0 || words[2] <= 0 ||
                words.Length != 3L + 9L * words[1] + 4L * words[2])
                throw new InvalidOperationException("Invalid GLOR vegetation data.");

            maxDistance = 0;
            foreach (Species type in species)
                maxDistance = Mathf.Max(maxDistance, type.viewDistance);

            cells = new Cell[words[1]];
            int cursor = 3;
            float NextFloat() => BitConverter.Int32BitsToSingle(words[cursor++]);
            Vector3 NextVector() => new Vector3(NextFloat(), NextFloat(), NextFloat());
            for (int i = 0; i < cells.Length; i++)
            {
                ref Cell cell = ref cells[i];
                cell.species = words[cursor++];
                cell.first = words[cursor++];
                cell.count = words[cursor++];
                cell.bounds = new Bounds(NextVector(), NextVector());
                if ((uint)cell.species >= (uint)species.Length || cell.first < 0 || cell.count < 0 ||
                    cell.first > words[2] - cell.count)
                    throw new InvalidOperationException("Invalid GLOR vegetation cell.");
            }

            regions = new Region[(cells.Length + CellsPerRegion - 1) / CellsPerRegion];
            for (int i = 0; i < regions.Length; i++)
            {
                ref Region region = ref regions[i];
                region.start = i * CellsPerRegion;
                region.end = Mathf.Min(cells.Length, region.start + CellsPerRegion);
                region.bounds = cells[region.start].bounds;
                for (int j = region.start + 1; j < region.end; j++)
                    region.bounds.Encapsulate(cells[j].bounds);
            }

            Matrix4x4 localToWorld = transform.localToWorldMatrix;
            transforms = new NativeArray<Matrix4x4>(words[2], Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < transforms.Length; i++)
            {
                Vector3 position = NextVector();
                uint packed = unchecked((uint)words[cursor++]);
                float size = (packed & 255) / 64f;
                float yaw = ((packed >> 8) & 65535) * (360f / 65536f);
                transforms[i] = localToWorld * Matrix4x4.TRS(position, Quaternion.Euler(0, yaw, 0), Vector3.one * size);
            }
        }

        public void Submit(Camera camera)
        {
            SubmittedInstances = SubmittedDraws = 0;
            if (data == null || species == null || species.Length == 0 || !SystemInfo.supportsInstancing ||
                (camera.cullingMask & (1 << gameObject.layer)) == 0)
                return;
            if (!transforms.IsCreated)
                Load();

            Matrix4x4 localToWorld = transform.localToWorldMatrix;
            GeometryUtility.CalculateFrustumPlanes(camera.projectionMatrix * camera.worldToCameraMatrix * localToWorld, planes);
            Vector3 eye = transform.InverseTransformPoint(camera.transform.position);
            float fieldDistance = maxDistance * range;
            foreach (Region region in regions)
            {
                if (region.bounds.SqrDistance(eye) > fieldDistance * fieldDistance ||
                    !GeometryUtility.TestPlanesAABB(planes, region.bounds))
                    continue;

                for (int i = region.start; i < region.end; i++)
                {
                    ref Cell cell = ref cells[i];
                    Species type = species[cell.species];
                    float distanceSquared = cell.bounds.SqrDistance(eye);
                    float limit = type.viewDistance * range;
                    if (limit <= 0 || distanceSquared > limit * limit || !GeometryUtility.TestPlanesAABB(planes, cell.bounds))
                        continue;

                    Mesh mesh = distanceSquared < type.lodDistance * type.lodDistance || type.farMesh == null
                        ? type.nearMesh : type.farMesh;
                    float fraction = limit > 100 ? 1 : Mathf.Lerp(1, 0.32f, Mathf.Clamp01(1.6f * distanceSquared / (limit * limit)));
                    int count = Mathf.CeilToInt(cell.count * density * fraction);
                    if (mesh == null || type.material == null || count == 0)
                        continue;
                    var parameters = new RenderParams(type.material)
                    {
                        camera = camera,
                        layer = gameObject.layer,
                        worldBounds = ToWorldBounds(cell.bounds, localToWorld),
                        receiveShadows = true,
                        shadowCastingMode = distanceSquared <= shadowDistance * shadowDistance && type.viewDistance <= 100
                            ? ShadowCastingMode.On : ShadowCastingMode.Off
                    };
                    for (int first = 0; first < count; first += InstancesPerDraw)
                    {
                        int batchSize = Mathf.Min(InstancesPerDraw, count - first);
                        Graphics.RenderMeshInstanced(parameters, mesh, 0, transforms, batchSize, cell.first + first);
                        SubmittedDraws++;
                    }
                    SubmittedInstances += count;
                }
            }
        }

        private static Bounds ToWorldBounds(Bounds bounds, Matrix4x4 matrix)
        {
            Vector3 x = Abs(matrix.MultiplyVector(Vector3.right * bounds.extents.x));
            Vector3 y = Abs(matrix.MultiplyVector(Vector3.up * bounds.extents.y));
            Vector3 z = Abs(matrix.MultiplyVector(Vector3.forward * bounds.extents.z));
            return new Bounds(matrix.MultiplyPoint3x4(bounds.center), 2 * (x + y + z));
        }

        private static Vector3 Abs(Vector3 v) => new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
    }
}
