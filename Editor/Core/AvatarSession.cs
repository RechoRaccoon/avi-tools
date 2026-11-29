using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// The avatar the Avi tools work on, and its meshes in the current pose. Geometry is re-baked lazily, only when
    /// a bone, blendshape or renderer actually moved, and the ray-cast tree only when something needs to hit-test.
    /// </summary>
    [InitializeOnLoad]
    public static class AvatarSession
    {
        static Transform s_Avatar;
        static readonly List<AvatarMesh> s_Meshes = new List<AvatarMesh>();
        static readonly Bvh s_Bvh = new Bvh();
        static bool s_ListDirty = true;
        static bool s_BvhDirty = true;
        static int s_GeometryVersion;

        /// <summary>Raised after the avatar changed (or was cleared).</summary>
        public static event Action AvatarChanged;
        /// <summary>Raised after the posed geometry was re-baked.</summary>
        public static event Action GeometryChanged;
        /// <summary>Raised when a renderer or mesh was added to, removed from or swapped on the avatar.</summary>
        public static event Action MeshesChanged;

        public static Transform Avatar => s_Avatar != null ? s_Avatar : null;
        public static int GeometryVersion => s_GeometryVersion;

        static AvatarSession()
        {
            EditorApplication.hierarchyChanged += MarkDirty;
            Undo.undoRedoPerformed += () => Rebake();   // may have swapped a mesh back, or put its vertices back
            AssemblyReloadEvents.beforeAssemblyReload += DisposeMeshes;
            EditorApplication.quitting += DisposeMeshes;
        }

        public static IReadOnlyList<AvatarMesh> Meshes
        {
            get
            {
                EnsureList();
                return s_Meshes;
            }
        }

        /// <summary>Re-reads the avatar's renderers and meshes the next time they are needed.</summary>
        public static void MarkDirty() => s_ListDirty = true;

        static readonly HashSet<Renderer> s_ToBake = new HashSet<Renderer>();
        static bool s_BakeAll;

        /// <summary>
        /// Like <see cref="MarkDirty"/>, and also re-bakes the renderer's mesh (every mesh when null) even though
        /// nothing moved: its vertices were edited in place.
        /// </summary>
        public static void Rebake(Renderer renderer = null)
        {
            s_ListDirty = true;
            if (renderer == null) s_BakeAll = true;
            else s_ToBake.Add(renderer);
        }

        /// <summary>Picks the avatar that contains <paramref name="t"/> (no-op when it is already the avatar).</summary>
        public static void SetAvatarFrom(Transform t)
        {
            var root = t != null ? FindAvatarRoot(t) : null;
            if (root == s_Avatar) return;
            s_Avatar = root;
            DisposeMeshes();
            s_ListDirty = true;
            AvatarChanged?.Invoke();
        }

        /// <summary>Uses the selected avatar, or the only avatar in the open scenes when nothing relevant is selected.</summary>
        public static void SetAvatarFromSelection()
        {
            var t = Selection.activeTransform;
            if (t != null) { SetAvatarFrom(t); return; }
            if (s_Avatar != null) return;
            Transform only = null;
            foreach (var animator in UnityEngine.Object.FindObjectsOfType<Animator>())
            {
                var root = FindAvatarRoot(animator.transform);
                if (root == only) continue;
                if (only != null) return; // more than one: let the user pick
                only = root;
            }
            if (only != null) SetAvatarFrom(only);
        }

        /// <summary>
        /// The avatar root: the object with a VRChat avatar descriptor (found by type name, so the SDK is optional),
        /// otherwise the top-most Animator, otherwise the hierarchy root.
        /// </summary>
        public static Transform FindAvatarRoot(Transform t)
        {
            Transform animatorRoot = null;
            var comps = new List<Component>();
            for (var p = t; p != null; p = p.parent)
            {
                p.GetComponents(comps);
                foreach (var c in comps)
                {
                    if (c == null) continue;
                    if (c.GetType().Name == "VRCAvatarDescriptor") return p;
                    if (c is Animator) animatorRoot = p;
                }
            }
            return animatorRoot != null ? animatorRoot : t.root;
        }

        static void EnsureList()
        {
            if (!s_ListDirty) return;
            s_ListDirty = false;

            bool changed = false;
            var old = new Dictionary<Renderer, AvatarMesh>();
            foreach (var m in s_Meshes)
                if (m.Renderer != null) old[m.Renderer] = m;
                else m.Dispose();
            s_Meshes.Clear();

            if (s_Avatar != null)
            {
                foreach (var r in s_Avatar.GetComponentsInChildren<Renderer>(true))
                {
                    Mesh mesh = r is SkinnedMeshRenderer smr ? smr.sharedMesh
                        : r is MeshRenderer && r.TryGetComponent(out MeshFilter mf) ? mf.sharedMesh : null;
                    if (mesh == null) continue;
                    if (old.TryGetValue(r, out var existing) && existing.SourceMesh == mesh)
                    {
                        old.Remove(r);
                        if (s_BakeAll || s_ToBake.Contains(r)) existing.Refresh(true);
                        s_Meshes.Add(existing);
                        continue;
                    }
                    var am = new AvatarMesh(r, mesh);
                    am.Refresh(true);
                    s_Meshes.Add(am);
                    changed = true;
                }
            }
            s_BakeAll = false;
            s_ToBake.Clear();
            if (old.Count > 0) changed = true;
            foreach (var m in old.Values) m.Dispose();
            s_BvhDirty = true;
            s_GeometryVersion++;
            GeometryChanged?.Invoke();
            if (changed) MeshesChanged?.Invoke();
        }

        /// <summary>Re-bakes moved meshes. Cheap when nothing moved. Returns true when anything changed.</summary>
        public static bool Refresh()
        {
            EnsureList();
            bool changed = false;
            foreach (var m in s_Meshes)
                if (m.Renderer != null && m.Refresh()) changed = true;
            if (!changed) return false;
            s_BvhDirty = true;
            s_GeometryVersion++;
            GeometryChanged?.Invoke();
            return true;
        }

        public static Bvh Bvh
        {
            get
            {
                Refresh();
                if (s_BvhDirty)
                {
                    s_Bvh.Build(s_Meshes);
                    s_BvhDirty = false;
                }
                return s_Bvh;
            }
        }

        public static bool Raycast(Ray ray, out MeshHit hit)
        {
            hit = default;
            return s_Avatar != null && Bvh.Raycast(ray, out hit);
        }

        /// <summary>Every distinct material on the avatar, in hierarchy order.</summary>
        public static List<Material> Materials()
        {
            var list = new List<Material>();
            var seen = new HashSet<Material>();
            foreach (var m in Meshes)
                for (int s = 0; s < m.SubmeshCount; s++)
                {
                    var mat = m.MaterialOf(s);
                    if (mat != null && seen.Add(mat)) list.Add(mat);
                }
            return list;
        }

        static void DisposeMeshes()
        {
            foreach (var m in s_Meshes) m.Dispose();
            s_Meshes.Clear();
            s_ListDirty = true;
            s_BvhDirty = true;
        }
    }
}
