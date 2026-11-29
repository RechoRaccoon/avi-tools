using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Undo for painting, woven into Unity's own undo stack: Ctrl+Z / Ctrl+Y and Edit > Undo History work as usual.
    /// Pixel steps keep only the rectangle a stroke touched, on the GPU, so history stays small and instant.
    /// </summary>
    [InitializeOnLoad]
    public static class PaintHistory
    {
        public sealed class Step
        {
            public string name;
            public Action undo, redo, dispose;
            public long bytes;
            internal int serial;
            internal object mergeKey;
            internal double time;
            internal readonly HashSet<PaintDoc> docs = new HashSet<PaintDoc>();
        }

        const long k_Budget = 768L * 1024 * 1024;
        static readonly List<Step> s_Steps = new List<Step>();
        static int s_Applied;        // number of steps in s_Steps currently applied
        static int s_BaseSerial;     // serial of the newest step that was trimmed away
        static int s_NextSerial = 1;
        static PaintHistoryProxy s_Proxy;

        /// <summary>Raised when a step is added, undone or redone.</summary>
        public static event Action Changed;

        static PaintHistory()
        {
            Undo.undoRedoPerformed += Sync;
        }

        public static bool CanUndo
        {
            get
            {
                for (int i = s_Applied - 1; i >= 0; i--) if (s_Steps[i].undo != null) return true;
                return false;
            }
        }

        public static bool CanRedo
        {
            get
            {
                for (int i = s_Applied; i < s_Steps.Count; i++) if (s_Steps[i].redo != null) return true;
                return false;
            }
        }

        /// <summary>
        /// Steps painting back one step, whatever else is on Unity's undo stack. The jump is itself recorded on that
        /// stack, so Ctrl+Z afterwards brings the step back.
        /// </summary>
        public static void UndoStep()
        {
            Strokes.End();
            while (s_Applied > 0)
            {
                var step = s_Steps[--s_Applied];
                if (step.undo == null) continue;   // emptied by a discarded document
                SafeRun(step.undo);
                break;
            }
            MoveProxy("Undo " + Name());
        }

        public static void RedoStep()
        {
            Strokes.End();
            while (s_Applied < s_Steps.Count)
            {
                var step = s_Steps[s_Applied++];
                if (step.redo == null) continue;
                SafeRun(step.redo);
                break;
            }
            MoveProxy("Redo " + Name());
        }

        static string Name() => s_Applied > 0 && s_Applied <= s_Steps.Count ? s_Steps[s_Applied - 1].name ?? "Paint" : "Paint";

        static void MoveProxy(string name)
        {
            if (Proxy.step != AppliedSerial)
            {
                Undo.RecordObject(Proxy, name);
                Proxy.step = AppliedSerial;
            }
            Changed?.Invoke();
        }

        static PaintHistoryProxy Proxy
        {
            get
            {
                if (s_Proxy == null)
                {
                    s_Proxy = ScriptableObject.CreateInstance<PaintHistoryProxy>();
                    s_Proxy.hideFlags = HideFlags.HideAndDontSave;
                }
                return s_Proxy;
            }
        }

        static int AppliedSerial => s_Applied > 0 ? s_Steps[s_Applied - 1].serial : s_BaseSerial;

        public static Step PixelStep(PaintDoc doc, PaintLayer layer, RectInt rect, RenderTexture before, RenderTexture after)
        {
            var step = new Step
            {
                undo = () => { PaintEngine.PasteRegion(before, layer.rt, rect); doc.Dirty = true; doc.NotifyChanged(); },
                redo = () => { PaintEngine.PasteRegion(after, layer.rt, rect); doc.Dirty = true; doc.NotifyChanged(); },
                dispose = () => { PaintEngine.Release(ref before); PaintEngine.Release(ref after); },
                bytes = (long)rect.width * rect.height * 8,
            };
            step.docs.Add(doc);
            return step;
        }

        /// <summary>Several steps undone and redone together (a stroke across several materials).</summary>
        public static Step Combine(string name, List<Step> parts)
        {
            if (parts.Count == 1) { parts[0].name = name; return parts[0]; }
            var step = new Step
            {
                name = name,
                undo = () => { for (int i = parts.Count - 1; i >= 0; i--) parts[i].undo(); },
                redo = () => { foreach (var p in parts) p.redo(); },
                dispose = () => { foreach (var p in parts) p.dispose?.Invoke(); },
            };
            foreach (var p in parts) { step.bytes += p.bytes; step.docs.UnionWith(p.docs); }
            return step;
        }

        /// <summary>
        /// Adds an already-performed change. Steps with the same <paramref name="mergeKey"/> pushed within a second
        /// (slider drags) fold into one.
        /// </summary>
        public static void Push(Step step, object mergeKey = null, PaintDoc doc = null)
        {
            if (step == null) return;
            if (doc != null) step.docs.Add(doc);
            double now = EditorApplication.timeSinceStartup;

            // Anything undone is gone once something new happens.
            for (int i = s_Steps.Count - 1; i >= s_Applied; i--) { s_Steps[i].dispose?.Invoke(); s_Steps.RemoveAt(i); }

            if (mergeKey != null && s_Applied > 0)
            {
                var top = s_Steps[s_Applied - 1];
                if (Equals(top.mergeKey, mergeKey) && now - top.time < 1.0 && top.serial == Proxy.step)
                {
                    top.redo = step.redo;
                    top.time = now;
                    step.dispose?.Invoke();
                    return;
                }
            }

            step.serial = s_NextSerial++;
            step.mergeKey = mergeKey;
            step.time = now;
            s_Steps.Add(step);
            s_Applied = s_Steps.Count;

            Undo.RecordObject(Proxy, step.name ?? "Paint");
            Proxy.step = step.serial;

            Trim();
            Changed?.Invoke();
        }

        static void Trim()
        {
            long total = 0;
            foreach (var s in s_Steps) total += s.bytes;
            while (total > k_Budget && s_Steps.Count > 1)
            {
                var old = s_Steps[0];
                total -= old.bytes;
                old.dispose?.Invoke();
                s_BaseSerial = old.serial;
                s_Steps.RemoveAt(0);
                s_Applied = Math.Max(0, s_Applied - 1);
            }
        }

        static void Sync()
        {
            if (s_Proxy == null) return;
            int target = s_Proxy.step;
            while (s_Applied > 0 && AppliedSerial > target)
            {
                s_Applied--;
                SafeRun(s_Steps[s_Applied].undo);
            }
            while (s_Applied < s_Steps.Count && s_Steps[s_Applied].serial <= target)
            {
                SafeRun(s_Steps[s_Applied].redo);
                s_Applied++;
            }
            Changed?.Invoke();
        }

        static void SafeRun(Action a)
        {
            try { a?.Invoke(); }
            catch (Exception e) { Debug.LogException(e); }
        }

        /// <summary>Forgets every step that touches the document (when it is discarded).</summary>
        public static void Forget(PaintDoc doc)
        {
            for (int i = s_Steps.Count - 1; i >= 0; i--)
            {
                if (!s_Steps[i].docs.Contains(doc)) continue;
                s_Steps[i].dispose?.Invoke();
                s_Steps[i].undo = s_Steps[i].redo = null;
                s_Steps[i].dispose = null;
                s_Steps[i].bytes = 0;
            }
            Changed?.Invoke();
        }
    }
}
