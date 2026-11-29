using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>Brush / eraser, size, opacity and hardness. The fill tool only shows opacity.</summary>
    sealed class BrushSection : VisualElement
    {
        readonly Button m_Brush, m_Eraser;
        readonly Slider m_Size, m_Opacity, m_Hardness;

        public BrushSection(bool fill)
        {
            style.marginTop = 6;

            if (!fill)
            {
                var row = UIUtil.Row(0);
                m_Brush = UIUtil.IconButton(Icons.Paint, "Brush", () => PaintSettings.Erase = false);
                m_Eraser = UIUtil.IconButton(Icons.Eraser, "Eraser", () => PaintSettings.Erase = true);
                row.Add(m_Brush);
                row.Add(m_Eraser);
                m_Size = UIUtil.Slider("Size", 0.1f, 30f, PaintSettings.Size * 100f, v => PaintSettings.Size = v / 100f, 30f);
                m_Size.tooltip = "Brush size (cm)   [ ]";
                m_Size.style.marginLeft = 6;
                row.Add(m_Size);
                Add(row);
            }

            m_Opacity = UIUtil.Slider("Opacity", 0f, 100f, PaintSettings.Opacity * 100f, v => PaintSettings.Opacity = v / 100f);
            var r2 = UIUtil.Row();
            r2.Add(m_Opacity);
            Add(r2);

            if (!fill)
            {
                m_Hardness = UIUtil.Slider("Hardness", 0f, 100f, PaintSettings.Hardness * 100f, v => PaintSettings.Hardness = v / 100f);
                var r3 = UIUtil.Row();
                r3.Add(m_Hardness);
                Add(r3);
            }

            UIUtil.WhileAttached(this, () => { PaintSettings.Changed += Refresh; Refresh(); }, () => PaintSettings.Changed -= Refresh);
        }

        void Refresh()
        {
            m_Size?.SetValueWithoutNotify(Mathf.Round(PaintSettings.Size * 1000f) / 10f);
            m_Opacity.SetValueWithoutNotify(Mathf.Round(PaintSettings.Opacity * 100f));
            m_Hardness?.SetValueWithoutNotify(Mathf.Round(PaintSettings.Hardness * 100f));
            if (m_Brush != null)
            {
                UIUtil.SetOn(m_Brush, !PaintSettings.Erase);
                UIUtil.SetOn(m_Eraser, PaintSettings.Erase);
            }
        }
    }
}
