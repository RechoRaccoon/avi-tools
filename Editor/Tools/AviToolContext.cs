using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.EditorTools;

namespace AviTools
{
    /// <summary>
    /// Unity's normal GameObject tools plus the Avi tools, which then appear in the Scene view's Tools overlay right
    /// under Move, Rotate, Scale, Rect and Transform. Move/Rotate/Scale behave exactly as in the default context.
    /// </summary>
    [EditorToolContext("Avi Tools")]
    public sealed class AviToolContext : EditorToolContext
    {
        public static readonly Type[] ToolTypes =
        {
            typeof(AviPaintTool), typeof(AviEraseTool), typeof(AviFillTool), typeof(AviPolygonTool), typeof(AviArmatureTool), typeof(AviOptimizerTool),
        };

        public override IEnumerable<Type> GetAdditionalToolTypes() => ToolTypes;
    }

    /// <summary>Keeps the Avi context active in place of the default GameObject context, so the tools are always there.</summary>
    [InitializeOnLoad]
    static class AviToolContextActivator
    {
        static double s_Last;

        static AviToolContextActivator()
        {
            EditorApplication.delayCall += Ensure;
            ToolManager.activeContextChanged += () => EditorApplication.delayCall += Ensure;
        }

        static void Ensure()
        {
            if (ToolManager.activeContextType != typeof(GameObjectToolContext)) return;
            // Never fight another tool that keeps switching back: at most once per second.
            double now = EditorApplication.timeSinceStartup;
            if (now - s_Last < 1.0) return;
            s_Last = now;
            ToolManager.SetActiveContext<AviToolContext>();
        }
    }
}
