using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Moves, rotates and scales the selected polygons with Unity's Transform handle. The first drag swaps in an
    /// editable copy of the mesh (the original asset is never touched); every drag is one step of Unity's undo (through
    /// <see cref="PolygonTransformProxy"/>, since Unity's undo doesn't keep mesh vertices) and of the selection panel's history.
    /// </summary>
    [InitializeOnLoad]
    public static class PolygonTransform
    {
        public static bool Active { get; private set; }
        public static event Action Changed;

        sealed class Edit
        {
            public Renderer renderer;
            public Mesh mesh;
            public int[] verts;                    // the vertices of the selected polygons
            public sbyte[] side;                   // per selected vertex: -1 left, 1 right, 0 middle
            public Vector3[] world;                // their world positions when the drag started
            public Matrix4x4[] skin, inverse;      // mesh space to world space, per vertex, and back
            public Vector3[] v0, n0, v1, n1;
            public Vector4[] t0, t1;
        }

        static readonly List<Edit> s_Edits = new List<Edit>();

        // Finished drags, oldest first. Unity's undo moves the proxy's step number; the meshes follow it.
        sealed class Done { public int serial; public List<Edit> edits; }
        static readonly List<Done> s_Done = new List<Done>();
        static int s_Applied;
        static int s_NextSerial = 1;
        static PolygonTransformProxy s_Proxy;

        static PolygonTransformProxy Proxy
        {
            get
            {
                if (s_Proxy == null)
                {
                    s_Proxy = ScriptableObject.CreateInstance<PolygonTransformProxy>();
                    s_Proxy.hideFlags = HideFlags.HideAndDontSave;
                }
                return s_Proxy;
            }
        }
        static bool s_Dragging;
        static int s_Group;
        static Vector3 s_StartPos, s_Pos, s_Scale = Vector3.one;
        static Quaternion s_StartRot = Quaternion.identity, s_Rot = Quaternion.identity;
        static bool s_HasPivot;
        static int s_PivotSel = -1, s_PivotGeo = -1;
        static Vector3 s_Pivot;

        // Parts on the avatar's left (-X) and right (+X) side, for the mirrored spread and per-side axis scaling.
        const float k_SideEps = 0.002f;
        static readonly Dictionary<(AvatarMesh, int), sbyte> s_IslandSide = new Dictionary<(AvatarMesh, int), sbyte>();
        static bool s_Pair;
        static readonly Vector3[] s_SidePivot = new Vector3[2];
        static Vector3 s_Out = Vector3.right;
        static Vector3 s_AxisScale = Vector3.one;
        static float s_Spread;

        static PolygonTransform()
        {
            PolySelection.Changed += () => { if (Active && !s_Dragging && !PolySelection.HasSelection) Stop(); };
            AvatarSession.AvatarChanged += Stop;
            ToolManager.activeToolChanged += () => { if (ToolManager.activeToolType != typeof(AviPolygonTool)) Stop(); };
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            AvatarSession.AvatarChanged += () => { s_Done.Clear(); s_Applied = 0; };
            Undo.undoRedoPerformed += () => { if (s_Proxy != null && !s_Dragging) Sync(s_Proxy.step); };
        }

        public static void Toggle()
        {
            if (Active) { Stop(); return; }
            if (!PolySelection.HasSelection) return;
            Active = true;
            s_PivotSel = -1;
            Changed?.Invoke();
            SceneView.RepaintAll();
        }

        public static void Stop()
        {
            if (!Active) return;
            if (s_Dragging) EndDrag();
            Active = false;
            Changed?.Invoke();
            SceneView.RepaintAll();
        }

        /// <summary>Draws the handle. Runs before the polygon tool's own clicks, so grabbing the handle wins.</summary>
        public static void OnSceneGUI()
        {
            if (!Active || AvatarSession.Avatar == null) return;
            var e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape && !s_Dragging) { Stop(); e.Use(); return; }

            if (!s_Dragging)
            {
                if (s_PivotSel != PolySelection.Version || s_PivotGeo != AvatarSession.GeometryVersion) FindPivot();
                if (!s_HasPivot) return;
                s_Pos = s_Pivot;
                s_Rot = Tools.pivotRotation == PivotRotation.Local ? AvatarSession.Avatar.rotation : Quaternion.identity;
                s_Scale = Vector3.one;
                s_AxisScale = Vector3.one;
                s_Spread = 0f;
            }

            var pos = s_Pos;
            var rot = s_Rot;
            var scale = s_Scale;
            EditorGUI.BeginChangeCheck();
            Handles.TransformHandle(ref pos, ref rot, ref scale);
            if (EditorGUI.EndChangeCheck() && Begin())
            {
                s_Pos = pos;
                s_Rot = rot;
                s_Scale = scale;
                ApplyDrag();
            }

            AxisScaleHandles();
            if (s_Pair) SpreadHandles();
            if (s_Dragging && GUIUtility.hotControl == 0) EndDrag();
        }

        static bool Begin()
        {
            if (!s_Dragging) BeginDrag();
            return s_Dragging;
        }

        static readonly Color k_Spread = new Color(0.35f, 0.85f, 0.85f, 1f);

        /// <summary>Small cubes on the negative axes: drag one to scale the selection along that axis only.</summary>
        static void AxisScaleHandles()
        {
            var at = s_Pos;
            var rot = s_Rot;
            float size = HandleUtility.GetHandleSize(at) * 0.7f;
            var axes = new[] { Vector3.right, Vector3.up, Vector3.forward };
            var colors = new[] { Handles.xAxisColor, Handles.yAxisColor, Handles.zAxisColor };
            for (int a = 0; a < 3; a++)
            {
                var dir = rot * -axes[a];
                using (new Handles.DrawingScope(colors[a]))
                {
                    EditorGUI.BeginChangeCheck();
                    float v = Handles.ScaleSlider(s_AxisScale[a], at, dir, Quaternion.LookRotation(dir), size, EditorSnapSettings.scale);
                    if (EditorGUI.EndChangeCheck() && Begin())
                    {
                        s_AxisScale[a] = v;
                        ApplyDrag();
                    }
                }
            }
        }

        /// <summary>
        /// With parts selected on both sides of the avatar (both ears, both hands), an arrow on each side pushes them
        /// apart or pulls them together, mirrored across the avatar's center.
        /// </summary>
        static void SpreadHandles()
        {
            using (new Handles.DrawingScope(new Color(k_Spread.r, k_Spread.g, k_Spread.b, 0.5f)))
                Handles.DrawDottedLine(s_SidePivot[0] - s_Out * s_Spread, s_SidePivot[1] + s_Out * s_Spread, 3f);
            for (int i = 0; i < 2; i++)
            {
                var outward = i == 0 ? -s_Out : s_Out;
                var at = s_SidePivot[i] + outward * s_Spread;
                float size = HandleUtility.GetHandleSize(at) * 0.6f;
                using (new Handles.DrawingScope(k_Spread))
                {
                    EditorGUI.BeginChangeCheck();
                    var moved = Handles.Slider(at, outward, size, Handles.ArrowHandleCap, EditorSnapSettings.move.x);
                    if (EditorGUI.EndChangeCheck() && Begin())
                    {
                        s_Spread = Vector3.Dot(moved - s_SidePivot[i], outward);
                        ApplyDrag();
                    }
                }
            }
        }

        static void FindPivot()
        {
            s_PivotSel = PolySelection.Version;
            s_PivotGeo = AvatarSession.GeometryVersion;
            s_HasPivot = false;
            s_IslandSide.Clear();
            var avatar = AvatarSession.Avatar;
            var b = new Bounds();
            var side = new Bounds[2];
            var hasSide = new bool[2];
            var islands = new Dictionary<int, (Vector3 sum, int n)>();
            foreach (var m in AvatarSession.Meshes)
            {
                var mask = PolySelection.MaskOf(m);
                if (mask == null || m.WorldVertices.Length == 0) continue;
                var ids = m.Islands;
                islands.Clear();
                for (int t = 0; t < mask.Length; t++)
                {
                    if (mask[t] == 0) continue;
                    var sum = Vector3.zero;
                    for (int k = 0; k < 3; k++)
                    {
                        var p = m.WorldVertices[m.Triangles[t * 3 + k]];
                        sum += p;
                        if (!s_HasPivot) { b = new Bounds(p, Vector3.zero); s_HasPivot = true; }
                        else b.Encapsulate(p);
                    }
                    islands.TryGetValue(ids[t], out var acc);
                    islands[ids[t]] = (acc.sum + sum, acc.n + 3);
                }
                foreach (var kv in islands)
                {
                    var c = kv.Value.sum / kv.Value.n;
                    float x = avatar != null ? avatar.InverseTransformPoint(c).x : c.x;
                    sbyte s = x > k_SideEps ? (sbyte)1 : x < -k_SideEps ? (sbyte)-1 : (sbyte)0;
                    s_IslandSide[(m, kv.Key)] = s;
                }
                // Each side's pivot is the middle of its parts, not of single islands.
                for (int t = 0; t < mask.Length; t++)
                {
                    if (mask[t] == 0) continue;
                    sbyte s = s_IslandSide[(m, ids[t])];
                    if (s == 0) continue;
                    int i = s < 0 ? 0 : 1;
                    for (int k = 0; k < 3; k++)
                    {
                        var p = m.WorldVertices[m.Triangles[t * 3 + k]];
                        if (!hasSide[i]) { side[i] = new Bounds(p, Vector3.zero); hasSide[i] = true; }
                        else side[i].Encapsulate(p);
                    }
                }
            }
            s_Pivot = b.center;
            s_Pair = hasSide[0] && hasSide[1];
            s_SidePivot[0] = side[0].center;
            s_SidePivot[1] = side[1].center;
            s_Out = avatar != null ? avatar.TransformDirection(Vector3.right).normalized : Vector3.right;
        }

        // ------------------------------------------------------------------ dragging

        static void BeginDrag()
        {
            var avatar = AvatarSession.Avatar;
            if (avatar == null) return;
            Undo.IncrementCurrentGroup();
            s_Group = Undo.GetCurrentGroup();
            s_Edits.Clear();
            bool swapped = false;
            foreach (var m in new List<AvatarMesh>(AvatarSession.Meshes))
            {
                var mask = PolySelection.MaskOf(m);
                if (mask == null || m.Renderer == null || m.WorldVertices.Length != m.SourceMesh.vertexCount) continue;
                var used = new bool[m.SourceMesh.vertexCount];
                var vertSide = new sbyte[used.Length];
                int count = 0;
                for (int t = 0; t < mask.Length; t++)
                {
                    if (mask[t] == 0) continue;
                    s_IslandSide.TryGetValue((m, m.Islands[t]), out var s);
                    for (int k = 0; k < 3; k++)
                    {
                        int v = m.Triangles[t * 3 + k];
                        if (!used[v]) { used[v] = true; count++; }
                        if (s != 0) vertSide[v] = s;
                    }
                }
                if (count == 0) continue;

                var mesh = Editable(m, avatar, ref swapped);
                var edit = new Edit
                {
                    renderer = m.Renderer,
                    mesh = mesh,
                    verts = new int[count],
                    side = new sbyte[count],
                    world = new Vector3[count],
                    v0 = mesh.vertices,
                    n0 = mesh.normals,
                    t0 = mesh.tangents,
                };
                for (int v = 0, i = 0; v < used.Length; v++)
                {
                    if (!used[v]) continue;
                    edit.verts[i] = v;
                    edit.side[i] = s_Pair ? vertSide[v] : (sbyte)0;
                    edit.world[i] = m.WorldVertices[v];
                    i++;
                }
                SkinMatrices(m, mesh, edit);
                edit.v1 = (Vector3[])edit.v0.Clone();
                edit.n1 = (Vector3[])edit.n0.Clone();
                edit.t1 = (Vector4[])edit.t0.Clone();
                s_Edits.Add(edit);
            }
            if (s_Edits.Count == 0) return;
            if (swapped) AssetDatabase.SaveAssets();
            s_StartPos = s_Pos;
            s_StartRot = s_Rot;
            s_Dragging = true;
        }

        /// <summary>The mesh to edit: an earlier Avi Tools copy as it is, otherwise a new copy swapped onto the renderer.</summary>
        static Mesh Editable(AvatarMesh m, Transform avatar, ref bool swapped)
        {
            var src = m.SourceMesh;
            string path = AssetDatabase.GetAssetPath(src);
            if (path.StartsWith(PolygonEdit.k_Root + "/") && path.EndsWith(".asset")) return src;
            var copy = UnityEngine.Object.Instantiate(src);
            copy.name = src.name;
            string dir = ProjectIO.EnsureFolder(PolygonEdit.k_Root + "/" + ProjectIO.Safe(avatar.name) + "/Meshes");
            AssetDatabase.CreateAsset(copy, AssetDatabase.GenerateUniqueAssetPath(dir + "/" + ProjectIO.Safe(src.name + "_Edited") + ".asset"));
            MeshFilter filter = null;
            if (m.Skinned == null) m.Renderer.TryGetComponent(out filter);
            PolygonEdit.Apply(m.Renderer, filter, copy, PolygonEdit.Weights(m.Skinned), "Transform Polygons");
            AvatarSession.MarkDirty();
            swapped = true;
            return copy;
        }

        /// <summary>Per selected vertex, the matrix that carries it from mesh space to where it is drawn, and its inverse.</summary>
        static void SkinMatrices(AvatarMesh m, Mesh mesh, Edit edit)
        {
            int n = edit.verts.Length;
            edit.skin = new Matrix4x4[n];
            edit.inverse = new Matrix4x4[n];
            var fallback = m.Renderer.localToWorldMatrix;
            var smr = m.Skinned;
            var bones = smr != null ? smr.bones : null;
            var bind = mesh.bindposes;
            if (bones == null || bones.Length == 0 || bind.Length == 0)
            {
                var inv = fallback.inverse;
                for (int i = 0; i < n; i++) { edit.skin[i] = fallback; edit.inverse[i] = inv; }
                return;
            }

            var boneMats = new Matrix4x4[bones.Length];
            for (int b = 0; b < bones.Length; b++)
                boneMats[b] = bones[b] != null && b < bind.Length ? bones[b].localToWorldMatrix * bind[b] : fallback;
            var perVertex = mesh.GetBonesPerVertex();
            var weights = mesh.GetAllBoneWeights();
            var start = new int[perVertex.Length + 1];
            for (int v = 0; v < perVertex.Length; v++) start[v + 1] = start[v] + perVertex[v];

            for (int i = 0; i < n; i++)
            {
                int v = edit.verts[i];
                var sum = new Matrix4x4();
                float total = 0f;
                if (v < perVertex.Length)
                {
                    for (int w = start[v]; w < start[v + 1]; w++)
                    {
                        var bw = weights[w];
                        if (bw.boneIndex < 0 || bw.boneIndex >= boneMats.Length) continue;
                        var bm = boneMats[bw.boneIndex];
                        for (int c = 0; c < 16; c++) sum[c] += bm[c] * bw.weight;
                        total += bw.weight;
                    }
                }
                if (total <= 0f) sum = fallback;
                edit.skin[i] = sum;
                edit.inverse[i] = sum.inverse;
            }
        }

        static void ApplyDrag()
        {
            var move = Matrix4x4.TRS(s_Pos, s_Rot, s_Scale) * Matrix4x4.TRS(s_StartPos, s_StartRot, Vector3.one).inverse;
            var turn = s_Rot * Quaternion.Inverse(s_StartRot);
            // Per-axis scale, in the handle's frame, about each side's own middle when parts sit on both sides.
            var axes = s_StartRot;
            var unaxes = Quaternion.Inverse(axes);
            var k = s_AxisScale;
            bool axisScale = k != Vector3.one;
            var inv = new Vector3(SafeInv(k.x), SafeInv(k.y), SafeInv(k.z));
            foreach (var ed in s_Edits)
            {
                if (ed.mesh == null) continue;
                bool normals = ed.n0.Length == ed.v0.Length, tangents = ed.t0.Length == ed.v0.Length;
                for (int i = 0; i < ed.verts.Length; i++)
                {
                    int v = ed.verts[i];
                    var w = ed.world[i];
                    int s = ed.side[i];
                    var p = move.MultiplyPoint3x4(w);
                    if (axisScale)
                    {
                        var c = s < 0 ? s_SidePivot[0] : s > 0 ? s_SidePivot[1] : s_StartPos;
                        p = c + axes * Vector3.Scale(unaxes * (p - c), k);
                    }
                    if (s != 0) p += s_Out * (s * s_Spread);
                    ed.v1[v] = ed.v0[v] + ed.inverse[i].MultiplyVector(p - w);
                    if (normals)
                    {
                        var n = turn * ed.skin[i].MultiplyVector(ed.n0[v]);
                        if (axisScale) n = axes * Vector3.Scale(unaxes * n, inv);
                        ed.n1[v] = ed.inverse[i].MultiplyVector(n).normalized;
                    }
                    if (tangents)
                    {
                        var t = ed.t0[v];
                        var d = turn * ed.skin[i].MultiplyVector(t);
                        if (axisScale) d = axes * Vector3.Scale(unaxes * d, k);
                        d = ed.inverse[i].MultiplyVector(d).normalized;
                        ed.t1[v] = new Vector4(d.x, d.y, d.z, t.w);
                    }
                }
                ed.mesh.vertices = ed.v1;
                if (normals) ed.mesh.normals = ed.n1;
                if (tangents) ed.mesh.tangents = ed.t1;
                ed.mesh.RecalculateBounds();
                AvatarSession.Rebake(ed.renderer);
            }
            SceneView.RepaintAll();
        }

        static float SafeInv(float x) => Mathf.Abs(x) > 1e-4f ? 1f / x : 1e4f * Mathf.Sign(x == 0f ? 1f : x);

        static void EndDrag()
        {
            s_Dragging = false;
            var edits = new List<Edit>(s_Edits);
            s_Edits.Clear();
            foreach (var ed in edits)
            {
                if (ed.mesh == null) continue;
                EditorUtility.SetDirty(ed.mesh);
                AssetDatabase.SaveAssetIfDirty(ed.mesh);
            }
            if (edits.Count > 0)
            {
                int before = AppliedSerial;
                if (s_Applied < s_Done.Count) s_Done.RemoveRange(s_Applied, s_Done.Count - s_Applied);
                int serial = s_NextSerial++;
                s_Done.Add(new Done { serial = serial, edits = edits });
                if (s_Done.Count > 100) s_Done.RemoveAt(0);
                s_Applied = s_Done.Count;
                Undo.RecordObject(Proxy, "Transform Polygons");
                Proxy.step = serial;
                PolySelection.PushStep(new PolySelection.Step
                {
                    undo = () => GoTo(before, "Undo Transform Polygons"),
                    redo = () => GoTo(serial, "Redo Transform Polygons"),
                });
                AvatarSession.Rebake();
            }
            Undo.SetCurrentGroupName("Transform Polygons");
            Undo.CollapseUndoOperations(s_Group);
            s_PivotSel = -1;
        }

        static int AppliedSerial => s_Applied > 0 ? s_Done[s_Applied - 1].serial : 0;

        /// <summary>From the panel's undo / redo: puts the meshes at that step, as a step of Unity's undo too.</summary>
        static void GoTo(int serial, string undoName)
        {
            Sync(serial);
            if (Proxy.step == serial) return;
            Undo.RecordObject(Proxy, undoName);
            Proxy.step = serial;
        }

        /// <summary>Undoes or redoes finished drags until the meshes are as they were right after drag <paramref name="serial"/>.</summary>
        static void Sync(int serial)
        {
            int target = 0;
            for (int i = 0; i < s_Done.Count; i++) if (s_Done[i].serial <= serial) target = i + 1;
            while (s_Applied > target) Put(s_Done[--s_Applied].edits, false);
            while (s_Applied < target) Put(s_Done[s_Applied++].edits, true);
        }

        static void Put(List<Edit> edits, bool after)
        {
            foreach (var ed in edits)
            {
                if (ed.mesh == null) continue;
                ed.mesh.vertices = after ? ed.v1 : ed.v0;
                if (ed.n0.Length == ed.v0.Length) ed.mesh.normals = after ? ed.n1 : ed.n0;
                if (ed.t0.Length == ed.v0.Length) ed.mesh.tangents = after ? ed.t1 : ed.t0;
                ed.mesh.RecalculateBounds();
                EditorUtility.SetDirty(ed.mesh);
                AssetDatabase.SaveAssetIfDirty(ed.mesh);
                AvatarSession.Rebake(ed.renderer);
            }
            s_PivotSel = -1;
            SceneView.RepaintAll();
        }
    }
}
