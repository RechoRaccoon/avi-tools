using System;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// The tool panel, drawn in the Inspector while an Avi tool is active. It shows what that tool needs:
    /// colors, brush, materials and layers for painting; selection buttons for polygons; blendshapes for the armature.
    /// </summary>
    [CustomEditor(typeof(AviPanelTarget))]
    public sealed class AviPanel : Editor
    {
        VisualElement m_Root;
        Type m_BuiltFor;

        protected override void OnHeaderGUI() { }
        public override bool UseDefaultMargins() => false;

        public override VisualElement CreateInspectorGUI()
        {
            m_Root = new VisualElement();
            m_Root.style.paddingLeft = 6;
            m_Root.style.paddingRight = 6;
            m_Root.style.paddingTop = 4;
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

            if (typeof(AviBrushTool).IsAssignableFrom(tool) || tool == typeof(AviFillTool))
            {
                bool fill = tool == typeof(AviFillTool);
                bool erase = tool == typeof(AviEraseTool);
                var colors = erase ? null : new ColorSection();
                var history = new HistoryBar(colors?.HexRow, PaintHistory.UndoStep, PaintHistory.RedoStep,
                    () => PaintHistory.CanUndo, () => PaintHistory.CanRedo, "paint");
                UIUtil.WhileAttached(history, () => { PaintHistory.Changed += history.Refresh; history.Refresh(); },
                    () => PaintHistory.Changed -= history.Refresh);
                m_Root.Add(history);
                if (colors != null) m_Root.Add(colors);
                m_Root.Add(new BrushSection(fill));
                m_Root.Add(new PaintTabs());
            }
            else if (tool == typeof(AviPolygonTool))
            {
                m_Root.Add(new SelectionSection());
            }
            else if (tool == typeof(AviArmatureTool))
            {
                m_Root.Add(new PoseSection());
            }
            else if (tool == typeof(AviOptimizerTool))
            {
                m_Root.Add(new OptimizerSection());
            }
        }
    }
}
