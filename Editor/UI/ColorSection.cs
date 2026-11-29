using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>Color wheel (hue and saturation) with a brightness bar, hex code, and recent colors.</summary>
    sealed class ColorSection : VisualElement
    {
        const int k_Wheel = 132;
        const int k_Bar = 14;
        const float k_Swatch = 14f;
        const float k_SwatchGap = 2f;

        static Texture2D s_WheelTex;
        readonly Texture2D m_BarTex;
        readonly VisualElement m_Wheel, m_WheelShade, m_Marker, m_Bar, m_BarMarker, m_Swatch, m_History;
        readonly TextField m_Hex;
        float m_H, m_S, m_V;
        bool m_Dragging;

        public ColorSection()
        {
            style.marginTop = 2;

            var top = UIUtil.Row(0);
            top.style.justifyContent = Justify.Center;
            Add(top);

            m_Wheel = new VisualElement();
            m_Wheel.style.width = m_Wheel.style.height = k_Wheel;
            m_Wheel.style.backgroundImage = WheelTexture();
            top.Add(m_Wheel);

            m_WheelShade = new VisualElement { pickingMode = PickingMode.Ignore };
            m_WheelShade.style.position = Position.Absolute;
            m_WheelShade.style.left = m_WheelShade.style.top = 0;
            m_WheelShade.style.width = m_WheelShade.style.height = k_Wheel;
            SetRadius(m_WheelShade, k_Wheel / 2f);
            m_WheelShade.style.backgroundColor = Color.black;
            m_Wheel.Add(m_WheelShade);

            m_Marker = Marker(10);
            m_Wheel.Add(m_Marker);

            m_Bar = new VisualElement();
            m_Bar.style.width = k_Bar;
            m_Bar.style.height = k_Wheel;
            m_Bar.style.marginLeft = 10;
            SetRadius(m_Bar, 3);
            m_BarTex = new Texture2D(1, 64, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp };
            m_Bar.style.backgroundImage = m_BarTex;
            top.Add(m_Bar);

            m_BarMarker = new VisualElement { pickingMode = PickingMode.Ignore };
            m_BarMarker.style.position = Position.Absolute;
            m_BarMarker.style.left = -2;
            m_BarMarker.style.width = k_Bar + 4;
            m_BarMarker.style.height = 4;
            SetBorder(m_BarMarker, 1, Color.white);
            SetRadius(m_BarMarker, 2);
            m_Bar.Add(m_BarMarker);

            // Recent colors, top down beside the brightness bar.
            m_History = new VisualElement();
            m_History.style.flexDirection = FlexDirection.Column;
            m_History.style.width = k_Swatch;
            m_History.style.height = k_Wheel;
            m_History.style.marginLeft = 8;
            top.Add(m_History);

            var row = UIUtil.Row(6);
            Add(row);
            m_Swatch = new VisualElement();
            m_Swatch.style.width = 34;
            m_Swatch.style.height = 18;
            SetRadius(m_Swatch, 3);
            SetBorder(m_Swatch, 1, new Color(0, 0, 0, 0.5f));
            row.Add(m_Swatch);
            var hash = new Label("#");
            hash.style.marginLeft = 6;
            hash.style.unityTextAlign = TextAnchor.MiddleRight;
            row.Add(hash);
            m_Hex = new TextField { maxLength = 6, isDelayed = true };
            m_Hex.style.flexGrow = 1;
            m_Hex.style.marginLeft = 0;
            m_Hex.RegisterValueChangedCallback(e =>
            {
                if (ColorUtility.TryParseHtmlString("#" + e.newValue.Trim().TrimStart('#'), out var c)) PaintSettings.Color = c;
                else Refresh();
            });
            row.Add(m_Hex);


            Drag(m_Wheel, PickWheel);
            Drag(m_Bar, PickBar);

            UIUtil.WhileAttached(this, () => { PaintSettings.Changed += Refresh; Refresh(); }, () => PaintSettings.Changed -= Refresh);
            FromColor(PaintSettings.Color);
            Refresh();
        }

        static void SetRadius(VisualElement e, float r) =>
            e.style.borderTopLeftRadius = e.style.borderTopRightRadius = e.style.borderBottomLeftRadius = e.style.borderBottomRightRadius = r;

        static void SetBorder(VisualElement e, float w, Color c)
        {
            e.style.borderTopWidth = e.style.borderBottomWidth = e.style.borderLeftWidth = e.style.borderRightWidth = w;
            e.style.borderTopColor = e.style.borderBottomColor = e.style.borderLeftColor = e.style.borderRightColor = c;
        }

        static VisualElement Marker(float size)
        {
            var m = new VisualElement { pickingMode = PickingMode.Ignore };
            m.style.position = Position.Absolute;
            m.style.width = m.style.height = size;
            SetRadius(m, size / 2f);
            SetBorder(m, 2, Color.white);
            return m;
        }

        static Texture2D WheelTexture()
        {
            if (s_WheelTex != null) return s_WheelTex;
            const int n = k_Wheel * 2;
            s_WheelTex = new Texture2D(n, n, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[n * n];
            float c = (n - 1) * 0.5f, r = n * 0.5f;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x - c) / r, dy = (y - c) / r;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01((1f - d) * r);   // one pixel of anti-aliasing at the rim
                    float hue = Mathf.Atan2(dy, dx) / (2f * Mathf.PI);
                    if (hue < 0) hue += 1f;
                    Color col = Color.HSVToRGB(hue, Mathf.Clamp01(d), 1f);
                    col.a = a;
                    px[y * n + x] = col;
                }
            s_WheelTex.SetPixels32(px);
            s_WheelTex.Apply(false, true);
            return s_WheelTex;
        }

        void Drag(VisualElement target, System.Action<Vector2> pick)
        {
            target.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                m_Dragging = true;
                target.CapturePointer(e.pointerId);
                pick(e.localPosition);
                e.StopPropagation();
            });
            target.RegisterCallback<PointerMoveEvent>(e =>
            {
                if (!target.HasPointerCapture(e.pointerId)) return;
                pick(e.localPosition);
                e.StopPropagation();
            });
            target.RegisterCallback<PointerUpEvent>(e =>
            {
                if (!target.HasPointerCapture(e.pointerId)) return;
                target.ReleasePointer(e.pointerId);
                m_Dragging = false;
                Refresh();
            });
        }

        void PickWheel(Vector2 p)
        {
            var d = new Vector2(p.x - k_Wheel / 2f, (k_Wheel / 2f) - p.y) / (k_Wheel / 2f);
            m_H = Mathf.Atan2(d.y, d.x) / (2f * Mathf.PI);
            if (m_H < 0) m_H += 1f;
            m_S = Mathf.Clamp01(d.magnitude);
            if (m_V < 0.05f) m_V = 1f;   // picking a hue on a black wheel should show it
            Push();
        }

        void PickBar(Vector2 p)
        {
            m_V = Mathf.Clamp01(1f - p.y / k_Wheel);
            Push();
        }

        void Push()
        {
            PaintSettings.Color = Color.HSVToRGB(m_H, m_S, m_V);
            RefreshVisuals();
        }

        void FromColor(Color c)
        {
            Color.RGBToHSV(c, out float h, out float s, out float v);
            if (v > 0.001f && s > 0.001f) m_H = h;
            if (v > 0.001f) m_S = s;
            m_V = v;
        }

        void Refresh()
        {
            var c = PaintSettings.Color;
            if (!m_Dragging && ColorUtility.ToHtmlStringRGB(Color.HSVToRGB(m_H, m_S, m_V)) != ColorUtility.ToHtmlStringRGB(c)) FromColor(c);
            RefreshVisuals();
            m_Hex.SetValueWithoutNotify(ColorUtility.ToHtmlStringRGB(c));
            RefreshHistory();
        }

        void RefreshVisuals()
        {
            var c = PaintSettings.Color;
            m_Swatch.style.backgroundColor = c;
            m_WheelShade.style.opacity = 1f - m_V;

            float r = k_Wheel / 2f;
            float ang = m_H * 2f * Mathf.PI;
            m_Marker.style.left = r + Mathf.Cos(ang) * m_S * r - 5f;
            m_Marker.style.top = r - Mathf.Sin(ang) * m_S * r - 5f;
            var mc = m_V > 0.6f ? Color.black : Color.white;
            m_Marker.style.borderTopColor = m_Marker.style.borderBottomColor = m_Marker.style.borderLeftColor = m_Marker.style.borderRightColor = mc;

            var top = Color.HSVToRGB(m_H, m_S, 1f);
            var px = new Color32[64];
            for (int i = 0; i < 64; i++) px[i] = Color.Lerp(Color.black, top, i / 63f);
            m_BarTex.SetPixels32(px);
            m_BarTex.Apply(false);
            m_Bar.MarkDirtyRepaint();
            m_BarMarker.style.top = (1f - m_V) * k_Wheel - 2f;
        }

        string m_HistoryKey;

        void RefreshHistory()
        {
            IReadOnlyList<Color> history = PaintSettings.History;
            var key = new System.Text.StringBuilder();
            foreach (var h in history) key.Append(ColorUtility.ToHtmlStringRGB(h));
            if (key.ToString() == m_HistoryKey) return;
            m_HistoryKey = key.ToString();
            m_History.Clear();
            foreach (var h in history)
            {
                var color = h;
                var sw = new VisualElement { tooltip = "#" + ColorUtility.ToHtmlStringRGB(color) };
                sw.style.width = k_Swatch;
                sw.style.height = (k_Wheel - (PaintSettings.MaxHistory - 1) * k_SwatchGap) / PaintSettings.MaxHistory;
                sw.style.marginBottom = k_SwatchGap;
                sw.style.flexShrink = 0;
                sw.style.backgroundColor = color;
                SetRadius(sw, 3);
                SetBorder(sw, 1, new Color(0, 0, 0, 0.45f));
                sw.RegisterCallback<PointerDownEvent>(e => { FromColor(color); PaintSettings.Color = color; e.StopPropagation(); });
                m_History.Add(sw);
            }
        }
    }
}
