using System.Collections.Generic;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// The small window behind Weight Paint From Body: which parts of the clothing follow the body (picked like
    /// Blender's L, with the Select Polygons tool), which of the body's bones it may use, and the button.
    /// </summary>
    sealed class WeightPaintWindow : EditorWindow
    {
        GameObject m_Target;
        List<(Transform bone, float weight)> m_Bones = new List<(Transform, float)>();
        readonly HashSet<Transform> m_Off = new HashSet<Transform>();
        string m_Problem;
        Vector2 m_Scroll;

        public static void Open(GameObject target)
        {
            var w = GetWindow<WeightPaintWindow>(true, "Weight Paint From Body");
            w.minSize = new Vector2(280, 320);
            if (w.m_Target != target) w.m_Off.Clear();
            w.m_Target = target;
            w.ReadBones();
            w.Show();
        }

        void OnEnable()
        {
            PolySelection.Changed += Repaint;
            Undo.undoRedoPerformed += Repaint;
            ToolManager.activeToolChanged += Repaint;
        }

        void OnDisable()
        {
            PolySelection.Changed -= Repaint;
            Undo.undoRedoPerformed -= Repaint;
            ToolManager.activeToolChanged -= Repaint;
        }

        static bool Picking => AviTool.IsActive<AviPolygonTool>();

        void ReadBones()
        {
            m_Bones = m_Target != null ? WeightTransfer.Preview(m_Target, out m_Problem) : new List<(Transform, float)>();
        }

        /// <summary>How many separate parts of the clothing are picked in Select Polygons (0: none, so automatic).</summary>
        int PickedParts()
        {
            var r = m_Target != null ? m_Target.GetComponent<Renderer>() : null;
            if (r == null || AvatarSession.Avatar == null) return 0;
            foreach (var m in AvatarSession.Meshes)
            {
                if (m.Renderer != r) continue;
                var mask = PolySelection.MaskOf(m);
                if (mask == null) return 0;
                var islands = m.Islands;
                var seen = new HashSet<int>();
                for (int t = 0; t < mask.Length; t++)
                    if (mask[t] != 0) seen.Add(islands[t]);
                return seen.Count;
            }
            return 0;
        }

        void OnGUI()
        {
            if (m_Target == null || !WeightTransfer.CanRun(m_Target))
            {
                EditorGUILayout.HelpBox("Right-click a piece of clothing in the Hierarchy and choose Weight Paint From Body.", MessageType.Info);
                return;
            }

            GUILayout.Space(4);
            EditorGUILayout.LabelField(m_Target.name, EditorStyles.boldLabel);

            // ---- parts
            GUILayout.Space(6);
            EditorGUILayout.LabelField("Parts that follow the body", EditorStyles.miniBoldLabel);
            int parts = PickedParts();
            EditorGUILayout.LabelField(parts == 0
                    ? "All of it. Parts sticking out move stiffly on their own."
                    : parts + (parts == 1 ? " part picked." : " parts picked.") + " The rest moves stiffly with the part it's joined to.",
                EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(Picking ? "Done Picking" : "Pick Parts", GUILayout.Height(22)))
                {
                    if (Picking) ToolManager.RestorePreviousPersistentTool();
                    else StartPicking();
                }
                using (new EditorGUI.DisabledScope(parts == 0))
                    if (GUILayout.Button("Clear", GUILayout.Width(60), GUILayout.Height(22))) PolySelection.Clear();
            }
            if (Picking)
                EditorGUILayout.LabelField("Click a part in the Scene view, Shift+click to add more, or hover and press L (Shift+L takes it away).",
                    EditorStyles.wordWrappedMiniLabel);

            // ---- bones
            GUILayout.Space(8);
            EditorGUILayout.LabelField("Bones it can follow", EditorStyles.miniBoldLabel);
            if (m_Problem != null) EditorGUILayout.HelpBox(m_Problem, MessageType.Warning);
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll, GUILayout.ExpandHeight(true));
            foreach (var (bone, _) in m_Bones)
            {
                if (bone == null) continue;
                bool on = !m_Off.Contains(bone);
                bool now = EditorGUILayout.ToggleLeft(bone.name, on);
                if (now == on) continue;
                if (now) m_Off.Remove(bone); else m_Off.Add(bone);
            }
            EditorGUILayout.EndScrollView();
            if (m_Off.Count > 0)
                EditorGUILayout.LabelField("Unticked bones hand their part to the nearest ticked bone above them.", EditorStyles.wordWrappedMiniLabel);

            // ---- go
            GUILayout.Space(6);
            if (GUILayout.Button("Weight Paint", GUILayout.Height(30)))
            {
                var target = m_Target;
                if (Picking) ToolManager.RestorePreviousPersistentTool();
                WeightTransfer.Run(new List<GameObject> { target }, m_Off.Count > 0 ? new HashSet<Transform>(m_Off) : null);
                GUIUtility.ExitGUI();
            }
            GUILayout.Space(4);
        }

        void StartPicking()
        {
            AvatarSession.SetAvatarFrom(m_Target.transform);
            AvatarSession.MarkDirty();
            Selection.activeGameObject = m_Target;
            ToolManager.SetActiveTool<AviPolygonTool>();
        }
    }
}
