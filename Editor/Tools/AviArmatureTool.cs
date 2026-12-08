using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// Blender-style armature over the avatar: click a bone, rotate it with the handle (the root bone also moves).
    /// Bones of clothing and accessories show too, whether parented under the avatar's bones or joined by an
    /// Armature Link, and linked clothing follows the avatar bones it joins (see <see cref="PoseRig"/>).
    /// The pose lives on the real bones, so it stays when switching tools and is keyed while the Animation window records.
    /// </summary>
    public sealed class AviArmatureTool : AviTool
    {
        static readonly int s_Hash = "AviToolsBone".GetHashCode();

        protected override Texture2D Icon => Icons.Armature;
        protected override string Title => "Armature";

        static Material s_Mat;
        Mesh m_Mesh;
        readonly List<Vector3> m_Verts = new List<Vector3>();
        readonly List<Color32> m_Colors = new List<Color32>();
        readonly List<int> m_Idx = new List<int>();
        readonly List<Vector3> m_Lines = new List<Vector3>();
        readonly List<(PoseRig.Bone bone, float dist)> m_Order = new List<(PoseRig.Bone, float)>();
        readonly Dictionary<PoseRig.Bone, int> m_Ids = new Dictionary<PoseRig.Bone, int>();
        readonly Vector3[] m_Corners = new Vector3[6];
        Quaternion m_GlobalRot = Quaternion.identity;
        static Transform s_Selected;   // the bone being posed; kept apart from Unity's selection, which shows the panel
        bool m_Editing;

        static readonly int[] k_Faces = { 0, 2, 3, 0, 3, 4, 0, 4, 5, 0, 5, 2, 1, 3, 2, 1, 4, 3, 1, 5, 4, 1, 2, 5 };
        static readonly Color k_Bone = new Color(0.55f, 0.6f, 0.68f, 0.92f);
        static readonly Color k_Hot = new Color(0.85f, 0.9f, 1f, 0.95f);
        static readonly Color k_Selected = new Color(0.27f, 0.68f, 1f, 0.95f);

        public override void OnActivated()
        {
            base.OnActivated();
            PoseHistory.Begin();
        }

        public override void OnWillBeDeactivated()
        {
            if (m_Editing) { PoseHistory.Push(); m_Editing = false; }
            base.OnWillBeDeactivated();
        }

        void OnDisable()
        {
            if (m_Mesh != null) DestroyImmediate(m_Mesh);
        }

        static Material Mat
        {
            get
            {
                if (s_Mat == null) s_Mat = new Material(Shader.Find("Hidden/AviTools/Bones")) { hideFlags = HideFlags.HideAndDontSave };
                return s_Mat;
            }
        }

        public override void OnToolGUI(EditorWindow window)
        {
            if (!(window is SceneView sv)) return;
            var rig = PoseHistory.Rig;
            var e = Event.current;
            int clickId = TakeClicks(s_Hash);
            if (rig == null)
            {
                if (e.type == EventType.MouseDown && e.button == 0 && !e.alt) PickAvatarIfNone(e);
                return;
            }

            // One pickable control per bone.
            m_Ids.Clear();
            foreach (var b in rig.Bones)
            {
                if (b.t == null || b.hidden) continue;
                int id = GUIUtility.GetControlID(s_Hash, FocusType.Passive);
                m_Ids[b] = id;
                if (e.type == EventType.Layout || e.type == EventType.MouseMove)
                    HandleUtility.AddControl(id, Mathf.Max(0f, HandleUtility.DistanceToLine(rig.Head(b), rig.Tail(b)) - 4f));
            }

            rig.TryGet(s_Selected, out var selected);

            if (e.type == EventType.Repaint) DrawBones(rig, sv.camera, selected);
            if (e.type == EventType.MouseMove) sv.Repaint();

            if (selected != null && !selected.hidden) BoneHandle(rig, selected);

            // A handle drag just ended: that's one pose step.
            if (m_Editing && GUIUtility.hotControl == 0)
            {
                m_Editing = false;
                PoseHistory.Push();
            }

            if (e.type == EventType.MouseDown && e.button == 0 && !e.alt)
            {
                foreach (var kv in m_Ids)
                {
                    if (HandleUtility.nearestControl != kv.Value) continue;
                    s_Selected = kv.Key.t;
                    e.Use();
                    return;
                }
                if (HandleUtility.nearestControl == clickId && s_Selected != null)
                {
                    s_Selected = null;
                    e.Use();
                }
            }
        }

        void BoneHandle(PoseRig rig, PoseRig.Bone bone)
        {
            var t = bone.t;
            bool local = Tools.pivotRotation == PivotRotation.Local;
            if (GUIUtility.hotControl == 0) m_GlobalRot = Quaternion.identity;
            var handleRot = local ? t.rotation : m_GlobalRot;

            EditorGUI.BeginChangeCheck();
            var pos = t.position;
            var rot = handleRot;
            if (bone.parent == null) Handles.TransformHandle(ref pos, ref rot);
            else rot = Handles.RotationHandle(handleRot, pos);
            if (!EditorGUI.EndChangeCheck()) return;

            Undo.RecordObject(t, "Pose Bone");
            t.rotation = rot * Quaternion.Inverse(handleRot) * t.rotation;
            if (!local) m_GlobalRot = rot;
            if (bone.parent == null) t.position = pos;
            PrefabUtility.RecordPrefabInstancePropertyModifications(t);
            // Linked clothing follows the avatar bones it joins; a linked bone posed itself keeps its new place.
            if (bone.follow != null) rig.Bind(bone);
            rig.Follow();
            m_Editing = true;
        }

        void DrawBones(PoseRig rig, Camera cam, PoseRig.Bone selected)
        {
            var camPos = cam.transform.position;
            m_Order.Clear();
            foreach (var b in rig.Bones)
                if (b.t != null && !b.hidden) m_Order.Add((b, (b.t.position - camPos).sqrMagnitude));
            m_Order.Sort((x, y) => y.dist.CompareTo(x.dist));   // far to near

            m_Verts.Clear(); m_Colors.Clear(); m_Idx.Clear(); m_Lines.Clear();
            int hotId = GUIUtility.hotControl == 0 ? HandleUtility.nearestControl : 0;
            foreach (var (b, _) in m_Order)
            {
                var head = rig.Head(b);
                var tail = rig.Tail(b);
                var axis = tail - head;
                float len = axis.magnitude;
                if (len < 1e-5f) continue;
                var dir = axis / len;
                var side = Vector3.ProjectOnPlane(b.t.right, dir);
                if (side.sqrMagnitude < 1e-6f) side = Vector3.ProjectOnPlane(Vector3.up, dir);
                if (side.sqrMagnitude < 1e-6f) side = Vector3.ProjectOnPlane(Vector3.forward, dir);
                side.Normalize();
                var side2 = Vector3.Cross(dir, side);
                float rad = len * 0.1f;
                var c = head + dir * (len * 0.1f);
                m_Corners[0] = head; m_Corners[1] = tail;
                m_Corners[2] = c + side * rad; m_Corners[3] = c + side2 * rad;
                m_Corners[4] = c - side * rad; m_Corners[5] = c - side2 * rad;

                bool isSel = b == selected;
                bool isHot = !isSel && m_Ids.TryGetValue(b, out int id) && id == hotId;
                var col = isSel ? k_Selected : isHot ? k_Hot : k_Bone;

                for (int f = 0; f < 8; f++)
                {
                    var a0 = m_Corners[k_Faces[f * 3]];
                    var a1 = m_Corners[k_Faces[f * 3 + 1]];
                    var a2 = m_Corners[k_Faces[f * 3 + 2]];
                    var n = Vector3.Cross(a1 - a0, a2 - a0).normalized;
                    var fc = (a0 + a1 + a2) / 3f;
                    var outward = fc - (head + dir * Vector3.Dot(fc - head, dir));
                    if (Vector3.Dot(n, outward) < 0f) n = -n;
                    float facing = Mathf.Abs(cam.orthographic ? Vector3.Dot(n, -cam.transform.forward) : Vector3.Dot(n, (camPos - fc).normalized));
                    float shade = 0.5f + 0.5f * facing;
                    Color32 fcol = new Color(col.r * shade, col.g * shade, col.b * shade, col.a);
                    int v0 = m_Verts.Count;
                    m_Verts.Add(a0); m_Verts.Add(a1); m_Verts.Add(a2);
                    m_Colors.Add(fcol); m_Colors.Add(fcol); m_Colors.Add(fcol);
                    m_Idx.Add(v0); m_Idx.Add(v0 + 1); m_Idx.Add(v0 + 2);
                }
                for (int k = 2; k < 6; k++)
                {
                    int next = k == 5 ? 2 : k + 1;
                    m_Lines.Add(m_Corners[0]); m_Lines.Add(m_Corners[k]);
                    m_Lines.Add(m_Corners[k]); m_Lines.Add(m_Corners[1]);
                    m_Lines.Add(m_Corners[k]); m_Lines.Add(m_Corners[next]);
                }
            }
            if (m_Verts.Count == 0) return;

            if (m_Mesh == null) m_Mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
            m_Mesh.Clear();
            m_Mesh.SetVertices(m_Verts);
            m_Mesh.SetColors(m_Colors);
            m_Mesh.SetTriangles(m_Idx, 0, true);
            Mat.SetPass(0);
            Graphics.DrawMeshNow(m_Mesh, Matrix4x4.identity);

            var zTest = Handles.zTest;
            Handles.zTest = CompareFunction.Always;
            using (new Handles.DrawingScope(new Color(0.05f, 0.06f, 0.08f, 0.85f)))
                Handles.DrawLines(m_Lines.ToArray());
            Handles.zTest = zTest;
        }
    }
}
