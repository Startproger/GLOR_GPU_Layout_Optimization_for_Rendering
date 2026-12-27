using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Overlays;
using UnityEngine.UIElements;
using RenderMode = Glor.VegetationField.RenderMode;

namespace Glor.Editor
{
    [InitializeOnLoad]
    [Overlay(typeof(SceneView), "Glor.RenderMode", "GLOR", true)]
    internal sealed class RenderModeOverlay : Overlay
    {
        private const string ModeKey = "Glor.Package.RenderMode";

        static RenderModeOverlay()
        {
            VegetationField.Mode = (RenderMode)SessionState.GetInt(ModeKey, (int)VegetationField.Mode);
        }

        public override VisualElement CreatePanelContent()
        {
            var modes = new List<RenderMode>((RenderMode[])Enum.GetValues(typeof(RenderMode)));
            modes.Reverse();
            var picker = new PopupField<RenderMode>(modes, VegetationField.Mode, Label, Label);
            picker.RegisterValueChangedCallback(eventArgs =>
            {
                VegetationField.Mode = eventArgs.newValue;
                SessionState.SetInt(ModeKey, (int)eventArgs.newValue);
                EditorApplication.QueuePlayerLoopUpdate();
                SceneView.RepaintAll();
            });
            return picker;
        }

        private static string Label(RenderMode mode)
        {
            if (mode == RenderMode.Unity) return "Unity Native";
            if (mode == RenderMode.Glor10) return "GLOR 1.0";
            string version = mode.ToString().Substring(4);
            return version.Length == 2 ? $"GLOR {version[0]}.{version[1]}" :
                $"GLOR {version[0]}.{version[1]}.{version.Substring(2)}";
        }
    }
}
