using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// The window behind Fix Outlines: the avatar's outlined meshes, which of them draw their outline over the
    /// surfaces they touch or clip into, how close counts as touching and how far that outline is pulled forward.
    /// </summary>
    sealed class OutlineFixWindow : EditorWindow
    {
        const string k_Menu = "GameObject/Fix Outlines (Poiyomi)…";
        const string k_PrefTouch = "AviTools.OutlineFix.TouchMm";
        const string k_PrefPull = "AviTools.OutlineFix.Pull";

        Transform m_Avatar;
        List<OutlineFix.Part> m_Parts = new List<OutlineFix.Part>();
        readonly HashSet<Renderer> m_NoPull = new HashSet<Renderer>();
        string m_Result;
        Vector2 m_Scroll;

        [MenuItem(k_Menu, false, 2)]
        static void Menu(MenuCommand cmd)
        {
            if (cmd.context != null && Selection.gameObjects.Length > 1 && cmd.context != Selection.activeGameObject) return;
            var go = Selection.activeGameObject != null ? Selection.activeGameObject : cmd.context as GameObject;
            Open(go != null ? AvatarSession.FindAvatarRoot(go.transform) : AvatarSession.Avatar);
        }

        [MenuItem(k_Menu, true)]
        static bool MenuValid() => Selection.activeGameObject != null && !EditorUtility.IsPersistent(Selection.activeGameObject);

        public static void Open(Transform avatar)
        {
            var w = GetWindow<OutlineFixWindow>(true, "Fix Outlines");
            w.minSize = new Vector2(300, 340);
            if (w.m_Avatar != avatar) { w.m_NoPull.Clear(); w.m_Result = null; }
            w.m_Avatar = avatar;
            w.Read();
            w.Show();
        }

        void OnEnable()
        {
            Undo.undoRedoPerformed += OnUndo;
            if (m_Avatar == null && AvatarSession.Avatar != null) m_Avatar = AvatarSession.Avatar;
            Read();
        }

        void OnDisable() => Undo.undoRedoPerformed -= OnUndo;

        void OnUndo() { Read(); Repaint(); }

        void Read()
        {
            bool first = m_Parts.Count == 0;
            m_Parts = OutlineFix.Find(m_Avatar);
            if (first)
                foreach (var p in m_Parts)
                    if (p.isBody) m_NoPull.Add(p.renderer);
        }

        static float TouchMm
        {
            get => EditorPrefs.GetFloat(k_PrefTouch, 8f);
            set => EditorPrefs.SetFloat(k_PrefTouch, value);
        }

        static float Pull
        {
            get => EditorPrefs.GetFloat(k_PrefPull, 3f);
            set => EditorPrefs.SetFloat(k_PrefPull, value);
        }

        void OnGUI()
        {
            GUILayout.Space(4);
            var picked = (Transform)EditorGUILayout.ObjectField("Avatar", m_Avatar, typeof(Transform), true);
            if (picked != m_Avatar)
            {
                m_Avatar = picked != null ? AvatarSession.FindAvatarRoot(picked) : null;
                m_NoPull.Clear();
                m_Parts.Clear();
                m_Result = null;
                Read();
            }
            if (m_Avatar == null)
            {
                EditorGUILayout.HelpBox("Pick the avatar (or right-click it in the Hierarchy and choose Fix Outlines).", MessageType.Info);
                return;
            }
            if (m_Parts.Count == 0)
            {
                EditorGUILayout.HelpBox("No mesh on this avatar uses a Poiyomi material with outlines turned on.", MessageType.Info);
                if (GUILayout.Button("Look again")) Read();
                return;
            }

            GUILayout.Space(4);
            EditorGUILayout.LabelField(
                "Smooths the outline over hard edges on every outlined mesh, so it doesn't break open or look hollow. " +
                "Ticked meshes also draw their outline over the surfaces they touch or clip into.",
                EditorStyles.wordWrappedMiniLabel);

            GUILayout.Space(6);
            EditorGUILayout.LabelField("Draw outline over what it touches", EditorStyles.miniBoldLabel);
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll, GUILayout.ExpandHeight(true));
            foreach (var p in m_Parts)
            {
                if (p.renderer == null) continue;
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(p.problem != null))
                    {
                        bool on = !m_NoPull.Contains(p.renderer);
                        bool now = EditorGUILayout.ToggleLeft(p.name + (p.isBody ? "  (body)" : ""), on);
                        if (now != on) { if (now) m_NoPull.Remove(p.renderer); else m_NoPull.Add(p.renderer); }
                    }
                    GUILayout.FlexibleSpace();
                    GUILayout.Label(p.problem != null ? "can't fix" : p.fixedAlready ? "fixed" : "", EditorStyles.miniLabel);
                }
                if (p.problem != null) EditorGUILayout.LabelField("   " + p.problem, EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.EndScrollView();

            GUILayout.Space(6);
            float touch = EditorGUILayout.Slider(new GUIContent("Touch distance (mm)",
                "How close to another surface counts as touching it. Raise it if an outline still disappears where clothing sits close to the body."),
                TouchMm, 1f, 40f);
            if (!Mathf.Approximately(touch, TouchMm)) TouchMm = touch;

            EditorGUI.BeginChangeCheck();
            float pull = EditorGUILayout.Slider(new GUIContent("Pull forward",
                "How far the touching parts of the outline are drawn towards the camera (Poiyomi's Outline Z Offset). Raise it if the outline still hides inside the body, lower it if it shows through things in front. Changes live after fixing."),
                Pull, 0f, 20f);
            if (EditorGUI.EndChangeCheck())
            {
                Pull = pull;
                OutlineFix.SetPull(m_Parts, pull);
            }

            GUILayout.Space(6);
            if (GUILayout.Button("Fix Outlines", GUILayout.Height(30)))
            {
                var pullOver = new HashSet<Renderer>();
                foreach (var p in m_Parts) if (p.renderer != null && !m_NoPull.Contains(p.renderer)) pullOver.Add(p.renderer);
                m_Result = OutlineFix.Run(m_Avatar, m_Parts, pullOver, TouchMm * 0.001f, Pull);
                Read();
                GUIUtility.ExitGUI();
            }
            using (new EditorGUI.DisabledScope(!m_Parts.Exists(p => p.fixedAlready)))
                if (GUILayout.Button("Put Back Original Meshes"))
                {
                    m_Result = OutlineFix.Restore(m_Parts);
                    Read();
                    GUIUtility.ExitGUI();
                }
            if (!string.IsNullOrEmpty(m_Result))
                EditorGUILayout.HelpBox(m_Result, MessageType.None);
            GUILayout.Space(4);
        }
    }
}
