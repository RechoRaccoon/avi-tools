using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>Whole-selection actions for the polygon tool.</summary>
    sealed class SelectionSection : VisualElement
    {
        public SelectionSection()
        {
            var row = UIUtil.Row(0);
            row.Add(Text("All", PolySelection.SelectAll));
            row.Add(Text("Invert", PolySelection.Invert));
            row.Add(Text("None", PolySelection.Clear));
            Add(row);
        }

        static Button Text(string text, System.Action action)
        {
            var b = new Button(action) { text = text };
            b.style.flexGrow = 1;
            b.style.marginLeft = 0;
            b.style.marginRight = 2;
            return b;
        }
    }
}
