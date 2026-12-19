using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// Every vertex attribute, submesh, bone weight and blend shape of a mesh in plain lists, so vertices can be
    /// remapped, submeshes merged and outline vertices appended, then written out as a new mesh. The source mesh is
    /// never changed.
    /// </summary>
    sealed class MeshData
    {
        public sealed class Frame
        {
            public float weight;
            public List<Vector3> dv, dn, dt;
        }

        public sealed class Shape
        {
            public string name;
            public readonly List<Frame> frames = new List<Frame>();
        }

        public string name;
        public readonly List<Vector3> pos = new List<Vector3>();
        public List<Vector3> nrm;
        public List<Vector4> tan;
        public List<Color32> col;
        public readonly List<Vector4>[] uv = new List<Vector4>[8];
        public readonly int[] uvDim = new int[8];
        public List<byte> bonesPer;
        public List<BoneWeight1> weights;
        List<int> m_WeightStart;
        public Matrix4x4[] bindposes;
        public readonly List<List<int>> subs = new List<List<int>>();
        public readonly List<MeshTopology> topo = new List<MeshTopology>();
        public readonly List<Shape> shapes = new List<Shape>();

        public int VertexCount => pos.Count;

        public static MeshData Read(Mesh m)
        {
            var d = new MeshData { name = m.name };
            int n = m.vertexCount;
            m.GetVertices(d.pos);
            if (m.HasVertexAttribute(VertexAttribute.Normal)) { d.nrm = new List<Vector3>(n); m.GetNormals(d.nrm); }
            if (m.HasVertexAttribute(VertexAttribute.Tangent)) { d.tan = new List<Vector4>(n); m.GetTangents(d.tan); }
            if (m.HasVertexAttribute(VertexAttribute.Color)) { d.col = new List<Color32>(n); m.GetColors(d.col); }
            for (int c = 0; c < 8; c++)
            {
                var attr = VertexAttribute.TexCoord0 + c;
                if (!m.HasVertexAttribute(attr)) continue;
                d.uvDim[c] = Mathf.Clamp(m.GetVertexAttributeDimension(attr), 2, 4);
                d.uv[c] = new List<Vector4>(n);
                m.GetUVs(c, d.uv[c]);
            }

            var per = m.GetBonesPerVertex();
            if (per.Length == n && n > 0)
            {
                var all = m.GetAllBoneWeights();
                d.bonesPer = new List<byte>(per.ToArray());
                d.weights = new List<BoneWeight1>(all.ToArray());
                d.bindposes = m.bindposes;
            }

            for (int s = 0; s < m.subMeshCount; s++)
            {
                var desc = m.GetSubMesh(s);
                d.topo.Add(desc.topology);
                d.subs.Add(new List<int>(m.GetIndices(s)));
            }

            if (m.blendShapeCount > 0)
            {
                var dv = new Vector3[n];
                var dn = new Vector3[n];
                var dt = new Vector3[n];
                for (int s = 0; s < m.blendShapeCount; s++)
                {
                    var shape = new Shape { name = m.GetBlendShapeName(s) };
                    for (int f = 0; f < m.GetBlendShapeFrameCount(s); f++)
                    {
                        m.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                        shape.frames.Add(new Frame
                        {
                            weight = m.GetBlendShapeFrameWeight(s, f),
                            dv = new List<Vector3>(dv), dn = new List<Vector3>(dn), dt = new List<Vector3>(dt),
                        });
                    }
                    d.shapes.Add(shape);
                }
            }
            return d;
        }

        /// <summary>Appends a copy of vertex <paramref name="src"/> (every attribute, weight and blend shape delta). Returns its index.</summary>
        public int CopyVertex(int src)
        {
            int index = pos.Count;
            pos.Add(pos[src]);
            nrm?.Add(nrm[src]);
            tan?.Add(tan[src]);
            col?.Add(col[src]);
            for (int c = 0; c < 8; c++) uv[c]?.Add(uv[c][src]);
            if (bonesPer != null)
            {
                EnsureWeightStart();
                int start = m_WeightStart[src], count = bonesPer[src];
                m_WeightStart.Add(weights.Count);
                bonesPer.Add((byte)count);
                for (int i = 0; i < count; i++) weights.Add(weights[start + i]);
            }
            foreach (var s in shapes)
                foreach (var f in s.frames)
                {
                    f.dv.Add(f.dv[src]);
                    f.dn.Add(f.dn[src]);
                    f.dt.Add(f.dt[src]);
                }
            return index;
        }

        /// <summary>Drops every vertex from <paramref name="count"/> on (those must not be used by any submesh left).</summary>
        public void Truncate(int count)
        {
            if (count >= pos.Count) return;
            int extra = pos.Count - count;
            pos.RemoveRange(count, extra);
            nrm?.RemoveRange(count, extra);
            tan?.RemoveRange(count, extra);
            col?.RemoveRange(count, extra);
            for (int c = 0; c < 8; c++) uv[c]?.RemoveRange(count, extra);
            if (bonesPer != null)
            {
                EnsureWeightStart();
                int w = m_WeightStart[count];
                weights.RemoveRange(w, weights.Count - w);
                bonesPer.RemoveRange(count, extra);
                m_WeightStart.RemoveRange(count, m_WeightStart.Count - count);
            }
            foreach (var sh in shapes)
                foreach (var f in sh.frames)
                {
                    f.dv.RemoveRange(count, extra);
                    f.dn.RemoveRange(count, extra);
                    f.dt.RemoveRange(count, extra);
                }
        }

        void EnsureWeightStart()
        {
            if (m_WeightStart != null) return;
            m_WeightStart = new List<int>(bonesPer.Count + 1);
            int acc = 0;
            foreach (var b in bonesPer) { m_WeightStart.Add(acc); acc += b; }
        }

        /// <summary>The strongest bone of a vertex, or -1 when it has none.</summary>
        public int MainBone(int v)
        {
            if (bonesPer == null) return -1;
            EnsureWeightStart();
            int start = m_WeightStart[v], count = bonesPer[v], best = -1;
            float w = -1f;
            for (int i = 0; i < count; i++)
                if (weights[start + i].weight > w) { w = weights[start + i].weight; best = weights[start + i].boneIndex; }
            return best;
        }

        public Mesh Build(string meshName)
        {
            var m = new Mesh { name = meshName };
            int n = pos.Count;
            m.indexFormat = n > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            m.SetVertices(pos);
            if (nrm != null) m.SetNormals(nrm);
            if (tan != null) m.SetTangents(tan);
            if (col != null) m.SetColors(col);
            for (int c = 0; c < 8; c++)
            {
                if (uv[c] == null) continue;
                switch (uvDim[c])
                {
                    case 2:
                        var l2 = new List<Vector2>(n);
                        foreach (var v in uv[c]) l2.Add(v);
                        m.SetUVs(c, l2);
                        break;
                    case 3:
                        var l3 = new List<Vector3>(n);
                        foreach (var v in uv[c]) l3.Add(v);
                        m.SetUVs(c, l3);
                        break;
                    default:
                        m.SetUVs(c, uv[c]);
                        break;
                }
            }
            if (bonesPer != null)
            {
                var per = new NativeArray<byte>(bonesPer.ToArray(), Allocator.Temp);
                var all = new NativeArray<BoneWeight1>(weights.ToArray(), Allocator.Temp);
                m.SetBoneWeights(per, all);
                per.Dispose();
                all.Dispose();
                m.bindposes = bindposes;
            }
            m.subMeshCount = subs.Count;
            for (int s = 0; s < subs.Count; s++) m.SetIndices(subs[s], topo[s], s, false);
            foreach (var s in shapes)
                foreach (var f in s.frames)
                    m.AddBlendShapeFrame(s.name, f.weight, f.dv.ToArray(), f.dn.ToArray(), f.dt.ToArray());
            m.RecalculateBounds();
            return m;
        }
    }
}
