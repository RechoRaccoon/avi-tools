using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using AT = global::AviTools;

namespace AviCreatorEssentials
{
    /// <summary>
    /// Keeps the Avatar Painter's layers and Avi Tools' Scene view painting in step. Each painter keeps its own save
    /// (Avatar Painter projects in AviCreatorEssentialsProjects, Avi Tools' "texture.layers~" folders), and each one,
    /// when it opens a material, continues from whichever of the two was saved last. Layers keep the same id in both,
    /// so the Avatar Painter's fill, image and adjustment layers and masks survive a trip through Avi Tools.
    /// Open sessions are refreshed when the other painter saves.
    /// </summary>
    internal static class AviToolsLink
    {
        // ------------------------------------------------------------------ Avi Tools asks the Avatar Painter

        /// <summary>
        /// The layers of the most recently saved Avatar Painter project that paints this material's property, when
        /// that project was saved after <paramref name="newerThanUtc"/>. Null otherwise.
        /// </summary>
        public static AT.ProjectIO.SharedStack FindNewerStack(Material material, string property, DateTime newerThanUtc)
        {
            if (material == null || string.IsNullOrEmpty(property)) return null;
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(material, out string guid, out long localId)) return null;

            SetData best = null;
            string bestFolder = null;
            DateTime bestTime = newerThanUtc;
            foreach (var folder in ProjectFolders())
            {
                string file = Path.Combine(folder, ProjectIO.FileName);
                DateTime time;
                try { time = File.GetLastWriteTimeUtc(file); }
                catch (Exception) { continue; }
                if (time <= bestTime) continue;
                var data = Read(file, time);
                if (data == null || data.isTemplate || data.sets == null) continue;
                foreach (var sd in data.sets)
                {
                    if (sd == null || sd.materialGuid != guid || sd.materialLocalId != localId || sd.property != property) continue;
                    // A live mirror shows another material's layers flipped; its own layers aren't what's on screen.
                    if (!string.IsNullOrEmpty(sd.mirrorSource) || sd.layers == null || sd.layers.Count == 0) continue;
                    best = sd;
                    bestFolder = folder;
                    bestTime = time;
                    break;
                }
            }
            if (best == null) return null;

            var stack = new AT.ProjectIO.SharedStack
            {
                dir = bestFolder,
                time = bestTime,
                width = Mathf.Clamp(best.width, 16, 8192),
                height = Mathf.Clamp(best.height, 16, 8192),
                active = best.activeLayer,
            };
            foreach (var ld in best.layers)
            {
                var source = ld.kind >= 0 && ld.kind <= (int)AT.LayerSource.Adjustment ? (AT.LayerSource)ld.kind : AT.LayerSource.Paint;
                string pixels = source == AT.LayerSource.Image ? ld.renderFile : ld.contentFile;
                stack.layers.Add(new AT.ProjectIO.SharedLayer
                {
                    id = ld.id,
                    name = ld.name,
                    source = source,
                    visible = ld.visible,
                    opacity = ld.opacity,
                    blend = AT.BlendModes.FromEssentials(ld.blend),
                    contentFile = string.IsNullOrEmpty(pixels) ? null : Path.Combine(bestFolder, pixels),
                    maskFile = ld.maskEnabled && !string.IsNullOrEmpty(ld.maskFile) ? Path.Combine(bestFolder, ld.maskFile) : null,
                    fillColor = ld.fillColor,
                });
            }
            return stack;
        }

        /// <summary>Avi Tools saved a material: an open Avatar Painter session showing it takes the new layers.</summary>
        public static void OnAviToolsSaved(Material material, string property)
        {
            var s = APSession.Current;
            if (s == null || material == null) return;
            foreach (var set in s.sets)
            {
                if (set.originalMaterial != material || set.property != property || !set.initialized || set.IsMirrored) continue;
                var stack = AT.ProjectIO.ReadSaved(material, property);
                if (stack == null) return;
                if (s.dirty && !EditorUtility.DisplayDialog("Avi Creator Essentials",
                        "Avi Tools just saved new paint on \"" + material.name + "\".\n\nLoad it into the Avatar Painter? " +
                        "Unsaved Avatar Painter changes to this material's layers will be replaced.", "Load it", "Keep mine"))
                    return;
                bool wasDirty = s.dirty;
                s.history.Clear();
                ProjectIO.MergeAviToolsLayers(s, set, stack);
                s.dirty = wasDirty;
                s.NotifyStructureChanged();
                return;
            }
        }

        // ------------------------------------------------------------------ the Avatar Painter asks Avi Tools

        /// <summary>
        /// After a project load: when Avi Tools saved this set's material after the project was saved, its layers
        /// are merged in.
        /// </summary>
        public static void PullNewer(APSession s, TextureSet set, DateTime projectTimeUtc)
        {
            if (s == null || set == null || set.originalMaterial == null || set.IsMirrored) return;
            try
            {
                var stack = AT.ProjectIO.ReadSaved(set.originalMaterial, set.property);
                if (stack == null || stack.time <= projectTimeUtc) return;
                ProjectIO.MergeAviToolsLayers(s, set, stack);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Avi Creator Essentials: couldn't read the Avi Tools layers of " + set.displayName + ".\n" + e.Message);
            }
        }

        /// <summary>
        /// A set started from its texture (no project loaded for it): when Avi Tools has layers for that texture,
        /// start from them instead of from the flattened picture.
        /// </summary>
        public static void Adopt(APSession s, TextureSet set) => PullNewer(s, set, DateTime.MinValue);

        /// <summary>The Avatar Painter saved a project: open Avi Tools documents of its materials load it.</summary>
        public static void AfterAceSave(APSession s)
        {
            if (s == null) return;
            var seen = new HashSet<Material>();
            foreach (var set in s.sets)
            {
                var m = set.originalMaterial;
                if (m == null || !set.initialized || !seen.Add(m)) continue;
                var doc = AT.PaintSession.Find(m);
                if (doc == null || doc.TextureProperty != set.property) continue;
                if (doc.Dirty && !EditorUtility.DisplayDialog("Avi Creator Essentials",
                        "Avi Tools has unsaved paint on \"" + m.name + "\".\n\nReplace it with the layers you just saved here?",
                        "Replace", "Keep Avi Tools' paint"))
                    continue;
                doc.Dirty = false;
                AT.PaintSession.Reload(m);
            }
        }

        // ------------------------------------------------------------------ project files

        /// <summary>Saved Avatar Painter projects (not recovery copies or templates), plus the open session's own folder.</summary>
        static IEnumerable<string> ProjectFolders()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string root = APUtil.ProjectsRoot;
            string[] dirs = Array.Empty<string>();
            try { if (Directory.Exists(root)) dirs = Directory.GetDirectories(root); }
            catch (Exception) { }
            foreach (var dir in dirs)
            {
                string name = Path.GetFileName(dir);
                if (name == "_Recovery" || name == "_Templates") continue;
                if (File.Exists(Path.Combine(dir, ProjectIO.FileName)) && seen.Add(Path.GetFullPath(dir))) yield return dir;
            }
            var current = APSession.Current?.projectFolder;
            if (!string.IsNullOrEmpty(current) && File.Exists(Path.Combine(current, ProjectIO.FileName)) && seen.Add(Path.GetFullPath(current)))
                yield return current;
        }

        static readonly Dictionary<string, (DateTime time, ProjectData data)> s_Cache = new Dictionary<string, (DateTime, ProjectData)>();

        static ProjectData Read(string file, DateTime time)
        {
            if (s_Cache.TryGetValue(file, out var hit) && hit.time == time) return hit.data;
            ProjectData data = null;
            try { data = JsonUtility.FromJson<ProjectData>(File.ReadAllText(file)); }
            catch (Exception e) { Debug.LogWarning("Avi Creator Essentials: couldn't read " + file + ".\n" + e.Message); }
            s_Cache[file] = (time, data);
            return data;
        }
    }
}
