using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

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
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.wantsToQuit += ConfirmQuit;
            EditorSceneManager.sceneSaved += _ => SaveAll();
            EditorApplication.delayCall += Restore;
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
            s_Block ??= new MaterialPropertyBlock();
            foreach (var (r, i) in s_Bound)
            {
                if (r == null) continue;
                s_Block.Clear();
                r.SetPropertyBlock(s_Block, i);
            }
            s_Bound.Clear();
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

        public static void SaveAll()
        {
            string avatarName = AvatarSession.Avatar != null ? AvatarSession.Avatar.name : "Avatar";
            foreach (var doc in s_Docs.Values)
                if (doc.Dirty) ProjectIO.Save(doc, avatarName);
            ActiveChanged?.Invoke();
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

        static void BeforeReload()
        {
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
}
