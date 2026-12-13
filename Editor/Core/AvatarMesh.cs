using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// One renderer of the avatar, with its geometry baked in the current pose. Triangles of every submesh are
    /// stored back to back, so a single triangle index identifies a polygon across the whole renderer.
    /// </summary>
    public sealed class AvatarMesh : IDisposable
    {
        public readonly Renderer Renderer;
        public readonly SkinnedMeshRenderer Skinned;
        public readonly Mesh SourceMesh;

        /// <summary>The mesh to draw for painting: the posed bake for skinned meshes, the shared mesh otherwise.</summary>
        public Mesh Baked => Skinned != null ? m_Baked : SourceMesh;
        /// <summary>Transform from <see cref="Baked"/> space to world space.</summary>
        public Matrix4x4 Matrix { get; private set; } = Matrix4x4.identity;

        public Vector3[] WorldVertices { get; private set; } = Array.Empty<Vector3>();
        public Vector2[] UV { get; }
        public int[] Triangles { get; }
        public int TriangleCount { get; }
        public int SubmeshCount { get; }
        readonly int[] m_SubmeshStart;   // first triangle of each submesh, plus a final end entry

        public bool Pickable => Renderer != null && Renderer.enabled && Renderer.gameObject.activeInHierarchy;

        Mesh m_Baked;
        readonly List<Vector3> m_Scratch = new List<Vector3>();
        int[] m_Islands;
        Mesh m_UVMesh;
        long m_Signature = long.MinValue;

        public AvatarMesh(Renderer renderer, Mesh mesh)
        {
            Renderer = renderer;
            Skinned = renderer as SkinnedMeshRenderer;
            SourceMesh = mesh;

            SubmeshCount = mesh.subMeshCount;
            m_SubmeshStart = new int[SubmeshCount + 1];
            var all = new List<int>();
            var tmp = new List<int>();
            for (int s = 0; s < SubmeshCount; s++)
            {
                m_SubmeshStart[s] = all.Count / 3;
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                mesh.GetTriangles(tmp, s);
                all.AddRange(tmp);
            }
            m_SubmeshStart[SubmeshCount] = all.Count / 3;
            Triangles = all.ToArray();
            TriangleCount = Triangles.Length / 3;

            var uv = new List<Vector2>();
            mesh.GetUVs(0, uv);
            UV = uv.Count == mesh.vertexCount ? uv.ToArray() : new Vector2[mesh.vertexCount];

            if (Skinned != null) m_Baked = new Mesh { name = mesh.name + " (Avi Tools bake)", hideFlags = HideFlags.HideAndDontSave };
        }

        public int SubmeshStart(int submesh) => m_SubmeshStart[submesh];
        public int SubmeshEnd(int submesh) => m_SubmeshStart[submesh + 1];

        public int SubmeshOf(int triangle)
        {
            int lo = 0, hi = SubmeshCount - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (m_SubmeshStart[mid] <= triangle) lo = mid; else hi = mid - 1;
            }
            return lo;
        }

        /// <summary>The material drawn on a submesh (Unity repeats the last submesh for extra materials; those are ignored).</summary>
        public Material MaterialOf(int submesh)
        {
            var mats = Renderer.sharedMaterials;
            return submesh < mats.Length ? mats[submesh] : null;
        }

        /// <summary>Cheap fingerprint of everything that moves the surface: bones, blendshapes and the renderer transform.</summary>
        public long ComputeSignature()
        {
            unchecked
            {
                long h = 17;
                void Add(float f) => h = h * 31 + f.GetHashCode();
                void AddMatrix(Transform t)
                {
                    var p = t.position; var r = t.rotation; var s = t.lossyScale;
                    Add(p.x); Add(p.y); Add(p.z); Add(r.x); Add(r.y); Add(r.z); Add(r.w); Add(s.x); Add(s.y); Add(s.z);
                }
                if (Renderer == null) return 0;
                AddMatrix(Renderer.transform);
                h = h * 31 + (Pickable ? 1 : 0);
                if (Skinned != null)
                {
                    foreach (var b in Skinned.bones)
                        if (b != null) AddMatrix(b);
                    for (int i = 0, n = SourceMesh.blendShapeCount; i < n; i++) Add(Skinned.GetBlendShapeWeight(i));
                }
                return h;
            }
        }

        /// <summary>Re-bakes the posed surface if anything moved. Returns true when the geometry changed.</summary>
        public bool Refresh(bool force = false)
        {
            long sig = ComputeSignature();
            if (!force && sig == m_Signature) return false;
            m_Signature = sig;

            var t = Renderer.transform;
            if (Skinned != null)
            {
                Skinned.BakeMesh(m_Baked, true);
                Matrix = BakeMatrix(t);
                m_Baked.GetVertices(m_Scratch);
            }
            else
            {
                Matrix = t.localToWorldMatrix;
                SourceMesh.GetVertices(m_Scratch);
            }

            int n = m_Scratch.Count;
            if (WorldVertices.Length != n) WorldVertices = new Vector3[n];
            var m = Matrix;
            for (int i = 0; i < n; i++) WorldVertices[i] = m.MultiplyPoint3x4(m_Scratch[i]);
            return true;
        }

        int m_BakeSpace = -1;   // 0: baked with the transform's scale, 1: without it

        /// <summary>
        /// Where the baked skinned mesh sits in the world. Whether the bake already holds the renderer's scale depends
        /// on how the model was imported (props with a scaled transform, like a tail at scale 100 under a 0.01 parent,
        /// differ from the body), so the first bake picks whichever placement lands on the renderer's own bounds.
        /// </summary>
        Matrix4x4 BakeMatrix(Transform t)
        {
            var unscaled = Matrix4x4.TRS(t.position, t.rotation, Vector3.one);
            var scaled = t.localToWorldMatrix;
            if (m_BakeSpace < 0)
            {
                var b = m_Baked.bounds;
                var target = Skinned.bounds;
                float Score(Matrix4x4 m)
                {
                    var wb = GeometryUtility.CalculateBounds(new[]
                    {
                        b.min, b.max, new Vector3(b.min.x, b.min.y, b.max.z), new Vector3(b.min.x, b.max.y, b.min.z),
                        new Vector3(b.max.x, b.min.y, b.min.z), new Vector3(b.min.x, b.max.y, b.max.z),
                        new Vector3(b.max.x, b.min.y, b.max.z), new Vector3(b.max.x, b.max.y, b.min.z),
                    }, m);
                    return (wb.center - target.center).magnitude + (wb.size - target.size).magnitude;
                }
                bool uniformOne = (t.lossyScale - Vector3.one).sqrMagnitude < 1e-6f;
                m_BakeSpace = uniformOne || Score(unscaled) <= Score(scaled) ? 0 : 1;
            }
            return m_BakeSpace == 0 ? unscaled : scaled;
        }

        /// <summary>
        /// Connected part id for every triangle, like Blender's "select linked" (L): triangles of the same submesh that
        /// share a corner (same place and same UV) belong together, so parts split by a UV seam stay apart even when
        /// their vertices touch in 3D, and separate pieces stay apart even when their UVs overlap.
        /// </summary>
        public int[] Islands
        {
            get
            {
                if (m_Islands != null) return m_Islands;
                var parent = new int[TriangleCount];
                for (int i = 0; i < parent.Length; i++) parent[i] = i;
                int Find(int x)
                {
                    while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                    return x;
                }
                // Joined where they share a corner in 3D with the same UV there, like Blender's L: pieces that only
                // touch in the UV map (overlapping UVs, or a mesh with no real UVs) stay apart, and so do parts split by a
                // UV seam.
                var pos = SourceMesh.vertices;
                var size = SourceMesh.bounds.size;
                float q = 1e5f / Mathf.Max(1e-6f, Mathf.Max(size.x, Mathf.Max(size.y, size.z)));
                var first = new Dictionary<(int, long, long, long, long, long), int>(TriangleCount);
                for (int s = 0; s < SubmeshCount; s++)
                {
                    first.Clear();
                    for (int t = SubmeshStart(s), end = SubmeshEnd(s); t < end; t++)
                    {
                        for (int k = 0; k < 3; k++)
                        {
                            int vi = Triangles[t * 3 + k];
                            var uv = UV[vi];
                            var p = vi < pos.Length ? pos[vi] : Vector3.zero;
                            var key = (s, (long)Mathf.Round(uv.x * 262144f), (long)Mathf.Round(uv.y * 262144f),
                                (long)Mathf.Round(p.x * q), (long)Mathf.Round(p.y * q), (long)Mathf.Round(p.z * q));
                            if (!first.TryGetValue(key, out int other)) { first.Add(key, t); continue; }
                            int ra = Find(t), rb = Find(other);
                            if (ra != rb) parent[ra] = rb;
                        }
                    }
                }
                var islands = new int[TriangleCount];
                for (int t = 0; t < TriangleCount; t++) islands[t] = Find(t);
                return m_Islands = islands;
            }
        }

        /// <summary>A mesh whose positions are the UVs, with the same submeshes, for drawing straight into texture space.</summary>
        public Mesh UVMesh
        {
            get
            {
                if (m_UVMesh != null) return m_UVMesh;
                m_UVMesh = new Mesh { name = SourceMesh.name + " (UV)", hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
                var pos = new Vector3[UV.Length];
                for (int i = 0; i < UV.Length; i++) pos[i] = UV[i];
                m_UVMesh.vertices = pos;
                m_UVMesh.subMeshCount = SubmeshCount;
                for (int s = 0; s < SubmeshCount; s++)
                {
                    int start = SubmeshStart(s), count = SubmeshEnd(s) - start;
                    var idx = new int[count * 3];
                    Array.Copy(Triangles, start * 3, idx, 0, idx.Length);
                    m_UVMesh.SetTriangles(idx, s, false);
                }
                m_UVMesh.bounds = new Bounds(new Vector3(0.5f, 0.5f, 0f), new Vector3(1e4f, 1e4f, 1f));
                return m_UVMesh;
            }
        }

        /// <summary>UV-space mesh holding only the given triangles of one submesh (null when there are none).</summary>
        public Mesh UVSubset(int submesh, Func<int, bool> include)
        {
            var idx = new List<int>();
            for (int t = SubmeshStart(submesh), end = SubmeshEnd(submesh); t < end; t++)
            {
                if (!include(t)) continue;
                idx.Add(Triangles[t * 3]); idx.Add(Triangles[t * 3 + 1]); idx.Add(Triangles[t * 3 + 2]);
            }
            if (idx.Count == 0) return null;
            var m = new Mesh { hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
            m.vertices = UVMesh.vertices;
            m.SetTriangles(idx, 0, false);
            m.bounds = UVMesh.bounds;
            return m;
        }

        /// <summary>Area-weighted texels per world meter of a submesh's surface, for a texture of the given width.</summary>
        public void AccumulateDensity(int submesh, ref double uvArea, ref double worldArea)
        {
            var v = WorldVertices;
            for (int t = SubmeshStart(submesh), end = SubmeshEnd(submesh); t < end; t++)
            {
                int a = Triangles[t * 3], b = Triangles[t * 3 + 1], c = Triangles[t * 3 + 2];
                worldArea += Vector3.Cross(v[b] - v[a], v[c] - v[a]).magnitude * 0.5;
                var ua = UV[a]; var ub = UV[b]; var uc = UV[c];
                uvArea += Math.Abs((ub.x - ua.x) * (uc.y - ua.y) - (uc.x - ua.x) * (ub.y - ua.y)) * 0.5;
            }
        }

        public void Dispose()
        {
            if (m_Baked != null) UnityEngine.Object.DestroyImmediate(m_Baked);
            if (m_UVMesh != null) UnityEngine.Object.DestroyImmediate(m_UVMesh);
        }
    }
}
