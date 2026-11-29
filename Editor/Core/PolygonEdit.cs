using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// Deletes or hides the selected polygons. Both write a new mesh asset (the original is never touched) and swap
    /// it onto the renderer, as one step of Unity's undo and of the selection panel's history. Hiding builds a
    /// "HiddenPolygons" blendshape that shrinks every hidden piece to a point; hiding more adds to it, and
    /// <see cref="ToggleShowHidden"/> brings the hidden pieces back, selected, so they can be changed and hidden again.
    /// </summary>
    [InitializeOnLoad]
    public static class PolygonEdit
    {
        public const string ShapeName = "HiddenPolygons";
        internal const string k_Root = "Assets/Avi Tools";

        static bool s_Revealed;
        static readonly Dictionary<Mesh, bool[]> s_HiddenCache = new Dictionary<Mesh, bool[]>();

        /// <summary>True while the hidden polygons are shown for editing.</summary>
        public static bool Revealed => s_Revealed;

        static PolygonEdit()
        {
            AvatarSession.AvatarChanged += () => s_Revealed = false;
        }

        // ------------------------------------------------------------------ hidden polygons

        static int ShapeIndex(AvatarMesh m) => m.Skinned != null ? m.SourceMesh.GetBlendShapeIndex(ShapeName) : -1;

        /// <summary>Triangles of the mesh that the HiddenPolygons blendshape hides (null when it has none).</summary>
        public static bool[] HiddenTriangles(AvatarMesh m)
        {
            int shape = ShapeIndex(m);
            if (shape < 0) return null;
            if (s_HiddenCache.TryGetValue(m.SourceMesh, out var cached) && cached != null && cached.Length == m.TriangleCount) return cached;
            var mesh = m.SourceMesh;
            int n = mesh.vertexCount;
            var dv = new Vector3[n];
            var dn = new Vector3[n];
            var dt = new Vector3[n];
            mesh.GetBlendShapeFrameVertices(shape, mesh.GetBlendShapeFrameCount(shape) - 1, dv, dn, dt);
            var moved = new bool[n];
            for (int i = 0; i < n; i++) moved[i] = dv[i].sqrMagnitude > 0f || dn[i].sqrMagnitude > 0f;
            var tris = m.Triangles;
            var hidden = new bool[m.TriangleCount];
            for (int t = 0; t < hidden.Length; t++)
                hidden[t] = moved[tris[t * 3]] && moved[tris[t * 3 + 1]] && moved[tris[t * 3 + 2]];
            return s_HiddenCache[m.SourceMesh] = hidden;
        }

        /// <summary>Triangles hidden right now (the blendshape is on), which can't be picked or selected.</summary>
        public static bool[] HiddenNow(AvatarMesh m)
        {
            int shape = ShapeIndex(m);
            if (shape < 0 || m.Skinned.GetBlendShapeWeight(shape) <= 0f) return null;
            return HiddenTriangles(m);
        }

        public static bool AnyHidden
        {
            get
            {
                if (AvatarSession.Avatar == null) return false;
                foreach (var m in AvatarSession.Meshes)
                    if (ShapeIndex(m) >= 0) return true;
                return false;
            }
        }

        /// <summary>Shows the hidden polygons, selected, so some can be deselected before hiding again; or hides them again.</summary>
        public static void ToggleShowHidden()
        {
            if (AvatarSession.Avatar == null) return;
            if (s_Revealed) { EndReveal(); return; }
            if (!AnyHidden) return;

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            var before = PolySelection.Snapshot();
            var weights = new List<(SkinnedMeshRenderer smr, int shape, float weight)>();
            foreach (var m in AvatarSession.Meshes)
            {
                int shape = ShapeIndex(m);
                if (shape < 0) continue;
                weights.Add((m.Skinned, shape, m.Skinned.GetBlendShapeWeight(shape)));
            }
            foreach (var m in new List<AvatarMesh>(AvatarSession.Meshes))
            {
                var hidden = HiddenTriangles(m);
                if (hidden != null) PolySelection.Add(m, hidden, "Show Hidden Polygons", record: false);
            }
            SetWeights(weights, 0f, "Show Hidden Polygons");
            var after = PolySelection.Snapshot();
            s_Revealed = true;
            Undo.SetCurrentGroupName("Show Hidden Polygons");
            Undo.CollapseUndoOperations(group);
            PolySelection.PushStep(new PolySelection.Step
            {
                undo = () => { SetWeights(weights, -1f, "Undo Show Hidden Polygons"); PolySelection.Restore(before, "Undo Show Hidden Polygons"); s_Revealed = false; },
                redo = () => { SetWeights(weights, 0f, "Redo Show Hidden Polygons"); PolySelection.Restore(after, "Redo Show Hidden Polygons"); s_Revealed = true; },
            });
            Refresh();
        }

        /// <summary>Hides the shown polygons again without changing them, and drops them from the selection.</summary>
        public static void EndReveal()
        {
            if (!s_Revealed) return;
            s_Revealed = false;
            if (AvatarSession.Avatar == null) return;
            var weights = new List<(SkinnedMeshRenderer smr, int shape, float weight)>();
            foreach (var m in AvatarSession.Meshes)
            {
                int shape = ShapeIndex(m);
                if (shape >= 0) weights.Add((m.Skinned, shape, 100f));
            }
            SetWeights(weights, -1f, "Hide Polygons");
            PolySelection.DropHidden();
            Refresh();
        }

        /// <summary>Sets each blendshape to <paramref name="weight"/>, or to its own stored weight when that is negative.</summary>
        static void SetWeights(List<(SkinnedMeshRenderer smr, int shape, float weight)> list, float weight, string undoName)
        {
            foreach (var (smr, shape, w) in list)
            {
                if (smr == null || smr.sharedMesh == null || shape >= smr.sharedMesh.blendShapeCount) continue;
                Undo.RecordObject(smr, undoName);
                smr.SetBlendShapeWeight(shape, weight >= 0f ? weight : w);
                PrefabUtility.RecordPrefabInstancePropertyModifications(smr);
            }
            SceneView.RepaintAll();
        }

        // ------------------------------------------------------------------ delete / hide

        public static void Delete() => Edit(false);

        public static void Hide() => Edit(true);

        /// <summary>True when <see cref="Hide"/> has something to do: a selection, or shown hidden polygons to update.</summary>
        public static bool CanHide => PolySelection.HasSelection || s_Revealed;

        struct Swap
        {
            public Renderer renderer;
            public MeshFilter filter;
            public Mesh before, after;
            public Dictionary<string, float> weightsBefore, weightsAfter;
        }

        static void Edit(bool hide)
        {
            var avatar = AvatarSession.Avatar;
            if (avatar == null || (!PolySelection.HasSelection && !(hide && s_Revealed))) return;
            string undoName = hide ? "Hide Polygons" : "Delete Polygons";
            string dir = null;
            var swaps = new List<Swap>();
            var selection = PolySelection.Snapshot();
            bool fellBack = false;

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            foreach (var m in new List<AvatarMesh>(AvatarSession.Meshes))
            {
                if (m.Renderer == null) continue;
                var mask = PolySelection.MaskOf(m);
                var cut = new bool[m.TriangleCount];
                int count = 0;
                if (mask != null)
                    for (int t = 0; t < cut.Length; t++)
                        if (mask[t] != 0) { cut[t] = true; count++; }

                bool hiding = hide && m.Skinned != null;
                if (hide && m.Skinned == null && count > 0) fellBack = true;
                var hidden = hiding ? HiddenTriangles(m) : null;
                if (hiding && hidden != null && !s_Revealed)
                    for (int t = 0; t < cut.Length; t++)
                        if (hidden[t] && !cut[t]) { cut[t] = true; count++; }

                // Nothing to do on this mesh, unless shown hidden polygons were all deselected (then the shape goes).
                if (count == 0 && !(hiding && hidden != null && s_Revealed)) continue;

                var src = m.SourceMesh;
                Mesh result = hiding ? BuildHidden(src, m, cut, count) : BuildRemoved(src, m, cut);
                result.name = src.name;
                dir ??= ProjectIO.EnsureFolder(k_Root + "/" + ProjectIO.Safe(avatar.name) + "/Meshes");
                string suffix = hiding ? "_Hidden" : "_Trimmed";
                string baseName = src.name.EndsWith("_Hidden") || src.name.EndsWith("_Trimmed") ? src.name : src.name + suffix;
                AssetDatabase.CreateAsset(result, AssetDatabase.GenerateUniqueAssetPath(dir + "/" + ProjectIO.Safe(baseName) + ".asset"));

                var swap = new Swap { renderer = m.Renderer, before = src, after = result, weightsBefore = Weights(m.Skinned) };
                if (m.Skinned == null) m.Renderer.TryGetComponent(out swap.filter);
                Apply(swap.renderer, swap.filter, result, swap.weightsBefore, undoName);
                if (hiding && m.Skinned != null)
                {
                    int shape = result.GetBlendShapeIndex(ShapeName);
                    if (shape >= 0) m.Skinned.SetBlendShapeWeight(shape, 100f);
                }
                swap.weightsAfter = Weights(m.Skinned);
                swaps.Add(swap);
            }

            if (swaps.Count == 0)
            {
                if (hide && s_Revealed) EndReveal();
                return;
            }
            AssetDatabase.SaveAssets();
            if (hide) s_Revealed = false;
            PolySelection.ClearSilently();
            Undo.SetCurrentGroupName(undoName);
            Undo.CollapseUndoOperations(group);

            PolySelection.PushStep(new PolySelection.Step
            {
                undo = () =>
                {
                    foreach (var s in swaps) Apply(s.renderer, s.filter, s.before, s.weightsBefore, "Undo " + undoName);
                    PolySelection.Restore(selection, "Undo " + undoName);
                    Refresh();
                },
                redo = () =>
                {
                    foreach (var s in swaps) Apply(s.renderer, s.filter, s.after, s.weightsAfter, "Redo " + undoName);
                    PolySelection.ClearSilently();
                    Refresh();
                },
            });
            if (fellBack)
                Debug.LogWarning("Avi Tools: a Mesh Renderer can't have blendshapes, so its selected polygons were deleted instead of hidden.");
            Refresh();
        }

        internal static void Apply(Renderer renderer, MeshFilter filter, Mesh mesh, Dictionary<string, float> weights, string undoName)
        {
            if (renderer == null) return;
            if (renderer is SkinnedMeshRenderer smr)
            {
                Undo.RecordObject(smr, undoName);
                smr.sharedMesh = mesh;
                if (weights != null && mesh != null)
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                        smr.SetBlendShapeWeight(i, weights.TryGetValue(mesh.GetBlendShapeName(i), out var w) ? w : 0f);
                EditorUtility.SetDirty(smr);
                PrefabUtility.RecordPrefabInstancePropertyModifications(smr);
            }
            else if (filter != null)
            {
                Undo.RecordObject(filter, undoName);
                filter.sharedMesh = mesh;
                EditorUtility.SetDirty(filter);
                PrefabUtility.RecordPrefabInstancePropertyModifications(filter);
            }
        }

        internal static Dictionary<string, float> Weights(SkinnedMeshRenderer smr)
        {
            var d = new Dictionary<string, float>();
            if (smr == null || smr.sharedMesh == null) return d;
            var mesh = smr.sharedMesh;
            for (int i = 0; i < mesh.blendShapeCount; i++) d[mesh.GetBlendShapeName(i)] = smr.GetBlendShapeWeight(i);
            return d;
        }

        static void Refresh()
        {
            AvatarSession.MarkDirty();
            AvatarSession.Refresh();
            SceneView.RepaintAll();
        }

        // ------------------------------------------------------------------ mesh building

        /// <summary>Index lists of every submesh, with the cut triangles left out of triangle submeshes.</summary>
        static void Remap(Mesh src, AvatarMesh m, Func<int, int, int> vertexOf, List<int>[] subs, MeshTopology[] topo, bool[] cut, bool dropCut)
        {
            for (int s = 0; s < src.subMeshCount; s++)
            {
                topo[s] = src.GetTopology(s);
                var list = subs[s] = new List<int>();
                if (topo[s] == MeshTopology.Triangles)
                {
                    for (int t = m.SubmeshStart(s), end = m.SubmeshEnd(s); t < end; t++)
                    {
                        if (dropCut && cut[t]) continue;
                        for (int k = 0; k < 3; k++) list.Add(vertexOf(m.Triangles[t * 3 + k], cut[t] ? 1 : 0));
                    }
                }
                else
                {
                    foreach (int v in src.GetIndices(s)) list.Add(vertexOf(v, 0));
                }
            }
        }

        /// <summary>The mesh without the cut polygons, and without the vertices only they used.</summary>
        static Mesh BuildRemoved(Mesh src, AvatarMesh m, bool[] cut)
        {
            var newIdx = new int[src.vertexCount];
            for (int i = 0; i < newIdx.Length; i++) newIdx[i] = -1;
            var map = new List<int>();
            var subs = new List<int>[src.subMeshCount];
            var topo = new MeshTopology[src.subMeshCount];
            Remap(src, m, (v, _) =>
            {
                if (newIdx[v] < 0) { newIdx[v] = map.Count; map.Add(v); }
                return newIdx[v];
            }, subs, topo, cut, true);
            return Build(src, map.ToArray(), subs, topo, null);
        }

        /// <summary>
        /// The whole mesh, the cut polygons given vertices of their own where they touch the rest, with a HiddenPolygons
        /// blendshape (replacing any earlier one) that shrinks every connected cut piece to its middle.
        /// </summary>
        static Mesh BuildHidden(Mesh src, AvatarMesh m, bool[] cut, int count)
        {
            int n = src.vertexCount;
            var usedCut = new bool[n];
            var usedKept = new bool[n];
            for (int t = 0; t < m.TriangleCount; t++)
                for (int k = 0; k < 3; k++)
                {
                    int v = m.Triangles[t * 3 + k];
                    if (cut[t]) usedCut[v] = true; else usedKept[v] = true;
                }
            var map = new List<int>(n);
            for (int i = 0; i < n; i++) map.Add(i);
            var dup = new int[n];
            for (int i = 0; i < n; i++)
            {
                dup[i] = i;
                if (usedCut[i] && usedKept[i]) { dup[i] = map.Count; map.Add(i); }
            }
            var subs = new List<int>[src.subMeshCount];
            var topo = new MeshTopology[src.subMeshCount];
            Remap(src, m, (v, isCut) => isCut != 0 ? dup[v] : v, subs, topo, cut, false);
            var mesh = Build(src, map.ToArray(), subs, topo, ShapeName);
            if (count == 0) return mesh;

            // Connected cut pieces (welded by position, so UV seams don't split a piece) and the middle of each.
            var pos = src.vertices;
            var nrm = src.normals;
            var tan = src.tangents;
            var weld = new int[n];
            var keys = new Dictionary<Vector3Int, int>(n);
            for (int i = 0; i < n; i++)
            {
                var p = pos[i];
                var key = new Vector3Int(Mathf.RoundToInt(p.x * 1e5f), Mathf.RoundToInt(p.y * 1e5f), Mathf.RoundToInt(p.z * 1e5f));
                if (!keys.TryGetValue(key, out int id)) keys.Add(key, id = keys.Count);
                weld[i] = id;
            }
            var parent = new int[keys.Count];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;
            int Find(int x)
            {
                while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                return x;
            }
            for (int t = 0; t < m.TriangleCount; t++)
            {
                if (!cut[t]) continue;
                int a = Find(weld[m.Triangles[t * 3]]);
                int b = Find(weld[m.Triangles[t * 3 + 1]]);
                int c = Find(weld[m.Triangles[t * 3 + 2]]);
                parent[b] = a;
                parent[Find(c)] = Find(a);
            }
            var sum = new Dictionary<int, (Vector3 sum, int count)>();
            var counted = new HashSet<int>();
            for (int i = 0; i < n; i++)
            {
                if (!usedCut[i] || !counted.Add(weld[i])) continue;
                int root = Find(weld[i]);
                sum.TryGetValue(root, out var acc);
                sum[root] = (acc.sum + pos[i], acc.count + 1);
            }

            int nn = map.Count;
            var dv = new Vector3[nn];
            var dn = new Vector3[nn];
            var dt = new Vector3[nn];
            for (int i = 0; i < n; i++)
            {
                if (!usedCut[i]) continue;
                int target = dup[i];
                var acc = sum[Find(weld[i])];
                dv[target] = acc.sum / Mathf.Max(acc.count, 1) - pos[i];
                // Flatten normals too: outline shaders push vertices out along them, which would leave a dot behind.
                if (nrm.Length == n) dn[target] = -nrm[i];
                if (tan.Length == n) dt[target] = -new Vector3(tan[i].x, tan[i].y, tan[i].z);
                if (dv[target].sqrMagnitude == 0f && dn[target].sqrMagnitude == 0f) dv[target] = new Vector3(0f, 1e-6f, 0f);
            }
            mesh.AddBlendShapeFrame(ShapeName, 100f, dv, dn, dt);
            return mesh;
        }

        static T[] Pick<T>(T[] a, int[] map)
        {
            var r = new T[map.Length];
            for (int i = 0; i < map.Length; i++) r[i] = a[map[i]];
            return r;
        }

        static List<T> Pick<T>(List<T> a, int[] map)
        {
            var r = new List<T>(map.Length);
            for (int i = 0; i < map.Length; i++) r.Add(a[map[i]]);
            return r;
        }

        /// <summary>
        /// A new mesh from picked vertices of the source (<paramref name="map"/>: source vertex of every new vertex) and
        /// new index lists, carrying over normals, tangents, colors, every UV channel, bone weights, bind poses and every
        /// blendshape except <paramref name="skipShape"/>.
        /// </summary>
        static Mesh Build(Mesh src, int[] map, List<int>[] subs, MeshTopology[] topo, string skipShape)
        {
            int nOld = src.vertexCount, nNew = map.Length;
            var m = new Mesh { name = src.name };
            if (nNew > 65535 || src.indexFormat == IndexFormat.UInt32) m.indexFormat = IndexFormat.UInt32;
            m.vertices = Pick(src.vertices, map);
            var nrm = src.normals;
            if (nrm.Length == nOld) m.normals = Pick(nrm, map);
            var tan = src.tangents;
            if (tan.Length == nOld) m.tangents = Pick(tan, map);
            var col = src.colors32;
            if (col.Length == nOld) m.colors32 = Pick(col, map);

            for (int ch = 0; ch < 8; ch++)
            {
                var attr = (VertexAttribute)((int)VertexAttribute.TexCoord0 + ch);
                if (!src.HasVertexAttribute(attr)) continue;
                int dim = src.GetVertexAttributeDimension(attr);
                if (dim == 2) { var l = new List<Vector2>(); src.GetUVs(ch, l); if (l.Count == nOld) m.SetUVs(ch, Pick(l, map)); }
                else if (dim == 3) { var l = new List<Vector3>(); src.GetUVs(ch, l); if (l.Count == nOld) m.SetUVs(ch, Pick(l, map)); }
                else { var l = new List<Vector4>(); src.GetUVs(ch, l); if (l.Count == nOld) m.SetUVs(ch, Pick(l, map)); }
            }

            var perVertex = src.GetBonesPerVertex();
            if (perVertex.Length == nOld)
            {
                var all = src.GetAllBoneWeights();
                var starts = new int[nOld + 1];
                for (int i = 0; i < nOld; i++) starts[i + 1] = starts[i] + perVertex[i];
                var counts = new NativeArray<byte>(nNew, Allocator.Temp);
                var list = new List<BoneWeight1>();
                for (int k = 0; k < nNew; k++)
                {
                    int o = map[k];
                    counts[k] = perVertex[o];
                    for (int j = 0; j < perVertex[o]; j++) list.Add(all[starts[o] + j]);
                }
                var weights = new NativeArray<BoneWeight1>(list.ToArray(), Allocator.Temp);
                m.SetBoneWeights(counts, weights);
                counts.Dispose();
                weights.Dispose();
            }
            m.bindposes = src.bindposes;

            var dv = new Vector3[nOld];
            var dn = new Vector3[nOld];
            var dt = new Vector3[nOld];
            for (int s = 0; s < src.blendShapeCount; s++)
            {
                string name = src.GetBlendShapeName(s);
                if (name == skipShape) continue;
                for (int f = 0; f < src.GetBlendShapeFrameCount(s); f++)
                {
                    src.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                    m.AddBlendShapeFrame(name, src.GetBlendShapeFrameWeight(s, f), Pick(dv, map), Pick(dn, map), Pick(dt, map));
                }
            }

            m.subMeshCount = subs.Length;
            for (int s = 0; s < subs.Length; s++) m.SetIndices(subs[s], topo[s], s, false);
            m.bounds = src.bounds;
            return m;
        }
    }
}
