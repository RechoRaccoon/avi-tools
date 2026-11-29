using System;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// The row at the top of a tool's panel: an optional field on the far left, then reset, undo and redo on the far
    /// right, evenly spaced.
    /// </summary>
    sealed class HistoryBar : VisualElement
    {
        readonly Button m_Undo, m_Redo;
        readonly Func<bool> m_CanUndo, m_CanRedo;

        public HistoryBar(VisualElement left, Action undo, Action redo, Func<bool> canUndo, Func<bool> canRedo,
            string what, Action reset = null, string resetTooltip = null)
        {
            style.flexDirection = FlexDirection.Row;
            style.alignItems = Align.Center;
            style.minHeight = 20;
            m_CanUndo = canUndo;
            m_CanRedo = canRedo;

            if (left != null) Add(left);
            var spacer = new VisualElement();
            spacer.style.flexGrow = 1;
            Add(spacer);

            if (reset != null) Add(UIUtil.IconButton(Icons.BuiltIn("Refresh"), resetTooltip, reset, "R"));
            m_Undo = UIUtil.IconButton(Icons.Undo, "Undo " + what, undo, "<");
            m_Redo = UIUtil.IconButton(Icons.Redo, "Redo " + what, redo, ">");
            m_Redo.style.marginRight = 0;
            Add(m_Undo);
            Add(m_Redo);
        }

        public void Refresh()
        {
            m_Undo.SetEnabled(m_CanUndo());
            m_Redo.SetEnabled(m_CanRedo());
        }
    }
}
