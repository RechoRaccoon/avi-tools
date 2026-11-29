using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>Paint straight onto the avatar in the Scene view.</summary>
    public sealed class AviPaintTool : AviTool
    {
        static readonly int s_Hash = "AviToolsPaint".GetHashCode();

        protected override Texture2D Icon => Icons.Paint;
        protected override string Title => "Paint";

        bool m_HasHover;
        MeshHit m_Hover;

        public override void OnActivated()
        {
            base.OnActivated();
            TextureView.OpenFor(this);
        }

        public override void OnWillBeDeactivated()
        {
            Strokes.End();
            base.OnWillBeDeactivated();
        }

        public override void OnToolGUI(EditorWindow window)
        {
            if (!(window is SceneView sv)) return;
            var e = Event.current;
            int id = TakeClicks(s_Hash);

            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseMove:
                    m_HasHover = Raycast(e.mousePosition, out m_Hover);
                    sv.Repaint();
                    break;

                case EventType.MouseDown:
                    if (e.button != 0 || e.alt) break;
                    if (PickAvatarIfNone(e)) break;
                    GUIUtility.hotControl = id;
                    Strokes.Begin3D(sv.camera);
                    m_HasHover = Raycast(e.mousePosition, out m_Hover);
                    if (m_HasHover)
                    {
                        var mesh = AvatarSession.Meshes[m_Hover.mesh];
                        var mat = mesh.MaterialOf(mesh.SubmeshOf(m_Hover.triangle));
                        if (mat != null) PaintSession.ActiveMaterial = mat;
                        Strokes.Point3D(m_Hover.point);
                    }
                    e.Use();
                    break;

                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id) break;
                    m_HasHover = Raycast(e.mousePosition, out m_Hover);
                    if (m_HasHover) Strokes.Point3D(m_Hover.point);
                    else Strokes.Lift();
                    e.Use();
                    break;

                case EventType.MouseUp:
                    if (GUIUtility.hotControl != id || e.button != 0) break;
                    GUIUtility.hotControl = 0;
                    Strokes.End();
                    e.Use();
                    break;

                case EventType.KeyDown:
                    if (BrushKeys(e)) { e.Use(); sv.Repaint(); }
                    break;

                case EventType.Repaint:
                    if (m_HasHover) DrawCursor(sv.camera, m_Hover.point);
                    break;
            }
        }

        /// <summary>[ and ] change the brush size.</summary>
        internal static bool BrushKeys(Event e)
        {
            if (e.keyCode == KeyCode.LeftBracket) { PaintSettings.Size /= 1.2f; return true; }
            if (e.keyCode == KeyCode.RightBracket) { PaintSettings.Size *= 1.2f; return true; }
            return false;
        }

        static void DrawCursor(Camera cam, Vector3 p)
        {
            var toCam = cam.orthographic ? -cam.transform.forward : (cam.transform.position - p).normalized;
            float r = PaintSettings.Size * 0.5f;
            var c = PaintSettings.Erase ? Color.white : PaintSettings.Color;
            using (new Handles.DrawingScope(new Color(0f, 0f, 0f, 0.6f)))
                Handles.DrawWireDisc(p, toCam, r * 1.04f, 2.5f);
            using (new Handles.DrawingScope(new Color(c.r, c.g, c.b, 1f)))
            {
                Handles.DrawWireDisc(p, toCam, r, 1.5f);
                if (PaintSettings.Hardness < 0.95f) Handles.DrawWireDisc(p, toCam, r * Mathf.Max(PaintSettings.Hardness, 0.05f), 1f);
            }
        }
    }
}
