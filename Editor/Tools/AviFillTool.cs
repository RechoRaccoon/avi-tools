using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>Fill a connected part of the avatar with the brush color.</summary>
    public sealed class AviFillTool : AviTool
    {
        static readonly int s_Hash = "AviToolsFill".GetHashCode();

        protected override Texture2D Icon => Icons.Fill;
        protected override string Title => "Fill";

        public override void OnActivated()
        {
            PaintSettings.Erase = false;
            base.OnActivated();
        }

        public override void OnWillBeDeactivated()
        {
            SceneOverlay.ClearHover();
            base.OnWillBeDeactivated();
        }

        public override void OnToolGUI(EditorWindow window)
        {
            if (!(window is SceneView)) return;
            var e = Event.current;
            int id = TakeClicks(s_Hash);

            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseMove:
                    if (Raycast(e.mousePosition, out var hover))
                    {
                        SceneOverlay.HoverRemoves = false;
                        SceneOverlay.SetHover(AvatarSession.Meshes[hover.mesh], hover.triangle);
                    }
                    else SceneOverlay.ClearHover();
                    break;

                case EventType.MouseDown:
                    if (e.button != 0 || e.alt) break;
                    if (PickAvatarIfNone(e)) break;
                    if (RaycastClick(e.mousePosition, out var hit))
                    {
                        var mesh = AvatarSession.Meshes[hit.mesh];
                        var mat = mesh.MaterialOf(mesh.SubmeshOf(hit.triangle));
                        if (mat != null) PaintSession.ActiveMaterial = mat;
                        PaintSettings.Erase = false;
                        Strokes.FillIsland(hit);
                    }
                    e.Use();
                    break;
            }
        }
    }
}
