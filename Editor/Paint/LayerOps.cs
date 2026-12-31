using System;
using UnityEngine;

namespace AviTools
{
    /// <summary>Undoable layer edits. Each one changes the document, then records how to undo and redo itself.</summary>
    public static class LayerOps
    {
        static void Done(PaintDoc doc)
        {
            doc.Dirty = true;
            doc.NotifyChanged();
        }

        static void Record(PaintDoc doc, string name, Action undo, Action redo, Action dispose = null, object mergeKey = null)
        {
            PaintHistory.Push(new PaintHistory.Step
            {
                name = name,
                undo = () => { undo(); Done(doc); },
                redo = () => { redo(); Done(doc); },
                dispose = dispose,
            }, mergeKey, doc);
        }

        static void DisposeIfDetached(PaintDoc doc, PaintLayer layer)
        {
            if (!doc.Layers.Contains(layer)) layer.Dispose();
        }

        public static void Add(PaintDoc doc)
        {
            var layer = doc.NewLayer(doc.NextLayerName());
            int index = doc.ActiveIndex + 1;
            void Insert() { doc.Layers.Insert(index, layer); doc.ActiveIndex = index; }
            void Remove() { doc.Layers.Remove(layer); doc.ActiveIndex = index - 1; }
            Insert();
            Done(doc);
            Record(doc, "Add Layer", Remove, Insert, () => DisposeIfDetached(doc, layer));
        }

        public static void Duplicate(PaintDoc doc)
        {
            var src = doc.Active;
            if (!src.Editable || src.mask != null) { PaintDoc.LockedLayerNotice(src); return; }
            var layer = doc.NewLayer(src.name + " copy");
            PaintEngine.Copy(src.rt, layer.rt);
            layer.opacity = src.opacity;
            layer.blend = src.blend;
            layer.visible = src.visible;
            int index = doc.ActiveIndex + 1;
            void Insert() { doc.Layers.Insert(index, layer); doc.ActiveIndex = index; }
            void Remove() { doc.Layers.Remove(layer); doc.ActiveIndex = index - 1; }
            Insert();
            Done(doc);
            Record(doc, "Duplicate Layer", Remove, Insert, () => DisposeIfDetached(doc, layer));
        }

        public static void Delete(PaintDoc doc)
        {
            if (doc.Layers.Count <= 1) return;
            int index = doc.ActiveIndex;
            var layer = doc.Layers[index];
            void Remove() { doc.Layers.RemoveAt(index); doc.ActiveIndex = Mathf.Max(0, index - 1); }
            void Insert() { doc.Layers.Insert(index, layer); doc.ActiveIndex = index; }
            Remove();
            Done(doc);
            Record(doc, "Delete Layer", Insert, Remove, () => DisposeIfDetached(doc, layer));
        }

        /// <summary>Merges the active layer into the one below it.</summary>
        public static void MergeDown(PaintDoc doc)
        {
            int index = doc.ActiveIndex;
            if (index <= 0) return;
            var top = doc.Layers[index];
            var below = doc.Layers[index - 1];
            // Avatar Painter layers (fills, images, adjustments, masked layers) keep their own settings there.
            if (!top.Editable || top.mask != null) { PaintDoc.LockedLayerNotice(top); return; }
            if (!below.Editable || below.mask != null) { PaintDoc.LockedLayerNotice(below); return; }
            var before = PaintEngine.CopyRegion(below.rt, new RectInt(0, 0, doc.Width, doc.Height));
            if (top.visible)
            {
                var tmp = PaintEngine.NewColor(doc.Width, doc.Height, "merge");
                PaintEngine.CompositeLayer(below.rt, tmp, new PaintEngine.LayerBlendArgs { layer = top.rt, opacity = top.opacity, blend = top.blend });
                PaintEngine.Copy(tmp, below.rt);
                PaintEngine.Release(ref tmp);
            }
            var after = PaintEngine.CopyRegion(below.rt, new RectInt(0, 0, doc.Width, doc.Height));
            var full = new RectInt(0, 0, doc.Width, doc.Height);
            void Merge() { PaintEngine.PasteRegion(after, below.rt, full); doc.Layers.Remove(top); doc.ActiveIndex = index - 1; }
            void Split() { PaintEngine.PasteRegion(before, below.rt, full); doc.Layers.Insert(index, top); doc.ActiveIndex = index; }
            doc.Layers.Remove(top);
            doc.ActiveIndex = index - 1;
            Done(doc);
            Record(doc, "Merge Down", Split, Merge, () =>
            {
                PaintEngine.Release(ref before);
                PaintEngine.Release(ref after);
                DisposeIfDetached(doc, top);
            });
        }

        public static void Move(PaintDoc doc, int from, int to)
        {
            if (from == to || from < 0 || to < 0 || from >= doc.Layers.Count || to >= doc.Layers.Count) return;
            var layer = doc.Layers[from];
            void Do() { doc.Layers.RemoveAt(from); doc.Layers.Insert(to, layer); doc.ActiveIndex = to; }
            void Back() { doc.Layers.RemoveAt(to); doc.Layers.Insert(from, layer); doc.ActiveIndex = from; }
            Do();
            Done(doc);
            Record(doc, "Move Layer", Back, Do);
        }

        public static void SetVisible(PaintDoc doc, PaintLayer layer, bool visible)
        {
            if (layer.visible == visible) return;
            layer.visible = visible;
            Done(doc);
            Record(doc, visible ? "Show Layer" : "Hide Layer", () => layer.visible = !visible, () => layer.visible = visible);
        }

        public static void SetOpacity(PaintDoc doc, PaintLayer layer, float opacity)
        {
            float old = layer.opacity;
            if (Mathf.Approximately(old, opacity)) return;
            layer.opacity = opacity;
            Done(doc);
            Record(doc, "Layer Opacity", () => layer.opacity = old, () => layer.opacity = opacity, null, ("opacity", layer));
        }

        public static void SetBlend(PaintDoc doc, PaintLayer layer, LayerBlend blend)
        {
            var old = layer.blend;
            if (old == blend) return;
            layer.blend = blend;
            Done(doc);
            Record(doc, "Layer Blend Mode", () => layer.blend = old, () => layer.blend = blend);
        }

        public static void Rename(PaintDoc doc, PaintLayer layer, string name)
        {
            var old = layer.name;
            if (string.IsNullOrWhiteSpace(name) || old == name) return;
            layer.name = name;
            Done(doc);
            Record(doc, "Rename Layer", () => layer.name = old, () => layer.name = name);
        }
    }
}
