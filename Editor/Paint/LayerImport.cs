using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>One layer read from another program's file: straight-alpha sRGB pixels, bottom row first.</summary>
    public sealed class ImportedLayer
    {
        public string name;
        public bool visible = true;
        public float opacity = 1f;
        public LayerBlend blend = LayerBlend.Normal;
        public int width, height;
        public Color32[] pixels;
    }

    /// <summary>Replaces a document's layers with the layers of a Photoshop (.psd / .psb) or Substance Painter (.spp) file.</summary>
    public static class LayerImport
    {
        const string k_DirKey = "AviTools.ImportDir";

        public static void Pick(PaintDoc doc)
        {
            if (doc == null) return;
            string path = EditorUtility.OpenFilePanelWithFilters("Import Layers", EditorPrefs.GetString(k_DirKey, ""),
                new[] { "Layered files", "psd,psb", "All files", "*" });
            if (string.IsNullOrEmpty(path)) return;
            EditorPrefs.SetString(k_DirKey, Path.GetDirectoryName(path));
            Import(doc, path);
        }

        public static bool Import(PaintDoc doc, string path)
        {
            Strokes.End();
            var layers = new List<PaintLayer>();
            Texture2D tex = null;
            string file = Path.GetFileName(path);
            try
            {
                void Emit(ImportedLayer l)
                {
                    EditorUtility.DisplayProgressBar("Avi Tools", file, Mathf.Repeat(layers.Count * 0.1f, 1f));
                    if (tex == null || tex.width != l.width || tex.height != l.height)
                    {
                        if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                        // Mipmaps let the blit shrink a larger file smoothly into the document.
                        tex = new Texture2D(l.width, l.height, TextureFormat.RGBA32, true, false)
                        {
                            hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp,
                        };
                    }
                    tex.SetPixels32(l.pixels);
                    tex.Apply(true);
                    var layer = doc.NewLayer(string.IsNullOrWhiteSpace(l.name) ? doc.NextLayerName() : l.name.Trim());
                    PaintEngine.FromSource(tex, layer.rt);
                    layer.visible = l.visible;
                    layer.opacity = Mathf.Clamp01(l.opacity);
                    layer.blend = l.blend;
                    layers.Add(layer);
                }

                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext == ".psd" || ext == ".psb") PsdReader.Read(path, Emit);
                else throw new NotSupportedException("pick a .psd or .psb file");
                if (layers.Count == 0) throw new InvalidDataException("the file has no layers");
            }
            catch (Exception e)
            {
                foreach (var l in layers) l.Dispose();
                Debug.LogWarning($"Avi Tools: couldn't import {file}: {e.Message}\n{e}");
                return false;
            }
            finally
            {
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                EditorUtility.ClearProgressBar();
            }
            Replace(doc, layers);
            return true;
        }

        /// <summary>Swaps the whole stack in one undoable step.</summary>
        static void Replace(PaintDoc doc, List<PaintLayer> fresh)
        {
            var old = new List<PaintLayer>(doc.Layers);
            int oldActive = doc.ActiveIndex, newActive = fresh.Count - 1;
            bool applied = true;

            void Set(List<PaintLayer> list, int active, bool isNew)
            {
                applied = isNew;
                doc.Layers.Clear();
                doc.Layers.AddRange(list);
                doc.ActiveIndex = active;
                doc.Dirty = true;
                doc.NotifyChanged();
            }

            Set(fresh, newActive, true);
            PaintHistory.Push(new PaintHistory.Step
            {
                name = "Import Layers",
                undo = () => Set(old, oldActive, false),
                redo = () => Set(fresh, newActive, true),
                // Only the side this step left out of the document is its own to free.
                dispose = () => { foreach (var l in applied ? old : fresh) if (!doc.Layers.Contains(l)) l.Dispose(); },
                bytes = (long)doc.Width * doc.Height * 4 * old.Count,
            }, null, doc);
        }
    }
}
