using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// Color wheel (hue and saturation) with a brightness bar and recent colors, sized to the panel's width. The hex
    /// field (<see cref="HexRow"/>) is placed by the panel, in its top row.
    /// </summary>
    sealed class ColorSection : VisualElement
    {
        const int k_Texture = 512;
        const float k_Bar = 14f;
        const float k_BarGap = 8f;
        const float k_HistoryGap = 6f;
        const float k_Swatch = 14f;
        const float k_SwatchGap = 2f;
        const float k_MinWheel = 80f;

        static Texture2D s_WheelTex;
        readonly Texture2D m_BarTex;
        readonly VisualElement m_Wheel, m_WheelShade, m_Marker, m_Bar, m_BarMarker, m_Swatch, m_History;
        readonly TextField m_Hex;
        float m_Size = 132f, m_PrevSize = -1f;
        float m_H, m_S, m_V;
        bool m_Dragging, m_Measured;

        /// <summary>Current color swatch and hex code.</summary>
        public readonly VisualElement HexRow;

        public ColorSection()
        {
            style.marginTop = 4;

            var top = UIUtil.Row(0);
            top.style.alignItems = Align.FlexStart;
            Add(top);

            m_Wheel = new VisualElement();
            m_Wheel.style.flexShrink = 0;
            m_Wheel.style.backgroundImage = WheelTexture();
            top.Add(m_Wheel);

            m_WheelShade = new VisualElement { pickingMode = PickingMode.Ignore };
            m_WheelShade.style.position = Position.Absolute;
            m_WheelShade.style.left = m_WheelShade.style.top = 0;
            m_WheelShade.style.right = m_WheelShade.style.bottom = 0;
            m_WheelShade.style.backgroundColor = Color.black;
            m_Wheel.Add(m_WheelShade);

            m_Marker = Marker(10);
            m_Wheel.Add(m_Marker);

            m_Bar = new VisualElement();
            m_Bar.style.width = k_Bar;
            m_Bar.style.flexShrink = 0;
            m_Bar.style.marginLeft = k_BarGap;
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
            m_History.style.flexShrink = 0;
            m_History.style.marginLeft = k_HistoryGap;
            top.Add(m_History);

            HexRow = new VisualElement();
            HexRow.style.flexDirection = FlexDirection.Row;
            HexRow.style.alignItems = Align.Center;
            m_Swatch = new VisualElement();
            m_Swatch.style.width = 20;
            m_Swatch.style.height = 18;
            SetRadius(m_Swatch, 3);
            SetBorder(m_Swatch, 1, new Color(0, 0, 0, 0.5f));
            HexRow.Add(m_Swatch);
            var hash = new Label("#");
            hash.style.marginLeft = 4;
            hash.style.paddingLeft = hash.style.paddingRight = 0;
            hash.style.unityTextAlign = TextAnchor.MiddleRight;
            HexRow.Add(hash);
            m_Hex = new TextField { maxLength = 6, isDelayed = true, tooltip = "Hex color" };
            m_Hex.style.width = 62;
            m_Hex.style.marginLeft = 1;
            m_Hex.RegisterValueChangedCallback(e =>
            {
                if (ColorUtility.TryParseHtmlString("#" + e.newValue.Trim().TrimStart('#'), out var c)) PaintSettings.Color = c;
                else Refresh();
            });
            HexRow.Add(m_Hex);

            Drag(m_Wheel, PickWheel);
            Drag(m_Bar, PickBar);

            RegisterCallback<GeometryChangedEvent>(_ => Resize());
            UIUtil.WhileAttached(this, () => { PaintSettings.Changed += Refresh; Refresh(); }, () => PaintSettings.Changed -= Refresh);
            FromColor(PaintSettings.Color);
            ApplySize();
            Refresh();
        }

        /// <summary>The wheel takes all the width the bar and the recent colors leave, and stays round.</summary>
        void Resize()
        {
            float width = contentRect.width;
            if (float.IsNaN(width) || width <= 0f) return;
            // Exactly the width left beside the bar and the recent colors, so both edges line up with the rest of the
            // panel at any size.
            float size = Mathf.Max(k_MinWheel, width - k_Bar - k_BarGap - k_Swatch - k_HistoryGap);
            if (m_Measured && Mathf.Abs(size - m_Size) < 0.5f) return;
            // The Inspector's scrollbar can come and go as the wheel changes height, flipping the width back and
            // forth: when a size comes straight back to the one before, settle on the smaller of the two.
            if (m_Measured && Mathf.Abs(size - m_PrevSize) < 0.5f && Mathf.Abs(size - m_Size) < 24f)
            {
                if (size >= m_Size) return;
            }
            m_PrevSize = m_Size;
            m_Measured = true;
            m_Size = size;
            ApplySize();
        }

        void ApplySize()
        {
            m_Wheel.style.width = m_Wheel.style.height = m_Size;
            SetRadius(m_WheelShade, m_Size / 2f);
            m_Bar.style.height = m_Size;
            m_History.style.height = m_Size;
            m_HistoryKey = null;
            RefreshVisuals();
            RefreshHistory();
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
            const int n = k_Texture;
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
            float r = m_Size / 2f;
            var d = new Vector2(p.x - r, r - p.y) / r;
            m_H = Mathf.Atan2(d.y, d.x) / (2f * Mathf.PI);
            if (m_H < 0) m_H += 1f;
            m_S = Mathf.Clamp01(d.magnitude);
            if (m_V < 0.05f) m_V = 1f;   // picking a hue on a black wheel should show it
            Push();
        }

        void PickBar(Vector2 p)
        {
            m_V = Mathf.Clamp01(1f - p.y / m_Size);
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

            float r = m_Size / 2f;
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
            m_BarMarker.style.top = (1f - m_V) * m_Size - 2f;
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
                sw.style.height = k_Swatch;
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
