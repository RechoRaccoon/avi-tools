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
            public string baseTex, normalTex, emissionTex;
            public float[] color, emission;
            public float normalStrength = 1f;
            public bool cutout, transparent, backfaceCulling = true;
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
                        man.materials.Add(MaterialOf(m, dir, texFiles));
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

        static MatJ MaterialOf(Material m, string dir, Dictionary<(Texture, bool), string> texFiles)
        {
            var look = MaterialLook.Read(m);
            var c = look.color;
            var e = look.emission ? look.emissionColor : Color.black;
            return new MatJ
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
            };
        }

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

mats = []
for m in man['materials']:
    mat = bpy.data.materials.new(m['name'])
    mat.use_nodes = True
    nt = mat.node_tree
    bsdf = next(n for n in nt.nodes if n.type == 'BSDF_PRINCIPLED')
    col = m['color']
    base = image(m['baseTex'], False)
    if base:
        tex = nt.nodes.new('ShaderNodeTexImage'); tex.image = base; tex.location = (-700, 300)
        out = tex.outputs['Color']
        if any(abs(c - 1.0) > 0.001 for c in col[:3]):
            mix = nt.nodes.new('ShaderNodeMixRGB'); mix.blend_type = 'MULTIPLY'; mix.inputs[0].default_value = 1.0
            mix.inputs[2].default_value = col; mix.location = (-400, 300)
            nt.links.new(out, mix.inputs[1]); out = mix.outputs[0]
        nt.links.new(out, socket(bsdf, 'Base Color'))
        if m['cutout'] or m['transparent']:
            nt.links.new(tex.outputs['Alpha'], socket(bsdf, 'Alpha'))
            for attr, val in (('blend_method', 'CLIP' if m['cutout'] else 'BLEND'), ('surface_render_method', 'DITHERED')):
                try: setattr(mat, attr, val)
                except Exception: pass
    else:
        socket(bsdf, 'Base Color').default_value = col
    nrm = image(m['normalTex'], True)
    if nrm:
        tex = nt.nodes.new('ShaderNodeTexImage'); tex.image = nrm; tex.location = (-700, -100)
        nm = nt.nodes.new('ShaderNodeNormalMap'); nm.location = (-400, -100)
        nm.inputs['Strength'].default_value = m['normalStrength']
        nt.links.new(tex.outputs['Color'], nm.inputs['Color'])
        nt.links.new(nm.outputs['Normal'], socket(bsdf, 'Normal'))
    em = m['emission']
    if max(em) > 0.004:
        ecol = socket(bsdf, 'Emission Color', 'Emission')
        estr = socket(bsdf, 'Emission Strength')
        peak = max(em)
        if estr is not None:
            estr.default_value = max(1.0, peak)
        tint = [c / max(1.0, peak) for c in em] + [1.0]
        etex = image(m['emissionTex'], False)
        if etex:
            tex = nt.nodes.new('ShaderNodeTexImage'); tex.image = etex; tex.location = (-700, -450)
            mix = nt.nodes.new('ShaderNodeMixRGB'); mix.blend_type = 'MULTIPLY'; mix.inputs[0].default_value = 1.0
            mix.inputs[2].default_value = tint; mix.location = (-400, -450)
            nt.links.new(tex.outputs['Color'], mix.inputs[1])
            nt.links.new(mix.outputs[0], ecol)
        else:
            ecol.default_value = tint
    mat.use_backface_culling = bool(m['backfaceCulling'])
    mats.append(mat)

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
