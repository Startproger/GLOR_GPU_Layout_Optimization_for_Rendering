using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.HighDefinition;

namespace Glor.Editor
{
    [InitializeOnLoad]
    public static class BaselineTools
    {
        public const string Root = "Assets/GLOR";
        public const string UrpScene = Root + "/Scenes/TimeGhost-URP.unity";
        public const string HdrpScene = Root + "/Scenes/TimeGhost-HDRP.unity";
        public const string UrpPipeline = Root + "/Pipelines/URP.asset";
        public const string HdrpPipeline = Root + "/Pipelines/HDRP.asset";
        private const string PackedModeMenu = "Tools/GLOR/Use GLOR 0.1 for vegetation";
        private const string SpatialModeMenu = "Tools/GLOR/Use GLOR 0.2 for vegetation";
        private const string IndirectModeMenu = "Tools/GLOR/Use GLOR 0.3 for vegetation";
        private const string PackedModeKey = "Glor.UsePackedVegetation";
        private const string ModeKey = "Glor.VegetationRenderMode";
        private static Scene requestedScene;

        static BaselineTools()
        {
            if (!Application.isBatchMode)
            {
                var previous = SessionState.GetBool(PackedModeKey, false)
                    ? VegetationField.RenderMode.Glor01 : VegetationField.RenderMode.Unity;
                VegetationField.Mode = (VegetationField.RenderMode)SessionState.GetInt(ModeKey, (int)previous);
            }
            EditorSceneManager.sceneOpened += (scene, mode) =>
            {
                if (IsBaseline(scene))
                    requestedScene = scene;
                ScheduleSceneSetup();
            };
            EditorSceneManager.activeSceneChangedInEditMode += (previous, current) => ScheduleSceneSetup();
            ScheduleSceneSetup();
        }

        [MenuItem("Tools/GLOR/Open Time Ghost (URP)")]
        public static void OpenUrp() => OpenFromMenu(false);

        [MenuItem("Tools/GLOR/Open Time Ghost (HDRP)")]
        public static void OpenHdrp() => OpenFromMenu(true);

        [MenuItem(PackedModeMenu, false, 30)]
        private static void TogglePacked() => ToggleMode(VegetationField.RenderMode.Glor01);

        [MenuItem(SpatialModeMenu, false, 31)]
        private static void ToggleSpatial() => ToggleMode(VegetationField.RenderMode.Glor02);

        [MenuItem(IndirectModeMenu, false, 32)]
        private static void ToggleIndirect() => ToggleMode(VegetationField.RenderMode.Glor03);

        private static void ToggleMode(VegetationField.RenderMode mode) =>
            SetVegetationMode(VegetationField.Mode == mode ? VegetationField.RenderMode.Unity : mode);

        internal static void SetVegetationMode(VegetationField.RenderMode mode)
        {
            VegetationField.Mode = mode;
            SessionState.SetInt(ModeKey, (int)mode);
            SceneView.RepaintAll();
            EditorApplication.QueuePlayerLoopUpdate();
            UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
        }

        [MenuItem(PackedModeMenu, true)]
        private static bool ValidatePackedMenu()
        {
            Menu.SetChecked(PackedModeMenu, VegetationField.Mode == VegetationField.RenderMode.Glor01);
            return true;
        }

        [MenuItem(SpatialModeMenu, true)]
        private static bool ValidateSpatialMenu()
        {
            Menu.SetChecked(SpatialModeMenu, VegetationField.Mode == VegetationField.RenderMode.Glor02);
            return true;
        }

        [MenuItem(IndirectModeMenu, true)]
        private static bool ValidateIndirectMenu()
        {
            Menu.SetChecked(IndirectModeMenu, VegetationField.Mode == VegetationField.RenderMode.Glor03);
            return true;
        }

        [OnOpenAsset(0)]
        private static bool OpenTimeGhostAsset(EntityId instanceId, int line)
        {
            string path = AssetDatabase.GetAssetPath(instanceId);
            if (EditorApplication.isPlayingOrWillChangePlaymode || (path != UrpScene && path != HdrpScene))
                return false;

            OpenFromMenu(path == HdrpScene);
            return true;
        }

        internal static void OpenFromSceneView(bool hdrp)
        {
            bool? active = ActiveTimeGhostPipeline;
            if (active == hdrp)
                return;
            OpenFromMenu(hdrp, showGameView: false);
        }

        internal static bool? ActiveTimeGhostPipeline
        {
            get
            {
                string path = SceneManager.GetActiveScene().path;
                if (path == UrpScene && GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset)
                    return false;
                if (path == HdrpScene && GraphicsSettings.currentRenderPipeline is HDRenderPipelineAsset)
                    return true;
                return null;
            }
        }

        private static void OpenFromMenu(bool hdrp, bool showGameView = true)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            bool enteringHdrp = hdrp && GraphicsSettings.currentRenderPipeline is not HDRenderPipelineAsset;
            OpenBaseline(hdrp, isolatePipelineSwitch: true);
            RefreshHdrpPreview(enteringHdrp);
            if (showGameView)
                EditorApplication.ExecuteMenuItem("Window/General/Game");
        }

        private static void ScheduleSceneSetup()
        {
            if (Application.isBatchMode)
                return;
            EditorApplication.delayCall -= SetupActiveScene;
            EditorApplication.delayCall += SetupActiveScene;
        }

        private static void SetupActiveScene()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                return;
            Scene[] loaded = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt)
                .Where(scene => scene.isLoaded && IsBaseline(scene)).ToArray();
            Scene scene = requestedScene.IsValid() && requestedScene.isLoaded
                ? requestedScene : loaded.Length > 1 ? loaded[loaded.Length - 1] : SceneManager.GetActiveScene();
            requestedScene = default;
            if (!IsBaseline(scene))
                return;

            foreach (Scene other in loaded)
            {
                if (other == scene)
                    continue;
                if (other.isDirty)
                {
                    const string recovery = Root + "/Recovery";
                    Directory.CreateDirectory(recovery);
                    string backup = $"{recovery}/{other.name}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.unity";
                    if (!EditorSceneManager.SaveScene(other, backup, saveAsCopy: true))
                        return;
                }
                if (!EditorSceneManager.CloseScene(other, removeScene: true))
                    return;
            }
            if (SceneManager.GetActiveScene() != scene)
                SceneManager.SetActiveScene(scene);

            bool hdrp = scene.path == HdrpScene;
            RenderPipelineAsset expected = AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>(hdrp ? HdrpPipeline : UrpPipeline);
            if (expected != null && (GraphicsSettings.defaultRenderPipeline != expected ||
                                     GraphicsSettings.currentRenderPipeline != expected))
            {
                bool enteringHdrp = hdrp && GraphicsSettings.currentRenderPipeline is not HDRenderPipelineAsset;
                SetPipeline(hdrp);
                RefreshHdrpPreview(enteringHdrp);
            }

            RestoreDefaultLightIfConverted(hdrp);

            EditorBuildSettingsScene[] buildScenes = EditorBuildSettings.scenes;
            if (buildScenes.Length != 1 || buildScenes[0].path != scene.path || !buildScenes[0].enabled)
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(scene.path, true) };

            Camera camera = Camera.main;
            if (camera != null && camera.gameObject.scene == scene && SceneView.lastActiveSceneView != null)
            {
                SceneView view = SceneView.lastActiveSceneView;
                view.sceneLighting = true;
                view.AlignViewToObject(camera.transform);
            }
            SceneView.RepaintAll();
        }

        private static bool IsBaseline(Scene scene) => scene.path == UrpScene || scene.path == HdrpScene;

        public static void ValidateBoth()
        {
            Validate(OpenBaseline(true), true);
            Validate(OpenBaseline(false), false);
        }

        public static void CaptureUrp() => Capture(false);
        public static void CaptureHdrp() => Capture(true);

        private static void RefreshHdrpPreview(bool enteringHdrp)
        {
            // In Unity 6.6 the editor preview can stay black after a live switch to HDRP.
            if (enteringHdrp && !Application.isBatchMode)
                EditorUtility.RequestScriptReload();
        }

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

        private static Scene OpenBaseline(bool hdrp, bool isolatePipelineSwitch = false)
        {
            // HDRP can initialize light data on whatever scene is loaded when it starts rendering.
            string path = hdrp ? HdrpScene : UrpScene;
            if (isolatePipelineSwitch && SceneManager.GetActiveScene().path != path)
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            SetPipeline(hdrp);
            return EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
        }

        private static void RestoreDefaultLightIfConverted(bool hdrp)
        {
            Light sun = RenderSettings.sun;
            if (sun == null || sun.type != LightType.Directional || sun.name != "Afternoon" ||
                !Mathf.Approximately(sun.intensity, 100000f))
                return;

            Undo.RecordObject(sun, "Restore GLOR test sunlight");
            sun.intensity = hdrp ? 1.88f * Mathf.PI : 1.88f;
            sun.useColorTemperature = false;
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
                    camera.Render();
                var counts = fields.Select(field => field.ReadDrawCountsForValidation(camera)).ToArray();
                if (counts.Sum(count => count.instances) <= 0)
                    throw new InvalidOperationException("No visible vegetation instances were submitted.");
                long packedBytes = fields.Sum(field => field.PackedBufferBytes);
                if (fields.Any(field => field.ActiveMode != VegetationField.Mode))
                    throw new InvalidOperationException("The requested vegetation renderer is not active.");
                RenderTexture.active = target;
                screenshot.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                screenshot.Apply();
                string[] args = Environment.GetCommandLineArgs();
                int capture = Array.IndexOf(args, "-glorCapture");
                if (capture >= 0 && capture + 1 < args.Length)
                    File.WriteAllBytes(args[capture + 1], screenshot.EncodeToPNG());
                Debug.Log($"GLOR_CAPTURE pipeline={(hdrp ? "HDRP" : "URP")} gpu={SystemInfo.graphicsDeviceName} " +
                    $"instances={counts.Sum(count => count.instances)} draws={counts.Sum(count => count.draws)} " +
                    $"packedBytes={packedBytes} mode={VegetationField.Mode} candidates={fields.Sum(field => field.CandidateCells)}");
            }
            finally
            {
                camera.targetTexture = null;
                RenderTexture.active = previous;
                UnityEngine.Object.DestroyImmediate(screenshot);
                UnityEngine.Object.DestroyImmediate(target);
            }
        }
    }
}
