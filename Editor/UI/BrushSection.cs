using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>Size, opacity and hardness of the brush. The fill tool only shows opacity.</summary>
    sealed class BrushSection : VisualElement
    {
        readonly SliderField m_Size, m_Opacity, m_Hardness;

        public BrushSection(bool fill)
        {
            style.marginTop = 4;

            if (!fill)
            {
                m_Size = UIUtil.Slider("Size", 0.1f, 30f, PaintSettings.Size * 100f, v => PaintSettings.Size = v / 100f);
                m_Size.tooltip = "Brush size (cm)   [ ]";
                var r1 = UIUtil.Row(0);
                r1.Add(m_Size);
                Add(r1);
            }

            m_Opacity = UIUtil.Slider("Opacity", 0f, 100f, PaintSettings.Opacity * 100f, v => PaintSettings.Opacity = v / 100f);
            var r2 = UIUtil.Row(fill ? 0 : 4);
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
        }
    }
}
