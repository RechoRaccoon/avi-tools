using System.Collections.Generic;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Inverted-hull outlines built straight into a mesh: a copy of the outlined triangles pushed out along smoothed
    /// normals with the winding flipped, added as one extra submesh. The hull shares the mesh's bones and blend
    /// shapes, so it follows visemes, toggles and posing with no extra renderer and no extra components, and works
    /// with any shader (Quest included) because the flip is in the mesh itself.
    /// All colors share one material: each hull vertex points into a tiny palette texture.
    /// </summary>
    static class OutlineBuilder
    {
        public sealed class Part
        {
            public int[] tris;
            public float width;          // metres
            public Vector2 paletteUV;
            public float[] mask;         // red channel of the width mask, or null
            public int maskW, maskH;
            public Vector2 maskScale = Vector2.one, maskOffset;
        }

        /// <summary>Appends the hull of every part to the mesh data. Returns the hull's triangles (one submesh).</summary>
        public static List<int> Append(MeshData d, Renderer r, List<Part> parts, List<Vector4> rawUV)
        {
            var hullTris = new List<int>();
            if (parts.Count == 0) return hullTris;
            int baseCount = d.VertexCount;

            var smooth = SmoothNormals(d, parts, baseCount);
            var scale = VertexScale(d, r, baseCount);

            if (d.uv[0] == null)
            {
                d.uv[0] = new List<Vector4>(new Vector4[baseCount]);
                d.uvDim[0] = 2;
            }
            if (rawUV == null || rawUV.Count < baseCount) rawUV = d.uv[0].GetRange(0, baseCount);

            var map = new Dictionary<long, int>();
            var factor = new Dictionary<int, float>();
            for (int p = 0; p < parts.Count; p++)
            {
                var part = parts[p];
                var t = part.tris;
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    int a = Hull(d, t[i], p, part, map, factor, smooth, scale, rawUV);
                    int b = Hull(d, t[i + 1], p, part, map, factor, smooth, scale, rawUV);
                    int c = Hull(d, t[i + 2], p, part, map, factor, smooth, scale, rawUV);
                    if (factor[a] < 0.05f && factor[b] < 0.05f && factor[c] < 0.05f) continue;
                    hullTris.Add(a); hullTris.Add(c); hullTris.Add(b);   // flipped winding: this makes it an outline
                }
            }
            return hullTris;
        }

        static int Hull(MeshData d, int v, int partIndex, Part part, Dictionary<long, int> map, Dictionary<int, float> factor,
            Vector3[] smooth, float[] scale, List<Vector4> rawUV)
        {
            long key = ((long)partIndex << 32) | (uint)v;
            if (map.TryGetValue(key, out int h)) return h;
            float f = 1f;
            if (part.mask != null)
            {
                Vector2 uv = rawUV[v];
                uv = Vector2.Scale(uv, part.maskScale) + part.maskOffset;
                int x = Mathf.Clamp((int)((uv.x - Mathf.Floor(uv.x)) * part.maskW), 0, part.maskW - 1);
                int y = Mathf.Clamp((int)((uv.y - Mathf.Floor(uv.y)) * part.maskH), 0, part.maskH - 1);
                f = part.mask[y * part.maskW + x];
            }
            h = d.CopyVertex(v);
            Vector3 n = smooth[v];
            d.pos[h] = d.pos[v] + n * (part.width * f / Mathf.Max(1e-5f, scale[v]));
            if (d.nrm != null) d.nrm[h] = -n;
            d.uv[0][h] = new Vector4(part.paletteUV.x, part.paletteUV.y, 0f, 0f);
            foreach (var s in d.shapes)
                foreach (var fr in s.frames) fr.dn[h] = -fr.dn[h];
            map[key] = h;
            factor[h] = f;
            return h;
        }

        /// <summary>Normals averaged over every vertex at the same position, so split edges (UV seams, hard edges) don't open gaps in the hull.</summary>
        static Vector3[] SmoothNormals(MeshData d, List<Part> parts, int count)
        {
            var normals = new Vector3[count];
            if (d.nrm != null)
                for (int i = 0; i < count; i++) normals[i] = d.nrm[i];
            else
                foreach (var part in parts)
                    for (int i = 0; i + 2 < part.tris.Length; i += 3)
                    {
                        int a = part.tris[i], b = part.tris[i + 1], c = part.tris[i + 2];
                        var fn = Vector3.Cross(d.pos[b] - d.pos[a], d.pos[c] - d.pos[a]);
                        normals[a] += fn; normals[b] += fn; normals[c] += fn;
                    }

            var used = new bool[count];
            foreach (var part in parts) foreach (var v in part.tris) used[v] = true;

            var sum = new Dictionary<Vector3Int, Vector3>();
            for (int i = 0; i < count; i++)
            {
                if (!used[i]) continue;
                var k = Key(d.pos[i]);
                sum.TryGetValue(k, out var s);
                sum[k] = s + normals[i].normalized;
            }
            var result = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                if (!used[i]) continue;
                var n = sum[Key(d.pos[i])];
                result[i] = n.sqrMagnitude > 1e-12f ? n.normalized : normals[i].normalized;
            }
            return result;
        }

        static Vector3Int Key(Vector3 p) => new Vector3Int(Mathf.RoundToInt(p.x * 100000f), Mathf.RoundToInt(p.y * 100000f), Mathf.RoundToInt(p.z * 100000f));

        /// <summary>World-space size of one mesh unit at each vertex, so the width is a real length however the avatar or its bones are scaled.</summary>
        static float[] VertexScale(MeshData d, Renderer r, int count)
        {
            var scale = new float[count];
            var smr = r as SkinnedMeshRenderer;
            if (smr == null || d.bonesPer == null || d.bindposes == null)
            {
                var ls = r.transform.lossyScale;
                float s = (Mathf.Abs(ls.x) + Mathf.Abs(ls.y) + Mathf.Abs(ls.z)) / 3f;
                for (int i = 0; i < count; i++) scale[i] = s;
                return scale;
            }
            var bones = smr.bones;
            var boneScale = new float[bones.Length];
            for (int b = 0; b < bones.Length; b++)
            {
                if (bones[b] == null || b >= d.bindposes.Length) { boneScale[b] = 1f; continue; }
                var m = bones[b].localToWorldMatrix * d.bindposes[b];
                boneScale[b] = (((Vector3)m.GetColumn(0)).magnitude + ((Vector3)m.GetColumn(1)).magnitude + ((Vector3)m.GetColumn(2)).magnitude) / 3f;
            }
            for (int i = 0; i < count; i++)
            {
                int b = d.MainBone(i);
                scale[i] = b >= 0 && b < boneScale.Length ? boneScale[b] : 1f;
            }
            return scale;
        }
    }
}
