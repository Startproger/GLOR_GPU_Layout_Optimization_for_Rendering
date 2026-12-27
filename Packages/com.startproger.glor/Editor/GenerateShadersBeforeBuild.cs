using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace Glor.Editor
{
    internal sealed class GenerateShadersBeforeBuild : IPreprocessBuildWithReport
    {
        public int callbackOrder => -1000;

        public void OnPreprocessBuild(BuildReport report) => PackedShaderGenerator.Generate();
    }
}
