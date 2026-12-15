using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.HighDefinition;

namespace Glor.Editor
{
    public static class BaselineTools
    {
        public const string Root = "Assets/GLOR";
        public const string UrpScene = Root + "/Scenes/TimeGhost-URP.unity";
        public const string HdrpScene = Root + "/Scenes/TimeGhost-HDRP.unity";
        public const string UrpPipeline = Root + "/Pipelines/URP.asset";
        public const string HdrpPipeline = Root + "/Pipelines/HDRP.asset";

        [MenuItem("Tools/GLOR/Open Time Ghost (URP)")]
        public static void OpenUrp() => OpenFromMenu(false);

        [MenuItem("Tools/GLOR/Open Time Ghost (HDRP)")]
        public static void OpenHdrp() => OpenFromMenu(true);

        private static void OpenFromMenu(bool hdrp)
        {
            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                Scene scene = OpenBaseline(hdrp);
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(scene.path, true) };
            }
        }

        public static void ValidateBoth()
        {
            Validate(OpenBaseline(true), true);
            Validate(OpenBaseline(false), false);
        }

        public static void CaptureUrp() => Capture(false);
        public static void CaptureHdrp() => Capture(true);

        public static void SetPipeline(bool hdrp)
        {
            RenderPipelineAsset pipeline = AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>(hdrp ? HdrpPipeline : UrpPipeline);
            if (pipeline == null)
                throw new InvalidOperationException("Missing GLOR pipeline asset.");
            int previousQuality = QualitySettings.GetQualityLevel();
            for (int i = 0; i < QualitySettings.names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.renderPipeline = null;
            }
            QualitySettings.SetQualityLevel(previousQuality, false);
            GraphicsSettings.defaultRenderPipeline = pipeline;
            AssetDatabase.SaveAssets();
        }

        private static Scene OpenBaseline(bool hdrp)
        {
            SetPipeline(hdrp);
            return EditorSceneManager.OpenScene(hdrp ? HdrpScene : UrpScene);
        }

        private static void Validate(Scene scene, bool hdrp)
        {
            RenderPipelineAsset pipeline = GraphicsSettings.currentRenderPipeline;
            if (hdrp ? pipeline is not HDRenderPipelineAsset : pipeline is not UniversalRenderPipelineAsset)
                throw new InvalidOperationException("Unexpected render pipeline.");
            GameObject[] roots = scene.GetRootGameObjects();
            var cameras = roots.SelectMany(root => root.GetComponentsInChildren<Camera>(true));
            var fields = roots.SelectMany(root => root.GetComponentsInChildren<VegetationField>(true)).ToArray();
            var renderers = roots.SelectMany(root => root.GetComponentsInChildren<Renderer>(true)).ToArray();
            int missingScripts = roots.SelectMany(root => root.GetComponentsInChildren<Transform>(true))
                .Sum(t => GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(t.gameObject));
            string shader = hdrp ? "HDRP/Lit" : "Universal Render Pipeline/Lit";
            int wrongMaterials = renderers.SelectMany(renderer => renderer.sharedMaterials)
                .Count(material => material == null || material.shader == null || material.shader.name != shader);
            int plants = 0;
            int cells = 0;
            foreach (VegetationField field in fields)
            {
                if (field.Data == null)
                    throw new InvalidOperationException("Vegetation data is missing.");
                var words = field.Data.GetData<int>();
                if (words.Length < 3 || words[0] != VegetationField.FormatMagic ||
                    words.Length != 3L + 9L * words[1] + 4L * words[2])
                    throw new InvalidOperationException("Vegetation data is invalid.");
                cells += words[1];
                plants += words[2];
                SerializedProperty types = new SerializedObject(field).FindProperty("species");
                for (int i = 0; i < types.arraySize; i++)
                {
                    SerializedProperty entry = types.GetArrayElementAtIndex(i);
                    var material = entry.FindPropertyRelative("material").objectReferenceValue as Material;
                    if (entry.FindPropertyRelative("nearMesh").objectReferenceValue == null ||
                        material == null || material.shader.name != shader || !material.enableInstancing)
                        throw new InvalidOperationException("Invalid vegetation mesh or material.");
                }
            }
            string[] unexpected = AssetDatabase.GetDependencies(scene.path).Where(path =>
                path.StartsWith("Assets/", StringComparison.Ordinal) &&
                !path.StartsWith(Root + "/", StringComparison.Ordinal) &&
                !path.StartsWith("Assets/TimeGhostSource/", StringComparison.Ordinal) &&
                path != "Assets/TimeGhostGeometry/TerrainTiles.asset").ToArray();
            if (!cameras.Any(camera => camera.isActiveAndEnabled && camera.CompareTag("MainCamera")) ||
                renderers.Length == 0 || fields.Length == 0 || plants == 0 || cells == 0 ||
                missingScripts != 0 || wrongMaterials != 0 || unexpected.Length != 0)
                throw new InvalidOperationException($"Incomplete baseline: missingScripts={missingScripts}, " +
                    $"wrongMaterials={wrongMaterials}, unexpected={string.Join(", ", unexpected)}.");
            Debug.Log($"GLOR_BASELINE pipeline={(hdrp ? "HDRP" : "URP")} renderers={renderers.Length} " +
                $"fields={fields.Length} cells={cells} plants={plants} missingScripts={missingScripts} wrongMaterials={wrongMaterials}");
        }

        private static void Capture(bool hdrp)
        {
            Scene scene = OpenBaseline(hdrp);
            Validate(scene, hdrp);
            var camera = Camera.main;
            var fields = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<VegetationField>()).ToArray();
            var target = new RenderTexture(1280, 720, 24, RenderTextureFormat.ARGBHalf);
            var screenshot = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
            target.Create();
            RenderTexture previous = RenderTexture.active;
            try
            {
                camera.targetTexture = target;
                CameraRoute.SetPose(camera.transform, 0);
                for (int i = 0; i < 3; i++)
                {
                    foreach (VegetationField field in fields)
                        field.Submit(camera);
                    camera.Render();
                }
                if (fields.Sum(field => field.SubmittedInstances) <= 0)
                    throw new InvalidOperationException("No visible vegetation instances were submitted.");
                RenderTexture.active = target;
                screenshot.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                screenshot.Apply();
                string[] args = Environment.GetCommandLineArgs();
                int capture = Array.IndexOf(args, "-glorCapture");
                if (capture >= 0 && capture + 1 < args.Length)
                    File.WriteAllBytes(args[capture + 1], screenshot.EncodeToPNG());
                Debug.Log($"GLOR_CAPTURE pipeline={(hdrp ? "HDRP" : "URP")} gpu={SystemInfo.graphicsDeviceName} " +
                    $"instances={fields.Sum(field => field.SubmittedInstances)} draws={fields.Sum(field => field.SubmittedDraws)}");
            }
            finally
            {
                camera.targetTexture = null;
                RenderTexture.active = previous;
                foreach (VegetationField field in fields)
                    field.Release();
                UnityEngine.Object.DestroyImmediate(screenshot);
                UnityEngine.Object.DestroyImmediate(target);
            }
        }
    }
}
