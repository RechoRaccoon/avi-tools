using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Moves, rotates and scales the selected polygons with Unity's Transform handle. The first drag swaps in an
    /// editable copy of the mesh (the original asset is never touched); every drag is one step of Unity's undo and
    /// of the selection panel's history.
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
            public Vector3[] world;                // their world positions when the drag started
            public Matrix4x4[] skin, inverse;      // mesh space to world space, per vertex, and back
            public Vector3[] v0, n0, v1, n1;
            public Vector4[] t0, t1;
        }

        static readonly List<Edit> s_Edits = new List<Edit>();
        static bool s_Dragging;
        static int s_Group;
        static Vector3 s_StartPos, s_Pos, s_Scale = Vector3.one;
        static Quaternion s_StartRot = Quaternion.identity, s_Rot = Quaternion.identity;
        static bool s_HasPivot;
        static int s_PivotSel = -1, s_PivotGeo = -1;
        static Vector3 s_Pivot;

        static PolygonTransform()
        {
            PolySelection.Changed += () => { if (Active && !s_Dragging && !PolySelection.HasSelection) Stop(); };
            AvatarSession.AvatarChanged += Stop;
            ToolManager.activeToolChanged += () => { if (ToolManager.activeToolType != typeof(AviPolygonTool)) Stop(); };
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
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
            }

            var pos = s_Pos;
            var rot = s_Rot;
            var scale = s_Scale;
            EditorGUI.BeginChangeCheck();
            Handles.TransformHandle(ref pos, ref rot, ref scale);
            if (EditorGUI.EndChangeCheck())
            {
                if (!s_Dragging) BeginDrag();
                if (s_Dragging)
                {
                    s_Pos = pos;
                    s_Rot = rot;
                    s_Scale = scale;
                    ApplyDrag();
                }
            }
            if (s_Dragging && GUIUtility.hotControl == 0) EndDrag();
        }

        static void FindPivot()
        {
            s_PivotSel = PolySelection.Version;
            s_PivotGeo = AvatarSession.GeometryVersion;
            s_HasPivot = false;
            var b = new Bounds();
            foreach (var m in AvatarSession.Meshes)
            {
                var mask = PolySelection.MaskOf(m);
                if (mask == null || m.WorldVertices.Length == 0) continue;
                for (int t = 0; t < mask.Length; t++)
                {
                    if (mask[t] == 0) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        var p = m.WorldVertices[m.Triangles[t * 3 + k]];
                        if (!s_HasPivot) { b = new Bounds(p, Vector3.zero); s_HasPivot = true; }
                        else b.Encapsulate(p);
                    }
                }
            }
            s_Pivot = b.center;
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
                int count = 0;
                for (int t = 0; t < mask.Length; t++)
                {
                    if (mask[t] == 0) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        int v = m.Triangles[t * 3 + k];
                        if (!used[v]) { used[v] = true; count++; }
                    }
                }
                if (count == 0) continue;

                var mesh = Editable(m, avatar, ref swapped);
                Undo.RegisterCompleteObjectUndo(mesh, "Transform Polygons");
                var edit = new Edit
                {
                    renderer = m.Renderer,
                    mesh = mesh,
                    verts = new int[count],
                    world = new Vector3[count],
                    v0 = mesh.vertices,
                    n0 = mesh.normals,
                    t0 = mesh.tangents,
                };
                for (int v = 0, i = 0; v < used.Length; v++)
                {
                    if (!used[v]) continue;
                    edit.verts[i] = v;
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
            foreach (var ed in s_Edits)
            {
                if (ed.mesh == null) continue;
                bool normals = ed.n0.Length == ed.v0.Length, tangents = ed.t0.Length == ed.v0.Length;
                for (int i = 0; i < ed.verts.Length; i++)
                {
                    int v = ed.verts[i];
                    var w = ed.world[i];
                    ed.v1[v] = ed.v0[v] + ed.inverse[i].MultiplyVector(move.MultiplyPoint3x4(w) - w);
                    if (normals)
                        ed.n1[v] = ed.inverse[i].MultiplyVector(turn * ed.skin[i].MultiplyVector(ed.n0[v])).normalized;
                    if (tangents)
                    {
                        var t = ed.t0[v];
                        var d = ed.inverse[i].MultiplyVector(turn * ed.skin[i].MultiplyVector(t)).normalized;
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
            Undo.SetCurrentGroupName("Transform Polygons");
            Undo.CollapseUndoOperations(s_Group);
            if (edits.Count == 0) return;
            PolySelection.PushStep(new PolySelection.Step
            {
                undo = () => Put(edits, false, "Undo Transform Polygons"),
                redo = () => Put(edits, true, "Redo Transform Polygons"),
            });
            AvatarSession.Rebake();
            s_PivotSel = -1;
        }

        static void Put(List<Edit> edits, bool after, string undoName)
        {
            foreach (var ed in edits)
            {
                if (ed.mesh == null) continue;
                Undo.RegisterCompleteObjectUndo(ed.mesh, undoName);
                ed.mesh.vertices = after ? ed.v1 : ed.v0;
                if (ed.n0.Length == ed.v0.Length) ed.mesh.normals = after ? ed.n1 : ed.n0;
                if (ed.t0.Length == ed.v0.Length) ed.mesh.tangents = after ? ed.t1 : ed.t0;
                ed.mesh.RecalculateBounds();
                EditorUtility.SetDirty(ed.mesh);
                AvatarSession.Rebake(ed.renderer);
            }
            s_PivotSel = -1;
            SceneView.RepaintAll();
        }
    }
}
