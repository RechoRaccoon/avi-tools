using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// While a painting tool is active, dragging with the right mouse button orbits the Scene view camera around the
    /// avatar (around the point under the pointer when it starts on the model) instead of turning the camera in place,
    /// and middle-dragging pans. Runs before the Scene view handles input, so the tools' clicks never block it.
    /// </summary>
    [InitializeOnLoad]
    static class CameraOrbit
    {
        static readonly int s_Hash = "AviToolsOrbit".GetHashCode();
        const float k_Speed = 0.35f;

        static bool s_Orbiting, s_Panning;
        static Vector3 s_Pivot;
        static float s_PanDepth;

        static CameraOrbit()
        {
            SceneView.beforeSceneGui += OnBeforeSceneGui;
        }

        static void OnBeforeSceneGui(SceneView sv)
        {
            var e = Event.current;
            int id = GUIUtility.GetControlID(s_Hash, FocusType.Passive);
            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown:
                    if (!AviTool.PaintingActive || GUIUtility.hotControl != 0) break;
                    if (e.button == 2)
                    {
                        s_PanDepth = DepthAt(e.mousePosition, sv);
                        s_Panning = true;
                    }
                    else if (e.button == 1 && !e.alt && !sv.in2DMode && AvatarSession.Avatar != null)
                    {
                        s_Pivot = PivotAt(e.mousePosition, sv);
                        s_Orbiting = true;
                    }
                    else break;
                    GUIUtility.hotControl = id;
                    e.Use();
                    break;

                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id) break;
                    if (s_Orbiting) Orbit(sv, e.delta);
                    else if (s_Panning) Pan(sv, e.delta);
                    e.Use();
                    break;

                case EventType.MouseUp:
                    if (GUIUtility.hotControl != id) break;
                    if (!(s_Orbiting && e.button == 1) && !(s_Panning && e.button == 2)) break;
                    s_Orbiting = s_Panning = false;
                    GUIUtility.hotControl = 0;
                    e.Use();
                    break;
            }
        }

        /// <summary>The model point under the pointer, else the middle of the avatar.</summary>
        static Vector3 PivotAt(Vector2 mouse, SceneView sv)
        {
            if (AvatarSession.Raycast(HandleUtility.GUIPointToWorldRay(mouse), out var hit)) return hit.point;
            bool any = false;
            var b = new Bounds();
            foreach (var m in AvatarSession.Meshes)
            {
                if (!m.Pickable) continue;
                if (!any) { b = m.Renderer.bounds; any = true; }
                else b.Encapsulate(m.Renderer.bounds);
            }
            return any ? b.center : sv.pivot;
        }

        /// <summary>How far in front of the camera the model is under the pointer (else its middle).</summary>
        static float DepthAt(Vector2 mouse, SceneView sv)
        {
            var t = sv.camera.transform;
            float d = Vector3.Dot(PivotAt(mouse, sv) - t.position, t.forward);
            return d > 0.01f ? d : sv.cameraDistance;
        }

        /// <summary>
        /// Middle-drag, like the legacy painter: the camera slides sideways so the point grabbed on the model stays
        /// under the pointer.
        /// </summary>
        static void Pan(SceneView sv, Vector2 delta)
        {
            var cam = sv.camera;
            float height = Mathf.Max(1f, sv.position.height);
            float perPoint = cam.orthographic
                ? 2f * cam.orthographicSize / height
                : 2f * s_PanDepth * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / height;
            var rot = sv.rotation;
            sv.pivot += (rot * Vector3.left * delta.x + rot * Vector3.up * delta.y) * perPoint;
            sv.Repaint();
        }

        static void Orbit(SceneView sv, Vector2 delta)
        {
            var camPos = sv.camera.transform.position;
            var rot = sv.rotation;

            var yaw = Quaternion.AngleAxis(delta.x * k_Speed, Vector3.up);
            camPos = s_Pivot + yaw * (camPos - s_Pivot);
            rot = yaw * rot;

            var right = rot * Vector3.right;
            var pitch = Quaternion.AngleAxis(delta.y * k_Speed, right);
            var fwd = pitch * rot * Vector3.forward;
            if (Mathf.Abs(Vector3.Dot(fwd, Vector3.up)) < 0.9998f)   // stop just short of straight up or down
            {
                camPos = s_Pivot + pitch * (camPos - s_Pivot);
                rot = pitch * rot;
            }

            // The Scene view camera sits cameraDistance behind its pivot; keep that distance so only the view moves.
            sv.rotation = rot;
            sv.pivot = camPos + rot * Vector3.forward * sv.cameraDistance;
            sv.Repaint();
        }
    }
}
