using UnityEditor;
using UnityEditor.Overlays;
using System.Collections.Generic;
using UnityEngine.UIElements;
using RenderMode = Glor.VegetationField.RenderMode;

namespace Glor.Editor
{
    [Overlay(typeof(SceneView), "Glor.RenderMode", "GLOR", true)]
    internal sealed class RenderModeOverlay : Overlay
    {
        public override VisualElement CreatePanelContent()
        {
            var panel = new VisualElement();
            var pipelines = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            var urp = new Button(() => RequestPipeline(false))
            {
                text = "URP",
                tooltip = "Open Time Ghost with Universal Render Pipeline. Edit mode only."
            };
            var hdrp = new Button(() => RequestPipeline(true))
            {
                text = "HDRP",
                tooltip = "Open Time Ghost with High Definition Render Pipeline. Edit mode only."
            };
            var modes = new List<RenderMode>
            {
                RenderMode.Unity, RenderMode.Glor01, RenderMode.Glor02, RenderMode.Glor03, RenderMode.Glor031,
                RenderMode.Glor04, RenderMode.Glor05, RenderMode.Glor06, RenderMode.Glor061, RenderMode.Glor062,
                RenderMode.Glor063, RenderMode.Glor064, RenderMode.Glor065, RenderMode.Glor066, RenderMode.Glor067, RenderMode.Glor07, RenderMode.Glor071, RenderMode.Glor073, RenderMode.Glor074, RenderMode.Glor075, RenderMode.Glor08, RenderMode.Glor081, RenderMode.Glor082, RenderMode.Glor083, RenderMode.Glor084, RenderMode.Glor085, RenderMode.Glor09, RenderMode.Glor091, RenderMode.Glor092, RenderMode.Glor093, RenderMode.Glor094, RenderMode.Glor095
            };
            var vegetation = new PopupField<RenderMode>(modes, VegetationField.Mode, ModeLabel, ModeLabel)
            {
                tooltip = "Select the Time Ghost vegetation renderer."
            };
            vegetation.RegisterValueChangedCallback(change => BaselineTools.SetVegetationMode(change.newValue));
            pipelines.Add(urp);
            pipelines.Add(hdrp);
            panel.Add(pipelines);
            panel.Add(vegetation);

            void Refresh()
            {
                bool? active = BaselineTools.ActiveTimeGhostPipeline;
                bool canChangePipeline = !EditorApplication.isPlayingOrWillChangePlaymode;
                urp.text = active == false ? "✓ URP" : "URP";
                hdrp.text = active == true ? "✓ HDRP" : "HDRP";
                urp.SetEnabled(canChangePipeline && active != false);
                hdrp.SetEnabled(canChangePipeline && active != true);
                vegetation.SetEnabled(active.HasValue);
                vegetation.SetValueWithoutNotify(VegetationField.Mode);
            }

            Refresh();
            panel.schedule.Execute(Refresh).Every(200);
            return panel;
        }

        private static string ModeLabel(RenderMode mode) => mode switch
        {
            RenderMode.Glor01 => "GLOR 0.1",
            RenderMode.Glor02 => "GLOR 0.2",
            RenderMode.Glor03 => "GLOR 0.3",
            RenderMode.Glor031 => "GLOR 0.3.1",
            RenderMode.Glor04 => "GLOR 0.4",
            RenderMode.Glor05 => "GLOR 0.5 expFall",
            RenderMode.Glor06 => "GLOR 0.6",
            RenderMode.Glor061 => "GLOR 0.6.1 expFall",
            RenderMode.Glor062 => "GLOR 0.6.2",
            RenderMode.Glor063 => "GLOR 0.6.3",
            RenderMode.Glor064 => "GLOR 0.6.4",
            RenderMode.Glor065 => "GLOR 0.6.5",
            RenderMode.Glor066 => "GLOR 0.6.6",
            RenderMode.Glor067 => "GLOR 0.6.7",
            RenderMode.Glor07 => "GLOR 0.7",
            RenderMode.Glor071 => "GLOR 0.7.1",
            RenderMode.Glor073 => "GLOR 0.7.3",
            RenderMode.Glor074 => "GLOR 0.7.4",
            RenderMode.Glor075 => "GLOR 0.7.5",
            RenderMode.Glor08 => "GLOR 0.8",
            RenderMode.Glor081 => "GLOR 0.8.1",
            RenderMode.Glor082 => "GLOR 0.8.2 (Hi-Z)",
            RenderMode.Glor083 => "GLOR 0.8.3 (Hi-Z history)",
            RenderMode.Glor084 => "GLOR 0.8.4 (LOD crossfade)",
            RenderMode.Glor085 => "GLOR 0.8.5 (shadow distance)",
            RenderMode.Glor09 => "GLOR 0.9 (static objects)",
            RenderMode.Glor091 => "GLOR 0.9.1 (solid LOD)",
            RenderMode.Glor092 => "GLOR 0.9.2 (long shadows)",
            RenderMode.Glor093 => "GLOR 0.9.3 (GPU wind)",
            RenderMode.Glor094 => "GLOR 0.9.4 (streaming)",
            RenderMode.Glor095 => "GLOR 0.9.5 (adaptive streaming)",
            _ => "Unity"
        };

        private static void RequestPipeline(bool hdrp)
        {
            // Scene and pipeline changes can rebuild the view that owns the clicked button.
            EditorApplication.delayCall += () => BaselineTools.OpenFromSceneView(hdrp);
        }
    }
}
