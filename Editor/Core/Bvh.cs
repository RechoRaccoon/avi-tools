using System;
using System.Collections.Generic;
using UnityEngine;

namespace AviTools
{
    /// <summary>Triangle hit returned by <see cref="Bvh.Raycast"/>.</summary>
    public struct MeshHit
    {
        public int mesh;          // index into AvatarMeshes.Meshes
        public int triangle;      // triangle index inside that mesh (all submeshes, in order)
        public Vector3 point;
        public Vector3 normal;    // face normal, facing the ray origin
        public Vector3 barycentric;
        public float distance;
    }

    /// <summary>
    /// Bounding volume hierarchy over world-space triangles of every avatar mesh. Built once per pose,
    /// it answers ray casts and box queries in microseconds, so hover and strokes never touch the full mesh.
    /// </summary>
    public sealed class Bvh
    {
        struct Node
        {
            public Vector3 min, max;
            public int start, count;   // leaf: triangle range in m_Order; inner: count == 0, start = right child
        }

        const int k_LeafSize = 6;

        Node[] m_Nodes = Array.Empty<Node>();
        int m_NodeCount;
        int[] m_Order = Array.Empty<int>();   // permutation of global triangle ids
        Vector3[] m_A = Array.Empty<Vector3>(), m_B = Array.Empty<Vector3>(), m_C = Array.Empty<Vector3>();
        Vector3[] m_Centroid = Array.Empty<Vector3>();
        int[] m_TriMesh = Array.Empty<int>();
        int[] m_TriLocal = Array.Empty<int>();
        int m_TriCount;
        readonly int[] m_Stack = new int[128];
        readonly Stack<int> m_QueryStack = new Stack<int>(64);

        public int TriangleCount => m_TriCount;

        public void Build(IReadOnlyList<AvatarMesh> meshes)
        {
            int total = 0;
            for (int i = 0; i < meshes.Count; i++)
                if (meshes[i].Pickable) total += meshes[i].TriangleCount;

            if (m_A.Length < total)
            {
                m_A = new Vector3[total];
                m_B = new Vector3[total];
                m_C = new Vector3[total];
                m_Centroid = new Vector3[total];
                m_TriMesh = new int[total];
                m_TriLocal = new int[total];
                m_Order = new int[total];
            }
            m_TriCount = total;

            int t = 0;
            for (int mi = 0; mi < meshes.Count; mi++)
            {
                var m = meshes[mi];
                if (!m.Pickable) continue;
                var v = m.WorldVertices;
                var idx = m.Triangles;
                for (int k = 0, n = m.TriangleCount; k < n; k++, t++)
                {
                    var a = v[idx[k * 3]];
                    var b = v[idx[k * 3 + 1]];
                    var c = v[idx[k * 3 + 2]];
                    m_A[t] = a; m_B[t] = b; m_C[t] = c;
                    m_Centroid[t] = (a + b + c) * (1f / 3f);
                    m_TriMesh[t] = mi;
                    m_TriLocal[t] = k;
                    m_Order[t] = t;
                }
            }

            int maxNodes = Math.Max(1, 2 * (total / k_LeafSize + 1));
            if (m_Nodes.Length < maxNodes) m_Nodes = new Node[maxNodes];
            m_NodeCount = 0;
            if (total == 0) return;
            BuildNode(0, total);
        }

        int BuildNode(int start, int count)
        {
            int index = m_NodeCount++;
            if (index >= m_Nodes.Length) Array.Resize(ref m_Nodes, m_Nodes.Length * 2);

            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = -min;
            Vector3 cmin = min, cmax = max;
            for (int i = start, end = start + count; i < end; i++)
            {
                int tri = m_Order[i];
                min = Vector3.Min(min, Vector3.Min(m_A[tri], Vector3.Min(m_B[tri], m_C[tri])));
                max = Vector3.Max(max, Vector3.Max(m_A[tri], Vector3.Max(m_B[tri], m_C[tri])));
                cmin = Vector3.Min(cmin, m_Centroid[tri]);
                cmax = Vector3.Max(cmax, m_Centroid[tri]);
            }

            if (count <= k_LeafSize)
            {
                m_Nodes[index] = new Node { min = min, max = max, start = start, count = count };
                return index;
            }

            var ext = cmax - cmin;
            int axis = ext.x > ext.y ? (ext.x > ext.z ? 0 : 2) : (ext.y > ext.z ? 1 : 2);
            int mid = start + count / 2;
            if (ext[axis] > 0f) Select(start, start + count - 1, mid, axis);

            // Children are stored as: left = index + 1, right = stored in start.
            m_Nodes[index] = new Node { min = min, max = max, count = 0 };
            BuildNode(start, mid - start);
            int right = BuildNode(mid, start + count - mid);
            m_Nodes[index].start = right;
            return index;
        }

        // Quickselect on centroid[axis] so that m_Order[k] is in its sorted position.
        void Select(int lo, int hi, int k, int axis)
        {
            while (hi > lo)
            {
                float pivot = m_Centroid[m_Order[(lo + hi) >> 1]][axis];
                int i = lo, j = hi;
                while (i <= j)
                {
                    while (m_Centroid[m_Order[i]][axis] < pivot) i++;
                    while (m_Centroid[m_Order[j]][axis] > pivot) j--;
                    if (i <= j)
                    {
                        (m_Order[i], m_Order[j]) = (m_Order[j], m_Order[i]);
                        i++; j--;
                    }
                }
                if (k <= j) hi = j;
                else if (k >= i) lo = i;
                else return;
            }
        }

        static bool RayBox(Vector3 o, Vector3 invD, Vector3 min, Vector3 max, float maxT, out float tNear)
        {
            float tx1 = (min.x - o.x) * invD.x, tx2 = (max.x - o.x) * invD.x;
            float tmin = Math.Min(tx1, tx2), tmax = Math.Max(tx1, tx2);
            float ty1 = (min.y - o.y) * invD.y, ty2 = (max.y - o.y) * invD.y;
            tmin = Math.Max(tmin, Math.Min(ty1, ty2)); tmax = Math.Min(tmax, Math.Max(ty1, ty2));
            float tz1 = (min.z - o.z) * invD.z, tz2 = (max.z - o.z) * invD.z;
            tmin = Math.Max(tmin, Math.Min(tz1, tz2)); tmax = Math.Min(tmax, Math.Max(tz1, tz2));
            tNear = tmin;
            return tmax >= Math.Max(tmin, 0f) && tmin < maxT;
        }

        public bool Raycast(Ray ray, out MeshHit hit, float maxDistance = float.MaxValue)
        {
            hit = default;
            if (m_NodeCount == 0) return false;
            var o = ray.origin;
            var d = ray.direction;
            var inv = new Vector3(1f / d.x, 1f / d.y, 1f / d.z);
            float best = maxDistance;
            int bestTri = -1;
            float bu = 0, bv = 0;

            int sp = 0;
            m_Stack[sp++] = 0;
            while (sp > 0)
            {
                int nodeIndex = m_Stack[--sp];
                ref var node = ref m_Nodes[nodeIndex];
                if (!RayBox(o, inv, node.min, node.max, best, out _)) continue;
                if (node.count > 0)
                {
                    for (int i = node.start, end = node.start + node.count; i < end; i++)
                    {
                        int tri = m_Order[i];
                        if (IntersectTriangle(o, d, m_A[tri], m_B[tri], m_C[tri], out float t, out float u, out float v) && t < best)
                        {
                            best = t; bestTri = tri; bu = u; bv = v;
                        }
                    }
                    continue;
                }
                int left = nodeIndex + 1, right = node.start;
                bool hl = RayBox(o, inv, m_Nodes[left].min, m_Nodes[left].max, best, out float tl);
                bool hr = RayBox(o, inv, m_Nodes[right].min, m_Nodes[right].max, best, out float tr);
                if (hl && hr)
                {
                    if (sp + 2 > m_Stack.Length) return Fallback(ray, out hit, maxDistance);
                    if (tl < tr) { m_Stack[sp++] = right; m_Stack[sp++] = left; }
                    else { m_Stack[sp++] = left; m_Stack[sp++] = right; }
                }
                else if (hl) m_Stack[sp++] = left;
                else if (hr) m_Stack[sp++] = right;
            }

            if (bestTri < 0) return false;
            var a = m_A[bestTri]; var b = m_B[bestTri]; var c = m_C[bestTri];
            var n = Vector3.Cross(b - a, c - a).normalized;
            if (Vector3.Dot(n, d) > 0f) n = -n;
            hit = new MeshHit
            {
                mesh = m_TriMesh[bestTri],
                triangle = m_TriLocal[bestTri],
                point = o + d * best,
                normal = n,
                barycentric = new Vector3(1f - bu - bv, bu, bv),
                distance = best,
            };
            return true;
        }

        bool Fallback(Ray ray, out MeshHit hit, float maxDistance)
        {
            // Only reached for degenerate trees deeper than the stack; a linear scan is always correct.
            hit = default;
            float best = maxDistance; int bestTri = -1; float bu = 0, bv = 0;
            for (int tri = 0; tri < m_TriCount; tri++)
                if (IntersectTriangle(ray.origin, ray.direction, m_A[tri], m_B[tri], m_C[tri], out float t, out float u, out float v) && t < best)
                { best = t; bestTri = tri; bu = u; bv = v; }
            if (bestTri < 0) return false;
            var n = Vector3.Cross(m_B[bestTri] - m_A[bestTri], m_C[bestTri] - m_A[bestTri]).normalized;
            if (Vector3.Dot(n, ray.direction) > 0f) n = -n;
            hit = new MeshHit { mesh = m_TriMesh[bestTri], triangle = m_TriLocal[bestTri], point = ray.GetPoint(best), normal = n,
                barycentric = new Vector3(1f - bu - bv, bu, bv), distance = best };
            return true;
        }

        /// <summary>Calls <paramref name="visit"/>(mesh, triangle) for every triangle whose bounds overlap the box.</summary>
        public void Query(Bounds box, Action<int, int> visit)
        {
            if (m_NodeCount == 0) return;
            var bmin = box.min; var bmax = box.max;
            var stack = m_QueryStack;
            stack.Clear();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int ni = stack.Pop();
                ref var node = ref m_Nodes[ni];
                if (node.max.x < bmin.x || node.min.x > bmax.x || node.max.y < bmin.y || node.min.y > bmax.y ||
                    node.max.z < bmin.z || node.min.z > bmax.z) continue;
                if (node.count > 0)
                {
                    for (int i = node.start, end = node.start + node.count; i < end; i++)
                    {
                        int tri = m_Order[i];
                        var tmin = Vector3.Min(m_A[tri], Vector3.Min(m_B[tri], m_C[tri]));
                        var tmax = Vector3.Max(m_A[tri], Vector3.Max(m_B[tri], m_C[tri]));
                        if (tmax.x < bmin.x || tmin.x > bmax.x || tmax.y < bmin.y || tmin.y > bmax.y ||
                            tmax.z < bmin.z || tmin.z > bmax.z) continue;
                        visit(m_TriMesh[tri], m_TriLocal[tri]);
                    }
                    continue;
                }
                stack.Push(ni + 1);
                stack.Push(node.start);
            }
        }

        /// <summary>
        /// Calls <paramref name="visit"/>(mesh, triangle) for every triangle whose screen footprint may touch a brush
        /// segment (aspect-corrected NDC endpoints, world radius). Conservative: never misses a triangle the GPU paints.
        /// </summary>
        public void QueryScreen(in StrokeView view, Vector2 a, Vector2 b, float radius, Action<int, int> visit)
        {
            if (m_NodeCount == 0) return;
            var lo = Vector2.Min(a, b);
            var hi = Vector2.Max(a, b);
            var vp = view.viewProj;
            var stack = m_QueryStack;
            stack.Clear();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int ni = stack.Pop();
                var node = m_Nodes[ni];
                if (!BoxOnScreen(view, vp, node.min, node.max, lo, hi, radius)) continue;
                if (node.count > 0)
                {
                    for (int i = node.start, end = node.start + node.count; i < end; i++)
                    {
                        int tri = m_Order[i];
                        if (TriOnScreen(view, vp, m_A[tri], m_B[tri], m_C[tri], lo, hi, radius))
                            visit(m_TriMesh[tri], m_TriLocal[tri]);
                    }
                    continue;
                }
                stack.Push(ni + 1);
                stack.Push(node.start);
            }
        }

        static bool Project(in Matrix4x4 vp, float aspect, Vector3 p, ref Vector2 min, ref Vector2 max, ref float wMin)
        {
            float x = vp.m00 * p.x + vp.m01 * p.y + vp.m02 * p.z + vp.m03;
            float y = vp.m10 * p.x + vp.m11 * p.y + vp.m12 * p.z + vp.m13;
            float w = vp.m30 * p.x + vp.m31 * p.y + vp.m32 * p.z + vp.m33;
            if (w <= 1e-5f) return false;
            float inv = 1f / w;
            var n = new Vector2(x * inv * aspect, y * inv);
            min = Vector2.Min(min, n);
            max = Vector2.Max(max, n);
            if (w < wMin) wMin = w;
            return true;
        }

        static bool Overlap(in StrokeView view, Vector2 min, Vector2 max, float wMin, Vector2 lo, Vector2 hi, float radius)
        {
            float r = view.NdcRadius(radius, wMin);
            return !(max.x < lo.x - r || min.x > hi.x + r || max.y < lo.y - r || min.y > hi.y + r);
        }

        static bool BoxOnScreen(in StrokeView view, in Matrix4x4 vp, Vector3 bmin, Vector3 bmax, Vector2 lo, Vector2 hi, float radius)
        {
            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = -min;
            float wMin = float.MaxValue;
            for (int c = 0; c < 8; c++)
            {
                var p = new Vector3((c & 1) != 0 ? bmax.x : bmin.x, (c & 2) != 0 ? bmax.y : bmin.y, (c & 4) != 0 ? bmax.z : bmin.z);
                if (!Project(vp, view.aspect, p, ref min, ref max, ref wMin)) return true; // crosses the camera plane
            }
            return Overlap(view, min, max, wMin, lo, hi, radius);
        }

        static bool TriOnScreen(in StrokeView view, in Matrix4x4 vp, Vector3 a, Vector3 b, Vector3 c, Vector2 lo, Vector2 hi, float radius)
        {
            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = -min;
            float wMin = float.MaxValue;
            if (!Project(vp, view.aspect, a, ref min, ref max, ref wMin) ||
                !Project(vp, view.aspect, b, ref min, ref max, ref wMin) ||
                !Project(vp, view.aspect, c, ref min, ref max, ref wMin)) return true; // crosses the camera plane
            return Overlap(view, min, max, wMin, lo, hi, radius);
        }

        static bool IntersectTriangle(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, out float t, out float u, out float v)
        {
            t = u = v = 0;
            var e1 = b - a;
            var e2 = c - a;
            var p = Vector3.Cross(d, e2);
            float det = Vector3.Dot(e1, p);
            if (det > -1e-12f && det < 1e-12f) return false;
            float inv = 1f / det;
            var s = o - a;
            u = Vector3.Dot(s, p) * inv;
            if (u < 0f || u > 1f) return false;
            var q = Vector3.Cross(s, e1);
            v = Vector3.Dot(d, q) * inv;
            if (v < 0f || u + v > 1f) return false;
            t = Vector3.Dot(e2, q) * inv;
            return t > 0f;
        }
    }
}
