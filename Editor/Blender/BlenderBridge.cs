using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace AviTools
{
    /// <summary>
    /// Open in Blender: writes the avatar (meshes as they stand in the scene, armature, bone weights, blend shapes with
    /// their current values, materials and textures) to a temporary folder, then starts Blender with a script that
    /// builds it in a new scene with Principled BSDF materials. Objects hidden in Unity are hidden in Blender too.
    /// Nothing in the Unity project or scene is changed.
    /// </summary>
    static class BlenderBridge
    {
        const string k_PathPref = "AviTools.BlenderPath";

        static readonly HashSet<string> s_BlenderReadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".tif", ".tiff", ".exr", ".hdr",
        };

        // ------------------------------------------------------------------ manifest (read by the Python script)

        /// <summary>How materials look in Blender (and in an exported FBX).</summary>
        public enum Style
        {
            /// <summary>Live toon shading like Poiyomi: a two-tone light step, unlit look, no self-shadows.</summary>
            Toon,
            /// <summary>Realistic shading: light falloff, soft self-shadows, sheen on soft surfaces. Outlines kept.</summary>
            Shaded,
        }

        const string k_StylePref = "AviTools.BlenderStyle";

        /// <summary>The style Open in Blender and Export FBX use, remembered between sessions.</summary>
        public static Style CurrentStyle
        {
            get => (Style)Mathf.Clamp(EditorPrefs.GetInt(k_StylePref, (int)Style.Toon), 0, 1);
            set => EditorPrefs.SetInt(k_StylePref, (int)value);
        }

        [Serializable] class Manifest
        {
            public string name;
            public string style = "toon";   // "toon" or "shaded"
            public List<BoneJ> bones = new List<BoneJ>();
            public List<MatJ> materials = new List<MatJ>();
            public List<MeshJ> meshes = new List<MeshJ>();
        }

        [Serializable] class BoneJ { public string name; public int parent = -1; public float[] head, tail; }

        [Serializable] class MatcapJ
        {
            public string tex, mask;
            public float[] color;                  // linear rgb, times intensity
            public float replace = 1f, multiply, add;
        }

        [Serializable] class EmissionJ
        {
            public string tex, mask;               // tex empty: the color glows everywhere the mask allows
            public int maskChannel;                // 0 R, 1 G, 2 B, 3 A, -1 brightness
            public float[] color;                  // linear rgb, times strength (can be above 1)
            public float[] st = { 1, 1, 0, 0 }, maskSt = { 1, 1, 0, 0 };   // texture scale and offset
        }

        [Serializable] class MatJ
        {
            public string name, shader;
            // The material's own textures. baseTex is a tinted copy only for an FBX export (an FBX can't carry a tint).
            public string baseTex, alphaTex, normalTex, emissionTex, emissionMask;
            public float[] color, emission;        // linear, as Blender's color sockets expect
            public float normalStrength = 1f;
            public bool cutout, transparent, backfaceCulling = true;
            // Unity culls the front faces (Poiyomi Cull: Front, used for eyes built as an inward bowl). Blender can
            // only hide back faces, so these triangles are turned around in Blender (keeping their normals).
            public bool cullFront;
            public float cutoff = 0.5f;

            // Toon shading (Poiyomi, lilToon, UTS, Toon Standard), rebuilt with nodes so it reacts to Blender's lights.
            public bool toon;
            public bool colorAdjust;
            public float hue, saturation = 1f, value = 1f, gamma = 1f;     // hue: 0 = no shift, 0.5 = opposite
            public float[] shadowColor;            // linear rgb of the shaded side
            public string shadowTex;               // shade map (multiplies the shadow color)
            public float shadowStrength = 1f, shadowBorder = 0.5f, shadowBlur = 0.1f;
            public float lightMin, lightCap = 1f, lightMono;
            public bool rim;
            public float[] rimColor;               // linear rgb, times strength
            public float rimWidth = 0.8f, rimSharpness = 0.25f;
            public string rimMask;
            public List<MatcapJ> matcaps = new List<MatcapJ>();
            public List<EmissionJ> emissions = new List<EmissionJ>();   // every glow layer, added on top unlit

            public float[] outlineColor;           // linear; empty without an outline
            public float outlineWidth;             // metres
        }

        [Serializable] class ShapeJ { public string name; public float value; public int count; public long offset; }

        [Serializable] class MeshJ
        {
            public string name, file, parentBone;
            public bool hidden, skinned;
            public int vertices, triangles;
            public bool hasNormals, hasUV;
            public int[] materials;
            public List<ShapeJ> shapes = new List<ShapeJ>();
        }

        // ------------------------------------------------------------------ entry

        public static void Open(GameObject avatar)
        {
            if (avatar == null) return;
            string blender = FindBlender();
            if (blender == null) return;

            string dir = Path.Combine(Path.GetTempPath(), "AviTools Blender", ProjectIO.Safe(avatar.name.Replace('/', ' ')) + " " + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            try
            {
                Directory.CreateDirectory(dir);
                Export(avatar, dir, "Open in Blender", false);
                string script = Path.Combine(dir, "import_avatar.py");
                File.WriteAllText(script, k_Script, new UTF8Encoding(false));
                EditorUtility.DisplayProgressBar("Open in Blender", "Starting Blender", 1f);
                StartDetached(blender, "--python \"" + script + "\"", dir);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.DisplayDialog("Open in Blender", "Couldn't open the avatar in Blender:\n\n" + e.Message, "OK");
            }
            finally { EditorUtility.ClearProgressBar(); }
        }

        /// <summary>
        /// Starts Blender as its own program, not tied to Unity. On Windows, blender.exe is a console program: started
        /// straight from Unity it shared Unity's output handles and got a visible console window. Blender then froze
        /// whenever it printed something nobody was reading (or while the console was in select mode after a click),
        /// and closing that console closed Blender. blender-launcher.exe (next to blender.exe since Blender 3.0) runs
        /// Blender with its console hidden, and starting it through the shell gives it no handles from Unity.
        /// </summary>
        static void StartDetached(string blender, string args, string dir)
        {
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                string launcher = Path.Combine(Path.GetDirectoryName(blender) ?? "", "blender-launcher.exe");
                var psi = new ProcessStartInfo(File.Exists(launcher) ? launcher : blender, args)
                {
                    UseShellExecute = true,
                    WorkingDirectory = dir,
                };
                Process.Start(psi)?.Dispose();
                return;
            }
            Process.Start(new ProcessStartInfo(blender, args) { UseShellExecute = false, WorkingDirectory = dir })?.Dispose();
        }

        /// <summary>
        /// One click to an FBX: builds the same scene as Open in Blender in a background Blender (no window), with
        /// linked clothing and accessories on the avatar's own bones, then exports it as an FBX with the textures
        /// embedded. Ready for animating in Blender or other tools, or importing into Resonite. Objects hidden in
        /// Unity are left out. Nothing in the Unity project or scene is changed.
        /// </summary>
        public static void ExportFbx(GameObject avatar)
        {
            const string title = "Export FBX";
            if (avatar == null) return;
            string blender = FindBlender();
            if (blender == null) return;

            string safeName = ProjectIO.Safe(avatar.name.Replace('/', ' '));
            string lastDir = EditorPrefs.GetString("AviTools.FbxFolder", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            string target = EditorUtility.SaveFilePanel(title, lastDir, safeName + ".fbx", "fbx");
            if (string.IsNullOrEmpty(target)) return;
            EditorPrefs.SetString("AviTools.FbxFolder", Path.GetDirectoryName(target));

            string dir = Path.Combine(Path.GetTempPath(), "AviTools Blender", safeName + " " + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            var log = new StringBuilder();
            try
            {
                Directory.CreateDirectory(dir);
                Export(avatar, dir, title, true);
                string script = Path.Combine(dir, "import_avatar.py");
                File.WriteAllText(script, k_Script, new UTF8Encoding(false));
                if (File.Exists(target)) File.Delete(target);

                var psi = new ProcessStartInfo(blender, "--background --factory-startup --python-exit-code 1 --python \"" + script + "\" -- --fbx \"" + target + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = dir,
                };
                using (var proc = new Process { StartInfo = psi })
                {
                    proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
                    proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    var started = DateTime.Now;
                    while (!proc.WaitForExit(100))
                    {
                        float t = (float)(DateTime.Now - started).TotalSeconds;
                        if (EditorUtility.DisplayCancelableProgressBar(title, "Blender is building and exporting the avatar (" + Mathf.FloorToInt(t) + "s)", Mathf.Clamp01(t / 60f)))
                        {
                            try { proc.Kill(); } catch (Exception) { }
                            return;
                        }
                    }
                    proc.WaitForExit();
                    File.WriteAllText(Path.Combine(dir, "blender_log.txt"), log.ToString(), new UTF8Encoding(false));
                    if (proc.ExitCode != 0 || !File.Exists(target))
                        throw new Exception("Blender stopped with code " + proc.ExitCode + ".\n\n" + Tail(log.ToString(), 12) + "\n\nFull log: " + Path.Combine(dir, "blender_log.txt"));
                }
                Debug.Log("Avi Tools: exported \"" + avatar.name + "\" to " + target, avatar);
                EditorUtility.RevealInFinder(target);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog(title, "Couldn't export the avatar:\n\n" + e.Message, "OK");
            }
            finally { EditorUtility.ClearProgressBar(); }
        }

        static string Tail(string text, int lines)
        {
            var all = text.TrimEnd().Split('\n');
            int from = Math.Max(0, all.Length - lines);
            return string.Join("\n", all, from, all.Length - from).Trim();
        }

        [MenuItem("Tools/Avi Tools/Set Blender Location…", false, 201)]
        static void PickBlender() => AskForBlender();

        /// <summary>
        /// Finds Blender without asking: the default install folders first (every drive's Program Files\Blender
        /// Foundation, newest version wins), then the .blend file association and Blender's registry keys, portable
        /// builds in Downloads / Desktop / Documents / drive roots, Steam libraries, the Microsoft Store, and PATH.
        /// Only when none of those has it is the user asked once. Whatever is found or picked is remembered.
        /// </summary>
        static string FindBlender()
        {
            string saved = EditorPrefs.GetString(k_PathPref, "");
            if (!string.IsNullOrEmpty(saved) && File.Exists(saved)) return saved;

            string found = FindInstalled();
            if (found != null) { EditorPrefs.SetString(k_PathPref, found); return found; }
            return AskForBlender();
        }

        static string FindInstalled()
        {
            // 1. Default install locations, on every drive.
            var defaults = new List<string>();
            var programFolders = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            };
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    {
                        programFolders.Add(Path.Combine(drive.RootDirectory.FullName, "Program Files"));
                        programFolders.Add(Path.Combine(drive.RootDirectory.FullName, "Program Files (x86)"));
                    }
            }
            catch (Exception) { }
            foreach (var pf in programFolders)
            {
                if (string.IsNullOrEmpty(pf)) continue;
                string foundation = Path.Combine(pf, "Blender Foundation");
                if (!Directory.Exists(foundation)) continue;
                try
                {
                    foreach (var d in Directory.GetDirectories(foundation)) defaults.Add(Path.Combine(d, "blender.exe"));
                }
                catch (Exception) { }
            }
            string best = Newest(defaults);
            if (best != null) return best;

            // 2. Whatever Windows opens .blend files with, and Blender's own registry keys.
            var more = new List<string>();
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                more.Add(FromCommand(RegValue(@"HKEY_CLASSES_ROOT\blendfile\shell\open\command", "")));
                more.Add(FromCommand(RegValue(@"HKEY_CLASSES_ROOT\Applications\blender-launcher.exe\shell\open\command", "")));
                more.Add(FromCommand(RegValue(@"HKEY_CLASSES_ROOT\Applications\blender.exe\shell\open\command", "")));
                more.Add(RegValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\blender.exe", ""));
                foreach (var key in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\BlenderFoundation", @"HKEY_CURRENT_USER\SOFTWARE\BlenderFoundation", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\BlenderFoundation" })
                {
                    string dir = RegValue(key, "Install_Dir");
                    if (!string.IsNullOrEmpty(dir)) more.Add(Path.Combine(dir, "blender.exe"));
                }
            }
            best = Newest(Fix(more));
            if (best != null) return best;

            // 3. Portable builds (the zip from blender.org, extracted anywhere handy): Downloads, Desktop, Documents
            //    and the root of each drive, a few folders deep.
            best = Newest(PortableBuilds());
            if (best != null) return best;

            // 4. Steam (every library), the Microsoft Store, PATH, and Mac / Linux.
            var rest = new List<string>();
            foreach (var lib in SteamLibraries()) rest.Add(Path.Combine(lib, "steamapps", "common", "Blender", "blender.exe"));
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(local)) rest.Add(Path.Combine(local, "Microsoft", "WindowsApps", "blender.exe"));
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    rest.Add(Path.Combine(dir.Trim().Trim('"'), "blender.exe"));
                    rest.Add(Path.Combine(dir.Trim().Trim('"'), "blender"));
                }
                catch (Exception) { }
            }
            rest.Add("/Applications/Blender.app/Contents/MacOS/Blender");
            rest.Add("/usr/bin/blender");
            rest.Add("/snap/bin/blender");
            foreach (var c in rest)
                if (Exists(c)) return c;
            return null;
        }

        static List<string> PortableBuilds()
        {
            var found = new List<string>();
            var roots = new List<string>();
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                roots.Add(Path.Combine(home, "Downloads"));
                roots.Add(Path.Combine(home, "Desktop"));
                roots.Add(Path.Combine(home, "Documents"));
                roots.Add(Path.Combine(home, "OneDrive", "Desktop"));
                roots.Add(Path.Combine(home, "OneDrive", "Documents"));
                roots.Add(home);
            }
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady) roots.Add(drive.RootDirectory.FullName);
            }
            catch (Exception) { }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in roots)
                if (seen.Add(r)) Scan(r, 0, found);
            return found;
        }

        /// <summary>Looks in folders whose name mentions Blender (and, near the top, every folder) for blender.exe, at most three levels down.</summary>
        static void Scan(string dir, int depth, List<string> found)
        {
            if (depth > 3 || !Directory.Exists(dir)) return;
            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch (Exception) { return; }
            foreach (var sub in subs)
            {
                string name = Path.GetFileName(sub);
                bool blenderish = name.IndexOf("blender", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!blenderish) continue;
                foreach (var exe in new[] { "blender.exe", "blender" })
                {
                    string candidate = Path.Combine(sub, exe);
                    if (Exists(candidate)) found.Add(candidate);
                }
                Scan(sub, depth + 1, found);   // zips often extract to blender-x\blender-x\blender.exe
            }
        }

        static bool Exists(string path)
        {
            try { return !string.IsNullOrEmpty(path) && File.Exists(path); }
            catch (Exception) { return false; }
        }

        /// <summary>The existing candidate with the highest version number in its folder name (Blender 4.10 beats 4.2).</summary>
        static string Newest(List<string> candidates)
        {
            string best = null;
            Version bestVersion = null;
            foreach (var c in candidates)
            {
                if (!Exists(c)) continue;
                var v = VersionOf(Path.GetFileName(Path.GetDirectoryName(c)));
                if (best == null || (v != null && (bestVersion == null || v > bestVersion))) { best = c; bestVersion = v; }
            }
            return best;
        }

        static Version VersionOf(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return null;
            var m = System.Text.RegularExpressions.Regex.Match(folder, @"(\d+)\.(\d+)(?:\.(\d+))?");
            if (!m.Success) return null;
            return new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0);
        }

        static List<string> Fix(List<string> paths)
        {
            var list = new List<string>();
            foreach (var p in paths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                string q = p.Trim().Trim('"');
                // blender-launcher.exe sits next to blender.exe; keep blender.exe as the path (Export FBX needs it, and
                // Open in Blender picks the launcher next to it).
                if (q.EndsWith("blender-launcher.exe", StringComparison.OrdinalIgnoreCase)) q = Path.Combine(Path.GetDirectoryName(q) ?? "", "blender.exe");
                list.Add(q);
            }
            return list;
        }

        static string RegValue(string key, string name)
        {
            // Looked up by reflection so this compiles whatever .NET profile the project uses; on Mac / Linux it just finds nothing.
            try
            {
                var reg = Type.GetType("Microsoft.Win32.Registry, mscorlib") ?? Type.GetType("Microsoft.Win32.Registry, Microsoft.Win32.Registry");
                var get = reg?.GetMethod("GetValue", new[] { typeof(string), typeof(string), typeof(object) });
                return get?.Invoke(null, new object[] { key, name, null }) as string;
            }
            catch (Exception) { return null; }
        }

        /// <summary>The program path at the start of a shell command like "C:\...\blender.exe" "%1".</summary>
        static string FromCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return null;
            command = command.Trim();
            if (command.StartsWith("\""))
            {
                int end = command.IndexOf('"', 1);
                return end > 1 ? command.Substring(1, end - 1) : null;
            }
            int exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return exe > 0 ? command.Substring(0, exe + 4) : command;
        }

        /// <summary>Steam's install folder and every extra library listed in libraryfolders.vdf.</summary>
        static List<string> SteamLibraries()
        {
            var libs = new List<string>();
            string steam = RegValue(@"HKEY_CURRENT_USER\SOFTWARE\Valve\Steam", "SteamPath")
                           ?? RegValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            if (string.IsNullOrEmpty(steam))
            {
                string x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrEmpty(x86)) steam = Path.Combine(x86, "Steam");
            }
            if (string.IsNullOrEmpty(steam)) return libs;
            steam = steam.Replace('/', Path.DirectorySeparatorChar);
            libs.Add(steam);
            try
            {
                string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch (Exception) { }
            return libs;
        }

        static string AskForBlender()
        {
            EditorUtility.DisplayDialog("Open in Blender", "Show Avi Tools where Blender is installed (blender.exe). It's remembered for next time.", "Choose…");
            string ext = Application.platform == RuntimePlatform.WindowsEditor ? "exe" : "";
            string path = EditorUtility.OpenFilePanel("Find blender.exe", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), ext);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            EditorPrefs.SetString(k_PathPref, path);
            return path;
        }

        // ------------------------------------------------------------------ export

        /// <summary>Unity (left-handed, Y up, faces +Z) to Blender (right-handed, Z up, faces -Y).</summary>
        static Vector3 B(Vector3 u) => new Vector3(-u.x, -u.z, u.y);

        static float[] F(Vector3 v) => new[] { v.x, v.y, v.z };

        /// <summary>
        /// Whether a renderer is switched off within the avatar: the renderer itself, or any object between it and
        /// the avatar's root. The root's own state (and its parents') doesn't count, so an avatar that is switched off
        /// in the scene (one of several versions kept side by side) still exports with its meshes.
        /// </summary>
        static bool HiddenInAvatar(Renderer r, Transform root)
        {
            if (!r.enabled) return true;
            for (var t = r.transform; t != null && t != root; t = t.parent)
                if (!t.gameObject.activeSelf) return true;
            return false;
        }

        static void Export(GameObject avatar, string dir, string title, bool forFbx)
        {
            var man = new Manifest { name = avatar.name.Replace('/', ' '), style = CurrentStyle == Style.Shaded ? "shaded" : "toon" };

            // Clothing and accessories joined by VRCFury Armature Link or Modular Avatar Merge Armature are folded
            // onto the avatar's own bones (or parented under them), so they move with the body in Blender instead
            // of sitting on a second, disconnected skeleton.
            var links = ArmatureLinks.Find(avatar);
            if (links.Links > 0)
                Debug.Log($"Avi Tools: {links.Links} armature link(s) on \"{avatar.name}\" joined to the avatar's armature ({links.Merged.Count} bones merged, {links.Reparented.Count} parented).", avatar);
            foreach (var note in links.Notes) Debug.LogWarning("Avi Tools: " + note, avatar);
            var renderers = new List<Renderer>();
            foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
                if ((r is SkinnedMeshRenderer s && s.sharedMesh != null) || (r is MeshRenderer && r.GetComponent<MeshFilter>()?.sharedMesh != null))
                    renderers.Add(r);

            // Armature: every bone a skinned mesh actually weights, plus their parents so the hierarchy is whole. The
            // unweighted container right under the avatar (Unity's "Armature" object) becomes the armature itself
            // in Blender, not a bone, as Blender's own FBX import does; otherwise it shows as a long bone from the
            // floor to the hips.
            var weighted = new HashSet<Transform>();
            foreach (var r in renderers)
            {
                if (!(r is SkinnedMeshRenderer smr) || smr.sharedMesh == null) continue;
                var bones = smr.bones;
                var all = smr.sharedMesh.GetAllBoneWeights();
                for (int i = 0; i < all.Length; i++)
                    if (all[i].weight > 0f && all[i].boneIndex >= 0 && all[i].boneIndex < bones.Length && bones[all[i].boneIndex] != null)
                        weighted.Add(links.Resolve(bones[all[i].boneIndex]));
            }
            var boneIndex = new Dictionary<Transform, int>();
            var boneList = new List<Transform>();
            bool IsContainer(Transform t) => links.Parent(t) == avatar.transform && !weighted.Contains(t);
            var visiting = new HashSet<Transform>();
            void AddBone(Transform t)
            {
                if (t == null || boneIndex.ContainsKey(t) || t == avatar.transform || IsContainer(t) || !visiting.Add(t)) return;
                var p = links.Parent(t);
                if (p != null && p != avatar.transform && p.IsChildOf(avatar.transform)) AddBone(p);
                boneIndex[t] = boneList.Count;
                boneList.Add(t);
            }
            foreach (var b in weighted) if (b.IsChildOf(avatar.transform)) AddBone(b);
            var usedNames = new HashSet<string>();
            var boneNames = new string[boneList.Count];
            for (int i = 0; i < boneList.Count; i++)
            {
                string n = boneList[i].name;
                for (int k = 2; !usedNames.Add(n); k++) n = boneList[i].name + "." + k.ToString("000");
                boneNames[i] = n;
            }
            // Bone tails follow Unity's skeleton: each bone points at the child that continues its chain (from the
            // humanoid mapping when there is one, so Hips points up to Spine, UpperArm to LowerArm and so on), and
            // end bones (head, toes, finger tips) continue their parent's direction at a fraction of its length.
            var next = HumanoidChain(avatar);
            var parentOf = new Transform[boneList.Count];
            var kidsOf = new Dictionary<Transform, List<Transform>>();
            for (int i = 0; i < boneList.Count; i++)
            {
                var p = links.Parent(boneList[i]);
                if (p == null || !boneIndex.ContainsKey(p)) continue;
                parentOf[i] = p;
                if (!kidsOf.TryGetValue(p, out var kl)) kidsOf[p] = kl = new List<Transform>();
                kl.Add(boneList[i]);
            }
            var tails = new Vector3[boneList.Count];
            for (int i = 0; i < boneList.Count; i++)
            {
                var t = boneList[i];
                Vector3 head = t.position, tail;
                var par = parentOf[i];
                bool hasParent = par != null;
                Vector3 parentDir = hasParent ? head - par.position : Vector3.zero;
                float parentLen = 0f;
                if (hasParent)
                {
                    int pi = boneIndex[par];
                    Vector3 pv = tails[pi] - par.position;
                    parentLen = pv.magnitude;
                    if (parentDir.sqrMagnitude < 1e-10f) parentDir = pv;
                }

                Transform target = null;
                if (next.TryGetValue(t, out var hn))
                {
                    if (hn != null && (hn.position - head).sqrMagnitude > 1e-10f) target = hn;
                }
                else
                {
                    // No humanoid hint: one child is the chain; with several, take the one that best continues the
                    // parent's direction (or points most upward at the root).
                    Vector3 refDir = parentDir.sqrMagnitude > 1e-10f ? parentDir.normalized : Vector3.up;
                    float best = float.NegativeInfinity;
                    int kids = 0;
                    Transform onlyKid = null;
                    kidsOf.TryGetValue(t, out var kids0);
                    for (int c = 0; kids0 != null && c < kids0.Count; c++)
                    {
                        var ch = kids0[c];
                        Vector3 d = ch.position - head;
                        if (d.sqrMagnitude < 1e-10f) continue;
                        kids++;
                        onlyKid = ch;
                        float score = Vector3.Dot(d.normalized, refDir);
                        if (score > best) { best = score; target = ch; }
                    }
                    if (kids == 1) target = onlyKid;
                    else if (kids > 1 && best < 0.3f) target = null; // children fan out sideways: treat as an end
                }

                if (target != null) tail = target.position;
                else
                {
                    Vector3 ext = parentDir.sqrMagnitude > 1e-10f ? parentDir.normalized : Vector3.up;
                    float len = parentLen > 1e-5f ? parentLen * 0.5f : 0.05f;
                    tail = head + ext * Mathf.Clamp(len, 0.005f, 0.15f);
                }
                tails[i] = tail;
                man.bones.Add(new BoneJ
                {
                    name = boneNames[i],
                    parent = par != null && boneIndex.TryGetValue(par, out int p) ? p : -1,
                    head = F(B(head)),
                    tail = F(B(tail)),
                });
            }

            var texFiles = new Dictionary<(Texture, bool), string>();
            var matIndex = new Dictionary<Material, int>();

            // Every mesh part drawn with each material, so a toon material's look can be baked over all of them.
            var users = new Dictionary<Material, List<(Renderer renderer, Mesh mesh, int submesh)>>();
            foreach (var r in renderers)
            {
                var um = r is SkinnedMeshRenderer usm ? usm.sharedMesh : r.GetComponent<MeshFilter>().sharedMesh;
                var umats = r.sharedMaterials;
                for (int s = 0; s < um.subMeshCount && s < umats.Length; s++)
                {
                    if (umats[s] == null) continue;
                    if (!users.TryGetValue(umats[s], out var list)) users[umats[s]] = list = new List<(Renderer, Mesh, int)>();
                    list.Add((r, um, s));
                }
            }

            for (int ri = 0; ri < renderers.Count; ri++)
            {
                var r = renderers[ri];
                EditorUtility.DisplayProgressBar(title, "Exporting " + r.name, ri / (float)renderers.Count);
                var mats = r.sharedMaterials;
                var mesh = r is SkinnedMeshRenderer sm ? sm.sharedMesh : r.GetComponent<MeshFilter>().sharedMesh;
                var mj = new MeshJ
                {
                    name = r.name,
                    hidden = HiddenInAvatar(r, avatar.transform),
                    file = "mesh" + ri + ".bin",
                };
                mj.materials = new int[mesh.subMeshCount];
                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    var m = s < mats.Length ? mats[s] : null;
                    if (m == null) { mj.materials[s] = -1; continue; }
                    if (!matIndex.TryGetValue(m, out int mi))
                    {
                        mi = man.materials.Count;
                        matIndex[m] = mi;
                                                man.materials.Add(MaterialOf(m, users.TryGetValue(m, out var mu) ? mu : null, dir, texFiles, forFbx));
                    }
                    mj.materials[s] = mi;
                }
                WriteMesh(r, mesh, Path.Combine(dir, mj.file), mj, boneIndex, links);

                // Anything not skinned (props, accessories, skinned meshes without bones) rides on the nearest bone
                // above it, following armature links, so a hat under a linked head bone moves with the head.
                if (!mj.skinned)
                {
                    int guard = 0;
                    for (var p = r.transform; p != null && p != avatar.transform && guard < 256; p = links.Parent(p), guard++)
                        if (boneIndex.TryGetValue(links.Resolve(p), out int bi)) { mj.parentBone = boneNames[bi]; break; }
                }
                man.meshes.Add(mj);
            }
            File.WriteAllText(Path.Combine(dir, "avatar.json"), JsonUtility.ToJson(man), new UTF8Encoding(false));
        }

        /// <summary>
        /// One mesh in Blender space as it stands in the scene: positions, normals, UVs, triangles with their material
        /// slot, the four strongest bone weights per vertex, then each blend shape as (count, indices, deltas).
        /// </summary>
        // For a humanoid avatar, the bone each body bone should point at, from the Animator's humanoid mapping.
        static Dictionary<Transform, Transform> HumanoidChain(GameObject avatar)
        {
            var map = new Dictionary<Transform, Transform>();
            var anim = avatar.GetComponent<Animator>();
            if (anim == null || !anim.isHuman || anim.avatar == null) return map;
            Transform Get(HumanBodyBones b) => anim.GetBoneTransform(b);
            Transform First(params HumanBodyBones[] bs) { foreach (var b in bs) { var t = Get(b); if (t != null) return t; } return null; }
            void Link(HumanBodyBones from, params HumanBodyBones[] to)
            {
                var f = Get(from);
                if (f == null || map.ContainsKey(f)) return;
                var t = First(to);
                if (t != null && t.IsChildOf(f)) map[f] = t;
            }
            Link(HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck, HumanBodyBones.Head);
            Link(HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck, HumanBodyBones.Head);
            Link(HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck, HumanBodyBones.Head);
            Link(HumanBodyBones.UpperChest, HumanBodyBones.Neck, HumanBodyBones.Head);
            Link(HumanBodyBones.Neck, HumanBodyBones.Head);
            foreach (bool left in new[] { true, false })
            {
                HumanBodyBones S(HumanBodyBones l, HumanBodyBones r) => left ? l : r;
                Link(S(HumanBodyBones.LeftShoulder, HumanBodyBones.RightShoulder), S(HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm));
                Link(S(HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm), S(HumanBodyBones.LeftLowerArm, HumanBodyBones.RightLowerArm));
                Link(S(HumanBodyBones.LeftLowerArm, HumanBodyBones.RightLowerArm), S(HumanBodyBones.LeftHand, HumanBodyBones.RightHand));
                Link(S(HumanBodyBones.LeftHand, HumanBodyBones.RightHand),
                    S(HumanBodyBones.LeftMiddleProximal, HumanBodyBones.RightMiddleProximal),
                    S(HumanBodyBones.LeftRingProximal, HumanBodyBones.RightRingProximal),
                    S(HumanBodyBones.LeftIndexProximal, HumanBodyBones.RightIndexProximal));
                Link(S(HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg), S(HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg));
                Link(S(HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg), S(HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot));
                Link(S(HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot), S(HumanBodyBones.LeftToes, HumanBodyBones.RightToes));
            }
            for (int b = (int)HumanBodyBones.LeftThumbProximal; b <= (int)HumanBodyBones.RightLittleDistal; b++)
            {
                // Proximal -> Intermediate -> Distal in each finger; Distal is an end bone.
                int phal = (b - (int)HumanBodyBones.LeftThumbProximal) % 3;
                if (phal < 2) Link((HumanBodyBones)b, (HumanBodyBones)(b + 1));
            }
            // The head ends the spine: it continues the neck instead of pointing at an eye or hair bone.
            var headBone = Get(HumanBodyBones.Head);
            if (headBone != null && !map.ContainsKey(headBone)) map[headBone] = null;
            return map;
        }

        static void WriteMesh(Renderer r, Mesh mesh, string path, MeshJ mj, Dictionary<Transform, int> boneIndex, ArmatureLinks links)
        {
            int n = mesh.vertexCount;
            var verts = mesh.vertices;
            var normals = mesh.normals;
            var uvs = new List<Vector2>();
            mesh.GetUVs(0, uvs);

            // Per-vertex skinning matrix (or the object's own matrix), so the mesh lands exactly where it shows.
            var smr = r as SkinnedMeshRenderer;
            var skin = new Matrix4x4[n];
            var boneOf = new int[n * 4];
            var weightOf = new float[n * 4];
            for (int i = 0; i < boneOf.Length; i++) boneOf[i] = -1;
            bool skinned = false;
            if (smr != null && smr.bones.Length > 0 && mesh.bindposes.Length > 0)
            {
                var bones = smr.bones;
                var bind = mesh.bindposes;
                var bm = new Matrix4x4[bones.Length];
                for (int b = 0; b < bones.Length; b++)
                    bm[b] = bones[b] != null && b < bind.Length ? bones[b].localToWorldMatrix * bind[b] : smr.transform.localToWorldMatrix;
                var per = mesh.GetBonesPerVertex();
                var all = mesh.GetAllBoneWeights();
                int w = 0;
                for (int v = 0; v < n; v++)
                {
                    int count = v < per.Length ? per[v] : 0;
                    var m = new Matrix4x4();
                    float total = 0f;
                    for (int k = 0; k < count; k++)
                    {
                        var bw = all[w + k];
                        if (bw.boneIndex < 0 || bw.boneIndex >= bm.Length) continue;
                        Add(ref m, bm[bw.boneIndex], bw.weight);
                        total += bw.weight;
                        if (k < 4 && bones[bw.boneIndex] != null && boneIndex.TryGetValue(links.Resolve(bones[bw.boneIndex]), out int gi))
                        {
                            boneOf[v * 4 + k] = gi;
                            weightOf[v * 4 + k] = bw.weight;
                        }
                    }
                    w += count;
                    skin[v] = total > 1e-5f ? m : smr.transform.localToWorldMatrix;
                }
                skinned = true;
            }
            else
            {
                var m = r.transform.localToWorldMatrix;
                for (int v = 0; v < n; v++) skin[v] = m;
            }
            mj.skinned = skinned;

            var tris = new List<int>();
            var triMat = new List<int>();
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                var idx = mesh.GetTriangles(s);
                // Unity's front faces wind clockwise in a left-handed space; mirrored into Blender's right-handed
                // space they must be reversed to stay front faces.
                for (int t = 0; t + 2 < idx.Length; t += 3) { tris.Add(idx[t]); tris.Add(idx[t + 2]); tris.Add(idx[t + 1]); }
                for (int t = 0; t < idx.Length / 3; t++) triMat.Add(s);
            }
            mj.vertices = n;
            mj.triangles = triMat.Count;
            mj.hasNormals = normals != null && normals.Length == n;
            mj.hasUV = uvs.Count == n;

            using (var bw = new BinaryWriter(File.Create(path)))
            {
                for (int v = 0; v < n; v++) WriteV(bw, B(skin[v].MultiplyPoint3x4(verts[v])));
                if (mj.hasNormals)
                    for (int v = 0; v < n; v++) WriteV(bw, B(skin[v].MultiplyVector(normals[v]).normalized));
                if (mj.hasUV)
                    foreach (var uv in uvs) { bw.Write(uv.x); bw.Write(uv.y); }
                foreach (var i in tris) bw.Write(i);
                foreach (var m in triMat) bw.Write(m);
                if (skinned)
                {
                    foreach (var b in boneOf) bw.Write(b);
                    foreach (var w in weightOf) bw.Write(w);
                }

                if (mesh.blendShapeCount > 0)
                {
                    var dv = new Vector3[n];
                    var dn = new Vector3[n];
                    var dt = new Vector3[n];
                    var idx = new List<int>();
                    var del = new List<Vector3>();
                    for (int s = 0; s < mesh.blendShapeCount; s++)
                    {
                        int last = mesh.GetBlendShapeFrameCount(s) - 1;
                        if (last < 0) continue;
                        mesh.GetBlendShapeFrameVertices(s, last, dv, dn, dt);
                        float frameWeight = mesh.GetBlendShapeFrameWeight(s, last);
                        idx.Clear();
                        del.Clear();
                        for (int v = 0; v < n; v++)
                        {
                            if (dv[v].sqrMagnitude <= 1e-14f) continue;
                            idx.Add(v);
                            del.Add(B(skin[v].MultiplyVector(dv[v])));
                        }
                        float current = smr != null ? smr.GetBlendShapeWeight(s) : 0f;
                        mj.shapes.Add(new ShapeJ
                        {
                            name = mesh.GetBlendShapeName(s),
                            value = Mathf.Clamp01(current / Mathf.Max(1e-3f, frameWeight)),
                            count = idx.Count,
                            offset = bw.BaseStream.Position,
                        });
                        foreach (var i in idx) bw.Write(i);
                        foreach (var d in del) WriteV(bw, d);
                    }
                }
            }
        }

        static void Add(ref Matrix4x4 m, Matrix4x4 a, float w)
        {
            for (int i = 0; i < 16; i++) m[i] += a[i] * w;
        }

        static void WriteV(BinaryWriter bw, Vector3 v)
        {
            bw.Write(v.x); bw.Write(v.y); bw.Write(v.z);
        }

        /// <summary>
        /// The material for Blender. Unity hands out colors in sRGB while Blender's color sockets are linear, so every
        /// color is converted (a tint passed as-is comes out far lighter in Blender). Nothing is baked: Blender gets
        /// the material's own textures and its toon shading settings (Poiyomi, lilToon...), and builds a live toon
        /// shader from them that reacts to Blender's lights like the Unity shader reacts to Unity's.
        /// </summary>
        static MatJ MaterialOf(Material m, List<(Renderer renderer, Mesh mesh, int submesh)> users, string dir,
            Dictionary<(Texture, bool), string> texFiles, bool forFbx)
        {
            var look = MaterialLook.Read(m);
            var c = look.color.linear;
            var e = look.emission ? look.emissionColor.linear : Color.black;
            var j = new MatJ
            {
                name = m.name,
                shader = m.shader != null ? m.shader.name : "",
                baseTex = TextureFile(look.mainTex, false, dir, texFiles),
                normalTex = TextureFile(look.normalTex, true, dir, texFiles),
                emissionTex = look.emission ? TextureFile(look.emissionTex, false, dir, texFiles) : null,
                emissionMask = look.emission ? TextureFile(look.emissionMask, true, dir, texFiles) : null,
                color = new[] { c.r, c.g, c.b, 1f },
                emission = new[] { e.r, e.g, e.b },
                normalStrength = look.normalScale,
                cutout = look.cutout,
                transparent = look.transparent,
                cutoff = MaterialLook.FloatOf(m, 0.5f, "_Cutoff", "_AlphaCutoff"),
                backfaceCulling = look.cull != 0,
                cullFront = look.cull == (int)UnityEngine.Rendering.CullMode.Front,
                toon = look.family != MaterialLook.Family.Generic,
            };
            if (look.outline)
            {
                var oc = look.outlineColor.linear;
                j.outlineColor = new[] { oc.r, oc.g, oc.b, 1f };
                float scale = 1f;
                if (look.outlineLocal && users != null && users.Count > 0)
                {
                    var r = users[0].renderer;
                    var t = r is SkinnedMeshRenderer smr && smr.rootBone != null ? smr.rootBone : r.transform;
                    var ls = t.lossyScale;
                    scale = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                }
                j.outlineWidth = look.outlineWidth * scale;
            }
            if (j.toon) ReadToon(m, look, j, dir, texFiles);
            ReadEmissions(m, look, j, dir, texFiles);

            // An FBX only carries a texture (importers ignore a tint next to it), so for an FBX the tint is put on a
            // copy of the texture. The opened Blender scene uses the real texture and tint.
            if (forFbx && look.mainTex != null && (Mathf.Abs(look.color.r - 1f) > 0.002f || Mathf.Abs(look.color.g - 1f) > 0.002f || Mathf.Abs(look.color.b - 1f) > 0.002f))
            {
                var tinted = QuestTextures.Render(look.mainTex, Mathf.Max(4, look.mainTex.width), Mathf.Max(4, look.mainTex.height), 0, false);
                var px = tinted.GetPixels32();
                // Texture times tint in linear space is the same as in gamma space, per channel, for a power curve.
                Color32 t = look.color;
                for (int i = 0; i < px.Length; i++)
                    px[i] = new Color32((byte)(px[i].r * t.r / 255), (byte)(px[i].g * t.g / 255), (byte)(px[i].b * t.b / 255), px[i].a);
                tinted.SetPixels32(px);
                tinted.Apply(false);
                string file = Path.Combine(dir, ProjectIO.Safe(m.name) + "_tinted_" + NextFileNumber() + ".png");
                File.WriteAllBytes(file, tinted.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(tinted);
                j.baseTex = file;
                j.color = new[] { 1f, 1f, 1f, 1f };
            }
            return j;
        }

        static float[] Lin(Color c, float k = 1f)
        {
            var l = c.linear;
            return new[] { l.r * k, l.g * k, l.b * k };
        }

        static bool On(Material m, float fallback, params string[] toggles) => MaterialLook.FloatOf(m, fallback, toggles) > 0.5f;

        static string Tex(Material m, string dir, Dictionary<(Texture, bool), string> files, bool data, params string[] names)
        {
            string p = MaterialLook.FirstTex(m, names);
            return p != null ? TextureFile(m.GetTexture(p), data, dir, files) : null;
        }

        /// <summary>
        /// The toon shading settings of Poiyomi, lilToon and the other toon shaders: color adjustment, the shaded
        /// side's color, where the light turns to shadow and how softly, light limits, rim light and matcaps.
        /// Each value falls back to that shader family's default when the material doesn't have it.
        /// </summary>
        static void ReadToon(Material m, MaterialLook look, MatJ j, string dir, Dictionary<(Texture, bool), string> files)
        {
            bool lil = look.family == MaterialLook.Family.LilToon;

            // Color adjustment
            if (lil && MaterialLook.Has(m, "_MainTexHSVG"))
            {
                var hsvg = m.GetVector("_MainTexHSVG");
                j.hue = hsvg.x; j.saturation = hsvg.y; j.value = hsvg.z; j.gamma = hsvg.w;
                j.colorAdjust = Mathf.Abs(hsvg.x) > 0.001f || Mathf.Abs(hsvg.y - 1f) > 0.001f || Mathf.Abs(hsvg.z - 1f) > 0.001f || Mathf.Abs(hsvg.w - 1f) > 0.001f;
            }
            else if (On(m, 0f, "_MainColorAdjustToggle", "_MainHueShiftToggle", "_ColorAdjustToggle"))
            {
                j.hue = MaterialLook.FloatOf(m, 0f, "_MainHueShift");
                j.saturation = 1f + MaterialLook.FloatOf(m, 0f, "_Saturation", "_MainSaturation");
                j.value = 1f + MaterialLook.FloatOf(m, 0f, "_MainBrightness", "_Brightness");
                j.gamma = MaterialLook.FloatOf(m, 1f, "_MainGamma");
                j.colorAdjust = true;
            }

            // Shading: the shaded side's color, where it starts and how soft the edge is.
            bool shading = lil ? On(m, 1f, "_UseShadow") : On(m, 1f, "_ShadingEnabled", "_EnableShading");
            j.shadowStrength = shading ? Mathf.Clamp01(MaterialLook.FloatOf(m, 1f, "_ShadowStrength", "_Shadow_Strength")) : 0f;
            var sc = MaterialLook.ColorOf(m, new Color(0.7f, 0.75f, 0.85f), "_ShadowColor", "_LightingShadowColor", "_1st_ShadeColor", "_ShadeColor");
            j.shadowColor = Lin(sc);
            j.shadowTex = Tex(m, dir, files, false, "_ShadowColorTex", "_1st_ShadeMap", "_ShadeMap");
            j.shadowBorder = Mathf.Clamp01(MaterialLook.FloatOf(m, 0.5f, "_ShadowBorder", "_BaseColor_Step", "_ShadeColor_Step"));
            j.shadowBlur = Mathf.Clamp01(MaterialLook.FloatOf(m, 0.1f, "_ShadowBlur", "_BaseShade_Feather", "_ShadeColor_Feather"));
            j.lightMin = Mathf.Max(0f, MaterialLook.FloatOf(m, 0f, "_LightingMinLightBrightness", "_LightMinLimit"));
            j.lightCap = Mathf.Max(0.01f, MaterialLook.FloatOf(m, 1f, "_LightingCap", "_LightMaxLimit"));
            j.lightMono = Mathf.Clamp01(MaterialLook.FloatOf(m, 0f, "_LightingMonochromatic", "_MonochromeLighting"));

            // Rim light
            j.rim = lil ? On(m, 0f, "_UseRim") : On(m, 0f, "_EnableRimLighting", "_RimLight", "_UseRim");
            if (j.rim)
            {
                var rc = MaterialLook.ColorOf(m, Color.white, "_RimLightColor", "_RimColor");
                float strength = lil ? 1f : MaterialLook.FloatOf(m, 1f, "_RimStrength", "_RimBrightness", "_RimIntensity");
                j.rimColor = Lin(rc, strength * (rc.a > 0f ? rc.a : 1f));
                if (lil)
                {
                    float border = Mathf.Clamp01(MaterialLook.FloatOf(m, 0.5f, "_RimBorder"));
                    j.rimWidth = 1f - border;
                    j.rimSharpness = 1f - Mathf.Clamp01(MaterialLook.FloatOf(m, 0.65f, "_RimBlur"));
                }
                else
                {
                    j.rimWidth = Mathf.Clamp01(MaterialLook.FloatOf(m, 0.8f, "_RimWidth", "_RimLightWidth"));
                    j.rimSharpness = Mathf.Clamp01(MaterialLook.FloatOf(m, 0.25f, "_RimSharpness", "_RimLightSharpness"));
                }
                j.rimMask = Tex(m, dir, files, true, "_RimMask", "_RimTex", "_RimColorTex");
                if (j.rimColor[0] + j.rimColor[1] + j.rimColor[2] < 0.001f) j.rim = false;
            }

            // Matcaps
            if (lil)
            {
                if (On(m, 0f, "_UseMatCap")) AddLilMatcap(m, j, dir, files, "_MatCapTex", "_MatCapColor", "_MatCapBlendMode", "_MatCapBlend", "_MatCapBlendMask");
                if (On(m, 0f, "_UseMatCap2nd")) AddLilMatcap(m, j, dir, files, "_MatCap2ndTex", "_MatCap2ndColor", "_MatCap2ndBlendMode", "_MatCap2ndBlend", "_MatCap2ndBlendMask");
            }
            else
            {
                AddPoiMatcap(m, j, dir, files, "");
                AddPoiMatcap(m, j, dir, files, "2");
            }
        }

        static float[] ST(Material m, string prop)
        {
            if (prop == null || !m.HasProperty(prop)) return new float[] { 1, 1, 0, 0 };
            var sc = m.GetTextureScale(prop);
            var of = m.GetTextureOffset(prop);
            return new[] { sc.x, sc.y, of.x, of.y };
        }

        /// <summary>
        /// Every emission layer of the material: Poiyomi has up to four (Emission 0 to 3), each with its own map,
        /// mask, color and strength; lilToon has two. Other shaders have the one MaterialLook reads. Each layer glows
        /// on top of the lit color and isn't darkened by the scene's light, as in Unity.
        /// </summary>
        static void ReadEmissions(Material m, MaterialLook look, MatJ j, string dir, Dictionary<(Texture, bool), string> files)
        {
            void Add(string mapProp, string maskProp, Color color, float strength, int channel, bool baseAsMap)
            {
                float k = Mathf.Max(0f, strength);
                var lin = color.linear;
                var e = new EmissionJ { color = new[] { lin.r * k, lin.g * k, lin.b * k }, maskChannel = channel };
                if (Mathf.Max(e.color[0], Mathf.Max(e.color[1], e.color[2])) < 0.002f) return;
                string map = mapProp != null ? MaterialLook.FirstTex(m, mapProp) : null;
                if (map != null) { e.tex = TextureFile(m.GetTexture(map), false, dir, files); e.st = ST(m, map); }
                else if (baseAsMap && look.mainTex != null)
                {
                    e.tex = TextureFile(look.mainTex, false, dir, files);
                    e.st = new[] { look.mainScale.x, look.mainScale.y, look.mainOffset.x, look.mainOffset.y };
                }
                string mask = maskProp != null ? MaterialLook.FirstTex(m, maskProp) : null;
                if (mask != null) { e.mask = TextureFile(m.GetTexture(mask), true, dir, files); e.maskSt = ST(m, mask); }
                j.emissions.Add(e);
            }

            if (look.family == MaterialLook.Family.Poiyomi)
            {
                foreach (var n in new[] { "", "1", "2", "3" })
                {
                    bool on = n == "" ? look.emission || On(m, 0f, "_EnableEmission") : On(m, 0f, "_EnableEmission" + n);
                    if (!on) continue;
                    var c = MaterialLook.ColorOf(m, Color.white, "_EmissionColor" + n);
                    float strength = MaterialLook.FloatOf(m, 1f, "_EmissionStrength" + n);
                    int channel = Mathf.RoundToInt(MaterialLook.FloatOf(m, 0f, "_EmissionMask" + n + "Channel", "_EmissionMaskChannel" + n));
                    Add("_EmissionMap" + n, "_EmissionMask" + n, c, strength, Mathf.Clamp(channel, 0, 3), On(m, 0f, "_EmissionBaseColorAsMap" + n));
                }
            }
            else if (look.family == MaterialLook.Family.LilToon)
            {
                if (On(m, 0f, "_UseEmission"))
                {
                    var c = MaterialLook.ColorOf(m, Color.white, "_EmissionColor");
                    Add("_EmissionMap", "_EmissionBlendMask", c, MaterialLook.FloatOf(m, 1f, "_EmissionBlend") * c.a, -1, false);
                }
                if (On(m, 0f, "_UseEmission2nd"))
                {
                    var c = MaterialLook.ColorOf(m, Color.white, "_Emission2ndColor");
                    Add("_Emission2ndMap", "_Emission2ndBlendMask", c, MaterialLook.FloatOf(m, 1f, "_Emission2ndBlend") * c.a, -1, false);
                }
            }
            else if (look.emission)
            {
                var e = new EmissionJ { color = new[] { look.emissionColor.linear.r, look.emissionColor.linear.g, look.emissionColor.linear.b }, maskChannel = -1 };
                if (look.emissionTex != null)
                {
                    e.tex = TextureFile(look.emissionTex, false, dir, files);
                    e.st = new[] { look.emissionScale.x, look.emissionScale.y, look.emissionOffset.x, look.emissionOffset.y };
                }
                if (look.emissionMask != null)
                {
                    e.mask = TextureFile(look.emissionMask, true, dir, files);
                    e.maskSt = new[] { look.emissionMaskScale.x, look.emissionMaskScale.y, look.emissionMaskOffset.x, look.emissionMaskOffset.y };
                }
                j.emissions.Add(e);
            }
        }

        static void AddPoiMatcap(Material m, MatJ j, string dir, Dictionary<(Texture, bool), string> files, string n)
        {
            if (!On(m, 0f, "_Matcap" + n + "Enable", "_MatcapEnable" + n)) return;
            string tex = Tex(m, dir, files, false, "_Matcap" + n);
            if (tex == null) return;
            var col = MaterialLook.ColorOf(m, Color.white, "_Matcap" + n + "Color");
            float intensity = MaterialLook.FloatOf(m, 1f, "_Matcap" + n + "Intensity");
            j.matcaps.Add(new MatcapJ
            {
                tex = tex,
                mask = Tex(m, dir, files, true, "_Matcap" + n + "Mask"),
                color = Lin(col, intensity * (col.a > 0f ? col.a : 1f)),
                replace = Mathf.Clamp01(MaterialLook.FloatOf(m, 1f, "_Matcap" + n + "Replace")),
                multiply = Mathf.Clamp01(MaterialLook.FloatOf(m, 0f, "_Matcap" + n + "Multiply")),
                add = Mathf.Max(0f, MaterialLook.FloatOf(m, 0f, "_Matcap" + n + "Add")),
            });
        }

        static void AddLilMatcap(Material m, MatJ j, string dir, Dictionary<(Texture, bool), string> files,
            string texProp, string colorProp, string modeProp, string blendProp, string maskProp)
        {
            string tex = Tex(m, dir, files, false, texProp);
            if (tex == null) return;
            var col = MaterialLook.ColorOf(m, Color.white, colorProp);
            float blend = Mathf.Clamp01(MaterialLook.FloatOf(m, 1f, blendProp)) * (col.a > 0f ? col.a : 1f);
            int mode = Mathf.RoundToInt(MaterialLook.FloatOf(m, 0f, modeProp));   // 0 normal, 1 add, 2 screen, 3 multiply
            var mc = new MatcapJ { tex = tex, mask = Tex(m, dir, files, true, maskProp), color = Lin(col), replace = 0f };
            if (mode == 1 || mode == 2) mc.add = blend;
            else if (mode == 3) mc.multiply = blend;
            else mc.replace = blend;
            j.matcaps.Add(mc);
        }

        static int s_FileCounter;
        static int NextFileNumber() => ++s_FileCounter;

        /// <summary>The texture's own file when Blender can read it, otherwise a PNG of what it shows.</summary>
        static string TextureFile(Texture t, bool normal, string dir, Dictionary<(Texture, bool), string> cache)
        {
            if (t == null) return null;
            if (cache.TryGetValue((t, normal), out var done)) return done;
            string path = AssetDatabase.GetAssetPath(t);
            string result = null;
            if (!string.IsNullOrEmpty(path) && s_BlenderReadable.Contains(Path.GetExtension(path)) && AssetDatabase.LoadMainAssetAtPath(path) == t)
            {
                string full = Path.GetFullPath(path);
                if (File.Exists(full)) result = full;
            }
            if (result == null)
            {
                var tex = QuestTextures.Render(t, Mathf.Max(4, t.width), Mathf.Max(4, t.height), normal ? 1 : 0, normal);
                result = Path.Combine(dir, ProjectIO.Safe(t.name) + "_" + cache.Count + ".png");
                File.WriteAllBytes(result, tex.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(tex);
            }
            cache[(t, normal)] = result;
            return result;
        }

        // ------------------------------------------------------------------ Blender side

        const string k_Script = @"# Written by Avi Tools: builds the exported avatar in a new Blender scene.
import bpy, json, os, sys
import numpy as np

D = os.path.dirname(os.path.abspath(__file__))
man = json.load(open(os.path.join(D, 'avatar.json'), encoding='utf-8'))
# 'toon': live toon shading like Poiyomi. 'shaded': realistic light falloff and soft self-shadows. Both keep outlines.
STYLE = man.get('style') or 'toon'

# Export FBX passes: -- --fbx <path>. Blender then runs without a window, builds the avatar in an empty file and
# writes the FBX.
args = sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else []
EXPORT = args[args.index('--fbx') + 1] if '--fbx' in args and args.index('--fbx') + 1 < len(args) else None

def window():
    wm = bpy.context.window_manager
    return wm.windows[0] if wm and len(wm.windows) else None

if EXPORT:
    bpy.ops.wm.read_homefile(use_empty=True)
    scene = bpy.context.scene
    scene.name = man['name']
    win = None
else:
    scene = bpy.data.scenes.new(man['name'])
    win = window()
    if win is not None:
        win.scene = scene
vl = scene.view_layers[0]
if not EXPORT and STYLE == 'shaded':
    # Shaded style: soft shadows and screen-space light bounce in EEVEE.
    for attr, val in (('use_shadows', True), ('use_raytracing', True), ('use_fast_gi', True), ('fast_gi_distance', 0.3)):
        try: setattr(scene.eevee, attr, val)
        except Exception: pass
if not EXPORT:
    # Unity shows plain sRGB colors (no film look): Blender's default AgX view makes colors duller and turns
    # bright glow pale, so the scene uses the Standard view to look like Unity.
    try:
        scene.view_settings.view_transform = 'Standard'
        scene.view_settings.look = 'None'
    except Exception as e:
        print('Avi Tools: view transform', e)
root = bpy.data.collections.new(man['name'])
scene.collection.children.link(root)

def override(**kw):
    ctx = dict(scene=scene, view_layer=vl)
    if win is not None:
        ctx['window'] = win
        ctx['screen'] = win.screen
        for area in win.screen.areas:
            if area.type == 'VIEW_3D':
                ctx['area'] = area
                ctx['region'] = [r for r in area.regions if r.type == 'WINDOW'][0]
                break
    ctx.update(kw)
    return bpy.context.temp_override(**ctx)

# ---------------------------------------------------------------- armature
arm_obj = None
if man['bones']:
    arm = bpy.data.armatures.new(man['name'] + ' Armature')
    arm_obj = bpy.data.objects.new('Armature', arm)
    root.objects.link(arm_obj)
    vl.objects.active = arm_obj
    arm_obj.select_set(True, view_layer=vl)
    with override(active_object=arm_obj, object=arm_obj, selected_objects=[arm_obj]):
        bpy.ops.object.mode_set(mode='EDIT')
        ebs = []
        for b in man['bones']:
            eb = arm.edit_bones.new(b['name'])
            eb.head = b['head']
            eb.tail = b['tail']
            ebs.append(eb)
        for b, eb in zip(man['bones'], ebs):
            if b['parent'] >= 0:
                eb.parent = ebs[b['parent']]
        bpy.ops.object.mode_set(mode='OBJECT')
bone_names = [b['name'] for b in man['bones']]

# ---------------------------------------------------------------- materials
images = {}
def image(path, non_color):
    if not path:
        return None
    key = (path, non_color)
    if key not in images:
        try:
            img = bpy.data.images.load(path, check_existing=True)
            if non_color:
                img.colorspace_settings.name = 'Non-Color'
            images[key] = img
        except Exception as e:
            print('Avi Tools: could not load', path, e)
            images[key] = None
    return images[key]

def socket(node, *names):
    for n in names:
        if n in node.inputs:
            return node.inputs[n]
    return None

def setin(node, value, *names):
    sock = socket(node, *names)
    if sock is not None:
        try: sock.default_value = value
        except Exception: pass

def tex_node(nt, img, loc):
    n = nt.nodes.new('ShaderNodeTexImage'); n.image = img; n.location = loc
    return n

def mapped(nt, tex, st):
    # Unity's texture scale and offset on a texture node.
    if not st or (abs(st[0] - 1) < 1e-4 and abs(st[1] - 1) < 1e-4 and abs(st[2]) < 1e-4 and abs(st[3]) < 1e-4):
        return
    uv = nt.nodes.new('ShaderNodeUVMap'); uv.location = (tex.location[0] - 400, tex.location[1])
    mp = nt.nodes.new('ShaderNodeMapping'); mp.location = (tex.location[0] - 200, tex.location[1])
    mp.inputs['Scale'].default_value = (st[0], st[1], 1.0)
    mp.inputs['Location'].default_value = (st[2], st[3], 0.0)
    nt.links.new(uv.outputs['UV'], mp.inputs['Vector'])
    nt.links.new(mp.outputs['Vector'], tex.inputs['Vector'])

def channel(nt, tex, c, loc):
    # One channel of a texture (0 R, 1 G, 2 B, 3 A), or its brightness (-1).
    if c == 3:
        return tex.outputs['Alpha']
    if c < 0:
        return bw(nt, tex.outputs['Color'], loc)
    try:
        sep = nt.nodes.new('ShaderNodeSeparateColor')
    except Exception:
        sep = nt.nodes.new('ShaderNodeSeparateRGB')
    sep.location = loc
    nt.links.new(tex.outputs['Color'], sep.inputs[0])
    return sep.outputs[c]

def node(nt, kind, loc, **props):
    n = nt.nodes.new(kind)
    n.location = loc
    for k, v in props.items():
        try: setattr(n, k, v)
        except Exception as e: print('Avi Tools:', kind, k, e)
    return n

def math(nt, op, a, b, loc, clamp=False):
    n = node(nt, 'ShaderNodeMath', loc, operation=op, use_clamp=clamp)
    put(nt, n.inputs[0], a)
    put(nt, n.inputs[1], b)
    return n.outputs[0]

def put(nt, sock, value):
    # A link from a socket, or a plain value (colors clamped if the socket won't take values above 1).
    if isinstance(value, bpy.types.NodeSocket):
        nt.links.new(value, sock)
    elif isinstance(value, (list, tuple)):
        v = list(value) + [1.0] * (len(sock.default_value) - len(value)) if hasattr(sock.default_value, '__len__') else value
        try: sock.default_value = v
        except Exception: sock.default_value = [min(1.0, c) for c in v]
    else:
        sock.default_value = value

def mix_rgb(nt, blend, a, b, loc, fac=1.0):
    # The Mix node (Blender 3.4 and later) in color mode, or the older MixRGB node.
    try:
        n = node(nt, 'ShaderNodeMix', loc)
        n.data_type = 'RGBA'
        n.blend_type = blend
        n.clamp_result = False
        ins = {s.identifier: s for s in n.inputs}
        f, ia, ib, res = ins['Factor_Float'], ins['A_Color'], ins['B_Color'], {s.identifier: s for s in n.outputs}['Result_Color']
    except Exception:
        n = node(nt, 'ShaderNodeMixRGB', loc, blend_type=blend)
        f, ia, ib, res = n.inputs[0], n.inputs[1], n.inputs[2], n.outputs[0]
    put(nt, f, fac)
    put(nt, ia, a)
    put(nt, ib, b)
    return res

def multiply(nt, a, b, loc):
    return mix_rgb(nt, 'MULTIPLY', a, b, loc)

def bw(nt, col, loc):
    n = node(nt, 'ShaderNodeRGBToBW', loc)
    put(nt, n.inputs[0], col)
    return n.outputs[0]

def diffuse_light(nt, normal, loc):
    # How much light reaches a surface facing `normal`, as a color: a white Diffuse BSDF turned into a color.
    d = node(nt, 'ShaderNodeBsdfDiffuse', loc)
    d.inputs['Color'].default_value = (1, 1, 1, 1)
    if normal is not None:
        nt.links.new(normal, d.inputs['Normal'])
    s2r = node(nt, 'ShaderNodeShaderToRGB', (loc[0] + 200, loc[1]))
    nt.links.new(d.outputs['BSDF'], s2r.inputs['Shader'])
    return s2r.outputs['Color']

def toon_group():
    # The Poiyomi-style lighting as one node group: in Blender's light, how bright the light is (independent of
    # which way the surface faces), its color, and how much of it this point faces (0 shadow side, 1 lit side).
    g = bpy.data.node_groups.get('Avi Toon Lighting')
    if g is not None:
        return g
    g = bpy.data.node_groups.new('Avi Toon Lighting', 'ShaderNodeTree')
    def sock(io, name, kind):
        try:
            return g.interface.new_socket(name=name, in_out=io, socket_type=kind)
        except AttributeError:
            return (g.inputs if io == 'INPUT' else g.outputs).new(kind, name)
    sock('INPUT', 'Normal', 'NodeSocketVector')
    sock('OUTPUT', 'Light', 'NodeSocketColor')
    sock('OUTPUT', 'Brightness', 'NodeSocketFloat')
    sock('OUTPUT', 'Facing', 'NodeSocketFloat')
    nt = g.node_tree if hasattr(g, 'node_tree') else g
    gi = node(nt, 'NodeGroupInput', (-1200, 0))
    go = node(nt, 'NodeGroupOutput', (900, 0))
    # Light on the surface itself, and on surfaces facing each of the six axis directions. For one light of
    # strength I from direction L, the six facing values are I * max(0, L.axis), so the root of their squares is I
    # whichever way the light shines: the light's full strength, as a toon shader uses it, independent of which way
    # this surface faces.
    here = diffuse_light(nt, gi.outputs['Normal'], (-1000, 600))
    lh = bw(nt, here, (-600, 600))
    squares = None
    axes = []
    for k, d in enumerate(((1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1))):
        v = node(nt, 'ShaderNodeCombineXYZ', (-1400, 300 - 250 * k))
        for c in range(3): v.inputs[c].default_value = d[c]
        lc = diffuse_light(nt, v.outputs[0], (-1200, 300 - 250 * k))
        axes.append(lc)
        l = bw(nt, lc, (-800, 300 - 250 * k))
        sq = math(nt, 'MULTIPLY', l, l, (-600, 300 - 250 * k))
        squares = sq if squares is None else math(nt, 'ADD', squares, sq, (-400, 300 - 250 * k))
    full = math(nt, 'MAXIMUM', math(nt, 'SQRT', squares, 0.0, (-200, 0)), lh, (0, 100))
    # Facing: the share of the full light this surface gets.
    facing = math(nt, 'DIVIDE', lh, math(nt, 'MAXIMUM', full, 1e-4, (0, 300)), (200, 300), clamp=True)
    # Light color, normalized to brightness 1.
    total = axes[0]
    for k, lc in enumerate(axes[1:]):
        total = mix_rgb(nt, 'ADD', total, lc, (-200, -400 - 150 * k))
    tl = bw(nt, total, (0, -600))
    inv = math(nt, 'DIVIDE', 1.0, math(nt, 'MAXIMUM', tl, 1e-4, (200, -700)), (400, -700))
    hue = node(nt, 'ShaderNodeVectorMath', (600, -500), operation='SCALE')
    nt.links.new(total, hue.inputs[0])
    nt.links.new(inv, hue.inputs['Scale'])
    nt.links.new(hue.outputs['Vector'], go.inputs['Light'])
    nt.links.new(full, go.inputs['Brightness'])
    nt.links.new(facing, go.inputs['Facing'])
    return g

# Colors in the manifest are linear (converted in Unity), as Blender's color sockets expect.
mats = []
for m in man['materials']:
    mat = bpy.data.materials.new(m['name'])
    try: mat.use_nodes = True
    except Exception: pass
    nt = mat.node_tree
    out = next(n for n in nt.nodes if n.type == 'OUTPUT_MATERIAL')
    bsdf = next(n for n in nt.nodes if n.type == 'BSDF_PRINCIPLED')
    out.location = (1800, 0); bsdf.location = (1500, -300)
    col = m['color']
    tinted = any(abs(c - 1.0) > 0.001 for c in col[:3])
    base = image(m['baseTex'], False)
    tex = None
    color_out = None
    if base:
        tex = tex_node(nt, base, (-1400, 300))
        color_out = tex.outputs['Color']
    # The FBX exporter only takes a texture wired straight into Base Color (Unity already put the tint on the
    # texture for an FBX), so the color adjustments only go in between when the scene stays in Blender.
    albedo = color_out
    if not EXPORT:
        if tinted:
            albedo = multiply(nt, albedo if albedo is not None else list(col), col, (-1100, 300)) if albedo is not None else list(col)
        if m['toon'] and m['colorAdjust'] and albedo is not None:
            hsv = node(nt, 'ShaderNodeHueSaturation', (-900, 300))
            hsv.inputs['Hue'].default_value = (0.5 + m['hue']) % 1.0
            hsv.inputs['Saturation'].default_value = max(0.0, m['saturation'])
            hsv.inputs['Value'].default_value = max(0.0, m['value'])
            put(nt, hsv.inputs['Color'], albedo)
            albedo = hsv.outputs['Color']
            if abs(m['gamma'] - 1.0) > 0.001:
                gm = node(nt, 'ShaderNodeGamma', (-700, 300))
                put(nt, gm.inputs['Color'], albedo)
                gm.inputs['Gamma'].default_value = 1.0 / max(0.01, m['gamma'])
                albedo = gm.outputs['Color']
    if albedo is not None and isinstance(albedo, bpy.types.NodeSocket):
        nt.links.new(albedo, socket(bsdf, 'Base Color'))
    else:
        setin(bsdf, list(albedo if albedo is not None else col), 'Base Color')
    if m['toon']:
        if STYLE == 'shaded':
            # Shaded style: soft surfaces (fur, hair, cloth, skin) get a broad, soft highlight and sheen along the
            # edges; eyes and other hard parts a tighter shine.
            hard = any(k in m['name'].lower() for k in ('eye', 'iris', 'pupil', 'glass', 'metal', 'lens', 'tooth', 'teeth', 'claw', 'nail'))
            setin(bsdf, 0.45 if hard else 0.75, 'Roughness')
            setin(bsdf, 0.45 if hard else 0.25, 'Specular IOR Level', 'Specular')
            if not hard:
                setin(bsdf, 0.6, 'Sheen Weight', 'Sheen')
                setin(bsdf, 0.45, 'Sheen Roughness')
        else:
            # Toon shaders aren't shiny: in Cycles (and the FBX) a matte surface is closest to them.
            setin(bsdf, 1.0, 'Roughness')
            setin(bsdf, 0.0, 'Specular IOR Level', 'Specular')

    alpha_out = None
    if m['cutout'] or m['transparent']:
        aimg = image(m.get('alphaTex') or m['baseTex'], False)
        if aimg:
            anode = tex if (tex is not None and aimg == base) else tex_node(nt, aimg, (-1400, 0))
            alpha_out = anode.outputs['Alpha']
            nt.links.new(alpha_out, socket(bsdf, 'Alpha'))
            for attr, val in (('blend_method', 'CLIP' if m['cutout'] else 'BLEND'), ('surface_render_method', 'DITHERED'),
                              ('alpha_threshold', m.get('cutoff', 0.5))):
                try: setattr(mat, attr, val)
                except Exception: pass

    normal = None
    nrm = image(m['normalTex'], True)
    if nrm:
        ntex = tex_node(nt, nrm, (-1400, -300))
        nm = node(nt, 'ShaderNodeNormalMap', (-1100, -300))
        nm.inputs['Strength'].default_value = m['normalStrength']
        nt.links.new(ntex.outputs['Color'], nm.inputs['Color'])
        nt.links.new(nm.outputs['Normal'], socket(bsdf, 'Normal'))
        normal = nm.outputs['Normal']

    em = m['emission']
    glow = None
    if EXPORT:
        # The FBX takes one emission texture and color: the first glow layer.
        if max(em) > 0.004:
            ecol = socket(bsdf, 'Emission Color', 'Emission')
            estr = socket(bsdf, 'Emission Strength')
            peak = max(em)
            if estr is not None:
                estr.default_value = max(1.0, peak)
            etex = image(m['emissionTex'], False)
            if etex:
                nt.links.new(tex_node(nt, etex, (-1400, -650)).outputs['Color'], ecol)
            else:
                put(nt, ecol, [c / max(1.0, peak) for c in em])
    else:
        # Every glow layer (Poiyomi has up to four): its map (or plain color) times its color and strength, inside
        # its mask, all added together. The sum glows on top of the lit color.
        for k, e in enumerate(m.get('emissions') or []):
            y = -650 - 400 * k
            layer = list(e['color'])
            eimg = image(e.get('tex'), False)
            if eimg:
                t = tex_node(nt, eimg, (-1400, y))
                mapped(nt, t, e.get('st'))
                layer = multiply(nt, t.outputs['Color'], list(e['color']), (-1100, y))
            mimg = image(e.get('mask'), True)
            if mimg:
                t = tex_node(nt, mimg, (-1400, y - 200))
                mapped(nt, t, e.get('maskSt'))
                amount = channel(nt, t, int(e.get('maskChannel', 0)), (-1200, y - 200))
                # Outside the mask the layer fades to black (no glow).
                layer = mix_rgb(nt, 'MIX', [0.0, 0.0, 0.0], layer, (-900, y), fac=amount)
            glow = layer if glow is None else mix_rgb(nt, 'ADD', glow, layer, (-700, y))
        if glow is not None:
            # Cycles: the glow goes into the Principled BSDF's emission.
            ecol = socket(bsdf, 'Emission Color', 'Emission')
            estr = socket(bsdf, 'Emission Strength')
            if estr is not None:
                estr.default_value = 1.0
            if ecol is not None:
                put(nt, ecol, glow)

    if m['toon'] and not EXPORT and STYLE == 'toon':
        # Material Preview / EEVEE: a toon shader like Poiyomi's, lit by the scene. Like Poiyomi, the color is
        # albedo x (shadow color on the side turned away from the light, white on the lit side) x the light's color
        # and brightness (between the material's minimum and maximum brightness), plus rim light, matcaps and glow.
        # Cycles keeps the matte Principled BSDF.
        lg = node(nt, 'ShaderNodeGroup', (-600, 900))
        lg.node_tree = toon_group()
        if normal is not None:
            nt.links.new(normal, lg.inputs['Normal'])
        else:
            gnode = node(nt, 'ShaderNodeNewGeometry', (-800, 900))
            nt.links.new(gnode.outputs['Normal'], lg.inputs['Normal'])
        # Lit side or shadow side, with the material's border and blur (Poiyomi's border 0.5 is the terminator).
        border, blur = float(m['shadowBorder']), max(0.01, float(m['shadowBlur']))
        edge = node(nt, 'ShaderNodeMapRange', (-300, 1000), interpolation_type='SMOOTHSTEP', clamp=True)
        nt.links.new(lg.outputs['Facing'], edge.inputs['Value'])
        centre = max(0.02, min(0.98, border * 0.3))
        edge.inputs['From Min'].default_value = max(0.0, centre - blur * 0.5)
        edge.inputs['From Max'].default_value = min(1.0, centre + blur * 0.5 + 0.001)
        lit_side = edge.outputs['Result']
        shade_col = list(m['shadowColor']) if m.get('shadowColor') else [0.6, 0.6, 0.7]
        shade = shade_col
        stex = image(m.get('shadowTex'), False)
        if stex:
            shade = multiply(nt, tex_node(nt, stex, (-600, 1200)).outputs['Color'], shade_col, (-300, 1200))
        # Shadow strength fades the shaded side towards white.
        shade = mix_rgb(nt, 'MIX', [1.0, 1.0, 1.0], shade, (-100, 1150), fac=float(m['shadowStrength']))
        ramp = mix_rgb(nt, 'MIX', shade, [1.0, 1.0, 1.0], (100, 1050), fac=lit_side)
        # Light: its color (or white, for monochromatic lighting) times its brightness, kept between min and max.
        bright = math(nt, 'MINIMUM', math(nt, 'MAXIMUM', lg.outputs['Brightness'], float(m['lightMin']), (-300, 800)),
                      float(m['lightCap']), (-100, 800))
        lcol = mix_rgb(nt, 'MIX', lg.outputs['Light'], [1.0, 1.0, 1.0], (-100, 650), fac=float(m['lightMono']))
        light = node(nt, 'ShaderNodeVectorMath', (100, 750), operation='SCALE')
        nt.links.new(lcol, light.inputs[0])
        nt.links.new(bright, light.inputs['Scale'])
        lighting = multiply(nt, ramp, light.outputs['Vector'], (300, 950))
        surf = albedo if albedo is not None else list(col)
        # Matcaps sit on the albedo before lighting (replace / multiply) or are added on top (add).
        added = []
        if m['matcaps']:
            vt = node(nt, 'ShaderNodeVectorTransform', (-800, 1500), vector_type='NORMAL', convert_from='WORLD', convert_to='CAMERA')
            if normal is not None:
                nt.links.new(normal, vt.inputs[0])
            else:
                nt.links.new(node(nt, 'ShaderNodeNewGeometry', (-1000, 1500)).outputs['Normal'], vt.inputs[0])
            uvm = node(nt, 'ShaderNodeMapping', (-600, 1500))
            uvm.inputs['Location'].default_value = (0.5, 0.5, 0.0)
            uvm.inputs['Scale'].default_value = (0.5, 0.5, 0.0)
            nt.links.new(vt.outputs[0], uvm.inputs['Vector'])
            for k, mc in enumerate(m['matcaps']):
                mimg = image(mc['tex'], False)
                if not mimg:
                    continue
                mt = tex_node(nt, mimg, (-400, 1500 + 300 * k))
                mt.extension = 'EXTEND'
                nt.links.new(uvm.outputs['Vector'], mt.inputs['Vector'])
                mcol = multiply(nt, mt.outputs['Color'], list(mc['color']), (-150, 1500 + 300 * k))
                amount = 1.0
                mk = image(mc.get('mask'), True)
                if mk:
                    amount = tex_node(nt, mk, (-400, 1650 + 300 * k)).outputs['Color']
                    amount = bw(nt, amount, (-150, 1650 + 300 * k))
                def scaled(v, loc):
                    return math(nt, 'MULTIPLY', amount, v, loc) if isinstance(amount, bpy.types.NodeSocket) else amount * v
                if mc['replace'] > 0.001:
                    surf = mix_rgb(nt, 'MIX', surf, mcol, (100, 1500 + 300 * k), fac=scaled(mc['replace'], (0, 1600 + 300 * k)))
                if mc['multiply'] > 0.001:
                    surf = mix_rgb(nt, 'MULTIPLY', surf, mcol, (250, 1500 + 300 * k), fac=scaled(mc['multiply'], (150, 1600 + 300 * k)))
                if mc['add'] > 0.001:
                    added.append((mcol, scaled(mc['add'], (300, 1600 + 300 * k))))
        lit = multiply(nt, surf, lighting, (500, 900))
        for mcol, amt in added:
            lit = mix_rgb(nt, 'ADD', lit, multiply(nt, mcol, light.outputs['Vector'], (550, 1300)), (700, 1300), fac=amt)
        # Rim light: a glow along the silhouette, its width and sharpness like Poiyomi's, tinted by the light.
        if m['rim'] and m.get('rimColor'):
            lw = node(nt, 'ShaderNodeLayerWeight', (300, 500))
            lw.inputs['Blend'].default_value = 0.5
            if normal is not None:
                nt.links.new(normal, lw.inputs['Normal'])
            rr = node(nt, 'ShaderNodeMapRange', (500, 500), interpolation_type='SMOOTHSTEP', clamp=True)
            nt.links.new(lw.outputs['Facing'], rr.inputs['Value'])
            width, sharp = float(m['rimWidth']), float(m['rimSharpness'])
            start = 1.0 - max(0.01, width)
            rr.inputs['From Min'].default_value = start
            rr.inputs['From Max'].default_value = min(1.0, start + max(0.01, (1.0 - sharp) * width))
            rim_amt = rr.outputs['Result']
            rmk = image(m.get('rimMask'), True)
            if rmk:
                rim_amt = math(nt, 'MULTIPLY', rim_amt, bw(nt, tex_node(nt, rmk, (300, 300)).outputs['Color'], (500, 300)), (700, 400))
            rim_col = multiply(nt, list(m['rimColor']), light.outputs['Vector'], (700, 600))
            lit = mix_rgb(nt, 'ADD', lit, rim_col, (900, 700), fac=rim_amt)
        if glow is not None:
            lit = mix_rgb(nt, 'ADD', lit, glow, (1100, 800))
        emit = node(nt, 'ShaderNodeEmission', (1300, 800))
        nt.links.new(lit, emit.inputs['Color'])
        final = emit.outputs['Emission']
        if alpha_out is not None:
            clear = node(nt, 'ShaderNodeBsdfTransparent', (1300, 1000))
            mixs = node(nt, 'ShaderNodeMixShader', (1500, 900))
            if m['cutout']:
                cut = math(nt, 'GREATER_THAN', alpha_out, float(m.get('cutoff', 0.5)), (1300, 1150))
                nt.links.new(cut, mixs.inputs[0])
            else:
                nt.links.new(alpha_out, mixs.inputs[0])
            nt.links.new(clear.outputs['BSDF'], mixs.inputs[1])
            nt.links.new(final, mixs.inputs[2])
            final = mixs.outputs['Shader']
        toon_out = node(nt, 'ShaderNodeOutputMaterial', (1800, 800))
        nt.links.new(final, toon_out.inputs['Surface'])
        try:
            toon_out.target = 'EEVEE'
            out.target = 'CYCLES'
            nt.nodes.active = toon_out
        except Exception as e:
            print('Avi Tools: toon output', e)
    mat.use_backface_culling = bool(m['backfaceCulling'])
    mats.append(mat)

# Outlines (Poiyomi, lilToon...) as an inverted shell, the usual way to draw them in Blender: a Solidify modifier
# pushes a copy of the mesh outwards with its normals flipped, and back-face culling shows only its rim. Only in the
# opened scene; the FBX gets plain meshes.
outline_mats = {}
def outline_material(color):
    key = tuple(round(c, 4) for c in color[:3]) if color else None
    if key in outline_mats:
        return outline_mats[key]
    om = bpy.data.materials.new('Outline' if key is None else 'Outline %02X%02X%02X' % tuple(int(min(1.0, c) ** (1 / 2.2) * 255) for c in key))
    om.use_nodes = True
    ont = om.node_tree
    for n in list(ont.nodes):
        if n.type != 'OUTPUT_MATERIAL':
            ont.nodes.remove(n)
    oout = next(n for n in ont.nodes if n.type == 'OUTPUT_MATERIAL')
    if key is None:
        # Slots whose material has no outline get an invisible shell.
        sh = ont.nodes.new('ShaderNodeBsdfTransparent')
        nt_out = sh.outputs['BSDF']
        for attr, val in (('blend_method', 'BLEND'), ('surface_render_method', 'DITHERED')):
            try: setattr(om, attr, val)
            except Exception: pass
    else:
        sh = ont.nodes.new('ShaderNodeEmission')
        sh.inputs['Color'].default_value = list(color[:3]) + [1.0]
        nt_out = sh.outputs['Emission']
    ont.links.new(nt_out, oout.inputs['Surface'])
    om.use_backface_culling = True
    for attr, val in (('shadow_method', 'NONE'), ('use_backface_culling_shadow', True)):
        try: setattr(om, attr, val)
        except Exception: pass
    outline_mats[key] = om
    return om

def add_outline(obj, me, mj, tmat, idx):
    widths = []
    for mi in mj['materials']:
        md = man['materials'][mi] if mi >= 0 else None
        widths.append(md['outlineWidth'] if md and md.get('outlineColor') else 0.0)
    wmax = max(widths) if widths else 0.0
    if wmax <= 1e-6:
        return
    slots = len(me.materials)
    for s, mi in enumerate(mj['materials']):
        if mi < 0:
            continue
        md = man['materials'][mi]
        me.materials.append(outline_material(md.get('outlineColor') if widths[s] > 0 else None))
    # Per-vertex width: the widest outline of the parts each vertex belongs to.
    nv = len(me.vertices)
    vw = np.zeros(nv, dtype=np.float32)
    tri = np.asarray(idx, dtype=np.int64).reshape(-1, 3)
    fw = np.array([widths[int(s)] if int(s) < len(widths) else 0.0 for s in tmat], dtype=np.float32) / wmax
    for c in range(3):
        np.maximum.at(vw, tri[:, c], fw)
    group = obj.vertex_groups.new(name='Avi Outline')
    for w in np.unique(np.round(vw, 3)):
        if w <= 0:
            continue
        group.add(np.nonzero(np.round(vw, 3) == w)[0].tolist(), float(w), 'REPLACE')
    mod = obj.modifiers.new('Outline', 'SOLIDIFY')
    mod.thickness = wmax
    mod.offset = 1.0
    mod.use_flip_normals = True
    mod.use_rim = False
    mod.use_even_offset = False
    mod.material_offset = slots
    mod.vertex_group = group.name
    mod.thickness_vertex_group = 0.0
    try: mod.use_quality_normals = True
    except Exception: pass

# ---------------------------------------------------------------- meshes
f32, i32 = np.dtype('<f4'), np.dtype('<i4')
hidden = []
for mj in man['meshes']:
    data = open(os.path.join(D, mj['file']), 'rb').read()
    n, t = mj['vertices'], mj['triangles']
    off = 0
    def take(dtype, count):
        global off
        a = np.frombuffer(data, dtype=dtype, count=count, offset=off)
        off += count * 4
        return a
    pos = take(f32, n * 3).reshape(n, 3)
    nrm = take(f32, n * 3).reshape(n, 3) if mj['hasNormals'] else None
    uv = take(f32, n * 2).reshape(n, 2) if mj['hasUV'] else None
    idx = take(i32, t * 3)
    tmat = take(i32, t)
    # Parts whose material culls front faces in Unity: turn their triangles around, so Blender's back-face culling
    # hides the side Unity hides. Their normals stay as they are, so they shade the same.
    front = [s for s, mi in enumerate(mj['materials']) if mi >= 0 and man['materials'][mi].get('cullFront')]
    if front:
        idx = idx.copy().reshape(-1, 3)
        sel = np.isin(tmat, front)
        idx[sel] = idx[sel][:, [0, 2, 1]]
        idx = idx.ravel()
    if mj['skinned']:
        bones = take(i32, n * 4).reshape(n, 4)
        weights = take(f32, n * 4).reshape(n, 4)

    me = bpy.data.meshes.new(mj['name'])
    me.vertices.add(n)
    me.vertices.foreach_set('co', pos.ravel())
    me.loops.add(t * 3)
    me.loops.foreach_set('vertex_index', idx)
    me.polygons.add(t)
    me.polygons.foreach_set('loop_start', np.arange(0, t * 3, 3, dtype=np.int32))
    try:
        me.polygons.foreach_set('loop_total', np.full(t, 3, dtype=np.int32))
    except Exception:
        pass
    slot_of = {}
    for s, mi in enumerate(mj['materials']):
        if mi >= 0:
            slot_of[s] = len(me.materials)
            me.materials.append(mats[mi])
    if slot_of:
        me.polygons.foreach_set('material_index', np.array([slot_of.get(int(s), 0) for s in tmat], dtype=np.int32))
    if uv is not None:
        layer = me.uv_layers.new(name='UVMap')
        layer.data.foreach_set('uv', uv[idx].ravel())
    me.update()
    me.polygons.foreach_set('use_smooth', np.ones(t, dtype=bool))
    if nrm is not None:
        try:
            if hasattr(me, 'use_auto_smooth'):
                me.use_auto_smooth = True
            me.normals_split_custom_set_from_vertices(nrm)
        except Exception as e:
            print('Avi Tools: normals', e)

    obj = bpy.data.objects.new(mj['name'], me)
    root.objects.link(obj)

    if mj['shapes']:
        obj.shape_key_add(name='Basis', from_mix=False)
        for sh in mj['shapes']:
            off = sh['offset']
            k = sh['count']
            sidx = take(i32, k)
            sdel = take(f32, k * 3).reshape(k, 3)
            co = pos.copy()
            co[sidx] += sdel
            key = obj.shape_key_add(name=sh['name'], from_mix=False)
            key.data.foreach_set('co', co.ravel())
            key.value = sh['value']

    if mj['skinned'] and arm_obj is not None:
        groups = {}
        for b in np.unique(bones[bones >= 0]):
            groups[int(b)] = obj.vertex_groups.new(name=bone_names[int(b)])
        for slot in range(4):
            bcol, wcol = bones[:, slot], weights[:, slot]
            ok = (bcol >= 0) & (wcol > 0)
            for b in np.unique(bcol[ok]):
                sel = ok & (bcol == b)
                vs = np.nonzero(sel)[0]
                ws = np.round(wcol[sel], 4)
                for w in np.unique(ws):
                    groups[int(b)].add(vs[ws == w].tolist(), float(w), 'ADD')
        obj.parent = arm_obj
        mod = obj.modifiers.new('Armature', 'ARMATURE')
        mod.object = arm_obj
    elif mj['parentBone'] and arm_obj is not None:
        vl.update()
        world = obj.matrix_world.copy()
        obj.parent = arm_obj
        obj.parent_type = 'BONE'
        obj.parent_bone = mj['parentBone']
        vl.update()
        obj.matrix_world = world
    if not EXPORT:
        # Toon shaders keep the shaded side at the shadow color times the light; Blender's cast shadows of the avatar
        # on itself (hair on the face, an arm on the body) would turn those parts almost black instead.
        if STYLE == 'toon':
            try: obj.visible_shadow = False
            except Exception: pass
        try:
            add_outline(obj, me, mj, tmat, idx)
        except Exception as e:
            print('Avi Tools: outline', e)
    if mj['hidden']:
        hidden.append(obj)

vl.update()
if EXPORT:
    # Hidden objects (toggled-off outfits and props) stay out of the FBX, so it shows what Unity shows.
    for obj in hidden:
        bpy.data.objects.remove(obj, do_unlink=True)
    hidden = []
for obj in hidden:
    obj.hide_set(True, view_layer=vl)
    obj.hide_render = True

if EXPORT:
    opts = dict(filepath=EXPORT, object_types={'ARMATURE', 'MESH'}, use_mesh_modifiers=False,
                mesh_smooth_type='FACE', add_leaf_bones=False, primary_bone_axis='Y', secondary_bone_axis='X',
                use_armature_deform_only=False, bake_anim=False, apply_unit_scale=True,
                apply_scale_options='FBX_SCALE_ALL', axis_forward='-Z', axis_up='Y',
                path_mode='COPY', embed_textures=True, use_custom_props=False)
    known = bpy.ops.export_scene.fbx.get_rna_type().properties.keys()
    opts = {k: v for k, v in opts.items() if k in known}
    with override():
        result = bpy.ops.export_scene.fbx(**opts)
    if 'FINISHED' not in result:
        raise RuntimeError('FBX export did not finish: %s' % (result,))
    print('Avi Tools: exported', EXPORT)

# Frame the avatar in every 3D view and show textures.
if win is not None:
    for area in win.screen.areas:
        if area.type == 'VIEW_3D':
            for space in area.spaces:
                if space.type == 'VIEW_3D':
                    space.shading.type = 'MATERIAL'
            try:
                with override(area=area, region=[r for r in area.regions if r.type == 'WINDOW'][0]):
                    bpy.ops.view3d.view_all(center=False)
            except Exception:
                pass
print('Avi Tools: imported', man['name'])
";
    }
}
