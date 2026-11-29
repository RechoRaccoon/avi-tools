using System.Collections.Generic;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Turns pointer input into paint: brush strokes on the model (3D) or the texture (2D), and island fills.
    /// A stroke can cross any number of materials; it becomes a single undo step.
    /// </summary>
    public static class Strokes
    {
        static readonly List<PaintDoc> s_Docs = new List<PaintDoc>();
        static readonly Dictionary<PaintDoc, List<(AvatarMesh, int)>> s_Parts = new Dictionary<PaintDoc, List<(AvatarMesh, int)>>();
        static readonly HashSet<long> s_Seen = new HashSet<long>();
        static readonly List<(Vector3 a, Vector3 b)> s_Seg = new List<(Vector3, Vector3)>(1);
        static readonly Dictionary<long, PaintDoc> s_DocOfPart = new Dictionary<long, PaintDoc>();
        static IReadOnlyList<AvatarMesh> s_Meshes;
        static RenderTexture s_Depth;
        static StrokeView s_View;
        static bool s_Active;
        static Vector3 s_Last;
        static bool s_HasLast;
        static PaintDoc s_Doc2D;
        static Vector2 s_Last2D;

        public static bool Active => s_Active;

        static float Radius => PaintSettings.Size * 0.5f;

        static PaintDoc Touch(PaintDoc doc)
        {
            if (doc == null || s_Docs.Contains(doc)) return doc;
            doc.BeginStroke(PaintSettings.Color, PaintSettings.Opacity, PaintSettings.Erase);
            s_Docs.Add(doc);
            return doc;
        }

        // ------------------------------------------------------------------ 3D

        public static void Begin3D(Camera cam)
        {
            Cancel();
            AvatarSession.Refresh();
            s_Meshes = AvatarSession.Meshes;
            PaintEngine.RenderDepth(cam, s_Meshes, ref s_Depth, out s_View);
            s_DocOfPart.Clear();
            s_Active = true;
            s_HasLast = false;
        }

        /// <summary>
        /// Adds a point the brush passed over (a surface hit). Consecutive points are joined, unless the pointer
        /// jumped across a gap in depth (from an arm to the body behind it), which would paint through the air between.
        /// </summary>
        public static void Point3D(Vector3 p)
        {
            if (!s_Active) return;
            bool join = s_HasLast && (p - s_Last).sqrMagnitude <= 4f * Radius * Radius;
            Segment3D(join ? s_Last : p, p);
            s_Last = p;
            s_HasLast = true;
        }

        /// <summary>The pointer left the model: the next point starts a new segment chain.</summary>
        public static void Lift() => s_HasLast = false;

        static void Segment3D(Vector3 a, Vector3 b)
        {
            float radius = Radius;
            var box = new Bounds((a + b) * 0.5f, Vector3.zero);
            box.Encapsulate(a);
            box.Encapsulate(b);
            box.Expand(radius * 2f);

            foreach (var list in s_Parts.Values) list.Clear();
            s_Seen.Clear();
            AvatarSession.Bvh.Query(box, (mi, tri) =>
            {
                var mesh = s_Meshes[mi];
                int sub = mesh.SubmeshOf(tri);
                long key = ((long)mi << 32) | (uint)sub;
                if (!s_Seen.Add(key)) return;
                if (!s_DocOfPart.TryGetValue(key, out var doc))
                    s_DocOfPart[key] = doc = PaintSession.Get(mesh.MaterialOf(sub));
                if (doc == null) return;
                if (!s_Parts.TryGetValue(doc, out var parts)) s_Parts[doc] = parts = new List<(AvatarMesh, int)>();
                parts.Add((mesh, sub));
            });

            s_Seg.Clear();
            s_Seg.Add((a, b));
            foreach (var kv in s_Parts)
            {
                if (kv.Value.Count == 0) continue;
                var doc = Touch(kv.Key);
                PaintEngine.Segments3D(doc.StrokeRaw, kv.Value, s_Seg, radius, PaintSettings.Hardness, s_View);
                doc.UpdateStroke();
            }
        }

        // ------------------------------------------------------------------ 2D (texture view)

        public static void Begin2D(PaintDoc doc, Vector2 uv)
        {
            Cancel();
            if (doc == null) return;
            s_Active = true;
            s_Doc2D = doc;
            Touch(doc);
            var p = new Vector2(uv.x * doc.Width, uv.y * doc.Height);
            s_Last2D = p;
            Draw2D(p, p);
        }

        public static void Point2D(Vector2 uv)
        {
            if (!s_Active || s_Doc2D == null) return;
            var p = new Vector2(uv.x * s_Doc2D.Width, uv.y * s_Doc2D.Height);
            Draw2D(s_Last2D, p);
            s_Last2D = p;
        }

        static void Draw2D(Vector2 a, Vector2 b)
        {
            float radius = Radius * s_Doc2D.TexelsPerMeter;
            PaintEngine.Segment2D(s_Doc2D.StrokeRaw, a, b, radius, PaintSettings.Hardness);
            s_Doc2D.UpdateStroke();
        }

        // ------------------------------------------------------------------ fill

        /// <summary>Fills the connected part under the hit with the brush color (only inside the polygon selection, if any).</summary>
        public static void FillIsland(MeshHit hit)
        {
            Cancel();
            var meshes = AvatarSession.Meshes;
            if (hit.mesh < 0 || hit.mesh >= meshes.Count) return;
            var mesh = meshes[hit.mesh];
            var islands = mesh.Islands;
            int id = islands[hit.triangle];
            s_Active = true;
            for (int s = 0; s < mesh.SubmeshCount; s++)
            {
                var doc = PaintSession.Get(mesh.MaterialOf(s));
                if (doc == null) continue;
                var subset = mesh.UVSubset(s, t => islands[t] == id);
                if (subset == null) continue;
                Touch(doc);
                PaintEngine.Solid(doc.StrokeRaw, subset, 0);
                Object.DestroyImmediate(subset);
                doc.UpdateStroke();
            }
            End("Fill");
        }

        // ------------------------------------------------------------------ finish

        public static void End(string name = "Paint")
        {
            if (!s_Active) return;
            s_Active = false;
            var steps = new List<PaintHistory.Step>();
            foreach (var doc in s_Docs)
            {
                var step = doc.EndStroke();
                if (step != null) steps.Add(step);
            }
            s_Docs.Clear();
            s_Doc2D = null;
            if (steps.Count == 0) return;
            PaintHistory.Push(PaintHistory.Combine(PaintSettings.Erase ? "Erase" : name, steps));
            if (!PaintSettings.Erase) PaintSettings.Remember(PaintSettings.Color);
        }

        public static void Cancel()
        {
            foreach (var doc in s_Docs) doc.CancelStroke();
            s_Docs.Clear();
            s_Doc2D = null;
            s_Active = false;
        }
    }
}
