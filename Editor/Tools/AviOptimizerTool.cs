using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Optimizer: the avatar's upload size, its VRChat performance stats against the Quest (or PC) limits, and every
    /// PhysBone with a remove button, all in the panel. A click in the Scene view picks which avatar to look at.
    /// </summary>
    public sealed class AviOptimizerTool : AviTool
    {
        static readonly int s_Hash = "AviToolsOptimizer".GetHashCode();

        protected override Texture2D Icon => Icons.Optimizer;
        protected override string Title => "Optimizer";

        public override void OnToolGUI(EditorWindow window)
        {
            if (!(window is SceneView)) return;
            var e = Event.current;
            int id = TakeClicks(s_Hash);
            if (e.GetTypeForControl(id) == EventType.MouseDown && e.button == 0 && !e.alt)
            {
                var go = HandleUtility.PickGameObject(e.mousePosition, false);
                if (go != null) AvatarSession.SetAvatarFrom(go.transform);
                e.Use();
            }
        }
    }
}
