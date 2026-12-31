using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// Opening and saving paint documents. Saving writes the flattened texture as a normal PNG asset and keeps the
    /// layers next to it in a "name.layers~" folder (the ~ keeps Unity from importing them), so reopening the
    /// material later brings every layer back.
    /// </summary>
    public static class ProjectIO
    {
        const string k_OutputRoot = "Assets/Avi Tools";
        const string k_StashRoot = "Library/AviTools/Stash";

        [Serializable]
        class LayerInfo
        {
            public string name; public string file; public bool visible = true; public float opacity = 1f; public int blend;
            // Added with the Avatar Painter link; older files have none of these and load as plain paint layers.
            public string id; public int source; public string mask;
        }

        [Serializable]
        class ProjectInfo
        {
            public int version = 1;
            public string material;   // GlobalObjectId, stash only
            public string avatar;     // GlobalObjectId, stash only
            public string property;
            public int width, height, active;
            public List<LayerInfo> layers = new List<LayerInfo>();
        }

        /// <summary>The texture property that holds the material's base color.</summary>
        public static string MainTextureProperty(Material m)
        {
            var shader = m.shader;
            if (shader == null) return null;
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
                if (shader.GetPropertyType(i) == ShaderPropertyType.Texture && (shader.GetPropertyFlags(i) & ShaderPropertyFlags.MainTexture) != 0)
                    return shader.GetPropertyName(i);
            if (m.HasProperty("_MainTex")) return "_MainTex";
            if (m.HasProperty("_BaseMap")) return "_BaseMap";
            for (int i = 0; i < count; i++)
                if (shader.GetPropertyType(i) == ShaderPropertyType.Texture && shader.GetPropertyTextureDimension(i) == TextureDimension.Tex2D)
                    return shader.GetPropertyName(i);
            return null;
        }

        static string LayersDir(string texturePath) =>
            Path.Combine(Path.GetDirectoryName(texturePath) ?? "", Path.GetFileNameWithoutExtension(texturePath) + ".layers~").Replace('\\', '/');

        // ------------------------------------------------------------------ open

        public static PaintDoc Open(Material material)
        {
            string prop = MainTextureProperty(material);
            if (prop == null) return null;
            var tex = material.GetTexture(prop);
            string path = tex != null ? AssetDatabase.GetAssetPath(tex) : null;

            // The Avatar Painter (Avi Creator Essentials) may have saved this material's layers more recently than
            // Avi Tools did: then its layers are the ones to continue from.
            string ownJson = !string.IsNullOrEmpty(path) ? Path.Combine(LayersDir(path), "layers.json") : null;
            DateTime ownTime = ownJson != null && File.Exists(ownJson) ? File.GetLastWriteTimeUtc(ownJson) : DateTime.MinValue;
            SharedStack theirs = null;
            try { theirs = global::AviCreatorEssentials.AviToolsLink.FindNewerStack(material, prop, ownTime); }
            catch (Exception e) { Debug.LogWarning("Avi Tools: couldn't read the Avatar Painter's projects.\n" + e.Message); }
            if (theirs != null)
            {
                var linked = FromShared(material, prop, tex, theirs);
                if (linked != null) return linked;
            }

            if (!string.IsNullOrEmpty(path))
            {
                var doc = TryLoad(material, prop, tex, LayersDir(path));
                if (doc != null) return doc;
            }

            // Paint at the source file's full resolution when it is a plain image, not at the import size.
            Texture2D full = null;
            if (!string.IsNullOrEmpty(path) && (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
            {
                var importer = AssetImporter.GetAtPath(path) as TextureImporter;
                full = new Texture2D(2, 2, TextureFormat.RGBA32, false, importer != null && !importer.sRGBTexture) { hideFlags = HideFlags.HideAndDontSave };
                if (!full.LoadImage(File.ReadAllBytes(path), false)) { UnityEngine.Object.DestroyImmediate(full); full = null; }
            }

            int w = full != null ? full.width : tex != null ? tex.width : 1024;
            int h = full != null ? full.height : tex != null ? tex.height : 1024;
            var d = new PaintDoc(material, prop, w, h, tex);
            var layer = d.NewLayer(tex != null ? tex.name : "Base");
            if (full != null) PaintEngine.FromSource(full, layer.rt);
            else if (tex != null) PaintEngine.FromSource(tex, layer.rt);
            else PaintEngine.Clear(layer.rt, Color.white);
            if (full != null) UnityEngine.Object.DestroyImmediate(full);
            d.Layers.Add(layer);
            d.Composite();
            return d;
        }

        static PaintDoc TryLoad(Material material, string prop, Texture source, string dir)
        {
            string json = Path.Combine(dir, "layers.json");
            if (!File.Exists(json)) return null;
            try
            {
                var info = JsonUtility.FromJson<ProjectInfo>(File.ReadAllText(json));
                if (info == null || info.layers.Count == 0 || info.width <= 0 || info.height <= 0) return null;
                var doc = new PaintDoc(material, prop, info.width, info.height, source);
                foreach (var li in info.layers)
                {
                    var layer = doc.NewLayer(li.name);
                    if (!string.IsNullOrEmpty(li.id)) layer.id = li.id;
                    layer.visible = li.visible;
                    layer.opacity = li.opacity;
                    layer.blend = BlendModes.FromSaved(li.blend);
                    layer.source = li.source >= 0 && li.source <= (int)LayerSource.Adjustment ? (LayerSource)li.source : LayerSource.Paint;
                    LoadPixels(Path.Combine(dir, li.file), layer.rt);
                    if (!string.IsNullOrEmpty(li.mask)) layer.mask = LoadMask(Path.Combine(dir, li.mask), doc.Width, doc.Height, layer.name);
                    doc.Layers.Add(layer);
                }
                doc.ActiveIndex = info.active;
                doc.Composite();
                return doc;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Avi Tools: couldn't read the layers in {dir}, starting from the texture instead.\n{e.Message}");
                return null;
            }
        }

        /// <summary>Loads a layer PNG (gamma values, straight alpha) into a layer, scaled to fit.</summary>
        internal static void LoadPixels(string file, RenderTexture rt)
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
            var img = new Texture2D(2, 2, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };
            if (img.LoadImage(File.ReadAllBytes(file), false)) PaintEngine.FromSource(img, rt);
            UnityEngine.Object.DestroyImmediate(img);
        }

        /// <summary>Loads a grayscale layer mask PNG (red channel, white shows the layer), or null if there is none.</summary>
        internal static RenderTexture LoadMask(string file, int width, int height, string name)
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) return null;
            var img = new Texture2D(2, 2, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
            RenderTexture mask = null;
            if (img.LoadImage(File.ReadAllBytes(file), false))
            {
                img.filterMode = FilterMode.Bilinear;
                mask = PaintEngine.NewMask(width, height, name + " mask");
                var prev = RenderTexture.active;
                Graphics.Blit(img, mask);
                RenderTexture.active = prev;
            }
            UnityEngine.Object.DestroyImmediate(img);
            return mask;
        }

        // ------------------------------------------------------------------ the Avatar Painter's copy of the layers

        /// <summary>One layer of a stack saved by either painter, as the other one reads it.</summary>
        public sealed class SharedLayer
        {
            public string id, name;
            public LayerSource source;
            public bool visible = true;
            public float opacity = 1f;
            public LayerBlend blend;
            public string contentFile;   // full path of the pixels (PNG, gamma, straight alpha), or null
            public string maskFile;      // full path of the mask (PNG, red channel), or null
            public Color fillColor = Color.white;   // gamma, fill layers without a content file
        }

        /// <summary>A layer stack saved by either painter.</summary>
        public sealed class SharedStack
        {
            public string dir;
            public DateTime time;        // when it was saved (UTC)
            public int width, height, active;
            public readonly List<SharedLayer> layers = new List<SharedLayer>();
        }

        /// <summary>The layers Avi Tools saved for this material's texture, or null when it has none.</summary>
        public static SharedStack ReadSaved(Material material, string property)
        {
            if (material == null || string.IsNullOrEmpty(property) || !material.HasProperty(property)) return null;
            var tex = material.GetTexture(property);
            string path = tex != null ? AssetDatabase.GetAssetPath(tex) : null;
            if (string.IsNullOrEmpty(path)) return null;
            string dir = LayersDir(path);
            string json = Path.Combine(dir, "layers.json");
            if (!File.Exists(json)) return null;
            try
            {
                var info = JsonUtility.FromJson<ProjectInfo>(File.ReadAllText(json));
                if (info == null || info.layers.Count == 0 || info.width <= 0 || info.height <= 0) return null;
                if (!string.IsNullOrEmpty(info.property) && info.property != property) return null;
                var stack = new SharedStack { dir = dir, time = File.GetLastWriteTimeUtc(json), width = info.width, height = info.height, active = info.active };
                foreach (var li in info.layers)
                    stack.layers.Add(new SharedLayer
                    {
                        id = li.id,
                        name = li.name,
                        source = li.source >= 0 && li.source <= (int)LayerSource.Adjustment ? (LayerSource)li.source : LayerSource.Paint,
                        visible = li.visible,
                        opacity = li.opacity,
                        blend = BlendModes.FromSaved(li.blend),
                        contentFile = string.IsNullOrEmpty(li.file) ? null : Path.Combine(dir, li.file),
                        maskFile = string.IsNullOrEmpty(li.mask) ? null : Path.Combine(dir, li.mask),
                    });
                return stack;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Avi Tools: couldn't read the layers in {dir}.\n{e.Message}");
                return null;
            }
        }

        /// <summary>Builds a document from a stack the Avatar Painter saved.</summary>
        static PaintDoc FromShared(Material material, string prop, Texture source, SharedStack stack)
        {
            var doc = new PaintDoc(material, prop, stack.width, stack.height, source);
            foreach (var sl in stack.layers)
            {
                var layer = doc.NewLayer(string.IsNullOrEmpty(sl.name) ? doc.NextLayerName() : sl.name);
                if (!string.IsNullOrEmpty(sl.id)) layer.id = sl.id;
                layer.source = sl.source;
                layer.visible = sl.visible;
                layer.opacity = sl.opacity;
                layer.blend = sl.blend;
                if (!string.IsNullOrEmpty(sl.contentFile)) LoadPixels(sl.contentFile, layer.rt);
                else if (sl.source == LayerSource.Fill) FillWith(layer.rt, sl.fillColor);
                layer.mask = LoadMask(sl.maskFile, stack.width, stack.height, layer.name);
                doc.Layers.Add(layer);
            }
            if (doc.Layers.Count == 0) { doc.Dispose(); return null; }
            doc.ActiveIndex = stack.active;
            // Land on a layer that can be painted, so the first stroke isn't refused.
            if (!doc.Active.Editable)
                for (int i = doc.Layers.Count - 1; i >= 0; i--)
                    if (doc.Layers[i].Editable) { doc.ActiveIndex = i; break; }
            doc.Composite();
            return doc;
        }

        static void FillWith(RenderTexture rt, Color gamma)
        {
            var px = new Texture2D(1, 1, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };
            px.SetPixel(0, 0, gamma);
            px.Apply(false);
            PaintEngine.FromSource(px, rt);
            UnityEngine.Object.DestroyImmediate(px);
        }

        // ------------------------------------------------------------------ save

        static void WriteLayers(PaintDoc doc, string dir, ProjectInfo info)
        {
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.GetFiles(dir, "layer_*.png")) File.Delete(old);
            foreach (var old in Directory.GetFiles(dir, "mask_*.png")) File.Delete(old);
            info.property = doc.TextureProperty;
            info.width = doc.Width;
            info.height = doc.Height;
            info.active = doc.ActiveIndex;
            info.layers.Clear();
            for (int i = 0; i < doc.Layers.Count; i++)
            {
                var l = doc.Layers[i];
                string file = $"layer_{i}.png";
                WritePng(l.rt, Path.Combine(dir, file));
                string mask = null;
                if (l.mask != null)
                {
                    mask = $"mask_{i}.png";
                    WritePng(l.mask, Path.Combine(dir, mask));
                }
                info.layers.Add(new LayerInfo
                {
                    name = l.name, file = file, visible = l.visible, opacity = l.opacity, blend = (int)l.blend,
                    id = l.id, source = (int)l.source, mask = mask,
                });
            }
            File.WriteAllText(Path.Combine(dir, "layers.json"), JsonUtility.ToJson(info, true));
        }

        static void WritePng(RenderTexture rt, string path)
        {
            var tex = PaintEngine.ReadBack(rt);
            File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(tex);
        }

        internal static string Safe(string s)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return string.IsNullOrWhiteSpace(s) ? "Unnamed" : s.Trim();
        }

        /// <summary>True when the material is its own .mat file in the project, so it can be changed.</summary>
        public static bool IsEditable(Material material)
        {
            string path = AssetDatabase.GetAssetPath(material);
            return !string.IsNullOrEmpty(path) && path.StartsWith("Assets/") && path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Extracts a material embedded in a model (FBX, Blend...) into a .mat file in a Materials folder beside the
        /// model and remaps the model to it, so every use of the model now draws with that file. Null when the
        /// material isn't a model's or the model can't be changed.
        /// </summary>
        public static Material ExtractFromModel(Material material)
        {
            string modelPath = AssetDatabase.GetAssetPath(material);
            if (string.IsNullOrEmpty(modelPath) || !modelPath.StartsWith("Assets/")) return null;
            if (!(AssetImporter.GetAtPath(modelPath) is ModelImporter importer)) return null;
            try
            {
                string dir = EnsureFolder(Path.GetDirectoryName(modelPath).Replace('\\', '/') + "/Materials");
                string dst = dir + "/" + Safe(material.name) + ".mat";
                var existing = AssetDatabase.LoadAssetAtPath<Material>(dst);
                if (existing == null)
                {
                    string error = AssetDatabase.ExtractAsset(material, dst);
                    if (!string.IsNullOrEmpty(error))
                    {
                        Debug.LogWarning($"Avi Tools: couldn't extract \"{material.name}\" from its model.\n{error}", material);
                        return null;
                    }
                    existing = AssetDatabase.LoadAssetAtPath<Material>(dst);
                }
                if (existing == null) return null;
                importer.AddRemap(new AssetImporter.SourceAssetIdentifier(typeof(Material), material.name), existing);
                AssetDatabase.WriteImportSettingsIfDirty(modelPath);
                AssetDatabase.ImportAsset(modelPath, ImportAssetOptions.ForceUpdate);
                return existing;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Avi Tools: couldn't extract \"{material.name}\" from its model.\n{e.Message}", material);
                return null;
            }
        }

        /// <summary>A copy of the material saved as a .mat file next to the avatar's painted textures.</summary>
        public static Material CopyMaterial(Material material, string avatarName)
        {
            try
            {
                string dir = EnsureFolder(k_OutputRoot + "/" + Safe(avatarName) + "/Materials");
                var copy = new Material(material) { name = material.name };
                AssetDatabase.CreateAsset(copy, AssetDatabase.GenerateUniqueAssetPath(dir + "/" + Safe(material.name) + ".mat"));
                return copy;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Avi Tools: couldn't make an editable copy of \"{material.name}\".\n{e.Message}", material);
                return null;
            }
        }

        /// <summary>Writes the texture and its layers, and points the material at the texture. Returns false on failure.</summary>
        public static bool Save(PaintDoc doc, string avatarName)
        {
            var material = doc.Material;
            string matPath = AssetDatabase.GetAssetPath(material);
            if (string.IsNullOrEmpty(matPath) || !matPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase) || !matPath.StartsWith("Assets/"))
            {
                Debug.LogWarning($"Avi Tools: \"{material.name}\" is built into a model or package and can't be changed. " +
                    "Extract it (select the model > Materials > Extract Materials) and paint again.", material);
                return false;
            }

            var current = material.GetTexture(doc.TextureProperty);
            string currentPath = current != null ? AssetDatabase.GetAssetPath(current) : null;
            string outPath;
            if (!string.IsNullOrEmpty(currentPath) && currentPath.StartsWith("Assets/") && File.Exists(Path.Combine(LayersDir(currentPath), "layers.json")))
                outPath = currentPath;   // our own earlier result: update it in place
            else
            {
                string dir = EnsureFolder(k_OutputRoot + "/" + Safe(avatarName));
                outPath = AssetDatabase.GenerateUniqueAssetPath(dir + "/" + Safe(material.name) + ".png");
            }

            WritePng(doc.Display, outPath);
            WriteLayers(doc, LayersDir(outPath), new ProjectInfo());

            AssetDatabase.ImportAsset(outPath, ImportAssetOptions.ForceSynchronousImport);
            if (outPath != currentPath) CopyImportSettings(doc.Source, outPath, Mathf.Max(doc.Width, doc.Height));

            var saved = AssetDatabase.LoadAssetAtPath<Texture2D>(outPath);
            if (saved == null) return false;
            if (material.GetTexture(doc.TextureProperty) != saved)
            {
                Undo.RecordObject(material, "Save Paint");
                material.SetTexture(doc.TextureProperty, saved);
                EditorUtility.SetDirty(material);
                AssetDatabase.SaveAssetIfDirty(material);
            }
            doc.Dirty = false;
            // An open Avatar Painter session showing this material picks the new layers up.
            try { global::AviCreatorEssentials.AviToolsLink.OnAviToolsSaved(material, doc.TextureProperty); }
            catch (Exception e) { Debug.LogWarning("Avi Tools: couldn't update the Avatar Painter.\n" + e.Message); }
            return true;
        }

        internal static string EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return path;
            string parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(parent)) EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
            return path;
        }

        static void CopyImportSettings(Texture source, string outPath, int size)
        {
            var dst = AssetImporter.GetAtPath(outPath) as TextureImporter;
            if (dst == null) return;
            var src = source != null ? AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(source)) as TextureImporter : null;
            if (src != null)
            {
                var s = new TextureImporterSettings();
                src.ReadTextureSettings(s);
                dst.SetTextureSettings(s);
                dst.maxTextureSize = src.maxTextureSize;
                dst.textureCompression = src.textureCompression;
                dst.crunchedCompression = src.crunchedCompression;
                dst.compressionQuality = src.compressionQuality;
            }
            else
            {
                dst.textureType = TextureImporterType.Default;
                dst.sRGBTexture = true;
                dst.alphaIsTransparency = true;
                dst.mipmapEnabled = true;
                dst.streamingMipmaps = true;
                int max = 32;
                while (max < size && max < 8192) max *= 2;
                dst.maxTextureSize = max;
            }
            dst.isReadable = false;
            dst.SaveAndReimport();
        }

        // ------------------------------------------------------------------ survive script reloads

        /// <summary>Keeps unsaved paint across script compiles (Unity reloads every script, and with it all GPU state).</summary>
        public static void Stash(IEnumerable<PaintDoc> docs, Transform avatar)
        {
            DeleteStash();
            int n = 0;
            foreach (var doc in docs)
            {
                if (!doc.Dirty) continue;
                var info = new ProjectInfo
                {
                    material = GlobalObjectId.GetGlobalObjectIdSlow(doc.Material).ToString(),
                    avatar = avatar != null ? GlobalObjectId.GetGlobalObjectIdSlow(avatar).ToString() : "",
                };
                WriteLayers(doc, Path.Combine(k_StashRoot, (n++).ToString()), info);
            }
        }

        /// <summary>Removes the stash folder; it may already be gone (another editor callback cleared it first).</summary>
        static void DeleteStash()
        {
            try { if (Directory.Exists(k_StashRoot)) Directory.Delete(k_StashRoot, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>Re-creates stashed documents. Returns them with the avatar they belonged to.</summary>
        public static List<(PaintDoc doc, Transform avatar)> Unstash()
        {
            var result = new List<(PaintDoc, Transform)>();
            string[] dirs;
            try { dirs = Directory.Exists(k_StashRoot) ? Directory.GetDirectories(k_StashRoot) : Array.Empty<string>(); }
            catch (IOException) { return result; }
            foreach (var dir in dirs)
            {
                try
                {
                    var info = JsonUtility.FromJson<ProjectInfo>(File.ReadAllText(Path.Combine(dir, "layers.json")));
                    if (!GlobalObjectId.TryParse(info.material, out var mid)) continue;
                    var material = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(mid) as Material;
                    if (material == null) continue;
                    Transform avatar = null;
                    if (GlobalObjectId.TryParse(info.avatar, out var aid))
                        avatar = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(aid) as Transform;
                    var doc = TryLoad(material, info.property ?? MainTextureProperty(material), material.GetTexture(info.property ?? "_MainTex"), dir);
                    if (doc == null) continue;
                    doc.Dirty = true;
                    result.Add((doc, avatar));
                }
                catch (Exception e)
                {
                    Debug.LogWarning("Avi Tools: couldn't restore unsaved paint after the script reload.\n" + e.Message);
                }
            }
            DeleteStash();
            return result;
        }
    }
}
