using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Selected polygons of the avatar, per renderer. Lives in a hidden ScriptableObject so Unity's own Undo
    /// (Ctrl+Z, Edit > Undo History) covers every selection change.
    /// </summary>
    [InitializeOnLoad]
    public static class PolySelection
    {
        static PolySelectionState s_State;
        static int s_Version;

        public static event Action Changed;
        public static int Version => s_Version;

        static PolySelection()
        {
            Undo.undoRedoPerformed += () =>
            {
                if (s_State == null) return;
                s_State.Unpack();
                Bump();
            };
            AvatarSession.AvatarChanged += Bump;
        }

        static PolySelectionState Get()
        {
            if (s_State != null) return s_State;
            s_State = ScriptableObject.CreateInstance<PolySelectionState>();
            s_State.hideFlags = HideFlags.HideAndDontSave;
            return s_State;
        }

        static void Bump()
        {
            s_Version++;
            Changed?.Invoke();
        }

        /// <summary>Selection bits of a mesh (1 = selected), or null when nothing of it is selected.</summary>
        public static byte[] MaskOf(AvatarMesh mesh)
        {
            var s = Get();
            int i = s.renderers.IndexOf(mesh.Renderer);
            if (i < 0) return null;
            var m = s.masks[i];
            return m != null && m.Length == mesh.TriangleCount ? m : null;
        }

        /// <summary>True when any polygon of the current avatar is selected.</summary>
        public static bool HasSelection
        {
            get
            {
                if (AvatarSession.Avatar == null) return false;
                foreach (var m in AvatarSession.Meshes)
                {
                    var mask = MaskOf(m);
                    if (mask == null) continue;
                    foreach (var b in mask) if (b != 0) return true;
                }
                return false;
            }
        }

        public static bool IsSelected(AvatarMesh mesh, int triangle)
        {
            var m = MaskOf(mesh);
            return m != null && m[triangle] != 0;
        }

        static byte[] Writable(PolySelectionState s, AvatarMesh mesh)
        {
            int i = s.renderers.IndexOf(mesh.Renderer);
            if (i < 0)
            {
                s.renderers.Add(mesh.Renderer);
                s.masks.Add(null);
                i = s.renderers.Count - 1;
            }
            var m = s.masks[i];
            if (m == null || m.Length != mesh.TriangleCount) s.masks[i] = m = new byte[mesh.TriangleCount];
            else s.masks[i] = m = (byte[])m.Clone(); // never mutate an array Undo may still hold
            return m;
        }

        static void Record(string name)
        {
            var s = Get();
            s.Pack();
            Undo.RegisterCompleteObjectUndo(s, name);
        }

        static void Commit()
        {
            Get().Pack();
            Bump();
        }

        /// <summary>Selects (or deselects) the connected part containing the triangle.</summary>
        public static void SetIsland(AvatarMesh mesh, int triangle, bool select)
        {
            Record(select ? "Select Linked" : "Deselect Linked");
            var s = Get();
            var m = Writable(s, mesh);
            var islands = mesh.Islands;
            int id = islands[triangle];
            byte v = select ? (byte)1 : (byte)0;
            for (int t = 0; t < m.Length; t++)
                if (islands[t] == id) m[t] = v;
            Commit();
        }

        public static void Clear()
        {
            if (!HasSelection) return;
            Record("Deselect All");
            var s = Get();
            for (int i = 0; i < s.masks.Count; i++) s.masks[i] = null;
            Commit();
        }

        public static void SelectAll()
        {
            Record("Select All");
            var s = Get();
            foreach (var mesh in AvatarSession.Meshes)
            {
                var m = Writable(s, mesh);
                for (int t = 0; t < m.Length; t++) m[t] = 1;
            }
            Commit();
        }

        public static void Invert()
        {
            Record("Invert Selection");
            var s = Get();
            foreach (var mesh in AvatarSession.Meshes)
            {
                if (!mesh.Pickable) continue;
                var m = Writable(s, mesh);
                for (int t = 0; t < m.Length; t++) m[t] = (byte)(m[t] == 0 ? 1 : 0);
            }
            Commit();
        }
    }
}
