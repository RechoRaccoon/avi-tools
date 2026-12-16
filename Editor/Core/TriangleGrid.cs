using System;
using System.Collections.Generic;
using UnityEngine;

namespace AviTools
{
    /// <summary>Triangles bucketed in a uniform grid, searched in growing shells around the query point.</summary>
    internal sealed class TriangleGrid
    {
        readonly List<Vector3> m_Pos;
        readonly List<int> m_Tris;
        readonly Dictionary<long, List<int>> m_Cells = new Dictionary<long, List<int>>();
        readonly Vector3 m_Min;
        readonly float m_Size;
        public float Size => m_Size;
        readonly Vector3Int m_Dims;
        readonly int[] m_Stamp;
        int m_Query;
        readonly int[] m_Owner;   // optional: which piece each triangle belongs to, so a query can skip one piece
        int m_Skip = -1;

        public TriangleGrid(List<Vector3> pos, List<int> tris, int[] owner = null)
        {
            m_Owner = owner;
            m_Pos = pos;
            m_Tris = tris;
            int triCount = tris.Count / 3;
            m_Stamp = new int[triCount];

            var bounds = new Bounds(pos[tris[0]], Vector3.zero);
            double edges = 0;
            for (int i = 0; i < tris.Count; i += 3)
            {
                var a = pos[tris[i]]; var b = pos[tris[i + 1]]; var c = pos[tris[i + 2]];
                bounds.Encapsulate(a); bounds.Encapsulate(b); bounds.Encapsulate(c);
                edges += (a - b).magnitude + (b - c).magnitude + (c - a).magnitude;
            }
            float avgEdge = (float)(edges / Math.Max(1, tris.Count));
            float diag = bounds.size.magnitude;
            m_Size = Mathf.Max(avgEdge * 2f, diag / 256f, 1e-4f);
            m_Min = bounds.min;
            var size = bounds.size;
            m_Dims = new Vector3Int(Mathf.FloorToInt(size.x / m_Size) + 1, Mathf.FloorToInt(size.y / m_Size) + 1, Mathf.FloorToInt(size.z / m_Size) + 1);

            for (int t = 0; t < triCount; t++)
            {
                var a = pos[tris[t * 3]]; var b = pos[tris[t * 3 + 1]]; var c = pos[tris[t * 3 + 2]];
                var lo = Cell(Vector3.Min(a, Vector3.Min(b, c)));
                var hi = Cell(Vector3.Max(a, Vector3.Max(b, c)));
                for (int x = lo.x; x <= hi.x; x++)
                    for (int y = lo.y; y <= hi.y; y++)
                        for (int z = lo.z; z <= hi.z; z++)
                        {
                            long key = Key(x, y, z);
                            if (!m_Cells.TryGetValue(key, out var list)) m_Cells[key] = list = new List<int>();
                            list.Add(t);
                        }
            }
        }

        Vector3Int Cell(Vector3 p) => new Vector3Int(
            Mathf.FloorToInt((p.x - m_Min.x) / m_Size), Mathf.FloorToInt((p.y - m_Min.y) / m_Size), Mathf.FloorToInt((p.z - m_Min.z) / m_Size));

        static long Key(int x, int y, int z) => ((long)x << 42) | ((long)y << 21) | (long)z;

        /// <summary>
        /// The closest triangle to <paramref name="p"/>, leaving out triangles whose owner is <paramref name="skipOwner"/>.
        /// With <paramref name="maxDistance"/>, the search may give up (or return something further) once nothing closer can be left.
        /// </summary>
        public bool Nearest(Vector3 p, out int bestTri, out Vector3 bestBary, out float distance, int skipOwner = -1, float maxDistance = float.MaxValue)
        {
            m_Skip = m_Owner != null ? skipOwner : -1;
            distance = float.MaxValue;
            bestTri = -1;
            bestBary = default;
            float best = float.MaxValue;
            m_Query++;
            var c = Cell(p);
            // Shells that lie wholly outside the grid hold nothing: start at the first one that reaches it.
            int outside = Mathf.Max(0, Mathf.Max(-c.x, c.x - (m_Dims.x - 1)), Mathf.Max(Mathf.Max(-c.y, c.y - (m_Dims.y - 1)), Mathf.Max(-c.z, c.z - (m_Dims.z - 1))));
            int maxR = outside + Mathf.Max(m_Dims.x, Mathf.Max(m_Dims.y, m_Dims.z)) + 1;
            for (int r = outside; r <= maxR; r++)
            {
                // Every cell in this shell is at least r - 1 cells away: nothing within maxDistance is left.
                if (r > 0 && (r - 1) * m_Size > maxDistance) break;
                for (int dx = -r; dx <= r; dx++)
                    for (int dy = -r; dy <= r; dy++)
                    {
                        bool edge = Math.Abs(dx) == r || Math.Abs(dy) == r;
                        for (int dz = -r; dz <= r; dz += edge || r == 0 ? 1 : 2 * r)
                            Visit(c.x + dx, c.y + dy, c.z + dz, p, ref best, ref bestTri, ref bestBary);
                    }
                // Every cell further out is at least r cells away from the point.
                if (bestTri >= 0 && Mathf.Sqrt(best) <= r * m_Size) break;
            }
            if (bestTri >= 0) distance = Mathf.Sqrt(best);
            return bestTri >= 0;
        }

        void Visit(int x, int y, int z, Vector3 p, ref float best, ref int bestTri, ref Vector3 bestBary)
        {
            if (x < 0 || y < 0 || z < 0 || x >= m_Dims.x || y >= m_Dims.y || z >= m_Dims.z) return;
            if (!m_Cells.TryGetValue(Key(x, y, z), out var list)) return;
            foreach (int t in list)
            {
                if (m_Stamp[t] == m_Query) continue;
                m_Stamp[t] = m_Query;
                if (m_Skip >= 0 && m_Owner[t] == m_Skip) continue;
                var q = Closest(p, m_Pos[m_Tris[t * 3]], m_Pos[m_Tris[t * 3 + 1]], m_Pos[m_Tris[t * 3 + 2]], out var bary);
                float d = (q - p).sqrMagnitude;
                if (d < best) { best = d; bestTri = t; bestBary = bary; }
            }
        }

        /// <summary>Closest point on triangle abc to p, with its barycentric weights (Ericson, Real-Time Collision Detection 5.1.5).</summary>
        static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out Vector3 bary)
        {
            var ab = b - a; var ac = c - a; var ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) { bary = new Vector3(1, 0, 0); return a; }
            var bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) { bary = new Vector3(0, 1, 0); return b; }
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                float v = d1 / (d1 - d3);
                bary = new Vector3(1 - v, v, 0);
                return a + v * ab;
            }
            var cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) { bary = new Vector3(0, 0, 1); return c; }
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                float w = d2 / (d2 - d6);
                bary = new Vector3(1 - w, 0, w);
                return a + w * ac;
            }
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
            {
                float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                bary = new Vector3(0, 1 - w, w);
                return b + w * (c - b);
            }
            float denom = 1f / (va + vb + vc);
            float vv = vb * denom, ww = vc * denom;
            if (float.IsNaN(vv) || float.IsNaN(ww)) { bary = new Vector3(1, 0, 0); return a; }   // degenerate triangle
            bary = new Vector3(1 - vv - ww, vv, ww);
            return a + ab * vv + ac * ww;
        }
    }
}
