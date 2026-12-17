using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AviTools
{
    /// <summary>
    /// The outline lines an inverted-hull outline can never draw: where one surface meets another (a scarf sinking
    /// into the body, a bell's ring sitting on the bell) and where an open hem lies on the body. The hull only shows
    /// around silhouettes, so these lines come and go with the angle. Here they are built as thin strips lying on the
    /// surface that is met, on the side away from the piece meeting it, in the outline's own color and width. They
    /// sit in a child object that rides the same bones, so they show from every angle and move with the avatar.
    /// </summary>
    static class OutlineLines
    {
        public const string k_Suffix = " (Outline Lines)";
        const float k_RimReach = 0.015f;    // metres: a rim or hem this close to another surface rests on it
        const float k_CoverCheck = 0.02f;   // metres: the piece this close above a strip hides it

        /// <summary>Every visible surface of the avatar in its current pose, split into connected pieces.</summary>
        public sealed class Scene
        {
            public readonly List<Vector3> pos = new List<Vector3>();
            public readonly List<int> tris = new List<int>();
            public readonly List<Vector3> faceNormals = new List<Vector3>();
            public readonly List<int> owner = new List<int>();           // piece id of each triangle
            public readonly List<int> pieceSize = new List<int>();       // triangles in each piece
            public readonly List<Renderer> pieceRenderer = new List<Renderer>();
            public readonly Dictionary<Renderer, int[]> triPiece = new Dictionary<Renderer, int[]>();   // per renderer triangle: piece id
            public TriangleGrid grid;

            public void Add(Renderer r, AvatarMesh am)
            {
                var wv = am.WorldVertices;
                var t = am.Triangles;
                int baseV = pos.Count;
                pos.AddRange(wv);

                // Pieces: triangles joined through shared spots (split vertices at seams count as joined).
                var weld = new int[wv.Length];
                var ids = new Dictionary<Vector3Int, int>();
                for (int i = 0; i < wv.Length; i++)
                {
                    var p = wv[i];
                    var key = new Vector3Int(Mathf.RoundToInt(p.x * 1e4f), Mathf.RoundToInt(p.y * 1e4f), Mathf.RoundToInt(p.z * 1e4f));
                    if (!ids.TryGetValue(key, out int id)) { id = ids.Count; ids[key] = id; }
                    weld[i] = id;
                }
                var parent = new int[ids.Count];
                for (int i = 0; i < parent.Length; i++) parent[i] = i;
                int Root(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    int a = Root(weld[t[i]]), b = Root(weld[t[i + 1]]), c = Root(weld[t[i + 2]]);
                    parent[b] = a; parent[Root(c)] = Root(a);
                }
                var pieceOfRoot = new Dictionary<int, int>();
                var tp = new int[t.Length / 3];
                for (int i = 0, k = 0; i + 2 < t.Length; i += 3, k++)
                {
                    int root = Root(weld[t[i]]);
                    if (!pieceOfRoot.TryGetValue(root, out int piece)) { piece = pieceSize.Count; pieceSize.Add(0); pieceRenderer.Add(r); pieceOfRoot[root] = piece; }
                    pieceSize[piece]++;
                    tp[k] = piece;
                    tris.Add(baseV + t[i]); tris.Add(baseV + t[i + 1]); tris.Add(baseV + t[i + 2]);
                    owner.Add(piece);
                    var va = wv[t[i]]; var vb = wv[t[i + 1]]; var vc = wv[t[i + 2]];
                    faceNormals.Add(Vector3.Cross(vb - va, vc - va).normalized);
                }
                triPiece[r] = tp;
            }

            public void Finish()
            {
                if (tris.Count > 0) grid = new TriangleGrid(pos, tris, owner.ToArray());
            }

            /// <summary>The closest point on any other piece, lifted off it, with that surface's normal.</summary>
            public bool Surface(Vector3 p, int skip, float reach, out Vector3 point, out Vector3 normal, out float signed)
            {
                point = default; normal = default; signed = 0f;
                if (grid == null || !grid.Nearest(p, out int tri, out var bary, out float dist, skip, reach) || dist > reach) return false;
                point = pos[tris[tri * 3]] * bary.x + pos[tris[tri * 3 + 1]] * bary.y + pos[tris[tri * 3 + 2]] * bary.z;
                normal = faceNormals[tri];
                signed = Vector3.Dot(p - point, normal) < 0f ? -dist : dist;
                return true;
            }
        }

        struct Strip
        {
            public Vector3 a, b, c, d;   // world, posed
            public int va, vb;           // mesh vertices whose bones the strip follows
            public Material look;
            // The line itself, before it was widened: for joining up gaps.
            public Vector3 end0, end1, side;
            public int v0, v1, piece;
            public float w;
        }

        /// <summary>Builds (or rebuilds) the line object for <paramref name="r"/>. Returns how many strips it has.</summary>
        public static int Build(Renderer r, Mesh mesh, Scene scene, string folder, float touch, float reach)
        {
            Remove(r);
            if (!scene.triPiece.TryGetValue(r, out var triPiece)) return 0;
            var strips = new List<Strip>();
            Vector3[] wv;
            int[] t;
            using (var am = new AvatarMesh(r, mesh))
            {
                am.Refresh(true);
                wv = am.WorldVertices;
                t = am.Triangles;

                // Signed distance of every vertex to the nearest other piece (NaN: nothing near).
                var f = new float[wv.Length];
                var fN = new Vector3[wv.Length];   // the other surface's normal there
                var fPiece = new int[wv.Length];
                for (int i = 0; i < f.Length; i++) f[i] = float.NaN;
                for (int k = 0; k < t.Length / 3; k++)
                {
                    int piece = triPiece[k];
                    for (int e = 0; e < 3; e++)
                    {
                        int v = t[k * 3 + e];
                        if (!float.IsNaN(f[v]) && fPiece[v] == piece) continue;
                        fPiece[v] = piece;
                        f[v] = scene.Surface(wv[v], piece, reach, out _, out fN[v], out float s) ? s : float.NaN;
                    }
                }

                // Open edges (an edge used by one triangle only, counted by spot so seams aren't edges).
                var weld = new int[wv.Length];
                var ids = new Dictionary<Vector3Int, int>();
                for (int i = 0; i < wv.Length; i++)
                {
                    var p = wv[i];
                    var key = new Vector3Int(Mathf.RoundToInt(p.x * 1e4f), Mathf.RoundToInt(p.y * 1e4f), Mathf.RoundToInt(p.z * 1e4f));
                    if (!ids.TryGetValue(key, out int id)) { id = ids.Count; ids[key] = id; }
                    weld[i] = id;
                }
                var edgeUse = new Dictionary<long, int>();
                long EdgeKey(int a, int b) { a = weld[a]; b = weld[b]; if (a > b) (a, b) = (b, a); return ((long)a << 32) | (uint)b; }
                for (int i = 0; i + 2 < t.Length; i += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        long key = EdgeKey(t[i + e], t[i + (e + 1) % 3]);
                        edgeUse[key] = edgeUse.TryGetValue(key, out int c) ? c + 1 : 1;
                    }

                // The mesh's own normals in the current pose.
                var nW = new Vector3[wv.Length];
                {
                    var raw = new List<Vector3>();
                    am.Baked.GetNormals(raw);
                    for (int i = 0; i < nW.Length && i < raw.Count; i++) nW[i] = am.Matrix.MultiplyVector(raw[i]).normalized;
                }

                for (int k = 0; k < t.Length / 3; k++)
                {
                    int piece = triPiece[k];
                    var look = Look(am, k);
                    if (look == null) continue;
                    // Where two pieces of the same mesh meet, only the smaller one draws, so the line isn't doubled.
                    int i0 = t[k * 3], i1 = t[k * 3 + 1], i2 = t[k * 3 + 2];
                    float f0 = f[i0], f1 = f[i1], f2 = f[i2];
                    float w = Width(look, r);

                    // ---- where the surface crosses into another one
                    if (!float.IsNaN(f0) && !float.IsNaN(f1) && !float.IsNaN(f2))
                    {
                        var cross = new List<(Vector3 p, int v)>(2);
                        void Edge(int a, int b, float fa, float fb)
                        {
                            if ((fa < 0f) == (fb < 0f)) return;
                            float u = fa / (fa - fb);
                            cross.Add((Vector3.Lerp(wv[a], wv[b], u), u < 0.5f ? a : b));
                        }
                        Edge(i0, i1, f0, f1); Edge(i1, i2, f1, f2); Edge(i2, i0, f2, f0);
                        if (cross.Count == 2)
                        {
                            // The strip goes towards the buried corner(s): that's where the other surface shows.
                            var buried = Vector3.zero;
                            if (f0 < 0f) buried += wv[i0]; if (f1 < 0f) buried += wv[i1]; if (f2 < 0f) buried += wv[i2];
                            int nb = (f0 < 0f ? 1 : 0) + (f1 < 0f ? 1 : 0) + (f2 < 0f ? 1 : 0);
                            buried /= nb;
                            if (SmallerSide(scene, r, piece, cross[0].p))
                                AddStrip(strips, scene, piece, cross[0].p, cross[1].p, buried, w, reach, cross[0].v, cross[1].v, look);
                        }
                    }

                    // ---- the rim of a piece resting on another surface: where its normal turns from facing away from that
                    // surface to facing into it (the bottom edge of a scarf with some thickness lying on the body)
                    if (!float.IsNaN(f0) && !float.IsNaN(f1) && !float.IsNaN(f2)
                        && Mathf.Max(f0, Mathf.Max(f1, f2)) <= k_RimReach && Mathf.Min(f0, Mathf.Min(f1, f2)) >= -k_RimReach)
                    {
                        float g0 = Vector3.Dot(nW[i0], fN[i0]), g1 = Vector3.Dot(nW[i1], fN[i1]), g2 = Vector3.Dot(nW[i2], fN[i2]);
                        var rim = new List<(Vector3 p, int v)>(2);
                        void RimEdge(int a, int b, float ga, float gb)
                        {
                            if ((ga < 0f) == (gb < 0f)) return;
                            float u = ga / (ga - gb);
                            rim.Add((Vector3.Lerp(wv[a], wv[b], u), u < 0.5f ? a : b));
                        }
                        RimEdge(i0, i1, g0, g1); RimEdge(i1, i2, g1, g2); RimEdge(i2, i0, g2, g0);
                        if (rim.Count == 2)
                        {
                            // Outwards: the way the rim faces, along the surface it rests on.
                            var up = (fN[i0] + fN[i1] + fN[i2]).normalized;
                            var facing = nW[i0] + nW[i1] + nW[i2];
                            facing -= up * Vector3.Dot(facing, up);
                            var mid = (rim[0].p + rim[1].p) * 0.5f;
                            if (facing.sqrMagnitude > 1e-8f && SmallerSide(scene, r, piece, mid))
                                AddStrip(strips, scene, piece, rim[0].p, rim[1].p, mid + facing.normalized * 0.01f, w, reach, rim[0].v, rim[1].v, look);
                        }
                    }

                    // ---- an open hem lying on another surface
                    for (int e = 0; e < 3; e++)
                    {
                        int a = t[k * 3 + e], b = t[k * 3 + (e + 1) % 3], c = t[k * 3 + (e + 2) % 3];
                        if (edgeUse[EdgeKey(a, b)] != 1) continue;
                        float fa = f[a], fb = f[b];
                        if (float.IsNaN(fa) || float.IsNaN(fb) || fa < 0f || fb < 0f || fa > k_RimReach || fb > k_RimReach) continue;
                        // Away from the triangle: past the hem.
                        var mid = (wv[a] + wv[b]) * 0.5f;
                        var away = mid + (mid - wv[c]);
                        if (SmallerSide(scene, r, piece, mid))
                            AddStrip(strips, scene, piece, wv[a], wv[b], away, w, reach, a, b, look);
                    }
                }

                DropCovered(strips, am);
            }
            if (strips.Count == 0) return 0;
            MakeObject(r, mesh, strips, wv, folder);
            return strips.Count;
        }

        /// <summary>
        /// When the met surface is another piece of the same renderer, true only for the smaller of the two pieces,
        /// so a bell's ring draws its line on the bell and the bell doesn't draw one on the ring as well.
        /// </summary>
        static bool SmallerSide(Scene scene, Renderer r, int piece, Vector3 p)
        {
            if (scene.grid == null || !scene.grid.Nearest(p, out int tri, out _, out _, piece, 0.05f)) return true;
            int other = scene.owner[tri];
            if (scene.pieceRenderer[other] != r) return true;
            return scene.pieceSize[piece] < scene.pieceSize[other] || (scene.pieceSize[piece] == scene.pieceSize[other] && piece < other);
        }

        static void AddStrip(List<Strip> strips, Scene scene, int piece, Vector3 p0, Vector3 p1, Vector3 towards, float w,
            float reach, int v0, int v1, Material look)
        {
            var dir = p1 - p0;
            float len = dir.magnitude;
            if (len < 1e-6f) return;
            dir /= len;
            // Overlap the neighbours a little so the joints between strips don't show gaps.
            p0 -= dir * (w * 0.4f);
            p1 += dir * (w * 0.4f);
            float lift = Mathf.Max(0.001f, w * 0.25f);
            if (!scene.Surface(p0, piece, reach, out var q0, out var n0, out _)) return;
            if (!scene.Surface(p1, piece, reach, out var q1, out var n1, out _)) return;
            var n = (n0 + n1).normalized;
            var side = Vector3.Cross(n, q1 - q0).normalized;
            var mid = (q0 + q1) * 0.5f;
            if (Vector3.Dot(side, towards - mid) < 0f) side = -side;
            Vector3 Onto(Vector3 p, Vector3 fallbackN)
            {
                return scene.Surface(p, piece, reach, out var q, out var qn, out _) ? q + qn * lift : p + fallbackN * lift;
            }
            var s = new Strip
            {
                a = q0 + n0 * lift,
                b = q1 + n1 * lift,
                c = Onto(q1 + side * w, n1),
                d = Onto(q0 + side * w, n0),
                va = v0, vb = v1,
                look = look,
                end0 = p0 + dir * (w * 0.4f), end1 = p1 - dir * (w * 0.4f), side = side,
                v0 = v0, v1 = v1, piece = piece, w = w,
            };
            // Front faces point away from the surface.
            if (Vector3.Dot(Vector3.Cross(s.b - s.a, s.d - s.a), n) < 0f) { (s.a, s.b) = (s.b, s.a); (s.c, s.d) = (s.d, s.c); (s.va, s.vb) = (s.vb, s.va); }
            strips.Add(s);
        }

        /// <summary>
        /// Strips that end up under the piece itself (where the body pokes up just beneath a scarf without coming
        /// through it) would show through it as stray lines. A strip is kept only if, looking straight up off the
        /// surface it lies on, the piece isn't right there above it.
        /// </summary>
        static void DropCovered(List<Strip> strips, AvatarMesh own)
        {
            if (strips.Count == 0) return;
            var bvh = new Bvh();
            bvh.Build(new[] { own });
            if (bvh.TriangleCount == 0) return;
            strips.RemoveAll(s =>
            {
                var up = Vector3.Cross(s.b - s.a, s.d - s.a).normalized;
                if (up.sqrMagnitude < 0.5f) return false;
                int covered = 0;
                foreach (var p in new[] { (s.c + s.d) * 0.5f, s.c, s.d })
                    if (bvh.Raycast(new Ray(p, up), out _, k_CoverCheck)) covered++;
                return covered >= 2;
            });
        }

        static Material Look(AvatarMesh am, int triangle)
        {
            var m = am.MaterialOf(am.SubmeshOf(triangle));
            return OutlineFix.IsOutlined(m) ? m : null;
        }

        /// <summary>The outline's width in metres, as Poiyomi draws it at a normal viewing distance.</summary>
        static float Width(Material m, Renderer r)
        {
            float w = m.HasProperty("_LineWidth") ? m.GetFloat("_LineWidth") * 0.01f : 0.002f;
            if (m.HasProperty("_OutlineSpace") && m.GetFloat("_OutlineSpace") < 0.5f) w *= Mathf.Abs(r.transform.lossyScale.x);
            return Mathf.Clamp(w, 0.0003f, 0.03f);
        }

        // ------------------------------------------------------------------ the object

        static string NameFor(Renderer r) => r.name + k_Suffix;

        public static void Remove(Renderer r)
        {
            if (r == null) return;
            for (int i = r.transform.childCount - 1; i >= 0; i--)
            {
                var c = r.transform.GetChild(i);
                if (c.name == NameFor(r)) Undo.DestroyObjectImmediate(c.gameObject);
            }
        }

        static void MakeObject(Renderer r, Mesh source, List<Strip> strips, Vector3[] posedWorld, string folder)
        {
            var smr = r as SkinnedMeshRenderer;
            var weights = source.boneWeights;
            bool skinned = smr != null && smr.bones.Length > 0 && weights.Length == source.vertexCount;
            var bindposes = source.bindposes;
            var bones = skinned ? smr.bones : null;

            // Posed world -> the mesh's own (bind) space, through the bones the strip follows.
            Matrix4x4 ToMesh(int v)
            {
                if (!skinned) return r.transform.worldToLocalMatrix;
                var bw = weights[v];
                var sum = new Matrix4x4();
                void Add(int bi, float wt)
                {
                    if (wt <= 0f || bi < 0 || bi >= bones.Length || bones[bi] == null || bi >= bindposes.Length) return;
                    var m = bones[bi].localToWorldMatrix * bindposes[bi];
                    for (int i = 0; i < 16; i++) sum[i] += m[i] * wt;
                }
                Add(bw.boneIndex0, bw.weight0); Add(bw.boneIndex1, bw.weight1); Add(bw.boneIndex2, bw.weight2); Add(bw.boneIndex3, bw.weight3);
                sum[15] = 1f;
                return sum.determinant != 0f ? sum.inverse : r.transform.worldToLocalMatrix;
            }

            var looks = new List<Material>();
            var lineMaterials = new List<Material>();
            var verts = new List<Vector3>();
            var bw4 = new List<BoneWeight>();
            var perLook = new List<List<int>>();
            var cache = new Dictionary<int, Matrix4x4>();
            Matrix4x4 Cached(int v) { if (!cache.TryGetValue(v, out var m)) cache[v] = m = ToMesh(v); return m; }
            foreach (var s in strips)
            {
                int li = looks.IndexOf(s.look);
                if (li < 0) { li = looks.Count; looks.Add(s.look); perLook.Add(new List<int>()); }
                int b0 = verts.Count;
                var m0 = Cached(s.va); var m1 = Cached(s.vb);
                verts.Add(m0.MultiplyPoint3x4(s.a)); verts.Add(m1.MultiplyPoint3x4(s.b));
                verts.Add(m1.MultiplyPoint3x4(s.c)); verts.Add(m0.MultiplyPoint3x4(s.d));
                if (skinned) { bw4.Add(weights[s.va]); bw4.Add(weights[s.vb]); bw4.Add(weights[s.vb]); bw4.Add(weights[s.va]); }
                var list = perLook[li];
                list.Add(b0); list.Add(b0 + 1); list.Add(b0 + 2);
                list.Add(b0); list.Add(b0 + 2); list.Add(b0 + 3);
            }

            // One lines mesh per renderer, refilled in place when run again (cleared first: copying a mesh of another
            // size over it leaves the renderer with a stale vertex layout).
            string path = folder + "/" + ProjectIO.Safe(r.transform.root.name + " " + r.name) + " lines.asset";
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            bool isNew = mesh == null;
            if (isNew) mesh = new Mesh();
            else mesh.Clear();
            mesh.name = System.IO.Path.GetFileNameWithoutExtension(path);   // Unity warns when it differs from the file name
            mesh.indexFormat = verts.Count > 65000 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;
            mesh.SetVertices(verts);
            mesh.subMeshCount = looks.Count;
            for (int i = 0; i < looks.Count; i++) mesh.SetTriangles(perLook[i], i);
            mesh.RecalculateNormals();
            if (skinned) { mesh.boneWeights = bw4.ToArray(); mesh.bindposes = bindposes; }
            mesh.RecalculateBounds();
            if (isNew) AssetDatabase.CreateAsset(mesh, path);
            else EditorUtility.SetDirty(mesh);
            foreach (var look in looks) lineMaterials.Add(LineMaterial(look, folder));

            var go = new GameObject(NameFor(r));
            Undo.RegisterCreatedObjectUndo(go, "Fix Outlines");
            go.transform.SetParent(r.transform, false);
            go.layer = r.gameObject.layer;
            if (skinned)
            {
                var lines = go.AddComponent<SkinnedMeshRenderer>();
                lines.bones = smr.bones;
                lines.rootBone = smr.rootBone;
                lines.sharedMesh = mesh;
                lines.sharedMaterials = lineMaterials.ToArray();
                lines.localBounds = smr.localBounds;
                lines.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                lines.probeAnchor = smr.probeAnchor;
            }
            else
            {
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var lines = go.AddComponent<MeshRenderer>();
                lines.sharedMaterials = lineMaterials.ToArray();
                lines.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
        }

        /// <summary>A flat, two-sided material in the outline's color (one per color, reused).</summary>
        static Material LineMaterial(Material look, string folder)
        {
            var color = look.HasProperty("_LineColor") ? look.GetColor("_LineColor") : Color.black;
            color.a = 1f;
            string path = folder + "/Outline Line " + ColorUtility.ToHtmlStringRGB(color) + ".mat";
            var shader = Shader.Find("AviTools/Outline Line") ?? Shader.Find("Unlit/Color");
            var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (existing != null)
            {
                if (existing.shader != shader) { existing.shader = shader; existing.color = color; EditorUtility.SetDirty(existing); }
                return existing;
            }
            var mat = new Material(shader) { name = "Outline Line " + ColorUtility.ToHtmlStringRGB(color) };
            mat.color = color;
            AssetDatabase.CreateAsset(mat, path);
            return mat;
        }
    }
}
