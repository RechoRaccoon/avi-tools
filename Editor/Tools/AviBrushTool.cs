using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>A brush on the avatar in the Scene view: the Paint and Erase tools.</summary>
    public abstract class AviBrushTool : AviTool
    {
        static readonly int s_Hash = "AviToolsBrush".GetHashCode();

        protected abstract bool Erasing { get; }

        bool m_HasHover;
        MeshHit m_Hover;
        Vector2 m_LastMouse;

        public override void OnActivated()
        {
            PaintSettings.Erase = Erasing;
            base.OnActivated();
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
                    PaintSettings.Erase = Erasing;
                    GUIUtility.hotControl = id;
                    m_HasHover = RaycastClick(e.mousePosition, out m_Hover);
                    Strokes.Begin3D(sv.camera);
                    if (m_HasHover)
                    {
                        var mesh = AvatarSession.Meshes[m_Hover.mesh];
                        var mat = mesh.MaterialOf(mesh.SubmeshOf(m_Hover.triangle));
                        if (mat != null) PaintSession.ActiveMaterial = mat;
                        Strokes.Point3D(m_Hover.point);
                    }
                    m_LastMouse = e.mousePosition;
                    e.Use();
                    break;

                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id) break;
                    Drag(e.mousePosition);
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
                    if (m_HasHover) DrawCursor(m_Hover.point, m_Hover.normal);
                    break;
            }
        }

        /// <summary>
        /// Follows the pointer across the surface in steps of under half a brush, so a fast stroke hugs the model
        /// instead of cutting straight between two far apart points.
        /// </summary>
        void Drag(Vector2 mouse)
        {
            float stepPx = 4f;
            if (m_HasHover)
            {
                float px = PaintSettings.Size * 0.5f / Mathf.Max(HandleUtility.GetHandleSize(m_Hover.point), 1e-6f) * 80f;
                stepPx = Mathf.Max(stepPx, px * 0.5f);
            }
            int steps = Mathf.Clamp(Mathf.CeilToInt((mouse - m_LastMouse).magnitude / stepPx), 1, 64);
            for (int i = 1; i <= steps; i++)
            {
                m_HasHover = Raycast(Vector2.Lerp(m_LastMouse, mouse, (float)i / steps), out m_Hover);
                if (m_HasHover) Strokes.Point3D(m_Hover.point);
                else Strokes.Lift();
            }
            m_LastMouse = mouse;
        }

        /// <summary>[ and ] change the brush size.</summary>
        internal static bool BrushKeys(Event e)
        {
            if (e.keyCode == KeyCode.LeftBracket) { PaintSettings.Size /= 1.2f; return true; }
            if (e.keyCode == KeyCode.RightBracket) { PaintSettings.Size *= 1.2f; return true; }
            return false;
        }

        /// <summary>The brush lies on the surface under the pointer, at its real size there.</summary>
        static void DrawCursor(Vector3 p, Vector3 n)
        {
            float r = PaintSettings.Size * 0.5f;
            var c = PaintSettings.Erase ? Color.white : PaintSettings.Color;
            p += n * (r * 0.02f);
            using (new Handles.DrawingScope(new Color(c.r, c.g, c.b, 0.12f)))
                Handles.DrawSolidDisc(p, n, r);
            using (new Handles.DrawingScope(new Color(0f, 0f, 0f, 0.6f)))
                Handles.DrawWireDisc(p, n, r * 1.04f, 2.5f);
            using (new Handles.DrawingScope(new Color(c.r, c.g, c.b, 1f)))
            {
                Handles.DrawWireDisc(p, n, r, 1.5f);
                if (PaintSettings.Hardness < 0.95f) Handles.DrawWireDisc(p, n, r * Mathf.Max(PaintSettings.Hardness, 0.05f), 1f);
            }
        }
    }
}
