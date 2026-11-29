using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// Polygon tool panel: selection undo / redo and deselect all on top, then select all / invert, and delete, hide
    /// and show hidden for the selected polygons.
    /// </summary>
    sealed class SelectionSection : VisualElement
    {
        readonly HistoryBar m_History;
        readonly Button m_Delete, m_Hide, m_ShowHidden;

        public SelectionSection()
        {
            var left = UIUtil.Row(0);
            left.Add(Text("All", PolySelection.SelectAll));
            left.Add(Text("Invert", PolySelection.Invert));
            m_History = new HistoryBar(left, PolySelection.UndoStep, PolySelection.RedoStep,
                () => PolySelection.CanUndo, () => PolySelection.CanRedo, "selection", PolySelection.Clear, "Deselect all");
            Add(m_History);

            var row = UIUtil.Row();
            m_Delete = UIUtil.IconButton(Icons.BuiltIn("TreeEditor.Trash"), "Delete selected polygons", PolygonEdit.Delete, "Del");
            m_Hide = UIUtil.IconButton(Icons.BuiltIn("animationvisibilitytoggleoff"), "Hide selected polygons", PolygonEdit.Hide, "Hide");
            m_ShowHidden = UIUtil.IconButton(Icons.BuiltIn("animationvisibilitytoggleon"), "Show hidden polygons", PolygonEdit.ToggleShowHidden, "Show");
            row.Add(m_Delete);
            row.Add(m_Hide);
            row.Add(m_ShowHidden);
            Add(row);

            UIUtil.WhileAttached(this, () =>
            {
                PolySelection.Changed += Refresh;
                AvatarSession.MeshesChanged += Refresh;
                Undo.undoRedoPerformed += Refresh;
                Refresh();
            }, () =>
            {
                PolySelection.Changed -= Refresh;
                AvatarSession.MeshesChanged -= Refresh;
                Undo.undoRedoPerformed -= Refresh;
            });
        }

        void Refresh()
        {
            m_History.Refresh();
            bool any = PolySelection.HasSelection;
            m_Delete.SetEnabled(any);
            m_Hide.SetEnabled(PolygonEdit.CanHide);
            m_ShowHidden.SetEnabled(PolygonEdit.Revealed || PolygonEdit.AnyHidden);
            UIUtil.SetOn(m_ShowHidden, PolygonEdit.Revealed);
        }

        static Button Text(string text, Action action)
        {
            var b = new Button(action) { text = text };
            b.style.height = 20;
            b.style.marginLeft = 0;
            b.style.marginRight = 2;
            b.style.paddingLeft = b.style.paddingRight = 6;
            return b;
        }
    }
}
