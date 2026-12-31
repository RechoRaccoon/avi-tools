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

        public bool outlines = true;
        public float outlineScale = 1f;
        public QuestTextures.Quality quality = QuestTextures.Quality.Balanced;
        public int maxSize = 2048;
        public float budgetMb = 8.5f;

        public static QuestOptions Load() => new QuestOptions
        {
            outlines = EditorPrefs.GetBool(k_Prefix + "Outlines", true),
            outlineScale = EditorPrefs.GetFloat(k_Prefix + "OutlineScale", 1f),
            quality = (QuestTextures.Quality)EditorPrefs.GetInt(k_Prefix + "Quality", (int)QuestTextures.Quality.Balanced),
            maxSize = EditorPrefs.GetInt(k_Prefix + "MaxSize", 2048),
            budgetMb = EditorPrefs.GetFloat(k_Prefix + "BudgetMb", 8.5f),
        };

        public void Save()
        {
            EditorPrefs.SetBool(k_Prefix + "Outlines", outlines);
            EditorPrefs.SetFloat(k_Prefix + "OutlineScale", outlineScale);
            EditorPrefs.SetInt(k_Prefix + "Quality", (int)quality);
            EditorPrefs.SetInt(k_Prefix + "MaxSize", maxSize);
            EditorPrefs.SetFloat(k_Prefix + "BudgetMb", budgetMb);
        }
    }

    /// <summary>
    /// Turns the materials of a (duplicated) avatar into Quest ones: every material is copied into the variant's
    /// folder as VRChat Toon Standard with the Realistic Very Soft ramp, keeping its base texture, normal map and the
    /// emission exactly as it shows on PC, and its culling. Each PC material gets its own Quest material and its own
    /// texture copies (nothing is combined). Outlines from the PC shaders are rebuilt as mesh outlines. Every Quest
    /// texture copy gets Android settings sized by measured detail, then the least-detailed ones shrink first until
    /// the textures fit Quest's download limit. PC materials, textures and meshes are never changed.
    /// </summary>
    static class QuestConverter
    {
        public sealed class Report
        {
            public int materials, textures, outlined;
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

        public static Report Run(GameObject avatar, string folder, QuestOptions o)
        {
            var rep = new Report();
            var shader = FindToonStandard();
            if (shader == null)
                throw new InvalidOperationException("VRChat's Toon Standard shader wasn't found. Update the VRChat SDK (3.8.1 or newer) in the Creator Companion, then try again.");

            string matDir = ProjectIO.EnsureFolder(folder + "/Materials");
            string texDir = ProjectIO.EnsureFolder(folder + "/Textures");
            string meshDir = ProjectIO.EnsureFolder(folder + "/Meshes");
            var ramp = FindRamp();
            if (ramp == null)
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

            // ---- one Quest material per PC material
            var questMats = new Dictionary<Material, Material>();
            int n = 0;
            foreach (var kv in looks)
            {
                n++;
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
                if (palette.Count > 0) outlineMat = OutlineMaterial(avatar.name, palette, shader, ramp, matDir, texDir);
            }
            var masks = new Dictionary<(Texture, int), (float[] px, int w, int h)>();
            var alphas = new Dictionary<Texture, (float[] px, int w, int h)>();
            var noOutline = new List<string>();

            // ---- meshes
            for (int ri = 0; ri < renderers.Count; ri++)
            {
                var r = renderers[ri];
                Progress("Building " + r.name, 0.4f + 0.3f * ri / renderers.Count);
                var mesh = MeshOf(r);
                var mats = r.sharedMaterials;
                int subCount = mesh.subMeshCount;

                bool anyOutline = false;
                for (int i = 0; i < Mathf.Min(mats.Length, subCount); i++)
                {
                    if (mats[i] == null) continue;
                    anyOutline |= outlineMat != null && looks[mats[i]].outline && mesh.GetTopology(i) == MeshTopology.Triangles;
                }

                if (!anyOutline)
                {
                    if (o.outlines) noOutline.Add(r.name);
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
                        var part = MakePart(look, mats[i], d.subs[i].ToArray(), o.outlineScale, palette, masks, alphas);
                        parts.Add(part);
                        rep.outlined++;
                    }

                var newMats = new List<Material>();
                for (int i = 0; i < subCount; i++)
                {
                    var m = i < mats.Length ? mats[i] : null;
                    newMats.Add(m != null ? questMats[m] : null);
                }

                if (parts.Count > 0)
                {
                    var hull = OutlineBuilder.Append(d, r, parts, null);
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

            if (o.outlines) NoteMissingOutlines(rep, noOutline, looks.Values);

            // ---- Android settings on every Quest texture: smallest size that keeps the detail, then fit the download limit
            var plans = new List<QuestTextures.Plan>();
            for (int i = 0; i < made.Count; i++)
            {
                Progress("Measuring detail of " + made[i].tex.name, 0.7f + 0.15f * i / Mathf.Max(1, made.Count));
                plans.Add(QuestTextures.Measure(made[i].tex, made[i].role, o.quality, o.maxSize));
            }
            // Quest's download limit is 10 MB. ASTC barely compresses further, meshes and animations need the rest.
            long budget = (long)(o.budgetMb * 1024 * 1024) - AvatarStats.MeshBytes(avatar.transform) / 2;
            budget = Math.Max(budget, 2L * 1024 * 1024);
            long natural = 0;
            foreach (var pl in plans) natural += pl.Bytes;
            QuestTextures.FitBudget(plans, budget);
            for (int i = 0; i < plans.Count; i++)
            {
                Progress("Optimizing " + plans[i].tex.name + " for Quest", 0.85f + 0.15f * i / Mathf.Max(1, plans.Count));
                QuestTextures.Apply(plans[i]);
                rep.androidBytes += plans[i].Bytes;
            }
            if (rep.androidBytes < natural)
                rep.notes.Add($"Textures were {natural / 1048576f:0.0} MB on Quest at full detail, so the least detailed ones were made smaller to fit {budget / 1048576f:0.0} MB.");
            if (rep.androidBytes > budget)
                rep.notes.Add("Even at their smallest the textures are over the Quest budget. Check the Optimizer's Measure exactly before uploading.");
            rep.textures = made.Count;
            AssetDatabase.SaveAssets();
            return rep;
        }

        /// <summary>
        /// Only the texture step of a Quest variant, on the avatar's own textures: every texture its materials use
        /// gets an Android override at the smallest size that keeps its detail (ASTC block by what the texture is
        /// for), then the least detailed ones shrink until they fit the Quest budget. Nothing is copied or converted
        /// and PC (Windows) settings are left as they are, so the avatar looks the same on PC.
        /// </summary>
        public static Report OptimizeTextures(GameObject avatar, QuestOptions o)
        {
            const string title = "Optimize Quest Textures";
            var rep = new Report();
            var roles = new Dictionary<Texture2D, QuestTextures.Role>();
            var order = new List<Texture2D>();
            var skipped = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenMats = new HashSet<Material>();
            foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
            {
                if (EditorOnly(r.transform, avatar.transform)) continue;
                foreach (var m in r.sharedMaterials)
                {
                    if (m == null || m.shader == null || !seenMats.Add(m)) continue;
                    var sh = m.shader;
                    for (int i = 0; i < sh.GetPropertyCount(); i++)
                    {
                        if (sh.GetPropertyType(i) != ShaderPropertyType.Texture) continue;
                        string prop = sh.GetPropertyName(i);
                        if (!m.HasProperty(prop) || !(m.GetTexture(prop) is Texture2D tex)) continue;
                        string path = AssetDatabase.GetAssetPath(tex);
                        if (string.IsNullOrEmpty(path)) continue;
                        if (!(AssetImporter.GetAtPath(path) is TextureImporter imp))
                        {
                            skipped.Add(tex.name);   // built into a model or a built-in texture: no settings of its own
                            continue;
                        }
                        if (path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) continue;   // read-only package asset (shader ramps and such)
                        var role = RoleOf(prop, imp);
                        if (roles.ContainsKey(tex))
                        {
                            // A texture shown as color anywhere keeps color quality.
                            if (role == QuestTextures.Role.Color) roles[tex] = role;
                            continue;
                        }
                        roles[tex] = role;
                        order.Add(tex);
                    }
                }
            }

            var plans = new List<QuestTextures.Plan>();
            for (int i = 0; i < order.Count; i++)
            {
                EditorUtility.DisplayProgressBar(title, "Measuring detail of " + order[i].name, 0.7f * i / Mathf.Max(1, order.Count));
                plans.Add(QuestTextures.Measure(order[i], roles[order[i]], o.quality, o.maxSize));
            }
            // Same budget as Create Quest Compatible Variant: Quest's 10 MB download limit, less room for meshes.
            long budget = (long)(o.budgetMb * 1024 * 1024) - AvatarStats.MeshBytes(avatar.transform) / 2;
            budget = Math.Max(budget, 2L * 1024 * 1024);
            long natural = 0;
            foreach (var pl in plans) natural += pl.Bytes;
            QuestTextures.FitBudget(plans, budget);
            for (int i = 0; i < plans.Count; i++)
            {
                EditorUtility.DisplayProgressBar(title, "Optimizing " + plans[i].tex.name + " for Quest", 0.7f + 0.3f * i / Mathf.Max(1, plans.Count));
                QuestTextures.Apply(plans[i]);
                rep.androidBytes += plans[i].Bytes;
            }
            if (rep.androidBytes < natural)
                rep.notes.Add($"Textures were {natural / 1048576f:0.0} MB on Quest at full detail, so the least detailed ones were made smaller to fit {budget / 1048576f:0.0} MB.");
            if (rep.androidBytes > budget)
                rep.notes.Add("Even at their smallest the textures are over the Quest budget. Check the Optimizer's Measure exactly before uploading.");
            if (skipped.Count > 0)
                rep.notes.Add("Left as they are (built into a model file, so they have no texture settings of their own): " + string.Join(", ", skipped) + ".");
            rep.textures = plans.Count;
            AssetDatabase.SaveAssets();
            return rep;
        }

        static QuestTextures.Role RoleOf(string prop, TextureImporter imp)
        {
            string p = prop.ToLowerInvariant();
            if (imp.textureType == TextureImporterType.NormalMap || p.Contains("normal") || p.Contains("bump")) return QuestTextures.Role.Normal;
            if (p.Contains("emission") || p.Contains("emissive") || p.Contains("glow")) return QuestTextures.Role.Emission;
            if (!imp.sRGBTexture) return QuestTextures.Role.Mask;
            return QuestTextures.Role.Color;
        }

        /// <summary>Objects tagged EditorOnly (or under one) aren't uploaded, so their textures don't count.</summary>
        static bool EditorOnly(Transform t, Transform root)
        {
            for (var p = t; p != null; p = p.parent)
            {
                if (p.CompareTag("EditorOnly")) return true;
                if (p == root) break;
            }
            return false;
        }

        /// <summary>One material's outline, with the width, color, width mask and alpha its PC shader uses.</summary>
        static OutlineBuilder.Part MakePart(MaterialLook look, Material mat, int[] tris, float scale, List<Color> palette,
            Dictionary<(Texture, int), (float[] px, int w, int h)> masks, Dictionary<Texture, (float[] px, int w, int h)> alphas,
            bool textures = true)
        {
            var part = new OutlineBuilder.Part
            {
                tris = tris,
                width = look.outlineWidth * Mathf.Max(0.01f, scale),
                local = look.outlineLocal,
                fixedSize = look.outlineFixedSize,
                maxDistance = look.outlineMaxDistance,
                fixWidth = look.outlineFixWidth,
                vertexMask = look.outlineVertexMask,
                vertexMaskStrength = look.outlineVertexMaskStrength,
                paletteUV = new Vector2((palette.IndexOf(look.outlineColor) + 0.5f) / PaletteWidth(palette.Count), 0.5f),
            };
            if (textures && look.outlineMask != null)
            {
                var key = (look.outlineMask, look.outlineMaskChannel);
                if (!masks.TryGetValue(key, out var mk))
                {
                    var px = QuestTextures.ReadMask(look.outlineMask, 256, out int mw, out int mh, channel: look.outlineMaskChannel);
                    mk = (px, mw, mh);
                    masks[key] = mk;
                }
                part.mask = mk.px; part.maskW = mk.w; part.maskH = mk.h;
                part.maskScale = look.outlineMaskScale; part.maskOffset = look.outlineMaskOffset;
                part.maskUV = look.outlineMaskUV;
            }
            if (textures && (look.cutout || look.transparent) && look.mainTex != null)
            {
                if (!alphas.TryGetValue(look.mainTex, out var ak))
                {
                    var px = QuestTextures.ReadMask(look.mainTex, 256, out int aw, out int ah, alpha: true);
                    ak = (px, aw, ah);
                    alphas[look.mainTex] = ak;
                }
                part.alpha = ak.px; part.alphaW = ak.w; part.alphaH = ak.h;
                part.alphaScale = look.mainScale; part.alphaOffset = look.mainOffset;
                part.alphaCutoff = look.cutout ? MaterialLook.FloatOf(mat, 0.5f, "_Cutoff", "_AlphaClip", "_AlphaCutoff") : -1f;
            }
            return part;
        }

        /// <summary>
        /// Adds outlines to an existing Quest avatar, read from its PC avatar's materials exactly as Run does. Each
        /// Quest renderer is matched to a PC renderer: the one at the same place in the hierarchy, else the one with
        /// the same name, else the one filling the same space (a separately made Quest body). The Quest mesh itself
        /// gets the outline, so a different, Quest-optimized mesh works too, at the PC outline's size. An outline
        /// added before is replaced, not doubled. Only the Quest avatar's meshes and materials change.
        /// </summary>
        /// <remarks>
        /// With <paramref name="only"/>, just those Quest renderers get an outline (one object that was missed). The
        /// Quest avatar's existing outline material is reused when its colors cover theirs, so no extra material.
        /// </remarks>
        public static Report AddOutlines(GameObject quest, GameObject pc, string folder, QuestOptions o, ICollection<Renderer> only = null)
        {
            var rep = new Report();
            var shader = FindToonStandard();
            if (shader == null)
                throw new InvalidOperationException("VRChat's Toon Standard shader wasn't found. Update the VRChat SDK (3.8.1 or newer) in the Creator Companion, then try again.");

            var pairs = PairRenderers(quest, pc, out var unmatched);
            if (only != null)
            {
                pairs.RemoveAll(x => !only.Contains(x.q));
                unmatched.RemoveAll(n => { foreach (var r in only) if (r != null && r.name == n) return false; return true; });
            }

            var looks = new Dictionary<Material, MaterialLook>();
            var palette = new List<Color>();
            foreach (var (_, p) in pairs)
                foreach (var m in p.sharedMaterials)
                {
                    if (m == null || looks.ContainsKey(m)) continue;
                    var look = MaterialLook.Read(m);
                    looks[m] = look;
                    if (look.outline && !palette.Contains(look.outlineColor)) palette.Add(look.outlineColor);
                }
            if (palette.Count == 0)
            {
                if (only != null)
                {
                    if (unmatched.Count > 0) rep.notes.Add("No PC mesh found to copy the outline from for " + string.Join(", ", unmatched) + ".");
                    if (pairs.Count > 0) rep.notes.Add("The matching PC object has no outline turned on in its materials.");
                }
                return rep;
            }

            string matDir = ProjectIO.EnsureFolder(folder + "/Materials");
            string texDir = ProjectIO.EnsureFolder(folder + "/Textures");
            string meshDir = ProjectIO.EnsureFolder(folder + "/Meshes");
            Material outlineMat = null;
            if (only != null)
            {
                outlineMat = ExistingOutlineMaterial(quest, only, palette, out var existing);
                if (outlineMat != null) palette = existing;
            }
            if (outlineMat == null)
            {
                string matName = quest.name;
                if (only != null) foreach (var r in only) if (r != null) { matName = quest.name + " " + r.name; break; }
                outlineMat = OutlineMaterial(matName, palette, shader, FindRamp(), matDir, texDir);
            }
            var masks = new Dictionary<(Texture, int), (float[] px, int w, int h)>();
            var alphas = new Dictionary<Texture, (float[] px, int w, int h)>();
            var noOutline = new List<string>();

            for (int pi = 0; pi < pairs.Count; pi++)
            {
                var (qr, pr) = pairs[pi];
                EditorUtility.DisplayProgressBar("Add Quest Outlines", "Building " + qr.name, (float)pi / pairs.Count);
                var pcMesh = MeshOf(pr);
                var qMesh = MeshOf(qr);
                var pcMats = pr.sharedMaterials;
                var qMats = new List<Material>(qr.sharedMaterials);

                // Start from the Quest mesh. If it already carries an outline from an earlier run (an extra last
                // submesh drawn with an outline material), take that submesh and its vertices off first.
                var d = MeshData.Read(qMesh);
                if (d.subs.Count >= 2 && qMats.Count == d.subs.Count && IsOutlineMaterial(qMats[qMats.Count - 1]))
                {
                    d.subs.RemoveAt(d.subs.Count - 1);
                    d.topo.RemoveAt(d.topo.Count - 1);
                    qMats.RemoveAt(qMats.Count - 1);
                    int used = 0;
                    foreach (var sub in d.subs) foreach (var v in sub) used = Mathf.Max(used, v + 1);
                    d.Truncate(used);
                }
                int subCount = d.subs.Count;
                bool sameMesh = pcMesh == qMesh || (subCount == pcMesh.subMeshCount && d.VertexCount == pcMesh.vertexCount);

                var parts = new List<OutlineBuilder.Part>();
                for (int i = 0; i < subCount; i++)
                {
                    if (d.topo[i] != MeshTopology.Triangles) continue;
                    var pcMat = PcMaterialFor(i, subCount, i < qMats.Count ? qMats[i] : null, pcMats, pcMesh, looks, sameMesh, out bool textures);
                    if (pcMat == null) continue;
                    var look = looks[pcMat];
                    if (!look.outline) continue;
                    parts.Add(MakePart(look, pcMat, d.subs[i].ToArray(), o.outlineScale, palette, masks, alphas, textures));
                    rep.outlined++;
                }
                if (parts.Count == 0) { noOutline.Add(qr.name); continue; }
                var hull = OutlineBuilder.Append(d, qr, parts, null);
                if (hull.Count == 0) { noOutline.Add(qr.name); continue; }
                d.subs.Add(hull);
                d.topo.Add(MeshTopology.Triangles);

                var newMats = new List<Material>();
                for (int i = 0; i < subCount; i++) newMats.Add(i < qMats.Count ? qMats[i] : null);
                newMats.Add(outlineMat);

                string meshName = qMesh.name.EndsWith(" (Quest)") ? qMesh.name : qMesh.name + " (Quest)";
                var built = d.Build(meshName);
                AssetDatabase.CreateAsset(built, AssetDatabase.GenerateUniqueAssetPath(meshDir + "/" + ProjectIO.Safe(qr.name) + ".asset"));
                Assign(qr, built, newMats.ToArray());
            }
            if (unmatched.Count > 0)
                rep.notes.Add("No PC mesh found to copy the outline from for " + string.Join(", ", unmatched) + ".");
            NoteMissingOutlines(rep, noOutline, looks.Values);
            AssetDatabase.SaveAssets();
            return rep;
        }

        /// <summary>
        /// Pairs each Quest renderer with the PC renderer it stands in for: same hierarchy path, else the same name
        /// anywhere, else the unclaimed PC renderer whose bounds overlap it most (a Quest body made as its own mesh).
        /// </summary>
        static List<(Renderer q, Renderer p)> PairRenderers(GameObject quest, GameObject pc, out List<string> unmatched)
        {
            var pairs = new List<(Renderer q, Renderer p)>();
            unmatched = new List<string>();
            var pcAll = new List<Renderer>();
            foreach (var r in pc.GetComponentsInChildren<Renderer>(true))
                if ((r is SkinnedMeshRenderer || r is MeshRenderer) && MeshOf(r) != null) pcAll.Add(r);
            var claimed = new HashSet<Renderer>();
            var left = new List<Renderer>();

            var qAll = new List<Renderer>();
            foreach (var r in quest.GetComponentsInChildren<Renderer>(true))
                if ((r is SkinnedMeshRenderer || r is MeshRenderer) && MeshOf(r) != null) qAll.Add(r);

            foreach (var r in qAll)
            {
                string path = AnimationUtility.CalculateTransformPath(r.transform, quest.transform);
                var t = path.Length == 0 ? pc.transform : pc.transform.Find(path);
                Renderer p = null;
                if (t != null)
                {
                    p = t.GetComponent(r.GetType()) as Renderer;
                    if (p == null) p = t.GetComponent<SkinnedMeshRenderer>();
                    if (p == null) p = t.GetComponent<MeshRenderer>();
                }
                if (p != null && pcAll.Contains(p) && claimed.Add(p)) pairs.Add((r, p));
                else left.Add(r);
            }

            var stillLeft = new List<Renderer>();
            foreach (var r in left)
            {
                Renderer match = null;
                int found = 0;
                foreach (var p in pcAll)
                    if (!claimed.Contains(p) && string.Equals(p.name, r.name, StringComparison.OrdinalIgnoreCase)) { match = p; found++; }
                if (found == 1) { claimed.Add(match); pairs.Add((r, match)); }
                else stillLeft.Add(r);
            }

            // Bounds are compared relative to each avatar's root, so the two avatars can stand anywhere in the scene.
            foreach (var r in stillLeft)
            {
                var qb = LocalBounds(r, quest.transform);
                Renderer best = null;
                float bestScore = 0.5f;
                foreach (var p in pcAll)
                {
                    if (claimed.Contains(p)) continue;
                    float score = Overlap(qb, LocalBounds(p, pc.transform));
                    if (score > bestScore) { bestScore = score; best = p; }
                }
                if (best != null) { claimed.Add(best); pairs.Add((r, best)); }
                else unmatched.Add(r.name);
            }
            return pairs;
        }

        static Bounds LocalBounds(Renderer r, Transform root)
        {
            var b = r.bounds;
            var c = root.InverseTransformPoint(b.center);
            var s = root.lossyScale;
            float k = (Mathf.Abs(s.x) + Mathf.Abs(s.y) + Mathf.Abs(s.z)) / 3f;
            return new Bounds(c, b.size / (k < 1e-6f ? 1f : k));
        }

        /// <summary>Intersection over union of two boxes, 0 to 1.</summary>
        static float Overlap(Bounds a, Bounds b)
        {
            var min = Vector3.Max(a.min, b.min);
            var max = Vector3.Min(a.max, b.max);
            var size = Vector3.Max(Vector3.zero, max - min);
            float inter = size.x * size.y * size.z;
            float union = a.size.x * a.size.y * a.size.z + b.size.x * b.size.y * b.size.z - inter;
            return union > 1e-12f ? inter / union : 0f;
        }

        /// <summary>
        /// An outline material already on the Quest avatar (outside <paramref name="skip"/>) whose palette has every
        /// color in <paramref name="wanted"/>. <paramref name="palette"/> then lists that texture's colors in its
        /// order, with the wanted colors' exact values in their places, so the hull's palette UVs land on them.
        /// </summary>
        static Material ExistingOutlineMaterial(GameObject quest, ICollection<Renderer> skip, List<Color> wanted, out List<Color> palette)
        {
            palette = null;
            var seen = new HashSet<Material>();
            foreach (var r in quest.GetComponentsInChildren<Renderer>(true))
            {
                if (skip.Contains(r)) continue;
                foreach (var m in r.sharedMaterials)
                {
                    if (!IsOutlineMaterial(m) || !seen.Add(m)) continue;
                    var colors = PaletteColors(m, out int width);
                    if (colors == null) continue;
                    var list = new List<Color>();
                    foreach (var c in colors) list.Add(c);
                    bool all = true;
                    foreach (var w in wanted)
                    {
                        Color32 wc = w;
                        int at = list.FindIndex(c => { Color32 cc = c; return cc.r == wc.r && cc.g == wc.g && cc.b == wc.b; });
                        if (at < 0) { all = false; break; }
                        list[at] = w;
                    }
                    if (!all || PaletteWidth(list.Count) != width) continue;
                    palette = list;
                    return m;
                }
            }
            return null;
        }

        /// <summary>
        /// The distinct colors of an outline material's palette texture, read from its PNG (so it needn't be
        /// readable), without the copies of the last color that pad it to a power of two. Null if it can't be read.
        /// </summary>
        static List<Color32> PaletteColors(Material m, out int width)
        {
            width = 0;
            var tex = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
            string path = tex != null ? AssetDatabase.GetAssetPath(tex) : null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, false, false);
            try
            {
                if (!t.LoadImage(File.ReadAllBytes(path)) || t.width < 1) return null;
                var px = t.GetPixels32();
                int w = t.width, y = t.height / 2;
                var row = new List<Color32>();
                for (int x = 0; x < w; x++) row.Add(px[y * w + x]);
                int n = w;
                while (n > 1 && Same(row[n - 1], row[n - 2])) n--;
                width = w;
                return row.GetRange(0, n);
            }
            finally { Object.DestroyImmediate(t); }
        }

        static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b;

        static bool IsOutlineMaterial(Material m)
        {
            if (m == null || !m.name.EndsWith(" Outline")) return false;
            var tex = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
            return tex == null || tex.name.EndsWith("Outline Colors");
        }

        /// <summary>
        /// The PC material whose outline a Quest submesh copies. Same mesh: the same slot. Otherwise the PC material
        /// with the Quest material's name, else the same slot when the slot counts match, else the outlined PC
        /// material covering the most triangles (a Quest body merged into fewer slots). Textures (width mask,
        /// cutout alpha) are only read when the slot is known to line up, since a remade mesh may have other UVs.
        /// </summary>
        static Material PcMaterialFor(int index, int subCount, Material questMat, Material[] pcMats, Mesh pcMesh,
            Dictionary<Material, MaterialLook> looks, bool sameMesh, out bool textures)
        {
            textures = true;
            int pcSubs = Mathf.Min(pcMats.Length, pcMesh.subMeshCount);
            if (sameMesh) return index < pcSubs ? pcMats[index] : null;
            if (questMat != null)
            {
                string qn = Strip(questMat.name);
                for (int i = 0; i < pcSubs; i++)
                    if (pcMats[i] != null && string.Equals(Strip(pcMats[i].name), qn, StringComparison.OrdinalIgnoreCase)) return pcMats[i];
            }
            if (subCount == pcSubs && index < pcSubs && pcMats[index] != null) return pcMats[index];
            textures = false;
            Material best = null;
            long most = -1;
            for (int i = 0; i < pcSubs; i++)
            {
                if (pcMats[i] == null || !looks[pcMats[i]].outline || pcMesh.GetTopology(i) != MeshTopology.Triangles) continue;
                long n = (long)pcMesh.GetIndexCount(i);
                if (n > most) { most = n; best = pcMats[i]; }
            }
            return best;
        }

        /// <summary>A material name without the Quest/PC tag a Quest copy usually adds.</summary>
        static string Strip(string n)
        {
            foreach (var tag in new[] { " (Quest)", " Quest", "_Quest", "-Quest", " (PC)", " PC", "_PC" })
                if (n.EndsWith(tag, StringComparison.OrdinalIgnoreCase)) return n.Substring(0, n.Length - tag.Length).Trim();
            return n.Trim();
        }

        /// <summary>
        /// Says which meshes got no outline and, for materials whose outline is switched on but can't show, why.
        /// A mesh is listed when none of its PC materials draws an outline the converter can read.
        /// </summary>
        static void NoteMissingOutlines(Report rep, List<string> meshes, IEnumerable<MaterialLook> looks)
        {
            if (meshes.Count > 0)
                rep.notes.Add("No outline on " + string.Join(", ", meshes) + " (their PC materials have no outline turned on).");
            foreach (var l in looks)
                if (l.outlineSkipped != null && l.material != null)
                    rep.notes.Add($"{l.material.name}: outline is on but its {l.outlineSkipped}, so it has none on Quest either.");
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
        internal static void Setup(Material m, Texture main, Color color, Vector2 mainScale, Vector2 mainOffset,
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
            string cullProp = MaterialLook.CullProperty(m.shader);
            if (cullProp != null) m.SetFloat(cullProp, cull);
            m.doubleSidedGI = cull == (int)CullMode.Off;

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

        /// <summary>VRChat's Toon Standard (not the Outline variant), found by name wherever the SDK keeps it.</summary>
        public static Shader FindToonStandard()
        {
            var s = Shader.Find(k_ToonStandard);
            if (s != null) return s;
            Shader fallback = null;
            foreach (var info in ShaderUtil.GetAllShaderInfo())
            {
                string n = info.name.ToLowerInvariant().Replace(" ", "");
                if (!n.Contains("toonstandard") || n.Contains("outline") || n.StartsWith("hidden/")) continue;
                var found = Shader.Find(info.name);
                if (found == null) continue;
                if (n.StartsWith("vrchat/")) return found;
                fallback = fallback ?? found;
            }
            if (fallback != null) return fallback;
            foreach (var guid in AssetDatabase.FindAssets("t:Shader ToonStandard"))
            {
                var sh = AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(guid));
                if (sh != null && !sh.name.ToLowerInvariant().Contains("outline")) return sh;
            }
            return null;
        }

        /// <summary>Toon Standard's built-in "Realistic Very Soft" shadow ramp, wherever the SDK keeps it.</summary>
        internal static Texture FindRamp()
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

        static Material OutlineMaterial(string avatarName, List<Color> palette, Shader shader, Texture ramp, string matDir, string texDir)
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

            var mat = new Material(shader) { name = ProjectIO.Safe(avatarName) + " Outline" };
            Setup(mat, paletteTex, Color.white, Vector2.one, Vector2.zero, null, 1f, Vector2.one, Vector2.zero,
                null, Color.black, Vector2.one, Vector2.zero, (int)CullMode.Back, ramp);
            AssetDatabase.CreateAsset(mat, AssetDatabase.GenerateUniqueAssetPath(matDir + "/" + mat.name + ".mat"));
            return mat;
        }
    }
}
