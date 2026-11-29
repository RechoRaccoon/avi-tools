using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Select whole connected parts of the avatar, like Blender's "select linked" (L). A click selects only the part
    /// under it (dragging adds the parts it crosses); Shift+click adds a part, or removes it when already selected. L / Shift+L select / deselect the part under the
    /// pointer. Everything else is dimmed and painting stays inside the selection.
    /// </summary>
    public sealed class AviPolygonTool : AviTool
    {
        static readonly int s_Hash = "AviToolsPolygon".GetHashCode();

        protected override Texture2D Icon => Icons.Polygon;
        protected override string Title => "Select Polygons";

        bool m_DragSelects;
        readonly HashSet<(AvatarMesh, int)> m_Dragged = new HashSet<(AvatarMesh, int)>();

        public override void OnWillBeDeactivated()
        {
            PolySelection.EndGroup();
            PolygonEdit.EndReveal();
            SceneOverlay.ClearHover();
            base.OnWillBeDeactivated();
        }

        public override void OnToolGUI(EditorWindow window)
        {
            if (!(window is SceneView)) return;
            var e = Event.current;
            PolygonTransform.OnSceneGUI();
            int id = TakeClicks(s_Hash);

            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseMove:
                    UpdateHover(e.mousePosition);
                    break;

                case EventType.MouseDown:
                    if (e.button != 0 || e.alt) break;
                    if (PickAvatarIfNone(e)) break;
                    if (RaycastClick(e.mousePosition, out var hit))
                    {
                        var mesh = AvatarSession.Meshes[hit.mesh];
                        m_Dragged.Clear();
                        PolySelection.BeginGroup();
                        if (e.shift)
                        {
                            // Shift: add the part, or take it away when it is already selected.
                            m_DragSelects = !PolySelection.IsSelected(mesh, hit.triangle);
                        }
                        else
                        {
                            // A plain click selects only this part.
                            m_DragSelects = true;
                            PolySelection.Clear();
                        }
                        GUIUtility.hotControl = id;
                        SceneOverlay.ClearHover();
                        Apply(mesh, hit.triangle);
                    }
                    else PolySelection.Clear();   // a click on empty space deselects everything
                    e.Use();
                    break;

                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id) break;
                    if (Raycast(e.mousePosition, out var over)) Apply(AvatarSession.Meshes[over.mesh], over.triangle);
                    e.Use();
                    break;

                case EventType.MouseUp:
                    if (GUIUtility.hotControl != id) break;
                    GUIUtility.hotControl = 0;
                    PolySelection.EndGroup();
                    UpdateHover(e.mousePosition);
                    e.Use();
                    break;

                case EventType.KeyDown:
                    if (e.keyCode == KeyCode.L && !e.control && !e.command && !e.alt)
                    {
                        if (Raycast(e.mousePosition, out var under))
                        {
                            PolySelection.SetIsland(AvatarSession.Meshes[under.mesh], under.triangle, !e.shift);
                            UpdateHover(e.mousePosition);
                        }
                        e.Use();
                    }
                    break;
            }
        }

        void Apply(AvatarMesh mesh, int triangle)
        {
            // Show the clicked part's material in the texture view, as painting does.
            var mat = mesh.MaterialOf(mesh.SubmeshOf(triangle));
            if (mat != null && mat != PaintSession.ActiveMaterial) PaintSession.ActiveMaterial = mat;
            if (!m_Dragged.Add((mesh, mesh.Islands[triangle]))) return;
            if (PolySelection.IsSelected(mesh, triangle) == m_DragSelects) return;
            PolySelection.SetIsland(mesh, triangle, m_DragSelects);
        }

        /// <summary>
        /// Highlights the unselected part under the pointer. Selected parts get no highlight, so clicking a part (or
        /// taking it out of the selection) changes its shade once instead of flashing through a hover color.
        /// </summary>
        static void UpdateHover(Vector2 point)
        {
            if (GUIUtility.hotControl == 0 && Raycast(point, out var hover))
            {
                var mesh = AvatarSession.Meshes[hover.mesh];
                if (PolySelection.IsSelected(mesh, hover.triangle)) { SceneOverlay.ClearHover(); return; }
                SceneOverlay.HoverRemoves = false;
                SceneOverlay.SetHover(mesh, hover.triangle);
            }
            else SceneOverlay.ClearHover();
        }
    }
}
