using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>Small helpers so every panel section looks the same and stays compact.</summary>
    static class UIUtil
    {
        public static VisualElement Row(float marginTop = 4f)
        {
            var r = new VisualElement();
            r.style.flexDirection = FlexDirection.Row;
            r.style.alignItems = Align.Center;
            r.style.marginTop = marginTop;
            return r;
        }

        public static VisualElement Separator()
        {
            var s = new VisualElement();
            s.style.height = 1;
            s.style.marginTop = 6;
            s.style.marginBottom = 2;
            s.style.backgroundColor = EditorGUIUtility.isProSkin ? new Color(0.14f, 0.14f, 0.14f) : new Color(0.6f, 0.6f, 0.6f);
            return s;
        }

        public static Button IconButton(Texture icon, string tooltip, Action onClick, string fallbackText = null)
        {
            var b = new Button(onClick) { tooltip = tooltip };
            b.style.width = 24;
            b.style.height = 20;
            b.style.marginLeft = 0;
            b.style.marginRight = 2;
            b.style.paddingLeft = b.style.paddingRight = b.style.paddingTop = b.style.paddingBottom = 0;
            b.style.alignItems = Align.Center;
            b.style.justifyContent = Justify.Center;
            if (icon != null)
            {
                var img = new Image { image = icon, scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
                img.style.width = 16;
                img.style.height = 16;
                b.Add(img);
            }
            else b.text = fallbackText ?? tooltip;
            return b;
        }

        public static void SetIcon(Button b, Texture icon)
        {
            if (b.childCount > 0 && b[0] is Image img) img.image = icon;
        }

        /// <summary>Toggle-style button: highlighted while on.</summary>
        public static void SetOn(VisualElement b, bool on)
        {
            b.style.backgroundColor = on
                ? (EditorGUIUtility.isProSkin ? new Color(0.27f, 0.37f, 0.49f) : new Color(0.59f, 0.71f, 0.86f))
                : new StyleColor(StyleKeyword.Null);
        }

        public static SliderField Slider(string label, float min, float max, float value, Action<float> onChange, float labelWidth = 54f) =>
            new SliderField(label, min, max, value, onChange, labelWidth);

        /// <summary>Calls <paramref name="subscribe"/> while the element is shown and <paramref name="unsubscribe"/> when it goes away.</summary>
        public static void WhileAttached(VisualElement e, Action subscribe, Action unsubscribe)
        {
            e.RegisterCallback<AttachToPanelEvent>(_ => subscribe());
            e.RegisterCallback<DetachFromPanelEvent>(_ => unsubscribe());
        }
    }

    /// <summary>
    /// A labelled slider with its value box, laid out by hand so the box always stays inside the panel: the track
    /// takes whatever width is left and shrinks first.
    /// </summary>
    sealed class SliderField : VisualElement
    {
        readonly Slider m_Slider;
        readonly FloatField m_Field;
        readonly float m_Min, m_Max;

        public SliderField(string label, float min, float max, float value, Action<float> onChange, float labelWidth)
        {
            m_Min = min;
            m_Max = max;
            style.flexDirection = FlexDirection.Row;
            style.alignItems = Align.Center;
            style.flexGrow = 1;
            style.flexShrink = 1;
            style.minWidth = 0;

            var l = new Label(label);
            l.style.width = labelWidth;
            l.style.flexShrink = 0;
            l.style.paddingLeft = 0;
            l.style.marginLeft = 0;
            Add(l);

            m_Slider = new Slider(min, max) { value = value };
            m_Slider.style.flexGrow = 1;
            m_Slider.style.flexShrink = 1;
            m_Slider.style.flexBasis = 0;
            m_Slider.style.minWidth = 20;
            m_Slider.style.marginLeft = 0;
            m_Slider.style.marginRight = 4;
            Add(m_Slider);

            m_Field = new FloatField { value = Round(value), isDelayed = true };
            m_Field.style.width = 40;
            m_Field.style.flexShrink = 0;
            m_Field.style.marginLeft = 0;
            m_Field.style.marginRight = 0;
            Add(m_Field);

            m_Slider.RegisterValueChangedCallback(e =>
            {
                m_Field.SetValueWithoutNotify(Round(e.newValue));
                onChange(e.newValue);
            });
            m_Field.RegisterValueChangedCallback(e =>
            {
                float v = Mathf.Clamp(e.newValue, m_Min, m_Max);
                m_Field.SetValueWithoutNotify(Round(v));
                m_Slider.SetValueWithoutNotify(v);
                onChange(v);
            });
        }

        static float Round(float v) => Mathf.Round(v * 10f) / 10f;

        public void SetValueWithoutNotify(float v)
        {
            m_Slider.SetValueWithoutNotify(v);
            m_Field.SetValueWithoutNotify(Round(v));
        }
    }
}
