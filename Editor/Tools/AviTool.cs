using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;

namespace AviTools
{
    /// <summary>Shared behaviour of the Avi tools: icon, avatar tracking, and owning left-clicks in the Scene view.</summary>
    public abstract class AviTool : EditorTool
    {
        GUIContent m_Icon;

        protected abstract Texture2D Icon { get; }
        protected abstract string Title { get; }

        public override GUIContent toolbarIcon
        {
            get
            {
                if (m_Icon == null || m_Icon.image == null)
                    m_Icon = Icon != null ? new GUIContent(Icon, Title) : new GUIContent(Title.Substring(0, 1), Title);
                return m_Icon;
            }
        }

        /// <summary>True while any Avi tool is the active Scene view tool.</summary>
        public static bool AnyActive => ToolManager.activeToolType != null && typeof(AviTool).IsAssignableFrom(ToolManager.activeToolType);

        public static bool IsActive<T>() where T : AviTool => ToolManager.activeToolType == typeof(T);

        /// <summary>True while Paint, Erase, Fill or Select Polygons is the active tool.</summary>
        public static bool PaintingActive
        {
            get
            {
                var t = ToolManager.activeToolType;
                return t != null && (typeof(AviBrushTool).IsAssignableFrom(t) || t == typeof(AviFillTool) || t == typeof(AviPolygonTool));
            }
        }

        public override void OnActivated()
        {
            AvatarSession.SetAvatarFromSelection();
            AviPanelTarget.Show();
            if (this is AviBrushTool || this is AviFillTool || this is AviPolygonTool)
                EditorApplication.delayCall += TextureView.OpenBesideScene;
            Selection.selectionChanged += OnSelectionChanged;
            SceneView.RepaintAll();
        }

        public override void OnWillBeDeactivated()
        {
            Selection.selectionChanged -= OnSelectionChanged;
            SceneView.RepaintAll();
        }

        /// <summary>
        /// Something else was selected, so the Inspector no longer shows the Avi panel: the Avi tool button lets go too,
        /// going back to the tool used before it (Move when that was an Avi tool as well).
        /// </summary>
        static void OnSelectionChanged()
        {
            if (AviPanelTarget.IsShown) return;
            EditorApplication.delayCall += () =>
            {
                if (!AnyActive || AviPanelTarget.IsShown) return;
                ToolManager.RestorePreviousPersistentTool();
                if (AnyActive) Tools.current = Tool.Move;
            };
        }

        /// <summary>Makes left-clicks ours instead of Unity's object picking. Returns this frame's control id.</summary>
        protected static int TakeClicks(int hash)
        {
            int id = GUIUtility.GetControlID(hash, FocusType.Passive);
            if (Event.current.type == EventType.Layout) HandleUtility.AddDefaultControl(id);
            return id;
        }

        /// <summary>With no avatar yet, a click picks the avatar under the pointer. Returns true when it handled the click.</summary>
        protected static bool PickAvatarIfNone(Event e)
        {
            if (AvatarSession.Avatar != null) return false;
            var go = HandleUtility.PickGameObject(e.mousePosition, false);
            if (go != null) AvatarSession.SetAvatarFrom(go.transform);
            e.Use();
            return true;
        }

        protected static bool Raycast(Vector2 guiPoint, out MeshHit hit) =>
            AvatarSession.Raycast(HandleUtility.GUIPointToWorldRay(guiPoint), out hit);

        /// <summary>
        /// A ray cast for a click: when it misses but Unity sees a renderer of the avatar under the pointer, the
        /// avatar's renderers are read again (something was added or swapped unnoticed) and the cast is retried.
        /// </summary>
        protected static bool RaycastClick(Vector2 guiPoint, out MeshHit hit)
        {
            if (Raycast(guiPoint, out hit)) return true;
            var avatar = AvatarSession.Avatar;
            var go = avatar != null ? HandleUtility.PickGameObject(guiPoint, false) : null;
            if (go == null || !go.transform.IsChildOf(avatar)) return false;
            AvatarSession.MarkDirty();
            return Raycast(guiPoint, out hit);
        }
    }
}
