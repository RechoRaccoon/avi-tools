using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Avi Creator Essentials is part of Avi Tools now. A project that still has the old package (from the Creator
    /// Companion, a Git URL or a copied Assets folder) would have every tool twice, so this offers to remove the old
    /// copy once. Only the old tool's code goes: painting projects (AviCreatorEssentialsProjects), settings, poses,
    /// brushes and baked textures (Assets/Avi Creator Essentials Data) and the shaper settings next to meshes stay.
    /// </summary>
    [InitializeOnLoad]
    static class LegacyPackageCheck
    {
        const string k_Package = "com.rechoraccoon.avi-creator-essentials";
        const string k_AskedKey = "AviTools.LegacyEssentials.Asked";

        static LegacyPackageCheck()
        {
            if (Application.isBatchMode) return;
            EditorApplication.delayCall += Check;
        }

        [MenuItem("Tools/Avi Tools/Remove Old Avi Creator Essentials…")]
        static void CheckFromMenu()
        {
            if (!Find(out _, out _)) EditorUtility.DisplayDialog("Avi Tools", "There's no old copy of Avi Creator Essentials in this project.", "OK");
            else Ask(true);
        }

        static void Check()
        {
            if (!Find(out _, out _)) return;
            // Ask once per project per session; the menu item asks again any time.
            string key = k_AskedKey + "." + Application.dataPath.GetHashCode();
            if (SessionState.GetBool(key, false)) return;
            SessionState.SetBool(key, true);
            Ask(false);
        }

        /// <summary>Where the old copy is: a folder under Packages or Assets, or a package the Package Manager installed.</summary>
        static bool Find(out string folder, out bool managed)
        {
            folder = null;
            managed = false;
            string root = Directory.GetParent(Application.dataPath).FullName;
            string embedded = Path.Combine(root, "Packages", k_Package);
            if (Directory.Exists(embedded)) { folder = embedded; return true; }
            foreach (var dir in new[] { "Assets/AviCreatorEssentials", "Assets/Avi Creator Essentials", "Assets/AvatarPainter" })
            {
                if (File.Exists(Path.Combine(root, dir, "Editor", "AviCreatorEssentials.Editor.asmdef")) ||
                    File.Exists(Path.Combine(root, dir, "AviCreatorEssentials.Editor.asmdef")))
                { folder = dir; return true; }
            }
            try
            {
                string manifest = Path.Combine(root, "Packages", "manifest.json");
                if (File.Exists(manifest) && File.ReadAllText(manifest).Contains("\"" + k_Package + "\"")) { managed = true; return true; }
            }
            catch (IOException) { }
            return false;
        }

        static void Ask(bool fromMenu)
        {
            if (!Find(out string folder, out bool managed)) return;
            bool ok = EditorUtility.DisplayDialog("Avi Tools",
                "Avi Creator Essentials is part of Avi Tools now, and this project still has the old package, so every tool is in it twice.\n\n" +
                "Remove the old package? Your painting projects, settings, poses, brushes, baked textures and shaper settings are kept, " +
                "and the Avatar Painter, Ear Shaper, Tail Shaper and the other tools keep working from Avi Tools.",
                "Remove old package", fromMenu ? "Cancel" : "Not now");
            if (!ok) return;
            try
            {
                if (managed)
                {
                    Client.Remove(k_Package);
                }
                else if (folder.StartsWith("Assets/", StringComparison.Ordinal))
                {
                    AssetDatabase.DeleteAsset(folder);
                }
                else
                {
                    // An embedded package (how the Creator Companion installs): drop it from the Creator Companion's
                    // own manifest too, so it isn't put back on the next resolve.
                    RemoveFromVpmManifest(Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Packages", "vpm-manifest.json"));
                    FileUtil.DeleteFileOrDirectory(folder);
                    FileUtil.DeleteFileOrDirectory(folder + ".meta");
                    AssetDatabase.Refresh();
                }
                Debug.Log("Avi Tools: removed the old Avi Creator Essentials package. Its tools are under Tools > Avi Creator Essentials, as before.");
            }
            catch (Exception e)
            {
                Debug.LogWarning("Avi Tools: couldn't remove the old Avi Creator Essentials package. " +
                    "Remove it in the Creator Companion (Manage Project) or the Package Manager.\n" + e.Message);
            }
        }

        /// <summary>Removes the old package's entries from vpm-manifest.json ("dependencies" and "locked").</summary>
        static void RemoveFromVpmManifest(string path)
        {
            if (!File.Exists(path)) return;
            string text = File.ReadAllText(path);
            // "com.rechoraccoon.avi-creator-essentials": { ... } with an optional comma before or after.
            var entry = new Regex("\\s*\"" + Regex.Escape(k_Package) + "\"\\s*:\\s*\\{[^{}]*(\\{[^{}]*\\}[^{}]*)*\\}\\s*,?");
            string result = entry.Replace(text, "");
            result = Regex.Replace(result, ",(\\s*\\})", "$1");   // a trailing comma left before a closing brace
            if (result != text) File.WriteAllText(path, result);
        }
    }
}
