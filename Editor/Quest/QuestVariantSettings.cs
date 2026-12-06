using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>The few choices behind Create Quest Compatible Variant.</summary>
    sealed class QuestVariantSettings : EditorWindow
    {
        QuestOptions m_Options;

        public static void Open()
        {
            var w = GetWindow<QuestVariantSettings>(true, "Quest Variant Settings");
            w.minSize = new Vector2(360, 190);
        }

        void OnEnable() => m_Options = QuestOptions.Load();

        void OnGUI()
        {
            EditorGUI.BeginChangeCheck();
            EditorGUIUtility.labelWidth = 170;
            m_Options.combineTextures = EditorGUILayout.Toggle(new GUIContent("Combine materials", "Opaque materials share one Quest material with one base, one normal and one emission texture."), m_Options.combineTextures);
            m_Options.outlines = EditorGUILayout.Toggle(new GUIContent("Match PC outlines", "Rebuild Poiyomi / lilToon / other shader outlines as mesh outlines on Quest."), m_Options.outlines);
            using (new EditorGUI.DisabledScope(!m_Options.outlines))
                m_Options.outlineScale = EditorGUILayout.Slider(new GUIContent("Outline width", "1 = the same width as on PC."), m_Options.outlineScale, 0.1f, 3f);
            m_Options.quality = (QuestTextures.Quality)EditorGUILayout.EnumPopup(new GUIContent("Texture quality", "Sharp keeps more detail, Small makes the download smaller."), m_Options.quality);
            m_Options.maxSize = EditorGUILayout.IntPopup("Largest Quest texture", m_Options.maxSize, new[] { "512", "1024", "2048" }, new[] { 512, 1024, 2048 });
            if (EditorGUI.EndChangeCheck()) m_Options.Save();
            EditorGUILayout.Space();
            EditorGUILayout.HelpBox("Right-click an avatar in the Hierarchy > Create Quest Compatible Variant. PC materials and textures are never changed.", MessageType.None);
        }
    }
}
