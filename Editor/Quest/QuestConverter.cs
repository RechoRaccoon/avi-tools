using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AviTools
{
    /// <summary>Choices for building a Quest variant, remembered between runs.</summary>
    sealed class QuestOptions
    {
        const string k_Prefix = "AviTools.Quest.";

        public bool combineTextures = true;
        public bool outlines = true;
        public float outlineScale = 1f;
        public QuestTextures.Quality quality = QuestTextures.Quality.Balanced;
        public int maxSize = 2048;

        public static QuestOptions Load() => new QuestOptions
        {
            combineTextures = EditorPrefs.GetBool(k_Prefix + "Combine", true),
            outlines = EditorPrefs.GetBool(k_Prefix + "Outlines", true),
            outlineScale = EditorPrefs.GetFloat(k_Prefix + "OutlineScale", 1f),
            quality = (QuestTextures.Quality)EditorPrefs.GetInt(k_Prefix + "Quality", (int)QuestTextures.Quality.Balanced),
            maxSize = EditorPrefs.GetInt(k_Prefix + "MaxSize", 2048),
        };

        public void Save()
        {
            EditorPrefs.SetBool(k_Prefix + "Combine", combineTextures);
            EditorPrefs.SetBool(k_Prefix + "Outlines", outlines);
            EditorPrefs.SetFloat(k_Prefix + "OutlineScale", outlineScale);
            EditorPrefs.SetInt(k_Prefix + "Quality", (int)quality);
            EditorPrefs.SetInt(k_Prefix + "MaxSize", maxSize);
        }
    }

    /// <summary>
    /// Turns the materials of a (duplicated) avatar into Quest ones: every material is copied into the variant's
    /// folder as VRChat Toon Standard with the Realistic Very Soft ramp, keeping its base texture, normal map and the
    /// emission exactly as it shows on PC; opaque materials are combined into one material with one base, one normal
    /// and one emission texture; outlines from the PC shaders are rebuilt as mesh outlines; and every Quest texture
    /// gets its own Android settings. PC materials, textures and meshes are never changed.
    /// </summary>
    static class QuestConverter
    {
        public sealed class Report
        {
            public int materials, textures, combined, outlined;
            public long androidBytes;
            public readonly List<string> notes = new List<string>();
        }

        const string k_ToonStandard = "VRChat/Mobile/Toon Standard";

        sealed class Slot
        {
            public Renderer renderer;
            public int index;
            public Material material;
        }

        sealed class Region
        {
            public MaterialLook look;
            public int size, pad;
            public RectInt rect;
            public Rect uv;   // content area in 0..1
        }

        public static Report Run(GameObject avatar, string folder, QuestOptions o)
        {
            var rep = new Report();
            var shader = Shader.Find(k_ToonStandard);
            if (shader == null)
            {
                shader = Shader.Find("VRChat/Mobile/Toon Lit");
                rep.notes.Add("VRChat Toon Standard wasn't found (update the VRChat SDK to 3.8.1 or newer). Toon Lit was used instead, without normal maps.");
            }
            if (shader == null) shader = Shader.Find("Standard");

            string matDir = ProjectIO.EnsureFolder(folder + "/Materials");
            string texDir = ProjectIO.EnsureFolder(folder + "/Textures");
            string meshDir = ProjectIO.EnsureFolder(folder + "/Meshes");
            var ramp = FindRamp();
            if (ramp == null && shader.name == k_ToonStandard)
                rep.notes.Add("The Realistic Very Soft shadow ramp wasn't found, so Toon Standard's default ramp is used. Pick it in the material's Shadow Ramp menu.");

            var renderers = new List<Renderer>();
            foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
                if ((r is SkinnedMeshRenderer || r is MeshRenderer) && MeshOf(r) != null) renderers.Add(r);

            var looks = new Dictionary<Material, MaterialLook>();
            var slots = new List<Slot>();
            foreach (var r in renderers)
            {
                var mats = r.sharedMaterials;
                int subCount = MeshOf(r).subMeshCount;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (i >= subCount)
                    {
                        rep.notes.Add($"{r.name}: extra material slot {i + 1} ({(mats[i] != null ? mats[i].name : "empty")}) draws the mesh twice, which Quest can't afford, so it was left off.");
                        continue;
                    }
                    if (mats[i] == null) continue;
                    if (!looks.ContainsKey(mats[i])) looks[mats[i]] = MaterialLook.Read(mats[i]);
                    slots.Add(new Slot { renderer = r, index = i, material = mats[i] });
                }
            }

            var texCache = new Dictionary<(Texture, QuestTextures.Role), Texture2D>();
            var made = new List<(Texture2D tex, QuestTextures.Role role)>();

            // ---- combined material
            var atlased = o.combineTextures ? PickAtlased(slots, looks, rep) : new HashSet<Material>();
            Material atlasMat = null;
            var regions = new Dictionary<Material, Region>();
            if (atlased.Count >= 2)
            {
                Progress("Combining textures", 0.1f);
                atlasMat = BuildAtlas(avatar.name, atlased, looks, regions, shader, ramp, matDir, texDir, made, o);
                if (atlasMat != null)
                {
                    rep.combined = atlased.Count;
                    rep.materials++;
                }
            }
            if (atlasMat == null) atlased.Clear();

            // ---- one Quest material per remaining PC material
            var questMats = new Dictionary<Material, Material>();
            int n = 0;
            foreach (var kv in looks)
            {
                n++;
                if (atlased.Contains(kv.Key)) continue;
                Progress("Converting " + kv.Key.name, 0.1f + 0.3f * n / looks.Count);
                questMats[kv.Key] = Convert(kv.Value, shader, ramp, matDir, texDir, texCache, made, rep);
                rep.materials++;
            }

            // ---- outlines share one palette material
            Material outlineMat = null;
            var palette = new List<Color>();
            if (o.outlines)
            {
                foreach (var kv in looks)
                    if (kv.Value.outline && !palette.Contains(kv.Value.outlineColor)) palette.Add(kv.Value.outlineColor);
                if (palette.Count > 0) outlineMat = OutlineMaterial(avatar.name, palette, matDir, texDir);
            }
            var masks = new Dictionary<Texture, (float[] px, int w, int h)>();

            // ---- meshes
            for (int ri = 0; ri < renderers.Count; ri++)
            {
                var r = renderers[ri];
                Progress("Building " + r.name, 0.4f + 0.3f * ri / renderers.Count);
                var mesh = MeshOf(r);
                var mats = r.sharedMaterials;
                int subCount = mesh.subMeshCount;

                bool anyAtlas = false, anyOutline = false;
                for (int i = 0; i < Mathf.Min(mats.Length, subCount); i++)
                {
                    if (mats[i] == null) continue;
                    anyAtlas |= atlased.Contains(mats[i]);
                    anyOutline |= outlineMat != null && looks[mats[i]].outline && mesh.GetTopology(i) == MeshTopology.Triangles;
                }

                if (!anyAtlas && !anyOutline)
                {
                    var plain = new Material[Mathf.Min(mats.Length, subCount)];
                    for (int i = 0; i < plain.Length; i++) plain[i] = mats[i] != null ? questMats[mats[i]] : null;
                    Assign(r, mesh, plain);
                    continue;
                }

                var d = MeshData.Read(mesh);

                // Outline triangles come from the original submeshes, before any are merged.
                var parts = new List<OutlineBuilder.Part>();
                if (anyOutline)
                    for (int i = 0; i < Mathf.Min(mats.Length, subCount); i++)
                    {
                        if (mats[i] == null || d.topo[i] != MeshTopology.Triangles) continue;
                        var look = looks[mats[i]];
                        if (!look.outline) continue;
                        var part = new OutlineBuilder.Part
                        {
                            tris = d.subs[i].ToArray(),
                            width = look.outlineWidth * Mathf.Max(0.01f, o.outlineScale),
                            paletteUV = new Vector2((palette.IndexOf(look.outlineColor) + 0.5f) / PaletteWidth(palette.Count), 0.5f),
                        };
                        if (look.outlineMask != null)
                        {
                            if (!masks.TryGetValue(look.outlineMask, out var mk))
                            {
                                var px = QuestTextures.ReadMask(look.outlineMask, 256, out int mw, out int mh);
                                mk = (px, mw, mh);
                                masks[look.outlineMask] = mk;
                            }
                            part.mask = mk.px; part.maskW = mk.w; part.maskH = mk.h;
                            part.maskScale = look.outlineMaskScale; part.maskOffset = look.outlineMaskOffset;
                        }
                        parts.Add(part);
                        rep.outlined++;
                    }

                var rawUV = d.uv[0] != null ? new List<Vector4>(d.uv[0]) : null;

                // Atlas: move UVs into each material's region.
                if (anyAtlas)
                {
                    if (d.uv[0] == null) { d.uv[0] = new List<Vector4>(new Vector4[d.VertexCount]); d.uvDim[0] = 2; }
                    var done = new bool[d.VertexCount];
                    for (int i = 0; i < Mathf.Min(mats.Length, subCount); i++)
                    {
                        if (mats[i] == null || !regions.TryGetValue(mats[i], out var reg)) continue;
                        var look = reg.look;
                        foreach (int v in d.subs[i])
                        {
                            if (done[v]) continue;
                            done[v] = true;
                            Vector4 uv = d.uv[0][v];
                            float tx = Mathf.Clamp01(uv.x * look.mainScale.x + look.mainOffset.x);
                            float ty = Mathf.Clamp01(uv.y * look.mainScale.y + look.mainOffset.y);
                            uv.x = reg.uv.x + tx * reg.uv.width;
                            uv.y = reg.uv.y + ty * reg.uv.height;
                            d.uv[0][v] = uv;
                        }
                    }
                }

                // New submesh list: combined materials merge into the first slot that used one of them.
                var newSubs = new List<List<int>>();
                var newTopo = new List<MeshTopology>();
                var newMats = new List<Material>();
                int atlasSlot = -1;
                for (int i = 0; i < subCount; i++)
                {
                    var m = i < mats.Length ? mats[i] : null;
                    if (m != null && atlased.Contains(m))
                    {
                        if (atlasSlot < 0)
                        {
                            atlasSlot = newSubs.Count;
                            newSubs.Add(new List<int>());
                            newTopo.Add(MeshTopology.Triangles);
                            newMats.Add(atlasMat);
                        }
                        newSubs[atlasSlot].AddRange(d.subs[i]);
                        continue;
                    }
                    newSubs.Add(d.subs[i]);
                    newTopo.Add(d.topo[i]);
                    newMats.Add(m != null ? questMats[m] : null);
                }
                d.subs.Clear(); d.subs.AddRange(newSubs);
                d.topo.Clear(); d.topo.AddRange(newTopo);

                if (parts.Count > 0)
                {
                    var hull = OutlineBuilder.Append(d, r, parts, rawUV);
                    if (hull.Count > 0)
                    {
                        d.subs.Add(hull);
                        d.topo.Add(MeshTopology.Triangles);
                        newMats.Add(outlineMat);
                    }
                }

                var built = d.Build(mesh.name + " (Quest)");
                AssetDatabase.CreateAsset(built, AssetDatabase.GenerateUniqueAssetPath(meshDir + "/" + ProjectIO.Safe(r.name) + ".asset"));
                Assign(r, built, newMats.ToArray());
            }

            // ---- Android settings on every Quest texture
            for (int i = 0; i < made.Count; i++)
            {
                Progress("Optimizing " + made[i].tex.name + " for Quest", 0.7f + 0.3f * i / Mathf.Max(1, made.Count));
                rep.androidBytes += QuestTextures.OptimizeForAndroid(made[i].tex, made[i].role, o.quality, o.maxSize);
            }
            rep.textures = made.Count;
            AssetDatabase.SaveAssets();
            return rep;
        }

        static void Progress(string what, float p) => EditorUtility.DisplayProgressBar("Create Quest Variant", what, p);

        static Mesh MeshOf(Renderer r)
        {
            if (r is SkinnedMeshRenderer smr) return smr.sharedMesh;
            var mf = r.GetComponent<MeshFilter>();
            return mf != null ? mf.sharedMesh : null;
        }

        static void Assign(Renderer r, Mesh mesh, Material[] mats)
        {
            Undo.RecordObject(r, "Create Quest Variant");
            if (r is SkinnedMeshRenderer smr)
            {
                if (smr.sharedMesh != mesh) smr.sharedMesh = mesh;
            }
            else
            {
                var mf = r.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != mesh)
                {
                    Undo.RecordObject(mf, "Create Quest Variant");
                    mf.sharedMesh = mesh;
                    PrefabUtility.RecordPrefabInstancePropertyModifications(mf);
                }
            }
            r.sharedMaterials = mats;
            PrefabUtility.RecordPrefabInstancePropertyModifications(r);
        }

        // ------------------------------------------------------------------ which materials can share one texture

        /// <summary>
        /// Opaque materials whose UVs stay inside one copy of their texture (no tiling) and that share no vertices with
        /// another material can be combined.
        /// </summary>
        static HashSet<Material> PickAtlased(List<Slot> slots, Dictionary<Material, MaterialLook> looks, Report rep)
        {
            var ok = new HashSet<Material>();
            foreach (var kv in looks)
                if (!kv.Value.cutout && !kv.Value.transparent) ok.Add(kv.Key);

            var byRenderer = new Dictionary<Renderer, List<Slot>>();
            foreach (var s in slots)
            {
                if (!byRenderer.TryGetValue(s.renderer, out var l)) byRenderer[s.renderer] = l = new List<Slot>();
                l.Add(s);
            }
            var uvCache = new Dictionary<Mesh, List<Vector2>>();
            var tiled = new HashSet<Material>();
            foreach (var kv in byRenderer)
            {
                var mesh = MeshOf(kv.Key);
                if (!uvCache.TryGetValue(mesh, out var uvs)) { uvs = new List<Vector2>(); mesh.GetUVs(0, uvs); uvCache[mesh] = uvs; }
                var owner = new Material[mesh.vertexCount];
                foreach (var s in kv.Value)
                {
                    if (!ok.Contains(s.material) || mesh.GetTopology(s.index) != MeshTopology.Triangles) { ok.Remove(s.material); continue; }
                    var look = looks[s.material];
                    var idx = mesh.GetIndices(s.index);
                    foreach (int v in idx)
                    {
                        if (owner[v] != null && owner[v] != s.material) { tiled.Add(owner[v]); tiled.Add(s.material); }
                        owner[v] = s.material;
                        if (uvs.Count == 0) continue;
                        float x = uvs[v].x * look.mainScale.x + look.mainOffset.x;
                        float y = uvs[v].y * look.mainScale.y + look.mainOffset.y;
                        if (x < -0.01f || x > 1.01f || y < -0.01f || y > 1.01f) tiled.Add(s.material);
                    }
                }
            }
            foreach (var m in tiled)
                if (ok.Remove(m)) rep.notes.Add($"\"{m.name}\" repeats its texture or shares vertices with another material, so it keeps its own Quest material.");
            return ok;
        }

        // ------------------------------------------------------------------ combined textures

        static Material BuildAtlas(string avatarName, HashSet<Material> mats, Dictionary<Material, MaterialLook> looks, Dictionary<Material, Region> regions,
            Shader shader, Texture ramp, string matDir, string texDir, List<(Texture2D, QuestTextures.Role)> made, QuestOptions o)
        {
            var list = new List<Region>();
            foreach (var m in mats)
            {
                var l = looks[m];
                int dim = 64;
                if (l.mainTex != null) dim = Mathf.Max(dim, Mathf.Max(l.mainTex.width, l.mainTex.height));
                if (l.normalTex != null) dim = Mathf.Max(dim, Mathf.Max(l.normalTex.width, l.normalTex.height));
                list.Add(new Region { look = l, size = QuestTextures.NextPow2(dim, 2048) });
            }
            list.Sort((a, b) => b.size.CompareTo(a.size));

            int side = 0;
            for (int attempt = 0; attempt < 8 && side == 0; attempt++)
            {
                long area = 0;
                foreach (var r in list) area += (long)r.size * r.size;
                int s = QuestTextures.NextPow2(Mathf.CeilToInt(Mathf.Sqrt(area)), 8192);
                s = Mathf.Max(s, list[0].size);
                for (; s <= 4096 && side == 0; s *= 2)
                    if (Pack(list, s)) side = s;
                if (side == 0)
                    foreach (var r in list) r.size = Mathf.Max(32, r.size / 2);
            }
            if (side == 0) return null;

            foreach (var r in list)
            {
                r.pad = Mathf.Max(2, r.size / 64);
                int inner = r.size - 2 * r.pad;
                r.uv = new Rect((r.rect.x + r.pad) / (float)side, (r.rect.y + r.pad) / (float)side, inner / (float)side, inner / (float)side);
                regions[r.look.material] = r;
            }

            bool anyNormal = false, anyEmission = false, doubleSided = false;
            float iMax = 1f;
            foreach (var r in list)
            {
                anyNormal |= r.look.normalTex != null;
                anyEmission |= r.look.emission;
                doubleSided |= r.look.cull == (int)CullMode.Off;
                if (r.look.emission) iMax = Mathf.Max(iMax, r.look.emissionColor.maxColorComponent);
            }

            string baseName = ProjectIO.Safe(avatarName) + " Combined";
            var main = Bake(side, list, false, (r, m) =>
            {
                m.SetTexture("_MainTex", r.look.mainTex != null ? r.look.mainTex : Texture2D.whiteTexture);
                m.SetVector("_ST", new Vector4(1, 1, 0, 0));
                m.SetColor("_Color", r.look.color);
                return 0;
            });
            var mainTex = QuestTextures.SavePng(main, texDir, baseName + " Base", QuestTextures.Role.Color);
            Object.DestroyImmediate(main);
            made.Add((mainTex, QuestTextures.Role.Color));

            Texture2D normalTex = null;
            if (anyNormal)
            {
                var flat = new Texture2D(4, 4, TextureFormat.RGBA32, false, true);
                var fp = new Color32[16];
                for (int i = 0; i < 16; i++) fp[i] = new Color32(128, 128, 255, 255);
                flat.SetPixels32(fp);
                flat.Apply();
                var nrm = Bake(side, list, true, (r, m) =>
                {
                    var l = r.look;
                    m.SetTexture("_MainTex", l.normalTex != null ? l.normalTex : flat);
                    m.SetVector("_ST", l.normalTex != null ? Relative(l.normalTexScale, l.normalTexOffset, l) : new Vector4(1, 1, 0, 0));
                    m.SetFloat("_Scale", l.normalTex != null ? l.normalScale : 1f);
                    return 1;
                });
                Object.DestroyImmediate(flat);
                normalTex = QuestTextures.SavePng(nrm, texDir, baseName + " Normal", QuestTextures.Role.Normal);
                Object.DestroyImmediate(nrm);
                made.Add((normalTex, QuestTextures.Role.Normal));
            }

            Texture2D emissionTex = null;
            if (anyEmission)
            {
                var em = Bake(side, list, false, (r, m) =>
                {
                    var l = r.look;
                    m.SetTexture("_MainTex", l.emissionTex != null ? l.emissionTex : Texture2D.whiteTexture);
                    m.SetVector("_ST", l.emissionTex != null ? Relative(l.emissionScale, l.emissionOffset, l) : new Vector4(1, 1, 0, 0));
                    m.SetTexture("_MaskTex", l.emissionMask != null ? l.emissionMask : Texture2D.whiteTexture);
                    m.SetVector("_MaskST", l.emissionMask != null ? Relative(l.emissionMaskScale, l.emissionMaskOffset, l) : new Vector4(1, 1, 0, 0));
                    m.SetColor("_Color", l.emission ? l.emissionColor / iMax : Color.black);
                    return 0;
                });
                emissionTex = QuestTextures.SavePng(em, texDir, baseName + " Emission", QuestTextures.Role.Emission);
                Object.DestroyImmediate(em);
                made.Add((emissionTex, QuestTextures.Role.Emission));
            }

            var mat = new Material(shader) { name = baseName };
            Setup(mat, mainTex, Color.white, Vector2.one, Vector2.zero,
                normalTex, 1f, Vector2.one, Vector2.zero,
                emissionTex, anyEmission ? new Color(iMax, iMax, iMax, 1f) : Color.black, Vector2.one, Vector2.zero,
                doubleSided ? (int)CullMode.Off : (int)CullMode.Back, ramp);
            AssetDatabase.CreateAsset(mat, AssetDatabase.GenerateUniqueAssetPath(matDir + "/" + baseName + ".mat"));
            return mat;
        }

        /// <summary>Scale/offset that maps the region's coordinate (the main texture's UV) to another texture's UV.</summary>
        static Vector4 Relative(Vector2 scale, Vector2 offset, MaterialLook l)
        {
            float ax = scale.x / (Mathf.Abs(l.mainScale.x) > 1e-5f ? l.mainScale.x : 1f);
            float ay = scale.y / (Mathf.Abs(l.mainScale.y) > 1e-5f ? l.mainScale.y : 1f);
            return new Vector4(ax, ay, offset.x - l.mainOffset.x * ax, offset.y - l.mainOffset.y * ay);
        }

        /// <summary>Quadtree packing of power-of-two squares (sorted largest first), which always fits when the area does.</summary>
        static bool Pack(List<Region> list, int side)
        {
            var free = new List<RectInt> { new RectInt(0, 0, side, side) };
            foreach (var r in list)
            {
                int best = -1;
                for (int i = 0; i < free.Count; i++)
                    if (free[i].width >= r.size && (best < 0 || free[i].width < free[best].width)) best = i;
                if (best < 0) return false;
                var f = free[best];
                free.RemoveAt(best);
                while (f.width > r.size)
                {
                    int h = f.width / 2;
                    free.Add(new RectInt(f.x + h, f.y, h, h));
                    free.Add(new RectInt(f.x, f.y + h, h, h));
                    free.Add(new RectInt(f.x + h, f.y + h, h, h));
                    f = new RectInt(f.x, f.y, h, h);
                }
                r.rect = f;
            }
            return true;
        }

        /// <summary>Draws every region with the bake shader (setup picks textures and returns the pass) into one readable texture.</summary>
        static Texture2D Bake(int side, List<Region> list, bool linear, Func<Region, Material, int> setup)
        {
            var atlas = new Texture2D(side, side, TextureFormat.RGBA32, false, linear);
            var fill = new Color32[side * side];
            var clear = linear ? new Color32(128, 128, 255, 255) : new Color32(0, 0, 0, 255);
            for (int i = 0; i < fill.Length; i++) fill[i] = clear;
            atlas.SetPixels32(fill);

            var m = QuestTextures.BakeMaterial;
            var prev = RenderTexture.active;
            try
            {
                foreach (var r in list)
                {
                    m.SetTexture("_MaskTex", Texture2D.whiteTexture);
                    m.SetVector("_MaskST", new Vector4(1, 1, 0, 0));
                    m.SetColor("_Color", Color.white);
                    m.SetFloat("_Scale", 1f);
                    int pass = setup(r, m);
                    float inner = r.size - 2 * r.pad;
                    float p = r.pad / inner;
                    m.SetVector("_Pad", new Vector4(-p, -p, 1f + p, 1f + p));
                    var rt = RenderTexture.GetTemporary(r.size, r.size, 0, RenderTextureFormat.ARGB32, linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB);
                    Graphics.Blit(m.GetTexture("_MainTex"), rt, m, pass);
                    RenderTexture.active = rt;
                    atlas.ReadPixels(new Rect(0, 0, r.size, r.size), r.rect.x, r.rect.y, false);
                    RenderTexture.active = prev;
                    RenderTexture.ReleaseTemporary(rt);
                }
            }
            finally { RenderTexture.active = prev; }
            atlas.Apply(false);
            return atlas;
        }

        // ------------------------------------------------------------------ single materials

        static Material Convert(MaterialLook l, Shader shader, Texture ramp, string matDir, string texDir,
            Dictionary<(Texture, QuestTextures.Role), Texture2D> cache, List<(Texture2D, QuestTextures.Role)> made, Report rep)
        {
            Texture2D Track(Texture src, QuestTextures.Role role)
            {
                if (src == null) return null;
                bool fresh = !cache.ContainsKey((src, role));
                var t = QuestTextures.Copy(src, role, texDir, cache);
                if (fresh && t != null) made.Add((t, role));
                return t;
            }

            var main = Track(l.mainTex, QuestTextures.Role.Color);
            var normal = Track(l.normalTex, QuestTextures.Role.Normal);

            Texture2D emission = null;
            Vector2 eScale = l.emissionScale, eOffset = l.emissionOffset;
            if (l.emission && l.emissionTex != null)
            {
                if (l.emissionMask == null) emission = Track(l.emissionTex, QuestTextures.Role.Emission);
                else
                {
                    // Bake map x mask into one texture, in the emission map's UV space.
                    int w = Mathf.Max(64, l.emissionTex.width), h = Mathf.Max(64, l.emissionTex.height);
                    var m = QuestTextures.BakeMaterial;
                    m.SetTexture("_MainTex", l.emissionTex);
                    m.SetVector("_ST", new Vector4(1, 1, 0, 0));
                    m.SetTexture("_MaskTex", l.emissionMask);
                    float ax = l.emissionMaskScale.x / (Mathf.Abs(eScale.x) > 1e-5f ? eScale.x : 1f);
                    float ay = l.emissionMaskScale.y / (Mathf.Abs(eScale.y) > 1e-5f ? eScale.y : 1f);
                    m.SetVector("_MaskST", new Vector4(ax, ay, l.emissionMaskOffset.x - eOffset.x * ax, l.emissionMaskOffset.y - eOffset.y * ay));
                    m.SetColor("_Color", Color.white);
                    m.SetVector("_Pad", new Vector4(0, 0, 1, 1));
                    var prev = RenderTexture.active;
                    var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    Graphics.Blit(l.emissionTex, rt, m, 0);
                    RenderTexture.active = rt;
                    var t = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
                    t.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                    t.Apply(false);
                    RenderTexture.active = prev;
                    RenderTexture.ReleaseTemporary(rt);
                    emission = QuestTextures.SavePng(t, texDir, l.material.name + " Emission", QuestTextures.Role.Emission);
                    Object.DestroyImmediate(t);
                    made.Add((emission, QuestTextures.Role.Emission));
                }
            }
            if (l.cutout || l.transparent)
                rep.notes.Add($"\"{l.material.name}\" is {(l.transparent ? "transparent" : "cutout")} on PC. Toon Standard is opaque, so it shows solid on Quest.");

            var mat = new Material(shader) { name = l.material.name };
            Setup(mat, main, l.color, l.mainScale, l.mainOffset,
                normal, l.normalScale, l.normalTexScale, l.normalTexOffset,
                emission, l.emission ? l.emissionColor : Color.black, eScale, eOffset,
                l.cull, ramp);
            AssetDatabase.CreateAsset(mat, AssetDatabase.GenerateUniqueAssetPath(matDir + "/" + ProjectIO.Safe(l.material.name) + ".mat"));
            return mat;
        }

        /// <summary>Fills a Toon Standard material. Every value is set explicitly, so nothing is left at a default that changes the look (a black emission color hiding the map, or a white one with no map lighting up the whole avatar).</summary>
        static void Setup(Material m, Texture main, Color color, Vector2 mainScale, Vector2 mainOffset,
            Texture normal, float normalScale, Vector2 nScale, Vector2 nOffset,
            Texture emission, Color emissionColor, Vector2 eScale, Vector2 eOffset, int cull, Texture ramp)
        {
            SetTex(m, main, mainScale, mainOffset, "_MainTex", "_BaseMap");
            SetColor(m, color, "_Color", "_BaseColor");
            SetTex(m, normal, nScale, nOffset, "_BumpMap", "_NormalMap");
            SetFloat(m, normalScale, "_BumpScale", "_NormalStrength");

            bool glow = emissionColor.maxColorComponent > 0.004f;
            SetTex(m, glow ? emission : null, eScale, eOffset, "_EmissionMap");
            SetColor(m, glow ? emissionColor : Color.black, "_EmissionColor");
            SetFloat(m, glow ? 1f : 0f, "_EmissionStrength");
            if (glow) { m.EnableKeyword("_EMISSION"); m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive; }
            else { m.DisableKeyword("_EMISSION"); m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.EmissiveIsBlack; }

            if (ramp != null) SetTex(m, ramp, Vector2.one, Vector2.zero, "_Ramp", "_ShadowRamp");
            SetFloat(m, cull, "_Culling", "_Cull", "_CullMode");

            Validate(m);

            // Keywords the shader's own inspector would set, in case it isn't available to do it.
            try
            {
                foreach (var k in m.shader.keywordSpace.keywordNames)
                {
                    string u = k.ToUpperInvariant();
                    if (u.Contains("DETAIL")) continue;
                    if (u.Contains("NORMAL") && normal != null) m.EnableKeyword(k);
                    if (u.Contains("EMISSION") && glow) m.EnableKeyword(k);
                }
            }
            catch (Exception) { }
        }

        /// <summary>Lets the shader's own inspector set its keywords for the values just written.</summary>
        static void Validate(Material m)
        {
            Editor ed = null;
            try
            {
                ed = Editor.CreateEditor(m);
                (ed as MaterialEditor)?.customShaderGUI?.ValidateMaterial(m);
            }
            catch (Exception) { }
            finally { if (ed != null) Object.DestroyImmediate(ed); }
        }

        static void SetTex(Material m, Texture t, Vector2 scale, Vector2 offset, params string[] names)
        {
            foreach (var n in names)
            {
                if (!m.HasProperty(n)) continue;
                m.SetTexture(n, t);
                m.SetTextureScale(n, scale);
                m.SetTextureOffset(n, offset);
                return;
            }
        }

        static void SetColor(Material m, Color c, params string[] names)
        {
            foreach (var n in names) if (m.HasProperty(n)) { m.SetColor(n, c); return; }
        }

        static void SetFloat(Material m, float v, params string[] names)
        {
            foreach (var n in names) if (m.HasProperty(n)) { m.SetFloat(n, v); return; }
        }

        /// <summary>Toon Standard's built-in "Realistic Very Soft" shadow ramp, wherever the SDK keeps it.</summary>
        static Texture FindRamp()
        {
            Texture fallback = null;
            foreach (var guid in AssetDatabase.FindAssets("t:Texture2D Soft"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                string n = Path.GetFileNameWithoutExtension(path).ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
                if (!n.Contains("realisticverysoft") && !n.Contains("verysoftrealistic")) continue;
                var t = AssetDatabase.LoadAssetAtPath<Texture>(path);
                if (t == null) continue;
                if (n.Contains("ramp") && path.ToLowerInvariant().Contains("vrchat")) return t;
                fallback = fallback ?? t;
            }
            return fallback;
        }

        // ------------------------------------------------------------------ outline material

        static int PaletteWidth(int colors) => Mathf.Max(4, Pow2(colors));

        static int Pow2(int v)
        {
            int p = 1;
            while (p < v) p *= 2;
            return p;
        }

        static Material OutlineMaterial(string avatarName, List<Color> palette, string matDir, string texDir)
        {
            int w = PaletteWidth(palette.Count);
            var tex = new Texture2D(w, 4, TextureFormat.RGBA32, false, false);
            var px = new Color32[w * 4];
            for (int x = 0; x < w; x++)
            {
                Color32 c = palette[Mathf.Min(x, palette.Count - 1)];
                c.a = 255;
                for (int y = 0; y < 4; y++) px[y * w + x] = c;
            }
            tex.SetPixels32(px);
            tex.Apply();
            string path = AssetDatabase.GenerateUniqueAssetPath(texDir + "/" + ProjectIO.Safe(avatarName) + " Outline Colors.png");
            File.WriteAllBytes(path, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var imp = AssetImporter.GetAtPath(path) as TextureImporter;
            if (imp != null)
            {
                imp.mipmapEnabled = false;
                imp.filterMode = FilterMode.Point;
                imp.wrapMode = TextureWrapMode.Clamp;
                imp.textureCompression = TextureImporterCompression.Uncompressed;
                imp.npotScale = TextureImporterNPOTScale.None;
                var a = imp.GetPlatformTextureSettings("Android");
                a.overridden = true;
                a.format = TextureImporterFormat.RGBA32;
                a.maxTextureSize = 32;
                imp.SetPlatformTextureSettings(a);
                imp.SaveAndReimport();
            }
            var paletteTex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);

            var shader = Shader.Find("VRChat/Mobile/Toon Lit") ?? Shader.Find(k_ToonStandard) ?? Shader.Find("Unlit/Texture");
            var mat = new Material(shader) { name = ProjectIO.Safe(avatarName) + " Outline" };
            SetTex(mat, paletteTex, Vector2.one, Vector2.zero, "_MainTex", "_BaseMap");
            SetColor(mat, Color.white, "_Color", "_BaseColor");
            AssetDatabase.CreateAsset(mat, AssetDatabase.GenerateUniqueAssetPath(matDir + "/" + mat.name + ".mat"));
            return mat;
        }
    }
}
