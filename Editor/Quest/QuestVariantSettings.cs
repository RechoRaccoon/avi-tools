using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>The few choices behind Create Quest Compatible Variant, texture priorities per material, and the atlas estimate.</summary>
    sealed class QuestVariantSettings : EditorWindow
    {
        static readonly GUIContent[] s_AtlasModes =
        {
            new GUIContent("Off", "Every material keeps its own Quest textures."),
            new GUIContent("Auto (only when smaller)", "Builds the shared atlas only when its textures come out smaller than the separate ones at the same detail. Otherwise the materials keep their own textures."),
            new GUIContent("Always", "Always builds the shared atlas, even if it's larger, and packs it smaller if it doesn't fit."),
        };

        QuestOptions m_Options;
        Vector2 m_Scroll;
        Transform m_Avatar;
        readonly List<Material> m_Materials = new List<Material>();
        string m_Estimate;
        Transform m_EstimateFor;

        public static void Open()
        {
            var w = GetWindow<QuestVariantSettings>(true, "Quest Variant Settings");
            w.minSize = new Vector2(400, 320);
        }

        void OnEnable()
        {
            m_Options = QuestOptions.Load();
            RefreshAvatar();
        }

        void OnSelectionChange()
        {
            RefreshAvatar();
            Repaint();
        }

        void OnFocus() => RefreshAvatar();

        void RefreshAvatar()
        {
            Transform t = null;
            var go = Selection.activeGameObject;
            if (go != null && !EditorUtility.IsPersistent(go)) t = AvatarSession.FindAvatarRoot(go.transform);
            if (t == null && AvatarSession.Avatar != null) t = AvatarSession.Avatar;
            if (t == m_Avatar && t != null) return;
            m_Avatar = t;
            m_Materials.Clear();
            if (t == null) return;
            var looks = new Dictionary<Material, MaterialLook>();
            QuestConverter.Collect(t.gameObject, new List<Renderer>(), looks, null);
            m_Materials.AddRange(looks.Keys);
            m_Materials.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));
        }

        void OnGUI()
        {
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
            EditorGUI.BeginChangeCheck();
            EditorGUIUtility.labelWidth = 170;
            m_Options.outlines = EditorGUILayout.Toggle(new GUIContent("Match PC outlines", "Rebuild Poiyomi / lilToon / other shader outlines as mesh outlines on Quest."), m_Options.outlines);
            using (new EditorGUI.DisabledScope(!m_Options.outlines))
                m_Options.outlineScale = EditorGUILayout.Slider(new GUIContent("Outline width", "1 = the same width as on PC."), m_Options.outlineScale, 0.1f, 3f);
            m_Options.quality = (QuestTextures.Quality)EditorGUILayout.EnumPopup(new GUIContent("Texture quality", "Sharp keeps more detail, Small makes the download smaller."), m_Options.quality);
            m_Options.budgetMb = EditorGUILayout.Slider(new GUIContent("Quest texture budget (MB)", "Textures shrink, least detailed first, until they fit this. Quest's whole download limit is 10 MB."), m_Options.budgetMb, 3f, 9.5f);
            m_Options.maxSize = EditorGUILayout.IntPopup("Largest Quest texture", m_Options.maxSize, new[] { "512", "1024", "2048" }, new[] { 512, 1024, 2048 });
            m_Options.atlas = (QuestAtlas.Mode)EditorGUILayout.Popup(new GUIContent("Shared texture atlas",
                "Combines the materials into one material with one color, one normal and one emission texture. Areas that are one flat color become tiny swatches; areas with any detail keep it at the measured resolution."),
                (int)m_Options.atlas, s_AtlasModes);
            if (EditorGUI.EndChangeCheck()) { m_Options.Save(); m_Estimate = null; }

            if (m_Options.atlas != QuestAtlas.Mode.Off)
                EditorGUILayout.HelpBox("Each flat color is stored once as a small swatch, and the triangles that use it point there. Fades, shading, lines and patterns are copied at the same resolution the separate textures would get, so no detail is lost. Fewer materials means fewer draw calls on Quest.", MessageType.None);

            // ---- per-material priority
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(m_Avatar != null ? "Texture priority: " + m_Avatar.name : "Texture priority", EditorStyles.boldLabel);
            if (m_Avatar == null)
                EditorGUILayout.HelpBox("Select an avatar to set which materials keep more texture detail on Quest.", MessageType.None);
            else
            {
                EditorGUILayout.LabelField("High keeps one size more detail and shrinks last for the budget. Low gives up one size and shrinks first. Used with or without the atlas.", EditorStyles.wordWrappedMiniLabel);
                foreach (var m in m_Materials)
                {
                    if (m == null) continue;
                    var p = QuestAtlas.GetPriority(m);
                    EditorGUI.BeginChangeCheck();
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        EditorGUILayout.ObjectField(m, typeof(Material), false, GUILayout.MinWidth(150));
                        p = (QuestAtlas.Priority)EditorGUILayout.EnumPopup(p, GUILayout.Width(80));
                    }
                    if (EditorGUI.EndChangeCheck()) { QuestAtlas.SetPriority(m, p); m_Estimate = null; }
                }

                // ---- estimate
                EditorGUILayout.Space();
                if (GUILayout.Button(new GUIContent("Estimate separate textures vs shared atlas", "Measures every texture and checks every triangle, as Create Quest Variant would, without writing anything. Takes a few seconds.")))
                    Estimate();
                if (m_Estimate != null && m_EstimateFor == m_Avatar)
                    EditorGUILayout.HelpBox(m_Estimate, MessageType.Info);
            }

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox("Right-click an avatar in the Hierarchy > Create Quest Compatible Variant. PC materials and textures are never changed.", MessageType.None);
            EditorGUILayout.EndScrollView();
        }

        void Estimate()
        {
            if (m_Avatar == null) return;
            try
            {
                var renderers = new List<Renderer>();
                var looks = new Dictionary<Material, MaterialLook>();
                QuestConverter.Collect(m_Avatar.gameObject, renderers, looks, null);
                var o = QuestOptions.Load();
                if (o.atlas == QuestAtlas.Mode.Off) o.atlas = QuestAtlas.Mode.Auto;
                var res = QuestAtlas.Analyze(renderers, looks, o, (what, p) => EditorUtility.DisplayProgressBar("Estimate Quest textures", what, p));

                long sep = 0, atl = 0;
                int drawSep = 0, drawAtl = 0, sepTex = 0, atlTex = 0;
                foreach (var g in res.groups)
                {
                    sep += g.separateBytes; sepTex += g.separateTextures; drawSep += g.drawSeparate;
                    if (g.use) { atl += g.atlasBytes; atlTex += g.TextureCount; drawAtl += g.drawAtlas; }
                    else { atl += g.separateBytes; atlTex += g.separateTextures; drawAtl += g.drawSeparate; }
                }
                var sb = new StringBuilder();
                sb.AppendLine($"Separate textures: {sepTex} texture{(sepTex == 1 ? "" : "s")}, about {sep / 1048576f:0.0} MB, {drawSep} draw call{(drawSep == 1 ? "" : "s")}.");
                sb.AppendLine($"With the atlas setting: {atlTex} texture{(atlTex == 1 ? "" : "s")}, about {atl / 1048576f:0.0} MB, {drawAtl} draw call{(drawAtl == 1 ? "" : "s")}.");
                foreach (var g in res.groups)
                    if (g.W > 0) sb.AppendLine($"Atlas for the {g.Label}: {g.W}×{g.H}, {g.flats.Count} flat color swatch{(g.flats.Count == 1 ? "" : "es")}.");
                sb.AppendLine("Sizes are on Quest at full measured detail, before the texture budget. Outline draw calls are included; the upload also has meshes and animations.");
                foreach (var n in res.notes) sb.AppendLine("• " + n);
                m_Estimate = sb.ToString().TrimEnd();
                m_EstimateFor = m_Avatar;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                m_Estimate = "Couldn't estimate: " + e.Message;
                m_EstimateFor = m_Avatar;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }
    }
}
