using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Glor.Editor
{
    public static class PackedShaderGenerator
    {
        private const string Output = "Assets/GLOR/Generated/Resources/GLOR/";
        private const string Urp = "com.unity.render-pipelines.universal";
        private const string Hdrp = "com.unity.render-pipelines.high-definition";
        private const string SpaceTransforms = "Packages/com.unity.render-pipelines.core/ShaderLibrary/SpaceTransforms.hlsl";
        private const string PackedInclude = "#include \"Packages/com.startproger.glor/Shaders/PackedVegetation.hlsl\"";
        private const string Procedural = " procedural:GlorSetup";
        private const string QuantizedVariant = "#pragma multi_compile_local _ GLOR_QUANTIZED_INSTANCES GLOR_COMPACT_TRANSFORMS";
        private const string LodVariant = "#pragma multi_compile_local_fragment _ GLOR_LOD_CROSSFADE";

        [InitializeOnLoadMethod]
        private static void ScheduleGeneration()
        {
            if (!Application.isBatchMode)
                EditorApplication.delayCall += Generate;
        }

        [MenuItem("Tools/GLOR/Rebuild packed Lit shaders", false, 50)]
        public static void Generate()
        {
            Directory.CreateDirectory(Output);

            string urpInput = ReadPackage(Urp, "ShaderLibrary/Input.hlsl");
            string urpCore = ReadPackage(Urp, "ShaderLibrary/Core.hlsl");
            string urpLit = ReadPackage(Urp, "Shaders/Lit.shader");
            urpInput = ReplaceRequired(urpInput, Include(SpaceTransforms), PackedInclude + "\n" + Include(SpaceTransforms));
            urpCore = ReplaceRequired(urpCore, $"Packages/{Urp}/ShaderLibrary/Input.hlsl", Output + "GlorUrpInput.hlsl");
            urpLit = ReplaceRequired(urpLit, "Shader \"Universal Render Pipeline/Lit\"", "Shader \"GLOR/Packed URP Lit\"");
            string litInput = Include($"Packages/{Urp}/Shaders/LitInput.hlsl");
            urpLit = ReplaceRequired(urpLit, litInput, Include(Output + "GlorUrpCore.hlsl") + "\n            " + litInput);
            urpLit = urpLit.Replace("#pragma target 2.0", "#pragma target 4.5");
            urpLit = Regex.Replace(urpLit, @"#pragma multi_compile_instancing(?:[ \t]*\r?\n[ \t]*#pragma instancing_options ([^\r\n]+))?",
                match => "#pragma multi_compile_instancing\n            #pragma instancing_options" +
                    (match.Groups[1].Success ? " " + match.Groups[1].Value : "") + Procedural);
            string motion = $"Packages/{Urp}/ShaderLibrary/ObjectMotionVectors.hlsl";
            urpLit = ReplaceRequired(urpLit, "#include_with_pragmas \"" + motion + "\"",
                "#pragma target 4.5\n            #pragma instancing_options" + Procedural +
                "\n            #include_with_pragmas \"" + motion + "\"");

            string hdrpVariables = ReadPackage(Hdrp, "Runtime/ShaderLibrary/ShaderVariables.hlsl");
            string hdrpLit = ReadPackage(Hdrp, "Runtime/Material/Lit/Lit.shader");
            string variablesPath = $"Packages/{Hdrp}/Runtime/ShaderLibrary/ShaderVariables.hlsl";
            string functionsPath = $"Packages/{Hdrp}/Runtime/ShaderLibrary/ShaderVariablesFunctions.hlsl";
            hdrpVariables = ReplaceRequired(hdrpVariables, Include(functionsPath),
                "#define GLOR_HDRP 1\n" + PackedInclude + "\n" + Include(functionsPath));
            hdrpLit = ReplaceRequired(hdrpLit, "Shader \"HDRP/Lit\"", "Shader \"GLOR/Packed HDRP Lit\"");
            hdrpLit = ReplaceRequired(hdrpLit, variablesPath, Output + "GlorHdrpVariables.hlsl");
            hdrpLit = Regex.Replace(hdrpLit, @"(#pragma instancing_options [^\r\n]+)", "$1" + Procedural);
            urpLit = AddQuantizedVariant(urpLit);
            hdrpLit = AddQuantizedVariant(hdrpLit);

            bool changed = Write("GlorUrpInput.hlsl", urpInput) | Write("GlorUrpCore.hlsl", urpCore) |
                Write("GlorHdrpVariables.hlsl", hdrpVariables) | Write("PackedUrpLit.shader", urpLit) |
                Write("PackedHdrpLit.shader", hdrpLit);
            if (changed)
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            EnsureRuntimeResources();
        }

        private static void EnsureRuntimeResources()
        {
            const string packageResources = "Packages/com.startproger.glor/Resources/GLOR/";
            const string catalogPath = Output + "RuntimeResources.asset";
            var cull = AssetDatabase.LoadAssetAtPath<ComputeShader>(packageResources + "VegetationCull.compute");
            var pyramid = AssetDatabase.LoadAssetAtPath<ComputeShader>(packageResources + "HiZPyramid.compute");
            var depth = AssetDatabase.LoadAssetAtPath<Shader>(packageResources + "HiZOccluderDepth.shader");
            if (cull == null || pyramid == null || depth == null)
                throw new InvalidOperationException("GLOR package shaders could not be loaded.");

            var catalog = AssetDatabase.LoadAssetAtPath<GlorResourceCatalog>(catalogPath);
            if (catalog == null)
            {
                catalog = ScriptableObject.CreateInstance<GlorResourceCatalog>();
                AssetDatabase.CreateAsset(catalog, catalogPath);
            }
            var data = new SerializedObject(catalog);
            data.FindProperty("vegetationCull").objectReferenceValue = cull;
            data.FindProperty("hiZPyramid").objectReferenceValue = pyramid;
            data.FindProperty("hiZOccluderDepth").objectReferenceValue = depth;
            if (data.ApplyModifiedPropertiesWithoutUndo())
                AssetDatabase.SaveAssetIfDirty(catalog);
        }

        private static string Include(string path) => $"#include \"{path}\"";

        private static string AddQuantizedVariant(string shader) =>
            Regex.Replace(shader, @"(^[ \t]*#pragma instancing_options [^\r\n]*procedural:GlorSetup[^\r\n]*)",
                "$1\n            " + QuantizedVariant, RegexOptions.Multiline).Replace("#pragma multi_compile _ LOD_FADE_CROSSFADE", LodVariant);

        private static string ReadPackage(string package, string path)
        {
            PackageInfo info = PackageInfo.FindForAssetPath($"Packages/{package}/{path}");
            if (info == null)
                throw new InvalidOperationException($"GLOR requires the Unity package {package}.");
            return File.ReadAllText(Path.Combine(info.resolvedPath, path));
        }

        private static string ReplaceRequired(string source, string before, string after)
        {
            if (!source.Contains(before))
                throw new InvalidOperationException($"GLOR shader generator could not find '{before}' in the installed package.");
            return source.Replace(before, after);
        }

        private static bool Write(string name, string content)
        {
            string path = Output + name;
            if (File.Exists(path) && File.ReadAllText(path) == content)
                return false;
            File.WriteAllText(path, content);
            return true;
        }
    }
}
