using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>Brush and color settings, remembered between sessions.</summary>
    public static class PaintSettings
    {
        const string k_Prefix = "AviTools.Paint.";
        const int k_HistorySize = 10;

        public static event Action Changed;

        static Color? s_Color;
        static List<Color> s_History;

        /// <summary>Brush color, in gamma space (what hex codes and color pickers show).</summary>
        public static Color Color
        {
            get => s_Color ??= ColorUtility.TryParseHtmlString("#" + EditorPrefs.GetString(k_Prefix + "Color", "E8467CFF"), out var c) ? c : Color.white;
            set
            {
                value.a = 1f;
                if (s_Color == value) return;
                s_Color = value;
                EditorPrefs.SetString(k_Prefix + "Color", ColorUtility.ToHtmlStringRGBA(value));
                Changed?.Invoke();
            }
        }

        /// <summary>Brush diameter in meters on the model.</summary>
        public static float Size
        {
            get => EditorPrefs.GetFloat(k_Prefix + "Size", 0.03f);
            set { EditorPrefs.SetFloat(k_Prefix + "Size", Mathf.Clamp(value, 0.001f, 1f)); Changed?.Invoke(); }
        }

        public static float Opacity
        {
            get => EditorPrefs.GetFloat(k_Prefix + "Opacity", 1f);
            set { EditorPrefs.SetFloat(k_Prefix + "Opacity", Mathf.Clamp01(value)); Changed?.Invoke(); }
        }

        public static float Hardness
        {
            get => EditorPrefs.GetFloat(k_Prefix + "Hardness", 0.75f);
            set { EditorPrefs.SetFloat(k_Prefix + "Hardness", Mathf.Clamp01(value)); Changed?.Invoke(); }
        }

        public static bool Erase
        {
            get => EditorPrefs.GetBool(k_Prefix + "Erase", false);
            set { EditorPrefs.SetBool(k_Prefix + "Erase", value); Changed?.Invoke(); }
        }

        public static IReadOnlyList<Color> History
        {
            get
            {
                if (s_History != null) return s_History;
                s_History = new List<Color>();
                foreach (var hex in EditorPrefs.GetString(k_Prefix + "History", "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    if (ColorUtility.TryParseHtmlString("#" + hex, out var c)) s_History.Add(c);
                return s_History;
            }
        }

        /// <summary>Moves the color to the front of the recent colors.</summary>
        public static void Remember(Color c)
        {
            _ = History;
            s_History.RemoveAll(h => ColorUtility.ToHtmlStringRGB(h) == ColorUtility.ToHtmlStringRGB(c));
            s_History.Insert(0, c);
            if (s_History.Count > k_HistorySize) s_History.RemoveRange(k_HistorySize, s_History.Count - k_HistorySize);
            var parts = new string[s_History.Count];
            for (int i = 0; i < parts.Length; i++) parts[i] = ColorUtility.ToHtmlStringRGB(s_History[i]);
            EditorPrefs.SetString(k_Prefix + "History", string.Join(";", parts));
            Changed?.Invoke();
        }
    }
}
