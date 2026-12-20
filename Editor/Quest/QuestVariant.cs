using System;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AviTools
{
    /// <summary>
    /// Hierarchy right-click > Create Quest Compatible Variant: duplicates the avatar, places the copy to its right
    /// with a little space between their hands in T-pose, names them "Name/PC" and "Name/Quest" (the VRChat SDK's
    /// variant naming), and converts the copy's materials, textures, meshes and outlines for Quest. The PC avatar
    /// and its assets are never changed apart from the /PC name.
    /// </summary>
    static class QuestVariant
    {
        const string k_Menu = "GameObject/Create Quest Compatible Variant";

        [MenuItem(k_Menu, false, 0)]
        static void Menu(MenuCommand cmd)
        {
            // A context-menu command runs once per selected object: only act once.
            if (cmd.context != null && Selection.gameObjects.Length > 1 && cmd.context != Selection.activeGameObject) return;
            var go = cmd.context as GameObject ?? Selection.activeGameObject;
            if (go != null) Create(go);
        }

        [MenuItem(k_Menu, true)]
        static bool MenuValid()
        {
            var go = Selection.activeGameObject;
            return go != null && !EditorUtility.IsPersistent(go) && !Application.isPlaying;
        }

        [MenuItem("Tools/Avi Tools/Quest Variant Settings…", false, 200)]
        static void OpenSettings() => QuestVariantSettings.Open();

        public static GameObject Create(GameObject picked)
        {
            if (picked == null || EditorUtility.IsPersistent(picked) || Application.isPlaying) return null;
            var root = AvatarSession.FindAvatarRoot(picked.transform).gameObject;
            var options = QuestOptions.Load();
            if (QuestConverter.FindToonStandard() == null)
            {
                EditorUtility.DisplayDialog("Create Quest Variant", "VRChat's Toon Standard shader wasn't found in this project. Update the VRChat SDK (3.8.1 or newer) in the Creator Companion, then try again.\n\nNothing was changed.", "OK");
                return null;
            }

            // Unsaved paint on the PC avatar belongs in its textures before they are copied.
            if (PaintSession.AnyDirty) PaintSession.SaveAll();

            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName("Create Quest Compatible Variant");
            int group = Undo.GetCurrentGroup();
            GameObject quest = null;
            QuestConverter.Report report = null;
            try
            {
                EditorUtility.DisplayProgressBar("Create Quest Variant", "Duplicating " + root.name, 0f);
                SplitName(root.name, out string baseName, out string suffix);
                if (suffix == null)
                {
                    Undo.RecordObject(root, "Create Quest Compatible Variant");
                    root.name = baseName + "/PC";
                    PrefabUtility.RecordPrefabInstancePropertyModifications(root);
                }

                quest = Duplicate(root);
                quest.name = baseName + "/Quest";
                PlaceBeside(root, quest);

                string folder = UniqueFolder("Assets/Avi Tools/Quest/" + ProjectIO.Safe(baseName));
                report = QuestConverter.Run(quest, folder, options);
                Debug.Log($"Avi Tools: Quest variant of \"{baseName}\" made in {folder}.", quest);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("Create Quest Variant", "Something went wrong while making the Quest variant:\n\n" + e.Message +
                    "\n\nThe PC avatar wasn't changed. Ctrl+Z removes the half-made copy.", "OK");
                return quest;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Undo.CollapseUndoOperations(group);
            }

            Selection.activeGameObject = quest;
            EditorGUIUtility.PingObject(quest);
            if (report != null)
            {
                string msg = $"{quest.name} is ready.\n\n" +
                             $"{report.materials} Quest material{(report.materials == 1 ? "" : "s")}" +
                             $", {report.textures} texture{(report.textures == 1 ? "" : "s")} (about {report.androidBytes / (1024f * 1024f):0.0} MB on Quest)" +
                             (report.outlined > 0 ? $", outlines on {report.outlined} material slot{(report.outlined == 1 ? "" : "s")}" : "") + ".";
                if (report.notes.Count > 0) msg += "\n\n• " + string.Join("\n• ", report.notes);
                EditorUtility.DisplayDialog("Create Quest Variant", msg, "OK");
            }
            return quest;
        }

        /// <summary>
        /// Adds outlines to a Name/Quest avatar (or the Quest partner of a Name/PC one), matching the outlines its
        /// Name/PC avatar's shaders draw, without converting anything else.
        /// </summary>
        public static void AddOutlines(GameObject picked)
        {
            const string title = "Add Quest Outlines";
            if (picked == null || EditorUtility.IsPersistent(picked) || Application.isPlaying) return;
            var root = AvatarSession.FindAvatarRoot(picked.transform).gameObject;
            SplitName(root.name, out string baseName, out string suffix);
            bool isQuest = string.Equals(suffix, "Quest", StringComparison.OrdinalIgnoreCase);
            bool isPc = string.Equals(suffix, "PC", StringComparison.OrdinalIgnoreCase);
            var quest = isQuest ? root : isPc ? FindPartner(root, baseName + "/Quest") : null;
            var pc = isPc ? root : isQuest ? FindPartner(root, baseName + "/PC") : null;
            if (quest == null || pc == null)
            {
                EditorUtility.DisplayDialog(title, $"This needs both \"{baseName}/PC\" and \"{baseName}/Quest\" in the scene. The outlines are copied from the PC avatar's materials onto the Quest one.\n\nNothing was changed.", "OK");
                return;
            }
            if (QuestConverter.FindToonStandard() == null)
            {
                EditorUtility.DisplayDialog(title, "VRChat's Toon Standard shader wasn't found in this project. Update the VRChat SDK (3.8.1 or newer) in the Creator Companion, then try again.\n\nNothing was changed.", "OK");
                return;
            }

            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(title);
            int group = Undo.GetCurrentGroup();
            QuestConverter.Report report;
            try
            {
                report = QuestConverter.AddOutlines(quest, pc, QuestFolder(quest, baseName), QuestOptions.Load());
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog(title, "Something went wrong while adding the outlines:\n\n" + e.Message + "\n\nCtrl+Z undoes any part that was changed.", "OK");
                return;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Undo.CollapseUndoOperations(group);
            }

            string msg = report.outlined > 0
                ? $"Outlines added to {quest.name} on {report.outlined} material slot{(report.outlined == 1 ? "" : "s")}."
                : $"{pc.name}'s materials don't draw any outlines, so nothing was added.";
            if (report.notes.Count > 0) msg += "\n\n• " + string.Join("\n• ", report.notes);
            EditorUtility.DisplayDialog(title, msg, "OK");
        }

        const string k_ObjectMenu = "GameObject/Add Outline to This Object";

        [MenuItem(k_ObjectMenu, false, 4)]
        static void ObjectMenu(MenuCommand cmd)
        {
            if (cmd.context != null && Selection.gameObjects.Length > 1 && cmd.context != Selection.activeGameObject) return;
            var picked = new System.Collections.Generic.List<GameObject>(Selection.gameObjects);
            if (picked.Count == 0 && cmd.context is GameObject go) picked.Add(go);
            AddOutlineToObjects(picked);
        }

        [MenuItem(k_ObjectMenu, true)]
        static bool ObjectMenuValid()
        {
            if (Application.isPlaying) return false;
            foreach (var go in Selection.gameObjects)
                if (!EditorUtility.IsPersistent(go) && go.GetComponentInChildren<Renderer>(true) != null) return true;
            return false;
        }

        /// <summary>
        /// Outlines just the picked objects (and what's under them) on a Name/Quest avatar, copying the size, color
        /// and mask from the same object on Name/PC. Picking the object on the PC avatar outlines its Quest twin.
        /// The rest of the Quest avatar is left as it is.
        /// </summary>
        public static void AddOutlineToObjects(System.Collections.Generic.List<GameObject> picked)
        {
            const string title = "Add Outline to This Object";
            picked.RemoveAll(g => g == null || EditorUtility.IsPersistent(g));
            if (picked.Count == 0 || Application.isPlaying) return;
            var root = AvatarSession.FindAvatarRoot(picked[0].transform).gameObject;
            SplitName(root.name, out string baseName, out string suffix);
            bool isQuest = string.Equals(suffix, "Quest", StringComparison.OrdinalIgnoreCase);
            bool isPc = string.Equals(suffix, "PC", StringComparison.OrdinalIgnoreCase);
            var quest = isQuest ? root : isPc ? FindPartner(root, baseName + "/Quest") : null;
            var pc = isPc ? root : isQuest ? FindPartner(root, baseName + "/PC") : null;
            if (quest == null || pc == null)
            {
                EditorUtility.DisplayDialog(title, $"This needs both \"{baseName}/PC\" and \"{baseName}/Quest\" in the scene. The outline is copied from the same object on the PC avatar.\n\nNothing was changed.", "OK");
                return;
            }
            if (QuestConverter.FindToonStandard() == null)
            {
                EditorUtility.DisplayDialog(title, "VRChat's Toon Standard shader wasn't found in this project. Update the VRChat SDK (3.8.1 or newer) in the Creator Companion, then try again.\n\nNothing was changed.", "OK");
                return;
            }

            // The Quest renderers to outline: the picked objects and their children, or their Quest twins by path.
            var only = new System.Collections.Generic.HashSet<Renderer>();
            var missing = new System.Collections.Generic.List<string>();
            foreach (var g in picked)
            {
                var t = g.transform;
                if (AvatarSession.FindAvatarRoot(t).gameObject != root) continue;
                if (isPc)
                {
                    string path = AnimationUtility.CalculateTransformPath(t, pc.transform);
                    t = path.Length == 0 ? quest.transform : quest.transform.Find(path);
                    if (t == null) { missing.Add(g.name); continue; }
                }
                foreach (var r in t.GetComponentsInChildren<Renderer>(true))
                    if (r is SkinnedMeshRenderer || r is MeshRenderer) only.Add(r);
            }
            if (only.Count == 0)
            {
                string why = missing.Count > 0
                    ? $"{string.Join(", ", missing)} has no object at the same place on {quest.name}. Right-click the object on the Quest avatar instead."
                    : "There's no mesh on the picked object.";
                EditorUtility.DisplayDialog(title, why + "\n\nNothing was changed.", "OK");
                return;
            }

            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(title);
            int group = Undo.GetCurrentGroup();
            QuestConverter.Report report;
            try
            {
                report = QuestConverter.AddOutlines(quest, pc, QuestFolder(quest, baseName), QuestOptions.Load(), only);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog(title, "Something went wrong while adding the outline:\n\n" + e.Message + "\n\nCtrl+Z undoes any part that was changed.", "OK");
                return;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Undo.CollapseUndoOperations(group);
            }

            var names = new System.Collections.Generic.List<string>();
            foreach (var r in only) names.Add(r.name);
            string list = string.Join(", ", names);
            string msg = report.outlined > 0
                ? $"Outline added to {list} on {quest.name}, matching {pc.name}."
                : $"No outline was added to {list}.";
            if (report.notes.Count > 0) msg += "\n\n• " + string.Join("\n• ", report.notes);
            Debug.Log("Avi Tools: " + msg.Replace("\n\n", " "), quest);
            if (report.outlined > 0 && report.notes.Count == 0 && SceneView.lastActiveSceneView != null)
                SceneView.lastActiveSceneView.ShowNotification(new GUIContent(msg), 3f);
            else
                EditorUtility.DisplayDialog(title, msg, "OK");
        }

        /// <summary>
        /// Only the texture optimizing step of Create Quest Compatible Variant, on the picked avatar's own textures:
        /// sets each one's Android size and compression. PC settings and everything else stay as they are.
        /// </summary>
        public static void OptimizeTextures(GameObject picked)
        {
            const string title = "Optimize Quest Textures";
            if (picked == null || EditorUtility.IsPersistent(picked) || Application.isPlaying) return;
            var root = AvatarSession.FindAvatarRoot(picked.transform).gameObject;

            // Unsaved paint belongs in the textures before they are measured.
            if (PaintSession.AnyDirty) PaintSession.SaveAll();

            QuestConverter.Report report;
            try
            {
                report = QuestConverter.OptimizeTextures(root, QuestOptions.Load());
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog(title, "Something went wrong while optimizing the textures:\n\n" + e.Message + "\n\nTextures done before this keep their new Android settings; PC settings weren't touched.", "OK");
                return;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            string msg = report.textures > 0
                ? $"{report.textures} texture{(report.textures == 1 ? "" : "s")} on {root.name} set up for Quest (about {report.androidBytes / (1024f * 1024f):0.0} MB on Quest). PC settings are unchanged."
                : $"{root.name} has no textures that can be optimized, so nothing was changed.";
            if (report.notes.Count > 0) msg += "\n\n• " + string.Join("\n• ", report.notes);
            Debug.Log("Avi Tools: " + msg.Replace("\n\n", " "), root);
            EditorUtility.DisplayDialog(title, msg, "OK");
        }

        /// <summary>The scene object with this name, preferring one beside the avatar.</summary>
        static GameObject FindPartner(GameObject root, string name)
        {
            GameObject found = null;
            foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (go.name != name || EditorUtility.IsPersistent(go) || !go.scene.IsValid() || go == root) continue;
                if (go.transform.parent == root.transform.parent && go.scene == root.scene) return go;
                found = found ?? go;
            }
            return found;
        }

        /// <summary>The folder the Quest variant's materials were made in, or a new one.</summary>
        static string QuestFolder(GameObject quest, string baseName)
        {
            foreach (var r in quest.GetComponentsInChildren<Renderer>(true))
                foreach (var m in r.sharedMaterials)
                {
                    string path = m != null ? AssetDatabase.GetAssetPath(m) : null;
                    if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/Avi Tools/Quest/")) continue;
                    string dir = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
                    if (dir.EndsWith("/Materials")) return dir.Substring(0, dir.Length - "/Materials".Length);
                }
            return UniqueFolder("Assets/Avi Tools/Quest/" + ProjectIO.Safe(baseName));
        }

        /// <summary>"Name/PC" → ("Name", "PC"); "Name" → ("Name", null).</summary>
        public static void SplitName(string name, out string baseName, out string suffix)
        {
            int i = name.LastIndexOf('/');
            if (i > 0 && i < name.Length - 1)
            {
                baseName = name.Substring(0, i).TrimEnd();
                suffix = name.Substring(i + 1).Trim();
            }
            else
            {
                baseName = name.TrimEnd('/', ' ');
                suffix = null;
            }
        }

        /// <summary>Duplicates like Ctrl+D (prefab connections kept, undoable), right after the original.</summary>
        static GameObject Duplicate(GameObject root)
        {
            Selection.objects = new Object[] { root };
            GameObject copy = null;
            try
            {
                Unsupported.DuplicateGameObjectsUsingPasteboard();
                copy = Selection.activeGameObject;
            }
            catch (Exception) { copy = null; }
            if (copy == null || copy == root)
            {
                copy = Object.Instantiate(root, root.transform.parent);
                Undo.RegisterCreatedObjectUndo(copy, "Create Quest Compatible Variant");
            }
            copy.transform.SetSiblingIndex(root.transform.GetSiblingIndex() + 1);
            return copy;
        }

        /// <summary>
        /// Moves the copy along the avatar's left by its full width plus a gap, so the T-posed hands sit a little
        /// apart (about 1 to 1.5 units for most avatars, more for big ones). Seen from the front, as the Scene view
        /// usually looks at an avatar, that's the viewer's right of the PC avatar.
        /// </summary>
        static void PlaceBeside(GameObject original, GameObject copy)
        {
            var t = original.transform;
            Vector3 right = t.right;
            float min = float.MaxValue, max = float.MinValue;
            foreach (var r in original.GetComponentsInChildren<Renderer>(true))
            {
                if (!(r is SkinnedMeshRenderer || r is MeshRenderer)) continue;
                var b = r.bounds;
                for (int i = 0; i < 8; i++)
                {
                    var c = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    float d = Vector3.Dot(c - t.position, right);
                    min = Mathf.Min(min, d);
                    max = Mathf.Max(max, d);
                }
            }
            float width = max > min ? max - min : 1.2f;
            float offset = width + Mathf.Max(0.08f, width * 0.08f);
            Undo.RecordObject(copy.transform, "Create Quest Compatible Variant");
            copy.transform.position = t.position - right * offset;
            copy.transform.rotation = t.rotation;
            PrefabUtility.RecordPrefabInstancePropertyModifications(copy.transform);
        }

        static string UniqueFolder(string path)
        {
            string candidate = path;
            for (int i = 2; AssetDatabase.IsValidFolder(candidate); i++) candidate = path + " " + i;
            return ProjectIO.EnsureFolder(candidate);
        }
    }
}
