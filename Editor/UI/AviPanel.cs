using System;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEditor.Overlays;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// The side panel docked on the right of the Scene view. It only exists while an Avi tool is active and shows
    /// what that tool needs: colors, brush, materials and layers for painting; blendshapes for the armature.
    /// </summary>
    [Overlay(typeof(SceneView), k_Id, "Avi Tools", defaultDisplay = true,
        defaultDockZone = DockZone.RightColumn, defaultDockPosition = DockPosition.Top, defaultLayout = Layout.Panel)]
    public sealed class AviPanel : Overlay, ITransientOverlay
    {
        const string k_Id = "avi-tools-panel";
        const float k_Width = 252f;

        VisualElement m_Root;
        Type m_BuiltFor;

        public bool visible => AviTool.AnyActive;

        public override VisualElement CreatePanelContent()
        {
            m_Root = new VisualElement();
            m_Root.style.width = k_Width;
            m_Root.style.paddingLeft = 2;
            m_Root.style.paddingRight = 2;
            m_Root.style.paddingBottom = 4;
            m_BuiltFor = null;
            UIUtil.WhileAttached(m_Root, () =>
            {
                ToolManager.activeToolChanged += Build;
                Build();
            }, () =>
            {
                ToolManager.activeToolChanged -= Build;
                m_BuiltFor = null;
            });
            Build();
            return m_Root;
        }

        void Build()
        {
            if (m_Root == null) return;
            var tool = ToolManager.activeToolType;
            if (tool == m_BuiltFor || tool == null || !typeof(AviTool).IsAssignableFrom(tool)) return;
            m_BuiltFor = tool;
            m_Root.Clear();

            if (tool == typeof(AviPaintTool) || tool == typeof(AviFillTool))
            {
                bool fill = tool == typeof(AviFillTool);
                m_Root.Add(new ColorSection());
                m_Root.Add(new BrushSection(fill));
                m_Root.Add(UIUtil.Separator());
                m_Root.Add(new MaterialStrip());
                m_Root.Add(new LayerSection());
            }
            else if (tool == typeof(AviPolygonTool))
            {
                m_Root.Add(new SelectionSection());
            }
            else if (tool == typeof(AviArmatureTool))
            {
                m_Root.Add(new PoseSection());
            }
        }
    }
}
