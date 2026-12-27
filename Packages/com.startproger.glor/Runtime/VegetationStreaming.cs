using System;
using UnityEngine;

namespace Glor
{
    [DisallowMultipleComponent, RequireComponent(typeof(VegetationField))]
    public sealed class VegetationStreaming : MonoBehaviour
    {
        [Serializable]
        public struct Tile
        {
            public string resourcePath;
            public Bounds bounds;
        }

        [SerializeField] private TextAsset source;
        [SerializeField] private Tile[] tiles;
        [SerializeField, Min(0f)] private float preloadMargin = 160f;
        [SerializeField, Min(0f)] private float unloadMargin = 320f;

        private sealed class Slot
        {
            public GameObject root;
            public VegetationField field;
            public TextAsset asset;
            public ResourceRequest request;
            public bool failed;
        }

        private VegetationField owner;
        private Slot[] slots;
        private float[] shadowScales;
        private bool ready;
        private Vector3 eye;
        private float viewDistance;
        private bool available;
        private bool wholeField;

        public int ResidentTiles { get; private set; }
        public bool UsingTiles => available && ready && !wholeField;
        public bool UsingWholeField => available && wholeField;
        internal bool AnyHiZActive { get; private set; }
        internal bool CanStream(VegetationField field) =>
            Application.isPlaying && isActiveAndEnabled && field.isActiveAndEnabled && source != null && source == field.Data && tiles is { Length: > 0 };

        private void LateUpdate()
        {
            owner ??= GetComponent<VegetationField>();
            Camera camera = VegetationField.StreamingMode ? Camera.main : null;
            available =
                CanStream(owner) && camera != null && camera.gameObject.scene == gameObject.scene;
            if (!available)
            {
                wholeField = false;
                Clear();
                return;
            }

            eye = transform.InverseTransformPoint(camera.transform.position);
            viewDistance = owner.StreamingDistance;
            // Keep the single indirect renderer when every tile can contribute.
            // A small exit margin avoids switching layouts at the tile boundary.
            wholeField = (VegetationField.Mode is VegetationField.RenderMode.Glor095 or VegetationField.RenderMode.Glor10) &&
                CoversAllTiles(viewDistance + (wholeField ? Mathf.Min(64f, preloadMargin) : 0f));
            if (wholeField)
            {
                Clear();
                return;
            }

            slots ??= Array.ConvertAll(tiles, _ => new Slot());
            shadowScales ??= owner.StreamingShadowScales();
            float preload = viewDistance + preloadMargin;
            float unload = viewDistance + Mathf.Max(preloadMargin, unloadMargin);
            float best = float.PositiveInfinity;
            int next = -1;
            bool pending = false;
            ready = true;
            ResidentTiles = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                Slot slot = slots[i];
                float distanceSquared = tiles[i].bounds.SqrDistance(eye);
                if (slot.request != null)
                {
                    if (slot.request.isDone)
                    {
                        slot.asset = slot.request.asset as TextAsset;
                        slot.request = null;
                        slot.failed = slot.asset == null;
                        if (slot.failed)
                            Debug.LogError($"GLOR tile unavailable: {tiles[i].resourcePath}", this);
                        else if (distanceSquared <= unload * unload)
                            Load(slot, i);
                    }
                    else
                        pending = true;
                }

                if (distanceSquared > unload * unload)
                    Release(slot);

                if (slot.field != null)
                    ResidentTiles++;
                else if (distanceSquared <= preload * preload && distanceSquared < best &&
                    slot.request == null && !slot.failed)
                {
                    best = distanceSquared;
                    next = i;
                }

                if (distanceSquared <= viewDistance * viewDistance && slot.field == null)
                    ready = false;
            }

            if (!pending && next >= 0)
                slots[next].request = Resources.LoadAsync<TextAsset>(tiles[next].resourcePath);
        }

        private bool CoversAllTiles(float distance)
        {
            float squared = distance * distance;
            foreach (var tile in tiles)
                if (tile.bounds.SqrDistance(eye) > squared)
                    return false;
            return true;
        }

        private void Load(Slot slot, int index)
        {
            try
            {
                slot.root = new GameObject($"GLOR tile {index}") { layer = gameObject.layer, hideFlags = HideFlags.DontSave };
                slot.root.SetActive(false);
                slot.root.transform.SetParent(transform, false);
                slot.field = slot.root.AddComponent<VegetationField>();
                owner.ConfigureStreamingTile(slot.field, slot.asset, shadowScales);
            }
            catch (Exception exception)
            {
                Release(slot);
                slot.failed = true;
                Debug.LogException(exception, this);
            }
        }

        internal void Submit(Camera camera)
        {
            AnyHiZActive = false;
            for (int i = 0; i < slots.Length; i++)
            {
                var field = slots[i].field;
                if (field == null || tiles[i].bounds.SqrDistance(eye) > viewDistance * viewDistance)
                    continue;
                field.ShadowDistanceOverride = owner.ShadowDistanceOverride;
                field.SubmitStreamingTile(camera);
                AnyHiZActive |= field.HiZActive;
            }
        }

        internal (int instances, int draws) Counts(Camera camera)
        {
            int instances = 0, draws = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                var field = slots[i].field;
                if (field == null || tiles[i].bounds.SqrDistance(eye) > viewDistance * viewDistance)
                    continue;
                var count = field.ReadDrawCountsForValidation(camera);
                instances += count.instances;
                draws += count.draws;
            }
            return (instances, draws);
        }

        internal (int gpuCells, int rebuilds, double rebuildMs) CandidateStats(Camera camera)
        {
            int cells = 0, rebuilds = 0;
            double milliseconds = 0;
            foreach (var slot in slots)
            {
                if (slot.field == null)
                    continue;
                var stats = slot.field.GetCandidateStats(camera);
                cells += stats.gpuCells;
                rebuilds += stats.rebuilds;
                milliseconds += stats.rebuildMs;
            }
            return (cells, rebuilds, milliseconds);
        }

        internal long BufferBytes(Func<VegetationField, long> bytes)
        {
            long sum = 0;
            if (slots != null)
                foreach (var slot in slots)
                    if (slot.field != null)
                        sum += bytes(slot.field);
            return sum;
        }

        private static void Release(Slot slot)
        {
            if (slot.field != null)
                slot.field.ReleaseStreamingTile();
            if (slot.root != null)
                Destroy(slot.root);
            if (slot.asset != null)
                Resources.UnloadAsset(slot.asset);
            slot.root = null;
            slot.field = null;
            slot.asset = null;
        }

        private void Clear()
        {
            ready = false;
            ResidentTiles = 0;
            if (slots == null)
                return;
            bool pending = false;
            foreach (var slot in slots)
            {
                Release(slot);
                if (slot.request == null)
                    continue;
                if (!slot.request.isDone)
                {
                    pending = true;
                    continue;
                }
                if (slot.request.asset is TextAsset asset)
                    Resources.UnloadAsset(asset);
                slot.request = null;
            }
            if (!pending)
                slots = null;
            shadowScales = null;
        }

        private void OnDisable()
        {
            available = false;
            wholeField = false;
            Clear();
            if (slots == null)
                return;
            foreach (var slot in slots)
                if (slot.request != null)
                {
                    ResourceRequest request = slot.request;
                    request.completed += _ =>
                    {
                        // A re-enabled controller may already have consumed this request.
                        if (slot.request != request || (this != null && isActiveAndEnabled))
                            return;
                        if (slot.request.asset is TextAsset asset)
                            Resources.UnloadAsset(asset);
                        slot.request = null;
                    };
                }
        }
    }
}
