using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Selected polygons of the avatar, per renderer. Lives in a hidden ScriptableObject so Unity's own Undo
    /// (Ctrl+Z, Edit > Undo History) covers every selection change. The panel's undo / redo buttons walk a history of
    /// their own that only holds selection steps and polygon edits (delete / hide).
    /// </summary>
    [InitializeOnLoad]
    public static class PolySelection
    {
        public sealed class Step
        {
            public Action undo, redo;
        }

        const int k_MaxSteps = 100;
        static PolySelectionState s_State;
        static int s_Version;
        static readonly List<Step> s_Undo = new List<Step>();
        static readonly List<Step> s_Redo = new List<Step>();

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
            AvatarSession.AvatarChanged += () =>
            {
                s_Undo.Clear();
                s_Redo.Clear();
                Bump();
            };
        }

        public static bool CanUndo => s_Undo.Count > 0;
        public static bool CanRedo => s_Redo.Count > 0;

        /// <summary>Adds an already-performed change to the panel's history.</summary>
        public static void PushStep(Step step)
        {
            s_Undo.Add(step);
            if (s_Undo.Count > k_MaxSteps) s_Undo.RemoveAt(0);
            s_Redo.Clear();
            Changed?.Invoke();
        }

        public static void UndoStep()
        {
            if (s_Undo.Count == 0) return;
            var step = s_Undo[s_Undo.Count - 1];
            s_Undo.RemoveAt(s_Undo.Count - 1);
            s_Redo.Add(step);
            step.undo?.Invoke();
            Bump();
        }

        public static void RedoStep()
        {
            if (s_Redo.Count == 0) return;
            var step = s_Redo[s_Redo.Count - 1];
            s_Redo.RemoveAt(s_Redo.Count - 1);
            s_Undo.Add(step);
            step.redo?.Invoke();
            Bump();
        }

        /// <summary>A copy of the whole selection, to go back to later with <see cref="Restore"/>.</summary>
        public static List<(Renderer renderer, byte[] mask)> Snapshot()
        {
            var s = Get();
            var list = new List<(Renderer, byte[])>();
            for (int i = 0; i < s.renderers.Count; i++)
                if (s.renderers[i] != null && s.masks[i] != null) list.Add((s.renderers[i], (byte[])s.masks[i].Clone()));
            return list;
        }

        public static void Restore(List<(Renderer renderer, byte[] mask)> snapshot, string name)
        {
            var s = Get();
            s.Pack();
            Undo.RegisterCompleteObjectUndo(s, name);
            s.renderers.Clear();
            s.masks.Clear();
            foreach (var (r, m) in snapshot)
            {
                s.renderers.Add(r);
                s.masks.Add((byte[])m.Clone());
            }
            Commit();
        }

        /// <summary>Runs a selection change as one step of both Unity's undo and the panel's history.</summary>
        static List<(Renderer, byte[])> s_GroupBefore;
        static string s_GroupName;

        /// <summary>Starts collecting selection changes (a drag across parts) into one panel history step.</summary>
        public static void BeginGroup()
        {
            s_GroupBefore = Snapshot();
            s_GroupName = null;
        }

        public static void EndGroup()
        {
            var before = s_GroupBefore;
            string name = s_GroupName;
            s_GroupBefore = null;
            if (before == null || name == null) return;
            var after = Snapshot();
            PushStep(new Step
            {
                undo = () => Restore(before, "Undo " + name),
                redo = () => Restore(after, "Redo " + name),
            });
        }

        static void Change(string name, Action change, bool push = true)
        {
            var before = Snapshot();
            Record(name);
            change();
            Commit();
            if (!push) return;
            if (s_GroupBefore != null) { s_GroupName ??= name; return; }
            var after = Snapshot();
            PushStep(new Step
            {
                undo = () => Restore(before, "Undo " + name),
                redo = () => Restore(after, "Redo " + name),
            });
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
            Change(select ? "Select Linked" : "Deselect Linked", () =>
            {
                var m = Writable(Get(), mesh);
                var islands = mesh.Islands;
                var hidden = PolygonEdit.HiddenNow(mesh);
                int id = islands[triangle];
                byte v = select ? (byte)1 : (byte)0;
                for (int t = 0; t < m.Length; t++)
                    if (islands[t] == id && (hidden == null || !hidden[t] || !select)) m[t] = v;
            });
        }

        /// <summary>Adds the given triangles of a mesh to the selection.</summary>
        public static void Add(AvatarMesh mesh, bool[] triangles, string name, bool record = true)
        {
            Change(name, () =>
            {
                var m = Writable(Get(), mesh);
                for (int t = 0; t < m.Length && t < triangles.Length; t++)
                    if (triangles[t]) m[t] = 1;
            }, record);
        }

        /// <summary>Takes the given triangles of a mesh out of the selection.</summary>
        public static void Remove(AvatarMesh mesh, bool[] triangles, string name)
        {
            if (MaskOf(mesh) == null) return;
            Change(name, () =>
            {
                var m = Writable(Get(), mesh);
                for (int t = 0; t < m.Length && t < triangles.Length; t++)
                    if (triangles[t]) m[t] = 0;
            });
        }

        /// <summary>Deselects every polygon the HiddenPolygons blendshape hides.</summary>
        public static void DropHidden()
        {
            Change("Hide Polygons", () =>
            {
                var s = Get();
                foreach (var mesh in AvatarSession.Meshes)
                {
                    var hidden = PolygonEdit.HiddenTriangles(mesh);
                    if (hidden == null || MaskOf(mesh) == null) continue;
                    var m = Writable(s, mesh);
                    for (int t = 0; t < m.Length; t++) if (hidden[t]) m[t] = 0;
                }
            }, false);
        }

        public static void Clear()
        {
            if (!HasSelection) return;
            Change("Deselect All", () =>
            {
                var s = Get();
                for (int i = 0; i < s.masks.Count; i++) s.masks[i] = null;
            });
        }

        /// <summary>Forgets the selection without a panel history step (after the selected polygons were edited away).</summary>
        public static void ClearSilently()
        {
            Record("Deselect All");
            var s = Get();
            for (int i = 0; i < s.masks.Count; i++) s.masks[i] = null;
            Commit();
        }

        public static void SelectAll()
        {
            Change("Select All", () =>
            {
                var s = Get();
                foreach (var mesh in AvatarSession.Meshes)
                {
                    if (!mesh.Pickable) continue;
                    var m = Writable(s, mesh);
                    var hidden = PolygonEdit.HiddenNow(mesh);
                    for (int t = 0; t < m.Length; t++) m[t] = (byte)(hidden != null && hidden[t] ? 0 : 1);
                }
            });
        }

        public static void Invert()
        {
            Change("Invert Selection", () =>
            {
                var s = Get();
                foreach (var mesh in AvatarSession.Meshes)
                {
                    if (!mesh.Pickable) continue;
                    var m = Writable(s, mesh);
                    var hidden = PolygonEdit.HiddenNow(mesh);
                    for (int t = 0; t < m.Length; t++) m[t] = (byte)(m[t] == 0 && (hidden == null || !hidden[t]) ? 1 : 0);
                }
            });
        }
    }
}
