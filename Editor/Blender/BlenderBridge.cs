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

        [Serializable] class Manifest
        {
            public string name;
            public List<BoneJ> bones = new List<BoneJ>();
            public List<MatJ> materials = new List<MatJ>();
            public List<MeshJ> meshes = new List<MeshJ>();
        }

        [Serializable] class BoneJ { public string name; public int parent = -1; public float[] head, tail; }

        [Serializable] class MatJ
        {
            public string name;
            // baseTex: the color texture (for toon shaders, the material's real look baked in Unity, tint included);
            // alphaTex: where transparency comes from when that isn't baseTex (the material's own main texture).
            public string baseTex, alphaTex, normalTex, emissionTex;
            public float[] color, emission;        // linear, as Blender's color sockets expect
            public float normalStrength = 1f;
            public bool cutout, transparent, backfaceCulling = true;
            public bool toon;                      // shade it like a toon shader (Poiyomi, lilToon...) in Blender
            public float shadow = 0.75f;           // brightness of the shaded side, toon shading
            public float[] outlineColor;           // linear; null without an outline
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
                Export(avatar, dir, "Open in Blender");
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
                Export(avatar, dir, title);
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

        static void Export(GameObject avatar, string dir, string title)
        {
            var man = new Manifest { name = avatar.name.Replace('/', ' ') };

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
                    hidden = !r.gameObject.activeInHierarchy || !r.enabled,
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
                        EditorUtility.DisplayProgressBar(title, "Matching the look of " + m.name, ri / (float)renderers.Count);
                        man.materials.Add(MaterialOf(m, users.TryGetValue(m, out var mu) ? mu : null, dir, texFiles));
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
        /// color is converted (a tint passed as-is comes out far lighter in Blender). Toon shaders (Poiyomi, lilToon,
        /// UTS, Toon Standard) do much more than texture times tint: color adjustments, hue shifts, decals, RGB
        /// masks, matcaps, rim light. Their real output is rendered in Unity, evenly lit, into the color texture.
        /// </summary>
        static MatJ MaterialOf(Material m, List<(Renderer renderer, Mesh mesh, int submesh)> users, string dir,
            Dictionary<(Texture, bool), string> texFiles)
        {
            var look = MaterialLook.Read(m);
            var c = look.color.linear;
            var e = look.emission ? look.emissionColor.linear : Color.black;
            var j = new MatJ
            {
                name = m.name,
                baseTex = TextureFile(look.mainTex, false, dir, texFiles),
                normalTex = TextureFile(look.normalTex, true, dir, texFiles),
                emissionTex = look.emission ? TextureFile(look.emissionTex, false, dir, texFiles) : null,
                color = new[] { c.r, c.g, c.b, 1f },
                emission = new[] { e.r, e.g, e.b },
                normalStrength = look.normalScale,
                cutout = look.cutout,
                transparent = look.transparent,
                backfaceCulling = look.cull != 0,
                toon = look.family != MaterialLook.Family.Generic,
                shadow = ShadedSide(m, look),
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

            bool baked = false;
            if (j.toon && users != null && users.Count > 0)
            {
                try { baked = BakeLook(m, look, users, dir, j); }
                catch (Exception ex) { UnityEngine.Debug.LogWarning($"Avi Tools: couldn't bake the look of \"{m.name}\" for Blender, using its texture and tint.\n{ex.Message}", m); }
            }
            // A tint goes into the texture itself: the FBX exporter only keeps a texture wired straight to the color.
            if (!baked && look.mainTex != null && (Mathf.Abs(look.color.r - 1f) > 0.002f || Mathf.Abs(look.color.g - 1f) > 0.002f || Mathf.Abs(look.color.b - 1f) > 0.002f))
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

        /// <summary>How bright the shaded side of a toon material is (1 = no shading).</summary>
        static float ShadedSide(Material m, MaterialLook look)
        {
            if (look.family == MaterialLook.Family.Generic) return 0.75f;
            float strength = Mathf.Clamp01(MaterialLook.FloatOf(m, 1f, "_ShadowStrength", "_Shadow_Strength", "_ShadowStrengthMask"));
            return Mathf.Lerp(1f, 0.72f, strength);
        }

        /// <summary>
        /// Renders the material with its own shader over every mesh part that uses it, with flat white light and no
        /// shadows, so the texture holds the colors the shader shows (what Poiyomi, lilToon and the others really
        /// draw), not just the main texture. Glow is baked to its own texture. Scene lights are switched off for the
        /// render so the result doesn't depend on the scene's lighting.
        /// </summary>
        static bool BakeLook(Material m, MaterialLook look, List<(Renderer renderer, Mesh mesh, int submesh)> users, string dir, MatJ j)
        {
            int size = look.mainTex != null ? Mathf.Max(look.mainTex.width, look.mainTex.height) : 1024;
            size = Mathf.Clamp(Mathf.NextPowerOfTwo(size), 512, 2048);

            var lights = new List<Light>();
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
                if (l.enabled) { l.enabled = false; lights.Add(l); }
            Texture2D color = null, glow = null;
            bool[] covered = null;
            try
            {
                var seen = new HashSet<(Mesh, int)>();
                foreach (var (_, mesh, submesh) in users)
                {
                    if (mesh == null || !seen.Add((mesh, submesh))) continue;
                    var pair = BakeFullyLit(m, mesh, submesh, size);
                    if (pair == null) continue;
                    if (color == null)
                    {
                        color = pair.baseTex; glow = pair.emission; covered = pair.covered;
                        continue;
                    }
                    // Later parts fill in what earlier ones didn't cover.
                    var dst = color.GetPixels32();
                    var src = pair.baseTex.GetPixels32();
                    Color32[] gd = glow != null ? glow.GetPixels32() : null, gs = pair.emission != null ? pair.emission.GetPixels32() : null;
                    if (gd == null && gs != null) { glow = new Texture2D(size, size, TextureFormat.RGBA32, false, false); gd = new Color32[src.Length]; }
                    for (int i = 0; i < dst.Length && i < src.Length; i++)
                    {
                        if (covered[i] || !pair.covered[i]) continue;
                        dst[i] = src[i];
                        covered[i] = true;
                        if (gd != null) gd[i] = gs != null ? gs[i] : new Color32(0, 0, 0, 255);
                    }
                    color.SetPixels32(dst);
                    color.Apply(false);
                    if (gd != null) { glow.SetPixels32(gd); glow.Apply(false); }
                    UnityEngine.Object.DestroyImmediate(pair.baseTex);
                    if (pair.emission != null) UnityEngine.Object.DestroyImmediate(pair.emission);
                }
            }
            finally
            {
                foreach (var l in lights) if (l != null) l.enabled = true;
            }
            if (color == null) return false;

            // The render's alpha is only coverage: transparency comes from the material's own texture. Blended
            // materials were drawn over black, so their colors are un-premultiplied first.
            var px = color.GetPixels32();
            for (int i = 0; i < px.Length; i++)
            {
                var p = px[i];
                if (look.transparent && p.a > 0 && p.a < 255)
                {
                    float k = 255f / p.a;
                    p.r = (byte)Mathf.Min(255, p.r * k); p.g = (byte)Mathf.Min(255, p.g * k); p.b = (byte)Mathf.Min(255, p.b * k);
                }
                p.a = 255;
                px[i] = p;
            }
            color.SetPixels32(px);
            color.Apply(false);
            AviCreatorEssentials.ShaderBakeRender.Dilate(color, covered, 16);

            string file = Path.Combine(dir, ProjectIO.Safe(m.name) + "_look_" + NextFileNumber() + ".png");
            File.WriteAllBytes(file, color.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(color);
            if (j.cutout || j.transparent) j.alphaTex = j.baseTex;
            j.baseTex = file;
            j.color = new[] { 1f, 1f, 1f, 1f };   // the tint is in the bake

            if (glow != null)
            {
                AviCreatorEssentials.ShaderBakeRender.Dilate(glow, covered, 16);
                string gfile = Path.Combine(dir, ProjectIO.Safe(m.name) + "_glow_" + NextFileNumber() + ".png");
                File.WriteAllBytes(gfile, glow.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(glow);
                j.emissionTex = gfile;
                j.emission = new[] { 1f, 1f, 1f };
            }
            return true;
        }

        static readonly Vector3[] s_LightDirs =
        {
            Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back,
        };

        /// <summary>
        /// One mesh part rendered fully lit. A toon shader splits a surface into a lit side and a shadow side, so a
        /// single light leaves half the model in shadow in the texture. The part is rendered with a light from each
        /// of six directions and every texel keeps its brightest render, the one where its side faced the light:
        /// the colors the shader shows in full light, everywhere. Glow keeps its strongest value.
        /// </summary>
        static AviCreatorEssentials.ShaderBakeRender.BakedPair BakeFullyLit(Material m, Mesh mesh, int submesh, int size)
        {
            AviCreatorEssentials.ShaderBakeRender.BakedPair best = null;
            Color32[] bp = null, bg = null;
            int[] bl = null;
            foreach (var d in s_LightDirs)
            {
                var rig = new AviCreatorEssentials.ShaderBakeRender.BakeRig { lightDir = d, lightIntensity = 1f, ambient = new Color(0.25f, 0.25f, 0.25f) };
                var pair = AviCreatorEssentials.ShaderBakeRender.Bake(m, mesh, submesh, size, rig, out _);
                if (pair == null) break;
                var px = pair.baseTex.GetPixels32();
                var gx = pair.emission != null ? pair.emission.GetPixels32() : null;
                if (best == null)
                {
                    best = pair;
                    bp = px;
                    bg = gx;
                    bl = new int[px.Length];
                    for (int i = 0; i < px.Length; i++) bl[i] = px[i].r * 30 + px[i].g * 59 + px[i].b * 11;
                    continue;
                }
                if (gx != null && bg == null) bg = new Color32[px.Length];
                for (int i = 0; i < px.Length && i < bp.Length; i++)
                {
                    if (!pair.covered[i]) continue;
                    int luma = px[i].r * 30 + px[i].g * 59 + px[i].b * 11;
                    if (!best.covered[i] || luma > bl[i]) { bp[i] = px[i]; bl[i] = luma; best.covered[i] = true; }
                    if (gx != null)
                    {
                        var g = bg[i];
                        bg[i] = new Color32((byte)Mathf.Max(g.r, gx[i].r), (byte)Mathf.Max(g.g, gx[i].g), (byte)Mathf.Max(g.b, gx[i].b), 255);
                    }
                }
                UnityEngine.Object.DestroyImmediate(pair.baseTex);
                if (pair.emission != null) UnityEngine.Object.DestroyImmediate(pair.emission);
            }
            if (best == null) return null;
            best.baseTex.SetPixels32(bp);
            best.baseTex.Apply(false);
            if (bg != null)
            {
                if (best.emission == null) best.emission = new Texture2D(best.baseTex.width, best.baseTex.height, TextureFormat.RGBA32, false, false);
                best.emission.SetPixels32(bg);
                best.emission.Apply(false);
            }
            return best;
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

def mix_rgb(nt, blend, loc):
    # The Mix node (Blender 3.4 and later) in color mode, or the older MixRGB node. Returns (A, B, Result).
    try:
        n = nt.nodes.new('ShaderNodeMix')
        n.data_type = 'RGBA'
        n.blend_type = blend
        n.clamp_result = False
        n.location = loc
        ins = {s.identifier: s for s in n.inputs}
        outs = {s.identifier: s for s in n.outputs}
        ins['Factor_Float'].default_value = 1.0
        return ins['A_Color'], ins['B_Color'], outs['Result_Color']
    except Exception:
        n = nt.nodes.new('ShaderNodeMixRGB')
        n.blend_type = blend
        n.inputs[0].default_value = 1.0
        n.location = loc
        return n.inputs[1], n.inputs[2], n.outputs[0]

def put(nt, sock, value):
    # A link from a socket, or a color value (clamped if the socket won't take values above 1).
    if isinstance(value, (list, tuple)):
        try: sock.default_value = value
        except Exception: sock.default_value = [min(1.0, c) for c in value]
    else:
        nt.links.new(value, sock)

def multiply(nt, a, b_value, loc):
    ia, ib, res = mix_rgb(nt, 'MULTIPLY', loc)
    put(nt, ia, a)
    put(nt, ib, b_value)
    return res

# Colors in the manifest are linear (converted in Unity), as Blender's color sockets expect.
mats = []
for m in man['materials']:
    mat = bpy.data.materials.new(m['name'])
    mat.use_nodes = True
    nt = mat.node_tree
    out = next(n for n in nt.nodes if n.type == 'OUTPUT_MATERIAL')
    bsdf = next(n for n in nt.nodes if n.type == 'BSDF_PRINCIPLED')
    col = m['color']
    tinted = any(abs(c - 1.0) > 0.001 for c in col[:3])
    base = image(m['baseTex'], False)
    color_out = None
    tex = None
    if base:
        tex = tex_node(nt, base, (-900, 300))
        color_out = tex.outputs['Color']
        # The FBX exporter only takes a texture wired straight into Base Color, so a tint goes in between only
        # when the scene stays in Blender.
        if tinted and not EXPORT:
            color_out = multiply(nt, color_out, col, (-600, 300))
        nt.links.new(color_out, socket(bsdf, 'Base Color'))
    else:
        setin(bsdf, col, 'Base Color')
    # Toon shaders aren't shiny: a matte surface is closer to them than the default plastic look.
    if m['toon']:
        setin(bsdf, 1.0, 'Roughness')
        setin(bsdf, 0.0, 'Specular IOR Level', 'Specular')
    alpha_out = None
    if m['cutout'] or m['transparent']:
        aimg = image(m.get('alphaTex') or m['baseTex'], False)
        if aimg:
            anode = tex if (tex is not None and aimg == base) else tex_node(nt, aimg, (-900, 0))
            alpha_out = anode.outputs['Alpha']
            nt.links.new(alpha_out, socket(bsdf, 'Alpha'))
            for attr, val in (('blend_method', 'CLIP' if m['cutout'] else 'BLEND'), ('surface_render_method', 'DITHERED')):
                try: setattr(mat, attr, val)
                except Exception: pass
    nm = None
    nrm = image(m['normalTex'], True)
    if nrm:
        ntex = tex_node(nt, nrm, (-900, -300))
        nm = nt.nodes.new('ShaderNodeNormalMap'); nm.location = (-600, -300)
        nm.inputs['Strength'].default_value = m['normalStrength']
        nt.links.new(ntex.outputs['Color'], nm.inputs['Color'])
        nt.links.new(nm.outputs['Normal'], socket(bsdf, 'Normal'))
    em = m['emission']
    glow = None   # emission color socket (or value) for the toon setup
    if max(em) > 0.004:
        ecol = socket(bsdf, 'Emission Color', 'Emission')
        estr = socket(bsdf, 'Emission Strength')
        peak = max(em)
        if estr is not None:
            estr.default_value = max(1.0, peak)
        tint = [c / max(1.0, peak) for c in em] + [1.0]
        etex = image(m['emissionTex'], False)
        if etex:
            enode = tex_node(nt, etex, (-900, -600))
            eout = multiply(nt, enode.outputs['Color'], tint, (-600, -600))
            nt.links.new(eout, ecol)
            glow = multiply(nt, enode.outputs['Color'], list(em) + [1.0], (-600, -800))
        else:
            ecol.default_value = tint
            glow = list(em) + [1.0]

    if m['toon'] and not EXPORT:
        # Material Preview / EEVEE: toon shading like Poiyomi and lilToon draw it. Light makes a soft two-tone
        # step over the texture instead of a realistic falloff, and the result is unlit (no shine). Cycles keeps
        # the matte Principled BSDF above.
        diff = nt.nodes.new('ShaderNodeBsdfDiffuse'); diff.location = (-600, 700)
        if nm is not None:
            nt.links.new(nm.outputs['Normal'], diff.inputs['Normal'])
        s2r = nt.nodes.new('ShaderNodeShaderToRGB'); s2r.location = (-400, 700)
        nt.links.new(diff.outputs['BSDF'], s2r.inputs['Shader'])
        ramp = nt.nodes.new('ShaderNodeValToRGB'); ramp.location = (-200, 700)
        ramp.color_ramp.interpolation = 'EASE'
        sh = float(m['shadow'])
        ramp.color_ramp.elements[0].position = 0.10
        ramp.color_ramp.elements[0].color = (sh, sh, sh, 1.0)
        ramp.color_ramp.elements[1].position = 0.20
        ramp.color_ramp.elements[1].color = (1.0, 1.0, 1.0, 1.0)
        nt.links.new(s2r.outputs['Color'], ramp.inputs['Fac'])
        lit = multiply(nt, color_out if color_out is not None else list(col), ramp.outputs['Color'], (100, 600))
        if glow is not None:
            ia, ib, res = mix_rgb(nt, 'ADD', (300, 600))
            put(nt, ia, lit)
            put(nt, ib, glow)
            lit = res
        emit = nt.nodes.new('ShaderNodeEmission'); emit.location = (500, 600)
        nt.links.new(lit, emit.inputs['Color'])
        final = emit.outputs['Emission']
        if alpha_out is not None:
            clear = nt.nodes.new('ShaderNodeBsdfTransparent'); clear.location = (500, 800)
            mix = nt.nodes.new('ShaderNodeMixShader'); mix.location = (700, 700)
            nt.links.new(alpha_out, mix.inputs[0])
            nt.links.new(clear.outputs['BSDF'], mix.inputs[1])
            nt.links.new(final, mix.inputs[2])
            final = mix.outputs['Shader']
        toon_out = nt.nodes.new('ShaderNodeOutputMaterial'); toon_out.location = (900, 600)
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
