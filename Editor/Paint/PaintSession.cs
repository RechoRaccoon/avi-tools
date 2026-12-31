using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AviTools
{
    /// <summary>
    /// Open paint documents (one per material) and the material being edited. While a document is open its live
    /// result replaces the texture on the avatar through a MaterialPropertyBlock: nothing in the scene or the
    /// project changes until it is saved.
    /// </summary>
    [InitializeOnLoad]
    public static class PaintSession
    {
        static readonly Dictionary<Material, PaintDoc> s_Docs = new Dictionary<Material, PaintDoc>();
        static readonly List<(Renderer renderer, int index)> s_Bound = new List<(Renderer, int)>();
        static Material s_Active;
        static MaterialPropertyBlock s_Block;

        /// <summary>Raised when the selected material changes, or a document opens or closes.</summary>
        public static event Action ActiveChanged;

        static PaintSession()
        {
            AvatarSession.AvatarChanged += () =>
            {
                s_Active = null;
                Rebind();
                ActiveChanged?.Invoke();
            };
            EditorApplication.hierarchyChanged += Rebind;
            // A renderer parented to the avatar (or a mesh swapped on it) changes where each material's paint may go.
            AvatarSession.MeshesChanged += () =>
            {
                foreach (var d in s_Docs.Values) d.RebuildCover();
                Rebind();
            };
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.wantsToQuit += ConfirmQuit;
            // Saving the scene (Ctrl+S) saves the paint: before the scene is written, so a material copy made for a
            // built-in material is saved with it. Unsaved paint marks the avatar's scene dirty so Ctrl+S always runs.
            EditorSceneManager.sceneSaving += (_, __) => SaveAll();
            PaintDoc.AnyChanged += MarkSceneDirty;
            EditorApplication.delayCall += () =>
            {
                ClearStaleBindings();
                Restore();
            };
        }

        public static IEnumerable<PaintDoc> Docs => s_Docs.Values;

        public static bool AnyDirty
        {
            get
            {
                foreach (var d in s_Docs.Values) if (d.Dirty) return true;
                return false;
            }
        }

        public static Material ActiveMaterial
        {
            get => s_Active;
            set
            {
                if (s_Active == value) return;
                s_Active = value;
                if (value != null) Get(value);
                ActiveChanged?.Invoke();
            }
        }

        public static PaintDoc ActiveDoc => s_Active != null ? Get(s_Active) : null;

        /// <summary>The material's document if it is already open.</summary>
        public static PaintDoc Find(Material m) => m != null && s_Docs.TryGetValue(m, out var d) ? d : null;

        /// <summary>The material's document, opening it if needed (null for materials without a texture slot).</summary>
        public static PaintDoc Get(Material m)
        {
            if (m == null) return null;
            if (s_Docs.TryGetValue(m, out var doc)) return doc;
            doc = ProjectIO.Open(m);
            if (doc == null) return null;
            Add(doc);
            return doc;
        }

        static void Add(PaintDoc doc)
        {
            s_Docs[doc.Material] = doc;
            Rebind();
            ActiveChanged?.Invoke();
        }

        /// <summary>Points every renderer slot that uses an open document's material at its live texture.</summary>
        public static void Rebind()
        {
            Unbind();
            if (s_Docs.Count == 0) return;

            if (AvatarSession.Avatar == null) return;
            foreach (var m in AvatarSession.Meshes)
            {
                var r = m.Renderer;
                if (r == null) continue;
                var mats = r.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null || !s_Docs.TryGetValue(mats[i], out var doc)) continue;
                    r.GetPropertyBlock(s_Block, i);
                    s_Block.SetTexture(doc.TextureProperty, doc.Display);
                    r.SetPropertyBlock(s_Block, i);
                    s_Bound.Add((r, i));
                }
            }
            SceneView.RepaintAll();
        }

        static void MarkSceneDirty(PaintDoc doc)
        {
            if (doc == null || !doc.Dirty || Application.isPlaying) return;
            var avatar = AvatarSession.Avatar;
            var scene = avatar != null ? avatar.gameObject.scene : SceneManager.GetActiveScene();
            if (scene.IsValid() && !scene.isDirty) EditorSceneManager.MarkSceneDirty(scene);
        }

        static bool s_Saving;

        public static void SaveAll()
        {
            if (s_Saving) return;
            s_Saving = true;
            try { SaveDirty(); }
            finally { s_Saving = false; }
        }

        static void SaveDirty()
        {
            string avatarName = AvatarSession.Avatar != null ? AvatarSession.Avatar.name : "Avatar";
            foreach (var doc in new List<PaintDoc>(s_Docs.Values))
            {
                if (!doc.Dirty) continue;
                if (!ProjectIO.IsEditable(doc.Material)) MakeEditable(doc, avatarName);
                ProjectIO.Save(doc, avatarName);
            }
            ActiveChanged?.Invoke();
        }

        /// <summary>
        /// A material built into the model file is extracted next to the model, and the model is set to use it, the
        /// same as the model's Extract Materials button: the model keeps one set of materials (its own) and the paint
        /// goes into them. Only materials that can't be extracted (inside a package or built into Unity) get a copy.
        /// </summary>
        static void MakeEditable(PaintDoc doc, string avatarName)
        {
            var original = doc.Material;
            Unbind();
            var copy = ProjectIO.ExtractFromModel(original) ?? ProjectIO.CopyMaterial(original, avatarName);
            if (copy == null) { Rebind(); return; }
            if (AvatarSession.Avatar != null)
                foreach (var r in AvatarSession.Avatar.GetComponentsInChildren<Renderer>(true))
                {
                    var mats = r.sharedMaterials;
                    bool hit = false;
                    for (int i = 0; i < mats.Length; i++)
                        if (mats[i] == original) { mats[i] = copy; hit = true; }
                    if (!hit) continue;
                    Undo.RecordObject(r, "Save Paint");
                    r.sharedMaterials = mats;
                    PrefabUtility.RecordPrefabInstancePropertyModifications(r);
                }
            s_Docs.Remove(original);
            doc.Retarget(copy);
            s_Docs[copy] = doc;
            if (s_Active == original) s_Active = copy;
            Rebind();
        }

        /// <summary>
        /// Opens an open document again from what was saved, after the Avatar Painter saved this material's layers.
        /// A document with unsaved paint is left alone (saving it later keeps its own layers). Returns true when it
        /// was reopened.
        /// </summary>
        public static bool Reload(Material m)
        {
            var doc = Find(m);
            if (doc == null || doc.Dirty || doc.InStroke) return false;
            bool wasActive = s_Active == m;
            PaintHistory.Forget(doc);
            s_Docs.Remove(m);
            doc.Dispose();
            var fresh = ProjectIO.Open(m);
            if (fresh != null) s_Docs[m] = fresh;
            if (wasActive && fresh == null) s_Active = null;
            Rebind();
            ActiveChanged?.Invoke();
            return fresh != null;
        }

        /// <summary>Closes a document, dropping unsaved changes, and shows the material's own texture again.</summary>
        public static void Close(PaintDoc doc)
        {
            if (doc == null) return;
            PaintHistory.Forget(doc);
            s_Docs.Remove(doc.Material);
            Rebind();
            doc.Dispose();
            ActiveChanged?.Invoke();
        }

        /// <summary>Gives every renderer slot this session pointed at a live texture its own texture back.</summary>
        static void Unbind()
        {
            s_Block ??= new MaterialPropertyBlock();
            foreach (var (r, i) in s_Bound)
            {
                if (r == null) continue;
                s_Block.Clear();
                r.SetPropertyBlock(s_Block, i);
            }
            s_Bound.Clear();
        }

        /// <summary>
        /// A script reload forgets which slots were bound while the renderers keep their property blocks, now pointing
        /// at destroyed textures (the model renders as one flat color). Any slot whose main texture override no
        /// longer exists is cleared.
        /// </summary>
        static void ClearStaleBindings()
        {
            s_Block ??= new MaterialPropertyBlock();
            foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>(true))
            {
                if (!r.HasPropertyBlock()) continue;
                var mats = r.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    r.GetPropertyBlock(s_Block, i);
                    if (s_Block.isEmpty) continue;
                    string prop = ProjectIO.MainTextureProperty(mats[i]);
                    if (prop == null || !s_Block.HasTexture(prop) || s_Block.GetTexture(prop) != null) continue;
                    s_Block.Clear();
                    r.SetPropertyBlock(s_Block, i);
                }
            }
        }

        static void BeforeReload()
        {
            Unbind();
            try { ProjectIO.Stash(s_Docs.Values, AvatarSession.Avatar); }
            catch (Exception e) { Debug.LogException(e); }
            foreach (var d in s_Docs.Values) d.Dispose();
            s_Docs.Clear();
        }

        static void Restore()
        {
            var restored = ProjectIO.Unstash();
            if (restored.Count == 0) return;
            foreach (var (doc, avatar) in restored)
            {
                if (avatar != null && AvatarSession.Avatar == null) AvatarSession.SetAvatarFrom(avatar);
                s_Docs[doc.Material] = doc;
            }
            Rebind();
            ActiveChanged?.Invoke();
        }

        static bool ConfirmQuit()
        {
            if (!AnyDirty) return true;
            int choice = EditorUtility.DisplayDialogComplex("Avi Tools", "Save your painting before quitting?", "Save", "Cancel", "Don't Save");
            if (choice == 1) return false;
            if (choice == 0) SaveAll();
            return true;
        }
    }

    /// <summary>File > Save Project (and anything else that saves assets) saves unsaved paint too.</summary>
    sealed class PaintSaveHook : AssetModificationProcessor
    {
        static string[] OnWillSaveAssets(string[] paths)
        {
            if (PaintSession.AnyDirty) EditorApplication.delayCall += PaintSession.SaveAll;
            return paths;
        }
    }
}
