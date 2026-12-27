using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glor.Editor
{
    internal static class ExampleField
    {
        [MenuItem("Tools/GLOR/Create example field", false, 10)]
        private static void Create()
        {
            var pipeline = GraphicsSettings.currentRenderPipeline;
            var shader = pipeline != null && pipeline.GetType().Name == "HDRenderPipelineAsset"
                ? Shader.Find("HDRP/Lit") : pipeline != null && pipeline.GetType().Name == "UniversalRenderPipelineAsset"
                    ? Shader.Find("Universal Render Pipeline/Lit") : null;
            if (shader == null)
            {
                Debug.LogWarning("Assign a URP or HDRP render pipeline asset before creating a GLOR example.");
                return;
            }

            const string generated = "Assets/GLOR/Generated/Examples";
            Directory.CreateDirectory(generated);
            AssetDatabase.Refresh();
            string pointsPath = AssetDatabase.GenerateUniqueAssetPath(generated + "/ExampleField.bytes");
            const int columns = 8, rows = 8, edge = 4;
            const int centersPerCell = edge * edge;
            using (var writer = new BinaryWriter(File.Create(pointsPath)))
            {
                writer.Write(VegetationField.FormatMagic);
                writer.Write(columns * rows);
                writer.Write(columns * rows * centersPerCell);
                int first = 0;
                for (int z = 0; z < rows; z++)
                    for (int x = 0; x < columns; x++)
                    {
                        writer.Write(0);
                        writer.Write(first);
                        writer.Write(centersPerCell);
                        writer.Write(x * edge - 14.5f);
                        writer.Write(.45f);
                        writer.Write(z * edge + 1.5f);
                        writer.Write((float)edge);
                        writer.Write(1f);
                        writer.Write((float)edge);
                        first += centersPerCell;
                    }
                for (int z = 0; z < rows; z++)
                    for (int x = 0; x < columns; x++)
                        for (int dz = 0; dz < edge; dz++)
                            for (int dx = 0; dx < edge; dx++)
                            {
                                writer.Write((float)(x * edge + dx - 16));
                                writer.Write(.45f);
                                writer.Write((float)(z * edge + dz));
                                int yaw = ((x * 2791 + z * 6337 + dx * 1491 + dz * 3011) & 65535) << 8;
                                writer.Write(yaw | 56);
                            }
            }
            AssetDatabase.ImportAsset(pointsPath, ImportAssetOptions.ForceSynchronousImport);
            var material = new Material(shader) { enableInstancing = true };
            material.SetColor("_BaseColor", new Color(.24f, .52f, .14f));
            AssetDatabase.CreateAsset(material, AssetDatabase.GenerateUniqueAssetPath(generated + "/ExampleField.mat"));

            var primitive = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var mesh = primitive.GetComponent<MeshFilter>().sharedMesh;
            Object.DestroyImmediate(primitive);
            var root = new GameObject("GLOR example field");
            Undo.RegisterCreatedObjectUndo(root, "Create GLOR example field");
            var field = root.AddComponent<VegetationField>();
            field.Configure(AssetDatabase.LoadAssetAtPath<TextAsset>(pointsPath), new[]
            {
                new VegetationField.Species
                {
                    nearMesh = mesh, material = material, viewDistance = 150f,
                    castShadowsWithLongViewDistance = true, windBend = .10f
                }
            }, 45f, 1f, 1f);
            field.PrepareCapacityTable();
            field.PreparePackedInstances();
            EditorSceneManager.MarkSceneDirty(root.scene);
            Selection.activeGameObject = root;
        }
    }
}
