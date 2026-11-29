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

        public static Slider Slider(string label, float min, float max, float value, Action<float> onChange, float labelWidth = 54f)
        {
            var s = new Slider(label, min, max) { value = value, showInputField = true };
            s.style.flexGrow = 1;
            s.style.marginLeft = s.style.marginRight = 0;
            s.labelElement.style.minWidth = labelWidth;
            s.labelElement.style.width = labelWidth;
            s.RegisterValueChangedCallback(e => onChange(e.newValue));
            return s;
        }

        /// <summary>Calls <paramref name="subscribe"/> while the element is shown and <paramref name="unsubscribe"/> when it goes away.</summary>
        public static void WhileAttached(VisualElement e, Action subscribe, Action unsubscribe)
        {
            e.RegisterCallback<AttachToPanelEvent>(_ => subscribe());
            e.RegisterCallback<DetachFromPanelEvent>(_ => unsubscribe());
        }
    }
}
