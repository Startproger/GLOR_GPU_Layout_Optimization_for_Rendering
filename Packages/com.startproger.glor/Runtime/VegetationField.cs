using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glor
{
#if UNITY_EDITOR
    [ExecuteAlways]
#endif
    public sealed class VegetationField : MonoBehaviour
    {
        public const int FormatMagic = 0x524F4C47;
        private const int InstancesPerDraw = 511;
        private const int CellsPerRegion = 32;

        public enum RenderMode { Unity, Glor01, Glor02, Glor03, Glor031, Glor04, Glor05, Glor06, Glor061, Glor062, Glor063, Glor064, Glor065, Glor066, Glor067, Glor07, Glor071, Glor073 = 18, Glor074, Glor075, Glor08, Glor081, Glor082, Glor083, Glor084, Glor085, Glor09, Glor091, Glor092, Glor093, Glor094, Glor095, Glor10 }

        [Serializable]
        public struct Species
        {
            public Mesh nearMesh;
            public Mesh farMesh;
            public Material material;
            public float lodDistance;
            [Range(0f, .2f)] public float windBend;
            public float viewDistance;
            public bool castShadowsWithLongViewDistance;

            internal bool AllowsShadowCasting => viewDistance <= 100f || castShadowsWithLongViewDistance;
        }

        [SerializeField] private TextAsset data;
        [SerializeField] private HiZOccluders hiZOccluders;
        [SerializeField] private Species[] species;
        [SerializeField] private float shadowDistance = 14f;
        [SerializeField, Range(0.1f, 1f)] private float density = 1f;
        [SerializeField, Range(0.25f, 2f)] private float range = 1f;
        [SerializeField, HideInInspector] private PreparedCapacity preparedCapacity;
        [SerializeField, HideInInspector] private PreparedInstances preparedInstances;
        // Bump when Morton ordering, packing or the prepared payload changes.
        private const int PreparedInstanceRevision = 1;

        [Serializable]
        private sealed class PreparedInstances
        {
            public TextAsset source;
            public int revision;
            public Hash128 sourceHash;
            public int[] cellOrder;
            public Bounds[] groupBounds;
            public Bounds[] smallGroupBounds;
            public bool adaptiveGroupsPrepared;
            public PackedVegetation.QuantizedInstance[] instances;
        }

        [Serializable]
        private sealed class PreparedCapacity
        {
            public TextAsset source;
            public int revision;
            public long fingerprint;
            public float[] distances;
            public int[] tiers;
        }

        internal struct Cell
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
        private PackedVegetation packed;
        private IndirectVegetation indirect;
        private RenderMode? loadedMode;
        private VegetationStreaming streaming;
        private float[] sharedShadowScales;
        private bool isStreamingTile;
        private int pointCount;
        private float maxDistance;

        public TextAsset Data => data;
        internal float? ShadowDistanceOverride { get; set; }
        public float EffectiveShadowDistance => ShadowDistanceOverride ?? shadowDistance;
        public static RenderMode Mode { get; set; } = CommandLineMode();
        public static bool RebasedTransformsEnabled { get; } =
            Array.Exists(Environment.GetCommandLineArgs(), arg => string.Equals(arg, "-glor12", StringComparison.OrdinalIgnoreCase));
        public static bool CompactTransformsEnabled { get; } = RebasedTransformsEnabled ||
            Array.Exists(Environment.GetCommandLineArgs(), arg => string.Equals(arg, "-glor11", StringComparison.OrdinalIgnoreCase));
        public static bool UsePackedRendering
        {
            get => Mode != RenderMode.Unity;
            set => Mode = !value ? RenderMode.Unity : UsePackedRendering ? Mode : RenderMode.Glor01;
        }
        public RenderMode ActiveMode { get; private set; }
        public int PointCount => pointCount;
        private bool UsingTiles => StreamingMode && streaming != null && streaming.UsingTiles;
        internal static bool StreamingMode => Mode is RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10;
        public long PackedBufferBytes => (packed?.BufferBytes ?? 0) +
            (StreamingMode && streaming != null ? streaming.BufferBytes(field => field.packed?.BufferBytes ?? 0) : 0);
        public long IndirectBufferBytes => (indirect?.BufferBytes ?? 0) +
            (StreamingMode && streaming != null ? streaming.BufferBytes(field => field.indirect?.BufferBytes ?? 0) : 0) +
            (HiZActive ? hiZOccluders.BufferBytes : 0);
        public bool HiZActive { get; private set; }
        public void SetHiZOccluders(HiZOccluders occluders) => hiZOccluders = occluders;
        public long IndirectIndexBytes => (indirect?.IndexBytes ?? 0) +
            (StreamingMode && streaming != null ? streaming.BufferBytes(field => field.indirect?.IndexBytes ?? 0) : 0);
        public int SubmittedInstances { get; private set; }
        public int SubmittedDraws { get; private set; }
        public int CandidateCells { get; private set; }
        public double SpatialSortMilliseconds { get; private set; }

        private static RenderMode CommandLineMode()
        {
            string[] args = Environment.GetCommandLineArgs();
            if (Array.Exists(args, arg => string.Equals(arg, "-unity-native", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Unity;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor10", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor10;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor095", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor095;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor094", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor094;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor093", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor093;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor092", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor092;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor091", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor091;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor09", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor09;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor085", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor085;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor084", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor084;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor083", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor083;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor082", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor082;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor081", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor081;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor08", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor08;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor075", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor075;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor074", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor074;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor073", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor073;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor071", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor071;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor07", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor07;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor067", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor067;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor066", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor066;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor065", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor065;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor064", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor064;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor063", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor063;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor062", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor062;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor061", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor061;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor06", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor06;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor05", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor05;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor04", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor04;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor031", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor031;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor03", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor03;
            if (Array.Exists(args, arg => string.Equals(arg, "-glor02", StringComparison.OrdinalIgnoreCase)))
                return RenderMode.Glor02;
            return Array.Exists(args, arg => string.Equals(arg, "-glor", StringComparison.OrdinalIgnoreCase))
                ? RenderMode.Glor01 : RenderMode.Glor10;
        }

        public void Configure(TextAsset source, Species[] types, float shadows, float fieldDensity, float fieldRange)
        {
            Release();
            data = source;
            species = types;
            shadowDistance = shadows;
            density = fieldDensity;
            range = fieldRange;
        }

        internal float StreamingDistance
        {
            get
            {
                float distance = 0f;
                foreach (var type in species)
                    distance = Mathf.Max(distance, VisibilityCapacity.EffectiveDistance(type));
                return distance * range;
            }
        }

        internal void ConfigureStreamingTile(VegetationField tile, TextAsset tileData, float[] shadowScales)
        {
            tile.Configure(tileData, species, shadowDistance, density, range);
            tile.isStreamingTile = true;
            tile.sharedShadowScales = shadowScales;
            tile.SetHiZOccluders(hiZOccluders);
            tile.Load(RenderMode.Glor094);
        }

        internal float[] StreamingShadowScales()
        {
            var words = data.GetData<int>();
            var sourceCells = ReadCells(words, species.Length, out int cursor, out _);
            return GetShadowRangeScales(words.GetSubArray(cursor, words[2] * 4), sourceCells);
        }

        internal void SubmitStreamingTile(Camera camera) => Submit(camera);
        internal void ReleaseStreamingTile() => Release();

        private void OnEnable()
        {
            RenderPipelineManager.beginContextRendering += SubmitForCameras;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginContextRendering -= SubmitForCameras;
            Release();
        }

        private void SubmitForCameras(ScriptableRenderContext context, List<Camera> cameras)
        {
            var scene = gameObject.scene;
            if (!scene.isLoaded)
                return;
            foreach (Camera camera in cameras)
            {
                if (camera.cameraType == CameraType.Game && camera.CompareTag("MainCamera") &&
                    camera.gameObject.scene == scene)
                    Submit(camera);
#if UNITY_EDITOR
                else if (camera.cameraType == CameraType.SceneView &&
                    UnityEngine.SceneManagement.SceneManager.GetActiveScene() == scene)
                    Submit(camera);
#endif
            }
        }

        private void Release()
        {
            if (transforms.IsCreated)
                transforms.Dispose();
            transforms = default;
            indirect?.Dispose();
            indirect = null;
            packed?.Dispose();
            packed = null;
            loadedMode = null;
            ActiveMode = RenderMode.Unity;
            SpatialSortMilliseconds = 0;
            pointCount = 0;
            cells = null;
            regions = null;
        }

        private static Cell[] ReadCells(NativeArray<int> words, int speciesCount, out int cursor, out bool contiguous)
        {
            if (words.Length < 3 || words[0] != FormatMagic || words[1] <= 0 || words[2] <= 0 ||
                words.Length != 3L + 9L * words[1] + 4L * words[2])
                throw new InvalidOperationException("Invalid GLOR vegetation data.");

            var result = new Cell[words[1]];
            int offset = 3;
            int nextPoint = 0;
            contiguous = true;
            float NextFloat() => BitConverter.Int32BitsToSingle(words[offset++]);
            Vector3 NextVector() => new Vector3(NextFloat(), NextFloat(), NextFloat());
            for (int i = 0; i < result.Length; i++)
            {
                ref Cell cell = ref result[i];
                cell.species = words[offset++];
                cell.first = words[offset++];
                cell.count = words[offset++];
                cell.bounds = new Bounds(NextVector(), NextVector());
                if ((uint)cell.species >= (uint)speciesCount || cell.first < 0 || cell.count < 0 ||
                    cell.first > words[2] - cell.count)
                    throw new InvalidOperationException("Invalid GLOR vegetation cell.");
                contiguous &= cell.first == nextPoint;
                nextPoint = cell.first + cell.count;
            }
            contiguous &= nextPoint == words[2];
            cursor = offset;
            return result;
        }

#if UNITY_EDITOR
        public bool PrepareCapacityTable()
        {
            preparedCapacity = null;
            if (data == null || species == null || species.Length == 0)
                return false;
            var words = data.GetData<int>();
            var sourceCells = ReadCells(words, species.Length, out int headerLength, out bool contiguous);
            if (!contiguous)
                return false;
            var distances = Array.ConvertAll(species, VisibilityCapacity.EffectiveDistance);
            preparedCapacity = new PreparedCapacity
            {
                source = data,
                revision = VisibilityCapacity.TableRevision,
                fingerprint = VisibilityCapacity.FingerprintHeader(words, headerLength),
                distances = distances,
                tiers = VisibilityCapacity.CalculateTiers(sourceCells, distances, words[2])
            };
            return true;
        }

        public bool PreparePackedInstances()
        {
            preparedInstances = null;
            if (data == null || species == null || species.Length == 0)
                return false;
            var words = data.GetData<int>();
            var sourceCells = ReadCells(words, species.Length, out int headerLength, out bool contiguous);
            if (!contiguous)
                return false;
            var order = GetSpatialOrder(sourceCells);
            using var sorted = SortSpatially(words.GetSubArray(headerLength, 4 * words[2]), sourceCells,
                order, true, out Cell[] sortedCells);
            var packedData = PackedVegetation.PreparePositions(sorted, sortedCells);
            if (packedData == null)
                return false;
            var groupBounds = VegetationCandidates.BuildBlockBounds(sortedCells);
            preparedInstances = new PreparedInstances
            {
                source = data,
                revision = PreparedInstanceRevision,
                sourceHash = Hash128.Compute(words),
                cellOrder = order,
                groupBounds = groupBounds,
                smallGroupBounds = VegetationCandidates.SelectSmallBlockBounds(sortedCells, groupBounds),
                adaptiveGroupsPrepared = true,
                instances = packedData
            };
            return true;
        }
#endif

        private PreparedInstances GetPreparedInstances(NativeArray<int> words)
        {
            var prepared = preparedInstances;
            if (prepared == null || prepared.source != data || prepared.revision != PreparedInstanceRevision ||
                prepared.instances == null || prepared.instances.Length != pointCount ||
                prepared.cellOrder == null || prepared.cellOrder.Length != cells.Length ||
                prepared.sourceHash != Hash128.Compute(words))
                return null;
            return prepared;
        }

        private int[] GetPreparedCapacity(NativeArray<int> words, int headerLength)
        {
            var table = preparedCapacity;
            if (table == null || table.source != data || table.revision != VisibilityCapacity.TableRevision ||
                table.distances == null || table.distances.Length != species.Length ||
                table.tiers == null || table.tiers.Length != VisibilityCapacity.Ranges.Length)
                return null;

            for (int i = 0; i < species.Length; i++)
                if (table.distances[i] != VisibilityCapacity.EffectiveDistance(species[i]))
                    return null;

            int previous = 1;
            foreach (int tier in table.tiers)
            {
                if (tier < previous || tier > words[2])
                    return null;
                previous = tier;
            }
            return table.fingerprint == VisibilityCapacity.FingerprintHeader(words, headerLength) ? table.tiers : null;
        }

        private void Load(RenderMode mode)
        {
            var words = data.GetData<int>();
            cells = ReadCells(words, species.Length, out int cursor, out bool contiguous);
            maxDistance = 0;
            foreach (Species type in species)
                maxDistance = Mathf.Max(maxDistance, type.viewDistance);

            pointCount = words[2];
            var source = words.GetSubArray(cursor, 4 * pointCount);
            bool useIndirect = mode >= RenderMode.Glor03;
            bool spatial = mode == RenderMode.Glor02 || useIndirect;
            if (spatial && contiguous)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var prepared = (mode is RenderMode.Glor071 or RenderMode.Glor073 or RenderMode.Glor074 or RenderMode.Glor075 or RenderMode.Glor08 or RenderMode.Glor081 or RenderMode.Glor082 or RenderMode.Glor083 or RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10) ? GetPreparedInstances(words) : null;
                var sourceCells = cells;
                var order = prepared?.cellOrder ?? GetSpatialOrder(sourceCells);
                bool compactTransforms = mode == RenderMode.Glor10 && CompactTransformsEnabled;
                using NativeArray<int> sorted = SortSpatially(source, sourceCells, order,
                    prepared == null || compactTransforms, out Cell[] sortedCells);
                SpatialSortMilliseconds = timer.Elapsed.TotalMilliseconds;
                bool useQuantized = mode is RenderMode.Glor07 or RenderMode.Glor071 or RenderMode.Glor073 or RenderMode.Glor074 or RenderMode.Glor075 or RenderMode.Glor08 or RenderMode.Glor081 or RenderMode.Glor082 or RenderMode.Glor083 or RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10;
                packed = PackedVegetation.Create(sorted, species, useQuantized ? sortedCells : null, prepared?.instances,
                    lodBlend: mode is RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09,
                    useWind: mode is RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10,
                    compactTransforms: compactTransforms, rebasedTransforms: RebasedTransformsEnabled);
                if (packed != null)
                {
                    cells = sortedCells;
                    ActiveMode = RenderMode.Glor02;
                    if (useIndirect)
                    {
                        bool usePreparedCapacity = mode == RenderMode.Glor067 || useQuantized;
                        int[] table = usePreparedCapacity ? GetPreparedCapacity(words, cursor) : null;
                        var indirectMode = mode is RenderMode.Glor074 or RenderMode.Glor075 or RenderMode.Glor08 or RenderMode.Glor081 or RenderMode.Glor082 or RenderMode.Glor083 or RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10 ? RenderMode.Glor071 : mode;
                        int groupSize = 0;
                        Bounds[] groupBounds = null;
                        if (mode is RenderMode.Glor08 or RenderMode.Glor081 or RenderMode.Glor082 or RenderMode.Glor083 or RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10)
                        {
                            groupSize = VegetationCandidates.CellsPerBlock;
                            groupBounds = prepared?.groupBounds;
                            if (mode is RenderMode.Glor081 or RenderMode.Glor082 or RenderMode.Glor083 or RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10)
                            {
                                groupBounds ??= VegetationCandidates.BuildBlockBounds(cells);
                                var small = prepared?.adaptiveGroupsPrepared == true
                                    ? prepared.smallGroupBounds
                                    : VegetationCandidates.SelectSmallBlockBounds(cells, groupBounds);
                                if (small != null && small.Length > 0)
                                {
                                    groupSize = VegetationCandidates.SmallCellsPerBlock;
                                    groupBounds = small;
                                }
                            }
                        }
                        indirect = IndirectVegetation.TryCreate(cells, species, indirectMode, range, table,
                            batchCulling: mode == RenderMode.Glor074,
                            cullNonShadowDrawsBySpecies: mode == RenderMode.Glor075,
                            groupSize, groupBounds, useHiZ: mode is RenderMode.Glor082 or RenderMode.Glor083 or RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10,
                            temporalHiZ: mode is RenderMode.Glor083 or RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10,
                            lodBlend: (mode is RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09) && packed.IsQuantized,
                            useWind: (mode is RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10) && packed.IsQuantized,
                            switchAfterLodBand: mode is RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10,
                            shadowRangeScales: mode is RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10 ? sharedShadowScales ?? GetShadowRangeScales(source, sourceCells) : null);
                        if (indirect != null)
                        {
                            if (packed.IsQuantized)
                                indirect.BindInstanceCells(packed);
                            ActiveMode = useQuantized && !packed.IsQuantized ? RenderMode.Glor067 : mode;
                        }
                        else
                        {
                            if (packed.IsQuantized)
                            {
                                packed.Dispose();
                                using var fallback = prepared == null ? default :
                                    SortSpatially(source, sourceCells, order, true, out _);
                                packed = PackedVegetation.Create(prepared == null ? sorted : fallback, species);
                                if (packed == null)
                                    ActiveMode = RenderMode.Unity;
                            }
                            Debug.LogWarning("GLOR 0.3 requires DX12, compute shaders and supported opaque materials. Using GLOR 0.2.", this);
                        }
                    }
                }
            }
            else if (mode != RenderMode.Unity)
            {
                if (spatial)
                    Debug.LogWarning("The spatial GLOR layout needs contiguous cell ranges. Using the GLOR 0.1 layout.", this);
                packed = PackedVegetation.Create(source, species);
                if (packed != null)
                    ActiveMode = RenderMode.Glor01;
            }

            if (indirect == null)
            {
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
            }

            if (packed == null)
            {
                float NextFloat() => BitConverter.Int32BitsToSingle(words[cursor++]);
                Vector3 NextVector() => new Vector3(NextFloat(), NextFloat(), NextFloat());
                Matrix4x4 localToWorld = transform.localToWorldMatrix;
                transforms = new NativeArray<Matrix4x4>(pointCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                for (int i = 0; i < transforms.Length; i++)
                {
                    Vector3 position = NextVector();
                    uint bits = unchecked((uint)words[cursor++]);
                    float size = (bits & 255) / 64f;
                    float yaw = ((bits >> 8) & 65535) * (360f / 65536f);
                    transforms[i] = localToWorld * Matrix4x4.TRS(position, Quaternion.Euler(0, yaw, 0), Vector3.one * size);
                }
            }
            loadedMode = mode;
        }

        private float[] GetShadowRangeScales(NativeArray<int> records, Cell[] sourceCells)
        {
            var maxScales = new int[species.Length];
            foreach (var cell in sourceCells)
            {
                if (!species[cell.species].AllowsShadowCasting)
                    continue;

                int maxScale = maxScales[cell.species];
                int end = cell.first + cell.count;
                for (int i = cell.first; i < end; i++)
                    maxScale = Mathf.Max(maxScale, records[i * 4 + 3] & 255);
                maxScales[cell.species] = maxScale;
            }

            var result = new float[species.Length];
            for (int i = 0; i < species.Length; i++)
            {
                result[i] = 1f;
                if (maxScales[i] == 0)
                    continue;

                float size = Mathf.Max(MaximumMeshDimension(species[i].nearMesh), MaximumMeshDimension(species[i].farMesh));
                size *= maxScales[i] / 64f;
                if (!float.IsNaN(size) && !float.IsInfinity(size))
                    result[i] = Mathf.Lerp(0.4f, 1f, Mathf.InverseLerp(0.65f, 1.8f, size));
            }
            return result;
        }

        private static float MaximumMeshDimension(Mesh mesh)
        {
            if (mesh == null)
                return 0f;
            Vector3 size = mesh.bounds.size;
            return Mathf.Max(size.x, Mathf.Max(size.y, size.z));
        }

        private static int[] GetSpatialOrder(Cell[] cells)
        {
            Vector3 min = cells[0].bounds.center;
            Vector3 max = min;
            foreach (Cell cell in cells)
            {
                min = Vector3.Min(min, cell.bounds.center);
                max = Vector3.Max(max, cell.bounds.center);
            }

            var keys = new ulong[cells.Length];
            var order = new int[cells.Length];
            for (int i = 0; i < cells.Length; i++)
            {
                Vector3 center = cells[i].bounds.center;
                uint x = (uint)Mathf.RoundToInt(Mathf.InverseLerp(min.x, max.x, center.x) * ushort.MaxValue);
                uint z = (uint)Mathf.RoundToInt(Mathf.InverseLerp(min.z, max.z, center.z) * ushort.MaxValue);
                uint morton = SpreadBits(x) | (SpreadBits(z) << 1);
                keys[i] = ((ulong)morton << 32) | (uint)i;
                order[i] = i;
            }
            Array.Sort(keys, order);
            return order;
        }

        private static NativeArray<int> SortSpatially(NativeArray<int> source, Cell[] cells, int[] order,
            bool copyRecords, out Cell[] sortedCells)
        {
            sortedCells = new Cell[cells.Length];
            var sorted = copyRecords
                ? new NativeArray<int>(source.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory)
                : default;
            int next = 0;
            for (int i = 0; i < order.Length; i++)
            {
                Cell cell = cells[order[i]];
                // Preserve the record order within a cell so distance-based thinning picks the same plants.
                if (copyRecords)
                    NativeArray<int>.Copy(source, cell.first * 4, sorted, next * 4, cell.count * 4);
                cell.first = next;
                sortedCells[i] = cell;
                next += cell.count;
            }
            return sorted;
        }

        private static uint SpreadBits(uint value)
        {
            value = (value | (value << 8)) & 0x00ff00ffu;
            value = (value | (value << 4)) & 0x0f0f0f0fu;
            value = (value | (value << 2)) & 0x33333333u;
            return (value | (value << 1)) & 0x55555555u;
        }

        private void Submit(Camera camera)
        {
            SubmittedInstances = SubmittedDraws = CandidateCells = 0;
            HiZActive = false;
            if (data == null || species == null || species.Length == 0 || !SystemInfo.supportsInstancing ||
                (camera.cullingMask & (1 << gameObject.layer)) == 0)
                return;
            RenderMode mode = isStreamingTile ? RenderMode.Glor094 : Mode;
            if (!isStreamingTile && StreamingMode && Application.isPlaying)
            {
                if (streaming == null)
                    TryGetComponent(out streaming);
                if (UsingTiles)
                {
                    if (loadedMode.HasValue)
                        Release();
                    if (pointCount == 0)
                        pointCount = data.GetData<int>()[2];
                    ActiveMode = mode;
                    streaming.Submit(camera);
                    HiZActive = streaming.AnyHiZActive;
                    return;
                }
            }
            if (loadedMode != mode)
            {
                Release();
                Load(mode);
            }

            Matrix4x4 localToWorld = transform.localToWorldMatrix;
            packed?.SetFieldMatrices(localToWorld, transform.worldToLocalMatrix);
            GeometryUtility.CalculateFrustumPlanes(camera.projectionMatrix * camera.worldToCameraMatrix * localToWorld, planes);
            Vector3 eye = transform.InverseTransformPoint(camera.transform.position);
            if (indirect != null)
            {
                HiZPyramid pyramid = null;
                Matrix4x4 hiZLocalToClip = default;
                if ((ActiveMode is RenderMode.Glor082 or RenderMode.Glor083 or RenderMode.Glor084 or RenderMode.Glor085 or RenderMode.Glor09 or RenderMode.Glor091 or RenderMode.Glor092 or RenderMode.Glor093 or RenderMode.Glor094 or RenderMode.Glor095 or RenderMode.Glor10) && hiZOccluders != null &&
                    hiZOccluders.TryBuild(camera, out pyramid, out Matrix4x4 viewProjection))
                {
                    HiZActive = true;
                    hiZLocalToClip = viewProjection * localToWorld;
                }

                SubmittedDraws = indirect.Submit(camera, packed, planes, eye, range, density,
                    EffectiveShadowDistance, localToWorld, gameObject.layer, pyramid, hiZLocalToClip);
                return;
            }
            float fieldDistance = maxDistance * range;
            foreach (Region region in regions)
            {
                if (region.bounds.SqrDistance(eye) > fieldDistance * fieldDistance ||
                    !GeometryUtility.TestPlanesAABB(planes, region.bounds))
                    continue;

                CandidateCells += region.end - region.start;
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
                        shadowCastingMode = distanceSquared <= EffectiveShadowDistance * EffectiveShadowDistance && type.AllowsShadowCasting
                            ? ShadowCastingMode.On : ShadowCastingMode.Off
                    };
                    if (packed != null)
                    {
                        packed.Draw(parameters, mesh, cell.species, cell.first, count);
                        SubmittedDraws++;
                    }
                    else
                    {
                        for (int first = 0; first < count; first += InstancesPerDraw)
                        {
                            int batchSize = Mathf.Min(InstancesPerDraw, count - first);
                            Graphics.RenderMeshInstanced(parameters, mesh, 0, transforms, batchSize, cell.first + first);
                            SubmittedDraws++;
                        }
                    }
                    SubmittedInstances += count;
                }
            }
        }

        // This readback is for parity checks only. The draw path keeps the counts on the GPU.
        public (int instances, int draws) ReadDrawCountsForValidation(Camera camera) =>
            UsingTiles ? streaming.Counts(camera) :
                indirect == null ? (SubmittedInstances, SubmittedDraws) : indirect.ReadDrawCounts(camera);

        public (int gpuCells, int rebuilds, double rebuildMs) GetCandidateStats(Camera camera) =>
            UsingTiles ? streaming.CandidateStats(camera) : indirect == null ? default : indirect.GetCandidateStats(camera);

        internal static Bounds ToWorldBounds(Bounds bounds, Matrix4x4 matrix)
        {
            Vector3 x = Abs(matrix.MultiplyVector(Vector3.right * bounds.extents.x));
            Vector3 y = Abs(matrix.MultiplyVector(Vector3.up * bounds.extents.y));
            Vector3 z = Abs(matrix.MultiplyVector(Vector3.forward * bounds.extents.z));
            return new Bounds(matrix.MultiplyPoint3x4(bounds.center), 2 * (x + y + z));
        }

        private static Vector3 Abs(Vector3 v) => new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
    }
}
