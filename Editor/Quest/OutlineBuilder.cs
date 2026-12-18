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
            public float width;          // metres, or object-space units when local
            public Vector2 paletteUV;
            public float[] mask;         // red channel of the width mask, or null
            public int maskW, maskH;
            public Vector2 maskScale = Vector2.one, maskOffset;
            public int maskUV;           // UV set the mask is read with
            // Width in the shader's object space (Poiyomi Local): the offset is added after skinning, so it scales
            // with the renderer's object-to-world matrix (the root bone for skinned meshes) but not with the bones
            // or the mesh's bind poses. Otherwise width is metres in the world.
            public bool local;
            // Poiyomi Fixed Size Over Distance, matched at a viewing distance of one metre.
            public bool fixedSize;
            public float maxDistance = 1f, fixWidth = 0.5f;
            public int vertexMask;       // vertex color channel scaling the width: 0 off, 1 R, 2 G, 3 B, 4 A
            public float vertexMaskStrength = 1f;
            // Main texture alpha of cutout/transparent materials: no outline where the surface itself is invisible.
            public float[] alpha;
            public int alphaW, alphaH;
            public Vector2 alphaScale = Vector2.one, alphaOffset;
            public float alphaCutoff = -1f;  // >= 0: cutout threshold; < 0: alpha scales the width
        }

        /// <summary>Appends the hull of every part to the mesh data. Returns the hull's triangles (one submesh).</summary>
        public static List<int> Append(MeshData d, Renderer r, List<Part> parts, List<Vector4> rawUV)
        {
            var hullTris = new List<int>();
            if (parts.Count == 0) return hullTris;
            int baseCount = d.VertexCount;

            var smooth = SmoothNormals(d, parts, baseCount);
            var scale = VertexScale(d, r, baseCount);
            float objectScale = ObjectScale(r);
            // Each part's outline width as a real length in the world, like the PC shader draws it.
            var world = new float[parts.Count];
            for (int p = 0; p < parts.Count; p++) world[p] = WorldWidth(parts[p], objectScale);

            if (d.uv[0] == null)
            {
                d.uv[0] = new List<Vector4>(new Vector4[baseCount]);
                d.uvDim[0] = 2;
            }
            if (rawUV == null || rawUV.Count < baseCount) rawUV = d.uv[0].GetRange(0, baseCount);

            var map = new Dictionary<long, int>();
            var factor = new Dictionary<int, float>();
            var source = new Dictionary<int, (int v, Vector3 offset)>();
            for (int p = 0; p < parts.Count; p++)
            {
                var part = parts[p];
                var t = part.tris;
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    int a = Hull(d, t[i], p, part, world[p], map, factor, source, smooth, scale, rawUV);
                    int b = Hull(d, t[i + 1], p, part, world[p], map, factor, source, smooth, scale, rawUV);
                    int c = Hull(d, t[i + 2], p, part, world[p], map, factor, source, smooth, scale, rawUV);
                    if (factor[a] < 0.05f && factor[b] < 0.05f && factor[c] < 0.05f) continue;
                    hullTris.Add(a); hullTris.Add(c); hullTris.Add(b);   // flipped winding: this makes it an outline
                }
            }
            ShrinkWithShapes(d, parts, source, baseCount);
            return hullTris;
        }

        /// <summary>
        /// Blend shapes that shrink geometry away (a common way to hide hair or clothing) would otherwise leave the
        /// hull at full width around the collapsed point, showing as dark dots. Each hull vertex's shape delta also
        /// pulls its outline offset in by how much the surface around its source vertex shrinks in that shape.
        /// </summary>
        static void ShrinkWithShapes(MeshData d, List<Part> parts, Dictionary<int, (int v, Vector3 offset)> source, int count)
        {
            if (d.shapes.Count == 0 || source.Count == 0) return;
            var edges = new List<(int a, int b)>();
            var seen = new HashSet<long>();
            foreach (var part in parts)
                for (int i = 0; i + 2 < part.tris.Length; i += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = part.tris[i + e], b = part.tris[i + (e + 1) % 3];
                        if (a > b) (a, b) = (b, a);
                        if (seen.Add(((long)a << 32) | (uint)b)) edges.Add((a, b));
                    }
            var before = new float[count];
            foreach (var (a, b) in edges)
            {
                float l = (d.pos[a] - d.pos[b]).magnitude;
                before[a] += l; before[b] += l;
            }
            var after = new float[count];
            foreach (var shape in d.shapes)
                foreach (var fr in shape.frames)
                {
                    if (fr.dv == null) continue;
                    bool any = false;
                    foreach (var kv in source)
                        if (fr.dv[kv.Value.v].sqrMagnitude > 1e-14f) { any = true; break; }
                    if (!any) continue;
                    System.Array.Clear(after, 0, count);
                    foreach (var (a, b) in edges)
                    {
                        float l = (d.pos[a] + fr.dv[a] - d.pos[b] - fr.dv[b]).magnitude;
                        after[a] += l; after[b] += l;
                    }
                    foreach (var kv in source)
                    {
                        int v = kv.Value.v;
                        if (before[v] < 1e-9f || fr.dv[v].sqrMagnitude < 1e-14f) continue;
                        float shrink = 1f - Mathf.Clamp01(after[v] / before[v]);
                        if (shrink > 1e-3f) fr.dv[kv.Key] -= kv.Value.offset * shrink;
                    }
                }
        }

        static int Hull(MeshData d, int v, int partIndex, Part part, float worldWidth, Dictionary<long, int> map, Dictionary<int, float> factor,
            Dictionary<int, (int v, Vector3 offset)> source, Vector3[] smooth, float[] scale, List<Vector4> rawUV)
        {
            long key = ((long)partIndex << 32) | (uint)v;
            if (map.TryGetValue(key, out int h)) return h;
            float f = 1f;
            if (part.mask != null)
            {
                var uvSet = part.maskUV > 0 ? d.uv[part.maskUV] : null;
                Vector2 uv = uvSet != null && v < uvSet.Count ? (Vector2)uvSet[v] : (Vector2)rawUV[v];
                uv = Vector2.Scale(uv, part.maskScale) + part.maskOffset;
                int x = Mathf.Clamp((int)((uv.x - Mathf.Floor(uv.x)) * part.maskW), 0, part.maskW - 1);
                int y = Mathf.Clamp((int)((uv.y - Mathf.Floor(uv.y)) * part.maskH), 0, part.maskH - 1);
                f = part.mask[y * part.maskW + x];
            }
            if (part.alpha != null)
            {
                float a = Sample(part.alpha, part.alphaW, part.alphaH, rawUV[v], part.alphaScale, part.alphaOffset);
                f *= part.alphaCutoff >= 0f ? (a < part.alphaCutoff ? 0f : 1f) : a;
            }
            if (part.vertexMask > 0)
            {
                // Like the shader: a mesh without vertex colors reads them as white.
                float c = 1f;
                if (d.col != null && v < d.col.Count)
                {
                    var vc = d.col[v];
                    c = (part.vertexMask == 1 ? vc.r : part.vertexMask == 2 ? vc.g : part.vertexMask == 3 ? vc.b : vc.a) / 255f;
                }
                f *= Mathf.Lerp(1f, c, part.vertexMaskStrength);
            }
            h = d.CopyVertex(v);
            Vector3 n = smooth[v];
            Vector3 offset = n * (worldWidth * f / scale[v]);
            d.pos[h] = d.pos[v] + offset;
            source[h] = (v, offset);
            if (d.nrm != null) d.nrm[h] = -n;
            d.uv[0][h] = new Vector4(part.paletteUV.x, part.paletteUV.y, 0f, 0f);
            foreach (var s in d.shapes)
                foreach (var fr in s.frames) fr.dn[h] = -fr.dn[h];
            map[key] = h;
            factor[h] = f;
            return h;
        }

        /// <summary>
        /// The PC outline's width in metres. Poiyomi Local space: width times the object's scale, and with Fixed Size
        /// the distance is divided by that scale before the max-distance clamp. World space: the scale is 1.
        /// </summary>
        static float WorldWidth(Part part, float objectScale)
        {
            float s = part.local ? objectScale : 1f;
            float w = part.width * s;
            if (part.fixedSize) w *= Mathf.Lerp(1f, Mathf.Clamp(1f / s, 0f, part.maxDistance), part.fixWidth);
            return w;
        }

        /// <summary>Scale of the matrix the shader sees as object-to-world: the root bone for a skinned mesh.</summary>
        static float ObjectScale(Renderer r)
        {
            var smr = r as SkinnedMeshRenderer;
            var t = smr != null && smr.rootBone != null ? smr.rootBone : r.transform;
            var ls = t.lossyScale;
            float s = (Mathf.Abs(ls.x) + Mathf.Abs(ls.y) + Mathf.Abs(ls.z)) / 3f;
            return s < 1e-6f ? 1f : s;
        }

        static float Sample(float[] px, int w, int h, Vector2 uv, Vector2 scale, Vector2 offset)
        {
            uv = Vector2.Scale(uv, scale) + offset;
            int x = Mathf.Clamp((int)((uv.x - Mathf.Floor(uv.x)) * w), 0, w - 1);
            int y = Mathf.Clamp((int)((uv.y - Mathf.Floor(uv.y)) * h), 0, h - 1);
            return px[y * w + x];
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
                if (s < 1e-6f) s = 1f;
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
            // Bones scaled (almost) to zero hide what they carry. Compensating the width for that scale would keep
            // a full-width outline around the collapsed geometry, showing as dots, so tiny bones get the typical
            // scale instead and their outline collapses with the mesh.
            var sorted = (float[])scale.Clone();
            System.Array.Sort(sorted);
            float typical = sorted.Length > 0 ? sorted[sorted.Length / 2] : 1f;
            if (typical < 1e-6f) typical = 1f;
            for (int i = 0; i < count; i++) scale[i] = Mathf.Max(scale[i], typical * 0.25f);
            return scale;
        }
    }
}
