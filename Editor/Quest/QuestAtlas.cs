using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AviTools
{
    /// <summary>
    /// Optional shared texture atlas for the Quest variant. Every material with the same culling becomes one Quest
    /// material with one base color, one normal and one emission texture, so each mesh draws once.
    ///
    /// Each triangle is checked against its textures. A triangle whose base color, normal and emission are each a
    /// single exact color over its whole area gets a small swatch: every distinct color combination is stored once,
    /// however many triangles or how much texture used it. A triangle with any detail (a fade, shading, a line, a
    /// pattern) keeps that part of its texture, copied at the resolution the per-texture path would have picked for
    /// it (measured detail, times the material's priority), so nothing is lost. Only the vertices on a border between
    /// two swatches or between a swatch and a detailed area are split, because UVs live on vertices.
    ///
    /// In Auto mode the atlas is used only when its textures come out smaller than the separate textures at the same
    /// detail; otherwise the materials keep their own textures.
    /// </summary>
    static class QuestAtlas
    {
        public enum Mode { Off, Auto, Always }
        public enum Priority { Low, Normal, High }

        const int Pad = 4;          // texels of the surrounding texture kept around each detailed area
        const int Cell = 8;         // swatch size: exact through the first mip levels and in ASTC blocks
        const int Align = 8;        // every area starts on a multiple of 8, so downsized maps stay aligned
        const int MaxRead = 4096;
        const float MaxSpan = 2f;   // UV islands spanning more than two repeats of a texture (tiling) stay separate

        static readonly QuestTextures.Role[] s_Roles = { QuestTextures.Role.Color, QuestTextures.Role.Normal, QuestTextures.Role.Emission };
        static readonly string[] s_RoleNames = { "Color", "Normal", "Emission" };
        static readonly Color32 s_FlatNormal = new Color32(128, 128, 255, 255);
        static readonly Color32 s_Black = new Color32(0, 0, 0, 255);

        // ------------------------------------------------------------------ per-material priority

        const string k_PriorityPrefix = "AviTools.Quest.Priority.";

        static string PriorityKey(Material m) => k_PriorityPrefix + GlobalObjectId.GetGlobalObjectIdSlow(m);

        public static Priority GetPriority(Material m) =>
            m == null ? Priority.Normal : (Priority)EditorPrefs.GetInt(PriorityKey(m), (int)Priority.Normal);

        public static void SetPriority(Material m, Priority p)
        {
            if (m == null) return;
            if (p == Priority.Normal) EditorPrefs.DeleteKey(PriorityKey(m));
            else EditorPrefs.SetInt(PriorityKey(m), (int)p);
        }

        /// <summary>Low = one size smaller than measured and the first to shrink for the budget; High = one size larger and the last.</summary>
        public static void ApplyPriority(QuestTextures.Plan plan, Priority p)
        {
            int steps = p == Priority.Low ? 1 : p == Priority.High ? -1 : 0;
            plan.pick = Mathf.Clamp(plan.pick + steps, 0, plan.sizes.Count - 1);
            plan.bias = p == Priority.Low ? 3 : p == Priority.High ? -3 : 0;
        }

        // ------------------------------------------------------------------ data

        public readonly struct FlatKey : IEquatable<FlatKey>
        {
            public readonly uint c, n, e;
            public FlatKey(Color32 c, Color32 n, Color32 e) { this.c = Pack(c); this.n = Pack(n); this.e = Pack(e); }
            static uint Pack(Color32 v) => (uint)(v.r | (v.g << 8) | (v.b << 16));
            public Color32 Get(int role)
            {
                uint v = role == 0 ? c : role == 1 ? n : e;
                return new Color32((byte)v, (byte)(v >> 8), (byte)(v >> 16), 255);
            }
            public bool Equals(FlatKey o) => c == o.c && n == o.n && e == o.e;
            public override bool Equals(object o) => o is FlatKey k && Equals(k);
            public override int GetHashCode() => unchecked((int)(c * 73856093u ^ n * 19349663u ^ e * 83492791u));
        }

        /// <summary>A texture read into memory, in its own UV space, with tint/strength already applied.</summary>
        sealed class Map
        {
            public Color32[] px;
            public int w = 1, h = 1;
            public Vector2 scale = Vector2.one, offset;
            public Color32 constant;

            public Vector2 Texel(Vector2 uv0)
            {
                var uv = Vector2.Scale(uv0, scale) + offset;
                return new Vector2(uv.x * w - 0.5f, uv.y * h - 0.5f);
            }

            public Color32 At(int x, int y)
            {
                x %= w; if (x < 0) x += w;
                y %= h; if (y < 0) y += h;
                return px[y * w + x];
            }

            public Color32 Sample(Vector2 uv0)
            {
                if (px == null) return constant;
                var t = Texel(uv0);
                int x0 = Mathf.FloorToInt(t.x), y0 = Mathf.FloorToInt(t.y);
                float fx = t.x - x0, fy = t.y - y0;
                Color32 a = At(x0, y0), b = At(x0 + 1, y0), c = At(x0, y0 + 1), d = At(x0 + 1, y0 + 1);
                return new Color32(
                    Mix(a.r, b.r, c.r, d.r, fx, fy), Mix(a.g, b.g, c.g, d.g, fx, fy), Mix(a.b, b.b, c.b, d.b, fx, fy), 255);
            }

            static byte Mix(byte a, byte b, byte c, byte d, float fx, float fy)
            {
                float top = a + (b - a) * fx, bottom = c + (d - c) * fx;
                return (byte)Mathf.Clamp(Mathf.RoundToInt(top + (bottom - top) * fy), 0, 255);
            }
        }

        /// <summary>A detailed area of one material's textures, in mesh UV space, and where it sits in the atlas (layout texels, padding included).</summary>
        public sealed class Island
        {
            public Vector2 min, max;
            public int x, y, w, h;
        }

        public sealed class Source
        {
            public Material material;
            public MaterialLook look;
            public Priority priority;
            public Group group;
            public string excluded;
            /// <summary>Layout texels per mesh UV unit, the most any of its maps needs.</summary>
            public Vector2 density = Vector2.one;
            public readonly Vector2[] roleDensity = new Vector2[3];
            public readonly List<Island> rects = new List<Island>();
            public readonly List<(Texture tex, int role, long bytes)> separate = new List<(Texture, int, long)>();
            internal readonly List<Use> uses = new List<Use>();
        }

        internal sealed class Use
        {
            public Renderer renderer;
            public int sub;
            public Source source;
            public int[] tris;
            public List<Vector2> uv;
            public int[] code;   // per triangle: >= 0 index into source.rects, < 0: -(swatch + 1)
        }

        public sealed class Group
        {
            public int cull;
            public readonly List<Source> sources = new List<Source>();
            public readonly Dictionary<FlatKey, int> flatIndex = new Dictionary<FlatKey, int>();
            public readonly List<FlatKey> flats = new List<FlatKey>();
            public readonly Dictionary<Color32Key, int> outlineCells = new Dictionary<Color32Key, int>();
            public int W, H;
            public float scale = 1f;
            public int stripX, stripY, stripCols;
            public readonly float[] factor = { 1f, 1f, 1f };
            public readonly bool[] needed = new bool[3];
            public float emissionScale = 1f;
            public long atlasBytes, separateBytes;
            public int drawSeparate, drawAtlas, extraVertices, separateTextures;
            public bool fits, use;
            public Material material;

            public int FlatId(FlatKey k)
            {
                if (flatIndex.TryGetValue(k, out int id)) return id;
                id = flats.Count;
                flats.Add(k);
                flatIndex[k] = id;
                return id;
            }

            public Vector2 FlatUV(int id)
            {
                int col = id % Mathf.Max(1, stripCols), row = id / Mathf.Max(1, stripCols);
                return new Vector2((stripX + Pad + col * Cell + Cell * 0.5f) / W, (stripY + Pad + row * Cell + Cell * 0.5f) / H);
            }

            public string Label => cull == (int)CullMode.Off ? "double-sided materials" : cull == (int)CullMode.Front ? "front-culled materials" : "materials";

            public int TextureCount { get { int n = 0; foreach (var b in needed) if (b) n++; return n; } }
        }

        public readonly struct Color32Key : IEquatable<Color32Key>
        {
            public readonly uint v;
            public Color32Key(Color c) { Color32 k = c; v = (uint)(k.r | (k.g << 8) | (k.b << 16)); }
            public bool Equals(Color32Key o) => v == o.v;
            public override bool Equals(object o) => o is Color32Key k && Equals(k);
            public override int GetHashCode() => (int)v;
        }

        public sealed class Result
        {
            public readonly List<Group> groups = new List<Group>();
            public readonly Dictionary<Material, Source> sources = new Dictionary<Material, Source>();
            internal readonly Dictionary<(Renderer, int), Use> uses = new Dictionary<(Renderer, int), Use>();
            public readonly List<string> notes = new List<string>();
            public Group outlineGroup;

            public Group GroupOf(Material m) =>
                m != null && sources.TryGetValue(m, out var s) && s.excluded == null && s.group != null && s.group.use ? s.group : null;

            public bool Atlased(Material m) => GroupOf(m) != null;

            public bool Touches(Renderer r)
            {
                foreach (var kv in uses)
                    if (kv.Key.Item1 == r && kv.Value.source.excluded == null && kv.Value.source.group != null && kv.Value.source.group.use) return true;
                return false;
            }

            public Group GroupOf(Renderer r, int sub) =>
                uses.TryGetValue((r, sub), out var u) && u.source.excluded == null && u.source.group != null && u.source.group.use ? u.source.group : null;

            public Vector2 OutlineUV(Color c) =>
                outlineGroup != null && outlineGroup.outlineCells.TryGetValue(new Color32Key(c), out int id) ? outlineGroup.FlatUV(id) : new Vector2(0.5f, 0.5f);

            public long AtlasBytes { get { long b = 0; foreach (var g in groups) if (g.use) b += g.atlasBytes; return b; } }
        }

        // ------------------------------------------------------------------ analysis

        /// <summary>
        /// Checks every triangle of every material, packs the atlas layout and estimates both ways (texture bytes on
        /// Quest at the same detail, and draw calls). Writes nothing.
        /// </summary>
        public static Result Analyze(List<Renderer> renderers, Dictionary<Material, MaterialLook> looks, QuestOptions o, Action<string, float> progress)
        {
            var res = new Result();
            int cap = Mathf.Clamp(o.maxSize * 2, 1024, 4096);

            // Sources and groups (one per culling mode).
            var byCull = new Dictionary<int, Group>();
            foreach (var kv in looks)
            {
                var s = new Source { material = kv.Key, look = kv.Value, priority = GetPriority(kv.Key) };
                if (!byCull.TryGetValue(kv.Value.cull, out var g)) byCull[kv.Value.cull] = g = new Group { cull = kv.Value.cull };
                s.group = g;
                g.sources.Add(s);
                res.sources[kv.Key] = s;
            }
            foreach (var g in byCull.Values)
            {
                float S = 1f;
                foreach (var s in g.sources)
                    if (s.look.emission) S = Mathf.Max(S, MaxComponent(s.look.emissionColor.linear));
                g.emissionScale = S;
            }

            // Uses: every triangle submesh that draws with one of these materials.
            var meshCache = new Dictionary<Mesh, List<Vector2>>();
            foreach (var r in renderers)
            {
                var mesh = MeshOf(r);
                var mats = r.sharedMaterials;
                int n = Mathf.Min(mats.Length, mesh.subMeshCount);
                for (int i = 0; i < n; i++)
                {
                    if (mats[i] == null || !res.sources.TryGetValue(mats[i], out var s)) continue;
                    if (mesh.GetTopology(i) != MeshTopology.Triangles)
                    {
                        s.excluded = "it draws lines or points";
                        continue;
                    }
                    if (!meshCache.TryGetValue(mesh, out var uv))
                    {
                        uv = new List<Vector2>();
                        if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0)) mesh.GetUVs(0, uv);
                        meshCache[mesh] = uv;
                    }
                    var u = new Use { renderer = r, sub = i, source = s, tris = mesh.GetTriangles(i), uv = uv };
                    s.uses.Add(u);
                    res.uses[(r, i)] = u;
                }
            }

            // Per material: measure, read, classify triangles, find detailed areas.
            int done = 0;
            foreach (var s in res.sources.Values)
            {
                done++;
                progress?.Invoke("Checking colors of " + s.material.name, 0.02f + 0.3f * done / Mathf.Max(1, res.sources.Count));
                if (s.excluded != null || s.uses.Count == 0) continue;
                var temps = new List<Object>();
                try
                {
                    MeasureSource(s, o, temps);
                    var maps = LoadMaps(s, s.group.emissionScale, temps);
                    Classify(s, maps);
                    if (s.excluded == null) MergeRects(s);
                }
                catch (Exception e)
                {
                    s.excluded = "its textures couldn't be read (" + e.Message + ")";
                }
                finally
                {
                    foreach (var t in temps) if (t != null) Object.DestroyImmediate(t);
                }
            }

            foreach (var s in res.sources.Values)
                if (s.excluded != null)
                {
                    s.group.sources.Remove(s);
                    if (s.uses.Count > 0) res.notes.Add($"\"{s.material.name}\" keeps its own textures because {s.excluded}.");
                }

            // Outline colors join the back-culled atlas as swatches (the hull is just more triangles of that material).
            Group outlineHost = byCull.TryGetValue((int)CullMode.Back, out var back) && back.sources.Count > 0 ? back : null;
            if (o.outlines && outlineHost != null)
                foreach (var l in looks.Values)
                    if (l.outline)
                    {
                        var key = new Color32Key(l.outlineColor);
                        if (outlineHost.outlineCells.ContainsKey(key)) continue;
                        Color32 oc = l.outlineColor; oc.a = 255;
                        outlineHost.outlineCells[key] = outlineHost.FlatId(new FlatKey(oc, s_FlatNormal, s_Black));
                    }

            foreach (var g in byCull.Values)
            {
                if (g.sources.Count == 0) continue;
                res.groups.Add(g);
                Plan(g, o, cap, res);
            }
            if (outlineHost != null && outlineHost.use && outlineHost.outlineCells.Count > 0) res.outlineGroup = outlineHost;
            return res;
        }

        static float MaxComponent(Color c) => Mathf.Max(c.r, Mathf.Max(c.g, c.b));

        static Mesh MeshOf(Renderer r)
        {
            if (r is SkinnedMeshRenderer smr) return smr.sharedMesh;
            var mf = r.GetComponent<MeshFilter>();
            return mf != null ? mf.sharedMesh : null;
        }

        /// <summary>
        /// The size the separate-texture path would give each map (measured detail and priority), which sets how
        /// densely its detailed areas are copied into the atlas, and what the separate textures would cost.
        /// </summary>
        static void MeasureSource(Source s, QuestOptions o, List<Object> temps)
        {
            var l = s.look;
            for (int r = 0; r < 3; r++)
            {
                Texture tex; Vector2 scale;
                if (r == 0) { tex = l.mainTex; scale = l.mainScale; }
                else if (r == 1) { tex = l.normalTex; scale = l.normalTexScale; }
                else
                {
                    tex = l.emission ? l.emissionTex : null; scale = l.emissionScale;
                    if (tex != null && l.emissionMask != null)
                    {
                        var baked = QuestConverter.BakeEmission(l);
                        temps.Add(baked);
                        tex = baked;
                    }
                }
                if (tex == null) continue;
                int w = Mathf.Max(1, tex.width), h = Mathf.Max(1, tex.height);
                int size; long bytes;
                if (tex is Texture2D t2)
                {
                    var plan = QuestTextures.Measure(t2, s_Roles[r], o.quality, o.maxSize);
                    ApplyPriority(plan, s.priority);
                    size = plan.Size;
                    bytes = plan.Bytes;
                }
                else
                {
                    size = Mathf.Min(QuestTextures.NextPow2(Mathf.Max(w, h), 8192), o.maxSize);
                    float k = Mathf.Min(1f, size / (float)Mathf.Max(w, h));
                    bytes = QuestTextures.AstcBytes(Mathf.RoundToInt(w * k), Mathf.RoundToInt(h * k), QuestTextures.Block(QuestTextures.Format(s_Roles[r], o.quality)), true);
                }
                float ratio = Mathf.Min(1f, size / (float)Mathf.Max(w, h));
                s.roleDensity[r] = new Vector2(ratio * w * Mathf.Abs(scale.x), ratio * h * Mathf.Abs(scale.y));
                s.separate.Add((r == 2 && l.emissionMask != null ? l.emissionTex : tex, r, bytes));
            }
            var d = Vector2.zero;
            foreach (var rd in s.roleDensity) d = Vector2.Max(d, rd);
            s.density = new Vector2(Mathf.Max(1f, d.x), Mathf.Max(1f, d.y));
        }

        /// <summary>The material's three maps in memory, with the tint, normal strength and emission color baked in.</summary>
        static Map[] LoadMaps(Source s, float emissionScale, List<Object> temps)
        {
            var l = s.look;
            var maps = new Map[3];

            // Base color x tint
            var tint = l.color.linear;
            maps[0] = new Map { scale = l.mainScale, offset = l.mainOffset, constant = Gamma(tint, 1f) };
            if (l.mainTex != null)
            {
                Read(maps[0], l.mainTex, 0, false, temps);
                var lut = Lut(tint, 1f);
                Apply(maps[0].px, lut);
            }

            // Normal x strength
            maps[1] = new Map { scale = l.normalTexScale, offset = l.normalTexOffset, constant = s_FlatNormal };
            if (l.normalTex != null)
            {
                Read(maps[1], l.normalTex, 1, true, temps);
                if (Mathf.Abs(l.normalScale - 1f) > 1e-3f)
                {
                    var px = maps[1].px;
                    for (int i = 0; i < px.Length; i++)
                    {
                        var n = new Vector3((px[i].r / 255f * 2f - 1f) * l.normalScale, (px[i].g / 255f * 2f - 1f) * l.normalScale, Mathf.Max(1e-4f, px[i].b / 255f * 2f - 1f));
                        n.Normalize();
                        px[i] = new Color32((byte)Mathf.RoundToInt((n.x * 0.5f + 0.5f) * 255f), (byte)Mathf.RoundToInt((n.y * 0.5f + 0.5f) * 255f), (byte)Mathf.RoundToInt((n.z * 0.5f + 0.5f) * 255f), 255);
                    }
                }
            }

            // Emission x color / shared strength
            maps[2] = new Map { scale = l.emissionScale, offset = l.emissionOffset, constant = s_Black };
            if (l.emission)
            {
                var c = l.emissionColor.linear;
                maps[2].constant = Gamma(c, emissionScale);
                Texture src = l.emissionTex;
                if (src != null)
                {
                    if (l.emissionMask != null)
                    {
                        var baked = QuestConverter.BakeEmission(l);
                        temps.Add(baked);
                        src = baked;
                    }
                    Read(maps[2], src, 0, false, temps);
                    Apply(maps[2].px, Lut(c, emissionScale));
                }
            }
            return maps;
        }

        static void Read(Map m, Texture src, int pass, bool linear, List<Object> temps)
        {
            int w = Mathf.Clamp(src.width, 1, MaxRead), h = Mathf.Clamp(src.height, 1, MaxRead);
            var t = QuestTextures.Render(src, w, h, pass, linear);
            temps.Add(t);
            m.px = t.GetPixels32();
            m.w = w; m.h = h;
            for (int i = 0; i < m.px.Length; i++) m.px[i].a = 255;
        }

        static Color32 Gamma(Color linear, float div) => new Color32(
            ToByte(Mathf.LinearToGammaSpace(Mathf.Clamp01(linear.r / div))),
            ToByte(Mathf.LinearToGammaSpace(Mathf.Clamp01(linear.g / div))),
            ToByte(Mathf.LinearToGammaSpace(Mathf.Clamp01(linear.b / div))), 255);

        static byte ToByte(float v) => (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);

        /// <summary>sRGB texel x linear color / div, back to sRGB, per channel.</summary>
        static byte[][] Lut(Color linear, float div)
        {
            var lut = new byte[3][];
            for (int ch = 0; ch < 3; ch++)
            {
                lut[ch] = new byte[256];
                float k = linear[ch] / div;
                for (int v = 0; v < 256; v++)
                    lut[ch][v] = ToByte(Mathf.LinearToGammaSpace(Mathf.Clamp01(Mathf.GammaToLinearSpace(v / 255f) * k)));
            }
            return lut;
        }

        static void Apply(Color32[] px, byte[][] lut)
        {
            for (int i = 0; i < px.Length; i++)
                px[i] = new Color32(lut[0][px[i].r], lut[1][px[i].g], lut[2][px[i].b], 255);
        }

        // ------------------------------------------------------------------ triangles

        static void Classify(Source s, Map[] maps)
        {
            foreach (var u in s.uses)
            {
                int triCount = u.tris.Length / 3;
                u.code = new int[triCount];
                var parent = new Dictionary<int, int>();
                var detailed = new List<int>();
                for (int t = 0; t < triCount; t++)
                {
                    int ia = u.tris[t * 3], ib = u.tris[t * 3 + 1], ic = u.tris[t * 3 + 2];
                    Vector2 a = UV(u.uv, ia), b = UV(u.uv, ib), c = UV(u.uv, ic);
                    float spanX = Mathf.Max(a.x, Mathf.Max(b.x, c.x)) - Mathf.Min(a.x, Mathf.Min(b.x, c.x));
                    float spanY = Mathf.Max(a.y, Mathf.Max(b.y, c.y)) - Mathf.Min(a.y, Mathf.Min(b.y, c.y));
                    if (spanX > MaxSpan || spanY > MaxSpan || float.IsNaN(spanX) || float.IsNaN(spanY))
                    {
                        s.excluded = "its textures tile (repeat) across the mesh";
                        return;
                    }
                    if (Flat(maps[0], a, b, c, out var cc) && Flat(maps[1], a, b, c, out var nn) && Flat(maps[2], a, b, c, out var ee))
                    {
                        u.code[t] = -(s.group.FlatId(new FlatKey(cc, nn, ee)) + 1);
                        continue;
                    }
                    detailed.Add(t);
                    Union(parent, ia, ib);
                    Union(parent, ia, ic);
                }

                // Connected detailed triangles form one area.
                var island = new Dictionary<int, int>();
                foreach (int t in detailed)
                {
                    int root = Find(parent, u.tris[t * 3]);
                    if (!island.TryGetValue(root, out int idx))
                    {
                        idx = s.rects.Count;
                        island[root] = idx;
                        s.rects.Add(new Island { min = new Vector2(float.MaxValue, float.MaxValue), max = new Vector2(float.MinValue, float.MinValue) });
                    }
                    var r = s.rects[idx];
                    for (int k = 0; k < 3; k++)
                    {
                        var p = UV(u.uv, u.tris[t * 3 + k]);
                        r.min = Vector2.Min(r.min, p);
                        r.max = Vector2.Max(r.max, p);
                    }
                    u.code[t] = idx;
                }
            }
            foreach (var r in s.rects)
                if (r.max.x - r.min.x > MaxSpan || r.max.y - r.min.y > MaxSpan)
                {
                    s.excluded = "its textures tile (repeat) across the mesh";
                    return;
                }
        }

        static Vector2 UV(List<Vector2> uv, int v) => uv != null && v < uv.Count ? uv[v] : Vector2.zero;

        static int Find(Dictionary<int, int> p, int v)
        {
            if (!p.TryGetValue(v, out int q)) { p[v] = v; return v; }
            if (q == v) return v;
            int root = Find(p, q);
            p[v] = root;
            return root;
        }

        static void Union(Dictionary<int, int> p, int a, int b)
        {
            int ra = Find(p, a), rb = Find(p, b);
            if (ra != rb) p[ra] = rb;
        }

        /// <summary>
        /// True when every texel the triangle shows (texel centers inside it, or within half a texel of its edges, so
        /// filtering at the edges counts) has exactly the same color.
        /// </summary>
        static bool Flat(Map m, Vector2 a, Vector2 b, Vector2 c, out Color32 value)
        {
            value = m.constant;
            if (m.px == null) return true;
            Vector2 A = m.Texel(a), B = m.Texel(b), C = m.Texel(c);
            value = m.At(Mathf.RoundToInt(A.x), Mathf.RoundToInt(A.y));
            if (!Same(m.At(Mathf.RoundToInt(B.x), Mathf.RoundToInt(B.y)), value)) return false;
            if (!Same(m.At(Mathf.RoundToInt(C.x), Mathf.RoundToInt(C.y)), value)) return false;

            int x0 = Mathf.FloorToInt(Mathf.Min(A.x, Mathf.Min(B.x, C.x)) - 0.5f), x1 = Mathf.CeilToInt(Mathf.Max(A.x, Mathf.Max(B.x, C.x)) + 0.5f);
            int y0 = Mathf.FloorToInt(Mathf.Min(A.y, Mathf.Min(B.y, C.y)) - 0.5f), y1 = Mathf.CeilToInt(Mathf.Max(A.y, Mathf.Max(B.y, C.y)) + 0.5f);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > (1L << 24)) return false;

            float area = (B.x - A.x) * (C.y - A.y) - (B.y - A.y) * (C.x - A.x);
            if (Mathf.Abs(area) < 1e-6f)
            {
                // A sliver: check along its edges.
                return Segment(m, A, B, value) && Segment(m, B, C, value) && Segment(m, C, A, value);
            }
            float sgn = Mathf.Sign(area);
            Edge(A, B, sgn, out var n0, out float d0);
            Edge(B, C, sgn, out var n1, out float d1);
            Edge(C, A, sgn, out var n2, out float d2);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    if (n0.x * x + n0.y * y - d0 < -0.5f) continue;
                    if (n1.x * x + n1.y * y - d1 < -0.5f) continue;
                    if (n2.x * x + n2.y * y - d2 < -0.5f) continue;
                    if (!Same(m.At(x, y), value)) return false;
                }
            return true;
        }

        static void Edge(Vector2 p, Vector2 q, float sgn, out Vector2 n, out float d)
        {
            var e = q - p;
            n = new Vector2(-e.y, e.x) * sgn;
            float len = n.magnitude;
            if (len < 1e-8f) { n = Vector2.zero; d = -1f; return; }   // zero-length edge: no constraint
            n /= len;
            d = Vector2.Dot(n, p);
        }

        static bool Segment(Map m, Vector2 a, Vector2 b, Color32 value)
        {
            int steps = Mathf.Clamp(Mathf.CeilToInt((b - a).magnitude * 2f), 1, 1 << 16);
            for (int i = 0; i <= steps; i++)
            {
                var p = Vector2.Lerp(a, b, i / (float)steps);
                if (!Same(m.At(Mathf.RoundToInt(p.x), Mathf.RoundToInt(p.y)), value)) return false;
            }
            return true;
        }

        static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b;

        /// <summary>Joins detailed areas that overlap or nearly touch (mirrored halves, neighbouring islands), so no texel is stored twice.</summary>
        static void MergeRects(Source s)
        {
            var rects = s.rects;
            var map = new int[rects.Count];
            for (int i = 0; i < map.Length; i++) map[i] = i;
            var alive = new bool[rects.Count];
            for (int i = 0; i < alive.Length; i++) alive[i] = true;
            Vector2 margin = new Vector2(2f * Pad / s.density.x, 2f * Pad / s.density.y);

            bool changed = true;
            while (changed)
            {
                changed = false;
                var order = new List<int>();
                for (int i = 0; i < rects.Count; i++) if (alive[i]) order.Add(i);
                order.Sort((p, q) => rects[p].min.x.CompareTo(rects[q].min.x));
                for (int oi = 0; oi < order.Count; oi++)
                {
                    int i = order[oi];
                    if (!alive[i]) continue;
                    for (int oj = oi + 1; oj < order.Count; oj++)
                    {
                        int j = order[oj];
                        if (!alive[j]) continue;
                        if (rects[j].min.x > rects[i].max.x + margin.x) break;
                        if (rects[j].min.y > rects[i].max.y + margin.y || rects[j].max.y < rects[i].min.y - margin.y) continue;
                        rects[i].min = Vector2.Min(rects[i].min, rects[j].min);
                        rects[i].max = Vector2.Max(rects[i].max, rects[j].max);
                        alive[j] = false;
                        map[j] = i;
                        changed = true;
                    }
                }
            }

            var kept = new List<Island>();
            var newIndex = new int[rects.Count];
            for (int i = 0; i < rects.Count; i++)
                if (alive[i]) { newIndex[i] = kept.Count; kept.Add(rects[i]); }
            int Resolve(int i) { while (map[i] != i) i = map[i]; return newIndex[i]; }
            foreach (var u in s.uses)
                for (int t = 0; t < u.code.Length; t++)
                    if (u.code[t] >= 0) u.code[t] = Resolve(u.code[t]);
            rects.Clear();
            rects.AddRange(kept);
        }

        // ------------------------------------------------------------------ layout and decision

        static void Plan(Group g, QuestOptions o, int cap, Result res)
        {
            // Which maps the atlas needs, and how much smaller than the layout each can be.
            for (int r = 0; r < 3; r++) g.factor[r] = 0f;
            g.needed[0] = true;
            foreach (var s in g.sources)
            {
                var l = s.look;
                if (l.normalTex != null) g.needed[1] = true;
                if (l.emission) g.needed[2] = true;
                for (int r = 0; r < 3; r++)
                {
                    var rd = s.roleDensity[r];
                    if (rd == Vector2.zero || s.rects.Count == 0) continue;
                    g.factor[r] = Mathf.Max(g.factor[r], Mathf.Max(rd.x / s.density.x, rd.y / s.density.y));
                }
            }
            for (int r = 0; r < 3; r++)
            {
                float f = 1f / 8f;
                while (f < g.factor[r] - 1e-4f && f < 1f) f *= 2f;
                g.factor[r] = f;
            }

            // Separate path, for comparison.
            var seen = new HashSet<(Texture, int)>();
            foreach (var s in g.sources)
                foreach (var (tex, role, bytes) in s.separate)
                    if (seen.Add((tex, role))) { g.separateBytes += bytes; g.separateTextures++; }

            g.fits = Pack(g, 1f, cap);
            if (!g.fits && o.atlas == Mode.Always)
            {
                float k = 0.9f;
                while (k > 0.05f && !Pack(g, k, cap)) k *= 0.9f;
                if (g.W == 0) { res.notes.Add($"The {g.Label} have too much detail for one atlas, so they keep their own textures."); return; }
            }

            g.atlasBytes = 0;
            if (g.W > 0)
                for (int r = 0; r < 3; r++)
                    if (g.needed[r])
                        g.atlasBytes += QuestTextures.AstcBytes(Mathf.Max(1, Mathf.RoundToInt(g.W * g.factor[r])), Mathf.Max(1, Mathf.RoundToInt(g.H * g.factor[r])),
                            QuestTextures.Block(QuestTextures.Format(s_Roles[r], o.quality)), true);

            // Draw calls and split vertices.
            var perRenderer = new Dictionary<Renderer, List<Use>>();
            foreach (var s in g.sources)
                foreach (var u in s.uses)
                {
                    if (!perRenderer.TryGetValue(u.renderer, out var list)) perRenderer[u.renderer] = list = new List<Use>();
                    list.Add(u);
                }
            foreach (var kv in perRenderer)
            {
                g.drawSeparate += kv.Value.Count;
                g.drawAtlas += 1;
                bool outlined = false;
                foreach (var u in kv.Value) outlined |= o.outlines && u.source.look.outline;
                if (outlined && g.outlineCells.Count > 0) g.drawSeparate += 1;   // the outline's own material goes away too
                var pairs = new HashSet<long>();
                var verts = new HashSet<int>();
                foreach (var u in kv.Value)
                    for (int t = 0; t < u.code.Length; t++)
                        for (int k = 0; k < 3; k++)
                        {
                            int v = u.tris[t * 3 + k];
                            verts.Add(v);
                            pairs.Add(((long)v << 32) | (uint)AssignId(u, t));
                        }
                g.extraVertices += pairs.Count - verts.Count;
            }

            bool smaller = g.atlasBytes <= g.separateBytes;
            g.use = g.W > 0 && (o.atlas == Mode.Always || (g.fits && smaller));
            string mb(long b) => (b / 1048576f).ToString("0.0");
            if (g.use)
                res.notes.Add($"Shared atlas for the {g.Label}: {g.sources.Count} material{(g.sources.Count == 1 ? "" : "s")} became 1, {g.drawSeparate} draw calls became {g.drawAtlas}, " +
                              $"{g.flats.Count} flat color{(g.flats.Count == 1 ? "" : "s")} stored as swatches, textures about {mb(g.atlasBytes)} MB instead of {mb(g.separateBytes)} MB" +
                              (g.extraVertices > 0 ? $", {g.extraVertices:N0} vertices split at color borders" : "") +
                              (g.scale < 0.999f ? $". It had to be packed at {g.scale * 100f:0}% of the measured detail to fit {cap}" : "") + ".");
            else if (!g.fits)
                res.notes.Add($"No shared atlas for the {g.Label}: their detailed areas don't fit one {cap} texture at full detail, so they keep their own textures.");
            else
                res.notes.Add($"No shared atlas for the {g.Label}: separate textures are smaller ({mb(g.separateBytes)} MB against {mb(g.atlasBytes)} MB), so they keep their own.");
        }

        static int AssignId(Use u, int t)
        {
            int c = u.code[t];
            if (c < 0) return -c - 1;
            return (1 << 30) + u.source.group.sources.IndexOf(u.source) * 65536 + c;
        }

        /// <summary>Shelf-packs every detailed area and the swatch strip into the smallest power-of-two atlas (at most 2:1) up to <paramref name="cap"/>.</summary>
        static bool Pack(Group g, float scale, int cap)
        {
            var items = new List<(int w, int h, Island rect)>();
            foreach (var s in g.sources)
                foreach (var r in s.rects)
                {
                    int w = AlignUp(Mathf.CeilToInt((r.max.x - r.min.x) * s.density.x * scale) + 2 * Pad);
                    int h = AlignUp(Mathf.CeilToInt((r.max.y - r.min.y) * s.density.y * scale) + 2 * Pad);
                    items.Add((w, h, r));
                }
            int n = g.flats.Count;
            int cols = n > 0 ? Mathf.CeilToInt(Mathf.Sqrt(n)) : 0, rows = n > 0 ? (n + cols - 1) / cols : 0;
            if (n > 0) items.Add((AlignUp(cols * Cell + 2 * Pad), AlignUp(rows * Cell + 2 * Pad), null));
            if (items.Count == 0) items.Add((AlignUp(Cell + 2 * Pad), AlignUp(Cell + 2 * Pad), null));
            items.Sort((p, q) => q.h != p.h ? q.h.CompareTo(p.h) : q.w.CompareTo(p.w));

            int bestW = 0, bestH = 0;
            List<(int x, int y)> best = null;
            for (int W = 64; W <= cap; W *= 2)
            {
                var pos = new List<(int, int)>(items.Count);
                int x = 0, y = 0, shelf = 0;
                bool ok = true;
                foreach (var it in items)
                {
                    if (it.w > W) { ok = false; break; }
                    if (x + it.w > W) { y += shelf; x = 0; shelf = 0; }
                    pos.Add((x, y));
                    x += it.w;
                    shelf = Mathf.Max(shelf, it.h);
                }
                if (!ok) continue;
                int H = 64;
                while (H < y + shelf) H *= 2;
                H = Mathf.Max(H, W / 2);
                if (H > cap || H > 2 * W) continue;
                if (best == null || (long)W * H < (long)bestW * bestH || ((long)W * H == (long)bestW * bestH && Mathf.Abs(W - H) < Mathf.Abs(bestW - bestH)))
                {
                    best = pos; bestW = W; bestH = H;
                }
            }
            if (best == null) return false;

            g.W = bestW; g.H = bestH; g.scale = scale;
            g.stripCols = Mathf.Max(1, cols);
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (it.rect == null) { g.stripX = best[i].x; g.stripY = best[i].y; continue; }
                it.rect.x = best[i].x; it.rect.y = best[i].y; it.rect.w = it.w; it.rect.h = it.h;
            }
            return true;
        }

        static int AlignUp(int v) => (v + Align - 1) / Align * Align;

        // ------------------------------------------------------------------ building

        /// <summary>Writes the atlas textures and one Quest material for every group that is used.</summary>
        public static void Build(Result res, string avatarName, Shader shader, Texture ramp, string matDir, string texDir,
            Action<Material, Texture, Texture, Texture, float, int> setup, Action<Texture2D, QuestTextures.Role, int> made, Action<string, float> progress)
        {
            int gi = 0;
            foreach (var g in res.groups)
            {
                gi++;
                if (!g.use) continue;
                string baseName = ProjectIO.Safe(avatarName) + " Atlas" + (g.cull == (int)CullMode.Off ? " Double-sided" : g.cull == (int)CullMode.Front ? " Front-culled" : "");
                var textures = new Texture2D[3];
                for (int r = 0; r < 3; r++)
                {
                    if (!g.needed[r]) continue;
                    progress?.Invoke($"Building {s_RoleNames[r].ToLowerInvariant()} atlas", 0.32f + 0.08f * gi / res.groups.Count);
                    var tex = Render(g, r);
                    textures[r] = QuestTextures.SavePng(tex, texDir, baseName + " " + s_RoleNames[r], s_Roles[r]);
                    Object.DestroyImmediate(tex);
                    var imp = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(textures[r])) as TextureImporter;
                    if (imp != null)
                    {
                        imp.wrapMode = TextureWrapMode.Clamp;
                        imp.SaveAndReimport();
                        textures[r] = AssetDatabase.LoadAssetAtPath<Texture2D>(AssetDatabase.GetAssetPath(textures[r]));
                    }
                    made(textures[r], s_Roles[r], Mathf.Max(textures[r].width, textures[r].height));
                }
                var mat = new Material(shader) { name = baseName };
                setup(mat, textures[0], textures[1], textures[2], g.needed[2] ? g.emissionScale : 0f, g.cull);
                AssetDatabase.CreateAsset(mat, AssetDatabase.GenerateUniqueAssetPath(matDir + "/" + baseName + ".mat"));
                g.material = mat;
            }
        }

        static Texture2D Render(Group g, int role)
        {
            float f = g.factor[role];
            int W = Mathf.Max(8, Mathf.RoundToInt(g.W * f)), H = Mathf.Max(8, Mathf.RoundToInt(g.H * f));
            var px = new Color32[W * H];
            var bg = role == 1 ? s_FlatNormal : s_Black;
            for (int i = 0; i < px.Length; i++) px[i] = bg;

            // Swatches
            for (int id = 0; id < g.flats.Count; id++)
            {
                int col = id % g.stripCols, row = id / g.stripCols;
                int lx = g.stripX + Pad + col * Cell, ly = g.stripY + Pad + row * Cell;
                FillBlock(px, W, H, lx, ly, Cell, Cell, f, g.flats[id].Get(role));
            }

            // Detailed areas, sampled straight from each material's own texture at this map's resolution.
            foreach (var s in g.sources)
            {
                if (s.rects.Count == 0) continue;
                var temps = new List<Object>();
                try
                {
                    var maps = LoadMaps(s, g.emissionScale, temps);
                    var m = maps[role];
                    var d = s.density * g.scale;
                    foreach (var r in s.rects)
                    {
                        int x0 = Mathf.FloorToInt(r.x * f), x1 = Mathf.Min(W, Mathf.CeilToInt((r.x + r.w) * f));
                        int y0 = Mathf.FloorToInt(r.y * f), y1 = Mathf.Min(H, Mathf.CeilToInt((r.y + r.h) * f));
                        for (int y = y0; y < y1; y++)
                        {
                            float ly = (y + 0.5f) / f;
                            float v = r.min.y + (ly - (r.y + Pad)) / d.y;
                            for (int x = x0; x < x1; x++)
                            {
                                float lx = (x + 0.5f) / f;
                                float u = r.min.x + (lx - (r.x + Pad)) / d.x;
                                px[y * W + x] = m.Sample(new Vector2(u, v));
                            }
                        }
                    }
                }
                finally
                {
                    foreach (var t in temps) if (t != null) Object.DestroyImmediate(t);
                }
            }

            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false, role == 1);
            tex.SetPixels32(px);
            tex.Apply(false);
            return tex;
        }

        static void FillBlock(Color32[] px, int W, int H, int lx, int ly, int w, int h, float f, Color32 c)
        {
            int x0 = Mathf.FloorToInt(lx * f), x1 = Mathf.Min(W, Mathf.Max(x0 + 1, Mathf.CeilToInt((lx + w) * f)));
            int y0 = Mathf.FloorToInt(ly * f), y1 = Mathf.Min(H, Mathf.Max(y0 + 1, Mathf.CeilToInt((ly + h) * f)));
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++) px[y * W + x] = c;
        }

        // ------------------------------------------------------------------ meshes

        /// <summary>
        /// The submesh's triangles with UVs pointing into the atlas. A vertex keeps its index the first time it is
        /// used; it is copied (weights, blend shapes and all) only where it borders a different swatch or area, or
        /// where a submesh that isn't atlased also uses it.
        /// </summary>
        public static List<int> Remap(Result res, MeshData d, Renderer r, int sub, List<Vector4> rawUV, HashSet<int> keep, Dictionary<int, int> claimed, Dictionary<long, int> copies)
        {
            var u = res.uses[(r, sub)];
            var g = u.source.group;
            var tris = d.subs[sub];
            var outTris = new List<int>(tris.Count);
            var uvList = d.uv[0];
            for (int t = 0; t < u.code.Length; t++)
            {
                int assign = AssignId(u, t);
                for (int k = 0; k < 3; k++)
                {
                    int v = tris[t * 3 + k];
                    long key = ((long)v << 32) | (uint)assign;
                    if (copies.TryGetValue(key, out int nv)) { outTris.Add(nv); continue; }
                    Vector4 raw = v < rawUV.Count ? rawUV[v] : Vector4.zero;
                    Vector2 auv;
                    int c = u.code[t];
                    if (c < 0) auv = g.FlatUV(-c - 1);
                    else
                    {
                        var rect = u.source.rects[c];
                        var den = u.source.density * g.scale;
                        auv = new Vector2((rect.x + Pad + (raw.x - rect.min.x) * den.x) / g.W, (rect.y + Pad + (raw.y - rect.min.y) * den.y) / g.H);
                    }
                    if (!keep.Contains(v) && !claimed.ContainsKey(v)) { nv = v; claimed[v] = assign; }
                    else nv = d.CopyVertex(v);
                    uvList[nv] = new Vector4(auv.x, auv.y, raw.z, raw.w);
                    copies[key] = nv;
                    outTris.Add(nv);
                }
            }
            return outTris;
        }
    }
}
