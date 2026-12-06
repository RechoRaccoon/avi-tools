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

        [Serializable] class LayerInfo { public string name; public string file; public bool visible = true; public float opacity = 1f; public int blend; }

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
                    layer.visible = li.visible;
                    layer.opacity = li.opacity;
                    layer.blend = (LayerBlend)li.blend;
                    string file = Path.Combine(dir, li.file);
                    if (File.Exists(file))
                    {
                        var img = new Texture2D(2, 2, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };
                        if (img.LoadImage(File.ReadAllBytes(file), false)) PaintEngine.FromSource(img, layer.rt);
                        UnityEngine.Object.DestroyImmediate(img);
                    }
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

        // ------------------------------------------------------------------ save

        static void WriteLayers(PaintDoc doc, string dir, ProjectInfo info)
        {
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.GetFiles(dir, "layer_*.png")) File.Delete(old);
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
                info.layers.Add(new LayerInfo { name = l.name, file = file, visible = l.visible, opacity = l.opacity, blend = (int)l.blend });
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
