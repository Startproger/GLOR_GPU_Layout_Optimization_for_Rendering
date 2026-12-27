using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Glor.Editor
{
    internal static class VegetationTileBaker
    {
        private const int TileSize = 512;
        private const int HeaderSize = 9;
        [MenuItem("Tools/GLOR/Bake streaming tiles for selected field", false, 52)]
        private static void BakeSelection()
        {
            var field = Selection.activeGameObject != null
                ? Selection.activeGameObject.GetComponent<VegetationField>() : null;
            if (field == null || field.Data == null || string.IsNullOrEmpty(field.gameObject.scene.path))
            {
                Debug.LogWarning("Save the scene and select a Vegetation Field with source data.");
                return;
            }

            var id = GlobalObjectId.GetGlobalObjectIdSlow(field);
            Bake(field, "Assets/GLOR/Generated/Streaming/Resources/", $"GLOR/FieldTiles/{id}");
        }

        internal static VegetationStreaming Bake(VegetationField field, string outputRoot, string resourcePrefix)
        {
            var component = field.GetComponent<VegetationStreaming>() ?? field.gameObject.AddComponent<VegetationStreaming>();
            var words = field.Data.GetData<int>();
            int cellCount = words[1];
            int pointsStart = 3 + HeaderSize * cellCount;
            var buckets = new SortedDictionary<(int, int), List<int>>();
            for (int i = 0; i < cellCount; i++)
            {
                int cell = 3 + i * HeaderSize;
                var key = (Mathf.FloorToInt(BitConverter.Int32BitsToSingle(words[cell + 3]) / TileSize),
                    Mathf.FloorToInt(BitConverter.Int32BitsToSingle(words[cell + 5]) / TileSize));
                if (!buckets.TryGetValue(key, out var list))
                    buckets.Add(key, list = new List<int>());
                list.Add(cell);
            }

            var target = new SerializedObject(component);
            target.FindProperty("source").objectReferenceValue = field.Data;
            var tiles = target.FindProperty("tiles");
            tiles.arraySize = buckets.Count;
            int index = 0;
            int total = 0;
            foreach (var pair in buckets)
            {
                string key = $"{resourcePrefix}/{pair.Key.Item1}_{pair.Key.Item2}";
                string path = outputRoot + key + ".bytes";
                Directory.CreateDirectory(Path.GetDirectoryName(path));

                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer);
                int count = 0;
                foreach (int cell in pair.Value)
                    count += words[cell + 2];
                total += count;
                writer.Write(words[0]);
                writer.Write(pair.Value.Count);
                writer.Write(count);

                Bounds bounds = default;
                int first = 0;
                foreach (int cell in pair.Value)
                {
                    int size = words[cell + 2];
                    var cellBounds = new Bounds(
                        new Vector3(BitConverter.Int32BitsToSingle(words[cell + 3]),
                            BitConverter.Int32BitsToSingle(words[cell + 4]), BitConverter.Int32BitsToSingle(words[cell + 5])),
                        new Vector3(BitConverter.Int32BitsToSingle(words[cell + 6]),
                            BitConverter.Int32BitsToSingle(words[cell + 7]), BitConverter.Int32BitsToSingle(words[cell + 8])));
                    if (first == 0)
                        bounds = cellBounds;
                    else
                        bounds.Encapsulate(cellBounds);

                    writer.Write(words[cell]);
                    writer.Write(first);
                    for (int i = 2; i < HeaderSize; i++)
                        writer.Write(words[cell + i]);
                    first += size;
                }
                foreach (int cell in pair.Value)
                {
                    int start = pointsStart + words[cell + 1] * 4;
                    int length = words[cell + 2] * 4;
                    for (int i = 0; i < length; i++)
                        writer.Write(words[start + i]);
                }

                byte[] contents = buffer.ToArray();
                if (!File.Exists(path) || !contents.SequenceEqual(File.ReadAllBytes(path)))
                {
                    File.WriteAllBytes(path, contents);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                }

                var tile = tiles.GetArrayElementAtIndex(index++);
                tile.FindPropertyRelative("resourcePath").stringValue = key;
                tile.FindPropertyRelative("bounds").boundsValue = bounds;
            }
            if (total != words[2])
                throw new InvalidDataException("A vegetation tile is missing instances.");
            target.ApplyModifiedPropertiesWithoutUndo();
            return component;
        }
    }
}
