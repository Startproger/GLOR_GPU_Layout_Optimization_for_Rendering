using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine.SceneManagement;

namespace Glor.Editor
{
    internal sealed class CapacityTableBaker : IProcessSceneWithReport
    {
        public int callbackOrder => 0;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report == null)
                return;
            foreach (var root in scene.GetRootGameObjects())
                foreach (var field in root.GetComponentsInChildren<VegetationField>(true))
                {
                    field.PrepareCapacityTable();
                    field.PreparePackedInstances();
                }
        }

        [MenuItem("CONTEXT/VegetationField/Prepare GLOR Capacity Table")]
        private static void PrepareFromMenu(MenuCommand command)
        {
            var field = (VegetationField)command.context;
            Undo.RecordObject(field, "Prepare GLOR Capacity Table");
            field.PrepareCapacityTable();
            PrefabUtility.RecordPrefabInstancePropertyModifications(field);
            EditorUtility.SetDirty(field);
        }
    }
}
