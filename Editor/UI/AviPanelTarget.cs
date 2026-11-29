using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// What the Inspector shows while an Avi tool is active. Selecting it clears the scene selection and turns the
    /// Inspector into the tool's panel; leaving the Avi tools deselects it again.
    /// </summary>
    public sealed class AviPanelTarget : ScriptableObject
    {
        static AviPanelTarget s_Instance;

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

        public static bool IsShown => s_Instance != null && Selection.activeObject == s_Instance;

        [InitializeOnLoadMethod]
        static void Init()
        {
            ToolManager.activeToolChanged += () =>
            {
                if (!AviTool.AnyActive && IsShown) Selection.activeObject = null;
            };
        }

        /// <summary>Puts the panel in the Inspector, opening an Inspector if none is open.</summary>
        public static void Show()
        {
            if (!IsShown) Selection.activeObject = Instance;
            var inspectorType = typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow");
            if (inspectorType != null && Resources.FindObjectsOfTypeAll(inspectorType).Length == 0)
                EditorWindow.GetWindow(inspectorType);
        }
    }
}
