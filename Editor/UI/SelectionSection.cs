using System;
using UnityEditor;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// Polygon tool panel: select all / deselect all / invert with undo / redo on one row, then full-width Transform, Hide and
    /// Delete buttons. With nothing selected and polygons hidden, Hide becomes "Edit Hidden Polygons", which shows
    /// them selected so some can be deselected before hiding again.
    /// </summary>
    sealed class SelectionSection : VisualElement
    {
        readonly HistoryBar m_History;
        readonly Button m_Hide, m_Delete, m_Transform;

        public SelectionSection()
        {
            var left = UIUtil.Row(0);
            left.Add(Text("Select All", PolySelection.SelectAll));
            left.Add(Text("Deselect All", PolySelection.Clear));
            left.Add(Text("Invert", PolySelection.Invert));
            m_History = new HistoryBar(left, PolySelection.UndoStep, PolySelection.RedoStep,
                () => PolySelection.CanUndo, () => PolySelection.CanRedo, "selection");
            Add(m_History);

            m_Transform = Wide(PolygonTransform.Toggle);
            m_Transform.text = "Transform Selected";
            m_Transform.style.marginTop = 6;
            Add(m_Transform);
            m_Hide = Wide(OnHide);
            Add(m_Hide);
            m_Delete = Wide(PolygonEdit.Delete);
            m_Delete.text = "Delete Selected";
            Add(m_Delete);

            UIUtil.WhileAttached(this, () =>
            {
                PolySelection.Changed += Refresh;
                AvatarSession.MeshesChanged += Refresh;
                Undo.undoRedoPerformed += Refresh;
                PolygonTransform.Changed += Refresh;
                Refresh();
            }, () =>
            {
                PolySelection.Changed -= Refresh;
                AvatarSession.MeshesChanged -= Refresh;
                Undo.undoRedoPerformed -= Refresh;
                PolygonTransform.Changed -= Refresh;
            });
        }

        static bool EditsHidden => !PolySelection.HasSelection && !PolygonEdit.Revealed && PolygonEdit.AnyHidden;

        void OnHide()
        {
            if (EditsHidden) PolygonEdit.ToggleShowHidden();
            else PolygonEdit.Hide();
            Refresh();
        }

        void Refresh()
        {
            m_History.Refresh();
            bool edit = EditsHidden;
            m_Hide.text = edit ? "Edit Hidden Polygons"
                : PolygonEdit.Revealed && !PolySelection.HasSelection ? "Apply"   // everything deselected: unhide all
                : "Hide Selected";
            m_Hide.SetEnabled(edit || PolygonEdit.CanHide);
            m_Delete.SetEnabled(PolySelection.HasSelection);
            m_Transform.SetEnabled(PolySelection.HasSelection);
            // On while the handle is shown, like a pressed toolbar toggle.
            m_Transform.style.backgroundColor = PolygonTransform.Active
                ? new StyleColor(new UnityEngine.Color(0.27f, 0.38f, 0.49f))
                : new StyleColor(StyleKeyword.Null);
        }

        static Button Wide(Action action)
        {
            var b = new Button(action);
            b.style.height = 22;
            b.style.marginLeft = b.style.marginRight = 0;
            b.style.marginTop = 2;
            b.style.unityTextAlign = UnityEngine.TextAnchor.MiddleCenter;
            return b;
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
