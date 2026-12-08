using System;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// What the Inspector shows while an Avi tool is active. Selecting it clears the scene selection and turns the
    /// Inspector into the tool's panel; leaving the Avi tools deselects it again, and selecting anything else leaves the
    /// Avi tools (see AviTool). With no Inspector open (a maximized
    /// Scene view), the panel gets its own Inspector, pinned full height to the Scene view's right edge.
    /// </summary>
    public sealed class AviPanelTarget : ScriptableObject
    {
        const float k_PopupWidth = 300f;
        const float k_TopOffset = 25f;
        const float k_BottomOffset = 15f;

        static AviPanelTarget s_Instance;
        static EditorWindow s_Popup;
        static Type s_InspectorType;
        static double s_NextPin;

        static AviPanelTarget Instance
        {
            get
            {
                if (s_Instance == null)
                {
                    s_Instance = CreateInstance<AviPanelTarget>();
                    s_Instance.name = "Avi Tools";
                    s_Instance.hideFlags = HideFlags.DontSave | HideFlags.HideInHierarchy;
                }
                return s_Instance;
            }
        }

        static Type InspectorType => s_InspectorType ??= typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow");

        public static bool IsShown => s_Instance != null && Selection.activeObject == s_Instance;

        [InitializeOnLoadMethod]
        static void Init()
        {
            ToolManager.activeToolChanged += () =>
            {
                if (AviTool.AnyActive) return;
                if (IsShown) Selection.activeObject = null;
                ClosePopup();
            };
            EditorApplication.update += KeepPinned;
            AssemblyReloadEvents.beforeAssemblyReload += ClosePopup;
        }

        /// <summary>Puts the panel in the Inspector, opening one if none is open.</summary>
        public static void Show()
        {
            if (!IsShown) Selection.activeObject = Instance;
            if (InspectorType == null || Resources.FindObjectsOfTypeAll(InspectorType).Length > 0) return;
            if (AviTool.PaintingActive && Maximized) return;   // the painting tools get no panel over a maximized Scene view
            s_Popup = (EditorWindow)CreateInstance(InspectorType);
            s_Popup.ShowUtility();
            Pin(true);
        }

        static void ClosePopup()
        {
            if (s_Popup != null) s_Popup.Close();
            s_Popup = null;
            s_ClosedByUser = false;
        }

        static bool s_ClosedByUser;

        static bool Maximized
        {
            get
            {
                var sv = SceneView.lastActiveSceneView;
                return sv != null && sv.maximized;
            }
        }

        static void KeepPinned()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < s_NextPin) return;
            s_NextPin = now + 0.2;
            if (s_Popup == null)
            {
                // Closed with its own close button: stay closed until the Scene view is restored.
                if (!ReferenceEquals(s_Popup, null)) { s_ClosedByUser = true; s_Popup = null; }
                var sv = SceneView.lastActiveSceneView;
                bool maximized = sv != null && sv.maximized;
                if (!maximized) { s_ClosedByUser = false; return; }
                // An Avi tool was already active when the Scene view was maximized: bring the panel along.
                if (!s_ClosedByUser && AviTool.AnyActive && !AviTool.PaintingActive && InspectorType != null && Resources.FindObjectsOfTypeAll(InspectorType).Length == 0)
                    Show();
                return;
            }
            // The layout came back with an Inspector of its own (the Scene view was restored): ours isn't needed.
            if (Resources.FindObjectsOfTypeAll(InspectorType).Length > 1) { ClosePopup(); return; }
            if (AviTool.PaintingActive && Maximized) { ClosePopup(); return; }
            Pin(false);
        }

        /// <summary>Full height along the right edge of the Scene view; only its width is the user's to change.</summary>
        static void Pin(bool first)
        {
            var sv = SceneView.lastActiveSceneView;
            if (s_Popup == null || sv == null) return;
            var area = sv.position;
            var current = s_Popup.position;
            float width = first ? k_PopupWidth : Mathf.Clamp(current.width, 200f, Mathf.Max(200f, area.width * 0.6f));
            // A utility window's frame (its own title row and border) sits outside the rect it is given: shifted so the
            // top lines up with the bottom of Unity's main toolbar (covering none of its buttons) and the bottom edge
            // with the bottom of the Scene view.
            var target = new Rect(area.xMax - width, area.y + k_TopOffset, width, area.height - k_TopOffset + k_BottomOffset);
            if (Vector2.Distance(current.position, target.position) < 1f && Vector2.Distance(current.size, target.size) < 1f) return;
            s_Popup.position = target;
        }
    }
}
