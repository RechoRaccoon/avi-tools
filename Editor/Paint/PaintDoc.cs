using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// The painting of one material's main texture: a stack of layers, their live composite (shown on the avatar
    /// through a property block, so no asset changes until saving), and the masks that keep paint where it belongs.
    /// </summary>
    public sealed class PaintDoc : IDisposable
    {
        public Material Material { get; private set; }
        public readonly string TextureProperty;
        public readonly Texture Source;
        public readonly int Width, Height;
        public readonly List<PaintLayer> Layers = new List<PaintLayer>();

        public RenderTexture Display;     // composite shown on the avatar (mipmapped)
        public RenderTexture Cover;       // 1 inside this material's UV triangles
        public RenderTexture StrokeRaw;   // brush coverage of the stroke in progress
        RenderTexture m_Stroke;           // coverage after gutter fill and selection mask
        RenderTexture m_CompA, m_CompB, m_Spare;
        RenderTexture m_Sel, m_SelRaw;
        int m_SelVersion = -1;
        bool m_HasSel;

        int m_Active;
        public int ActiveIndex
        {
            get => Mathf.Clamp(m_Active, 0, Layers.Count - 1);
            set { m_Active = Mathf.Clamp(value, 0, Layers.Count - 1); Changed?.Invoke(); }
        }
        public PaintLayer Active => Layers[ActiveIndex];

        /// <summary>Unsaved changes.</summary>
        public bool Dirty;
        /// <summary>Raised when layers or pixels change.</summary>
        public event Action Changed;
        /// <summary>Raised when any document's layers or pixels change.</summary>
        public static event Action<PaintDoc> AnyChanged;

        // stroke state
        bool m_InStroke;
        PaintLayer m_StrokeLayer;
        Color m_StrokeColor;
        float m_StrokeOpacity;
        bool m_StrokeErase;

        float m_TexelsPerMeter = -1;

        public PaintDoc(Material material, string property, int width, int height, Texture source)
        {
            Material = material;
            TextureProperty = property;
            Source = source;
            Width = width;
            Height = height;

            string n = material.name;
            Display = PaintEngine.NewColor(width, height, n + " (Avi Tools)", mips: true);
            m_CompA = PaintEngine.NewColor(width, height, n + " comp A");
            m_CompB = PaintEngine.NewColor(width, height, n + " comp B");
            m_Spare = PaintEngine.NewColor(width, height, n + " spare");
            Cover = PaintEngine.NewMask(width, height, n + " cover");
            StrokeRaw = PaintEngine.NewMask(width, height, n + " stroke raw");
            m_Stroke = PaintEngine.NewMask(width, height, n + " stroke");
            RebuildCover();
        }

        /// <summary>Points the document at another material (an editable copy of the one it was opened from).</summary>
        internal void Retarget(Material material)
        {
            Material = material;
            RebuildCover();
        }

        /// <summary>Every (mesh, submesh) of the current avatar drawn with this material.</summary>
        public List<(AvatarMesh mesh, int submesh)> Parts()
        {
            var list = new List<(AvatarMesh, int)>();
            if (AvatarSession.Avatar == null) return list;
            foreach (var m in AvatarSession.Meshes)
                for (int s = 0; s < m.SubmeshCount; s++)
                    if (m.MaterialOf(s) == Material) list.Add((m, s));
            return list;
        }

        public void RebuildCover()
        {
            PaintEngine.Clear(Cover, Color.clear);
            foreach (var (mesh, s) in Parts()) PaintEngine.Solid(Cover, mesh.UVMesh, s);
            m_SelVersion = -1;
            m_TexelsPerMeter = -1;
        }

        /// <summary>Texels per world meter on the model, so 2D and 3D brushes are the same physical size.</summary>
        public float TexelsPerMeter
        {
            get
            {
                if (m_TexelsPerMeter > 0) return m_TexelsPerMeter;
                double uv = 0, world = 0;
                foreach (var (mesh, s) in Parts()) mesh.AccumulateDensity(s, ref uv, ref world);
                m_TexelsPerMeter = world > 1e-12 && uv > 1e-12 ? (float)Math.Sqrt(uv * Width * Height / world) : Width;
                return m_TexelsPerMeter;
            }
        }

        /// <summary>The polygon selection as a texture mask, or null when nothing is selected.</summary>
        public RenderTexture Selection
        {
            get
            {
                if (m_SelVersion == PolySelection.Version) return m_HasSel ? m_Sel : null;
                m_SelVersion = PolySelection.Version;
                m_HasSel = PolySelection.HasSelection;
                if (!m_HasSel) return null;
                if (m_Sel == null)
                {
                    m_Sel = PaintEngine.NewMask(Width, Height, Material.name + " selection");
                    m_SelRaw = PaintEngine.NewMask(Width, Height, Material.name + " selection raw");
                }
                PaintEngine.Clear(m_SelRaw, Color.clear);
                foreach (var (mesh, s) in Parts())
                {
                    var mask = PolySelection.MaskOf(mesh);
                    if (mask == null) continue;
                    var subset = mesh.UVSubset(s, t => mask[t] != 0);
                    if (subset == null) continue;
                    PaintEngine.Solid(m_SelRaw, subset, 0);
                    UnityEngine.Object.DestroyImmediate(subset);
                }
                PaintEngine.Dilate(m_SelRaw, m_Sel, Cover, null);
                return m_Sel;
            }
        }

        // ------------------------------------------------------------------ compositing

        public void Composite()
        {
            PaintEngine.Clear(m_CompA, Color.clear);
            var acc = m_CompA;
            var tmp = m_CompB;
            foreach (var layer in Layers)
            {
                // Adjustment layers from the Avatar Painter work on the pixels below them and are only drawn there.
                if (!layer.visible || layer.source == LayerSource.Adjustment) continue;
                bool stroke = m_InStroke && layer == m_StrokeLayer;
                PaintEngine.CompositeLayer(acc, tmp, Args(layer, stroke));
                (acc, tmp) = (tmp, acc);
            }
            PaintEngine.Copy(acc, Display);
        }

        PaintEngine.LayerBlendArgs Args(PaintLayer layer, bool withStroke) => new PaintEngine.LayerBlendArgs
        {
            layer = layer.rt,
            opacity = layer.opacity,
            blend = layer.blend,
            mask = layer.mask,
            stroke = withStroke ? m_Stroke : null,
            strokeColor = m_StrokeColor,
            strokeOpacity = m_StrokeOpacity,
            strokeMode = m_StrokeErase ? 2 : 1,
        };

        public void NotifyChanged()
        {
            Composite();
            Changed?.Invoke();
            AnyChanged?.Invoke(this);
        }

        // ------------------------------------------------------------------ strokes

        public bool InStroke => m_InStroke;

        public void BeginStroke(Color color, float opacity, bool erase)
        {
            if (!Active.Editable)
            {
                // Fill, image and adjustment layers come from the Avatar Painter and are edited there.
                m_InStroke = false;
                LockedLayerNotice(Active);
                return;
            }
            m_InStroke = true;
            m_StrokeLayer = Active;
            m_StrokeColor = color;
            m_StrokeOpacity = opacity;
            m_StrokeErase = erase;
            PaintEngine.Clear(StrokeRaw, Color.clear);
            PaintEngine.Clear(m_Stroke, Color.clear);
        }

        /// <summary>Call after drawing into <see cref="StrokeRaw"/>: refreshes the live result.</summary>
        public void UpdateStroke()
        {
            if (!m_InStroke) return;
            PaintEngine.Dilate(StrokeRaw, m_Stroke, Cover, Selection);
            Composite();
        }

        /// <summary>Merges the stroke into its layer. Returns the undo step, or null when nothing was painted.</summary>
        public PaintHistory.Step EndStroke()
        {
            if (!m_InStroke) return null;
            m_InStroke = false;
            var layer = m_StrokeLayer;
            m_StrokeLayer = null;
            var uv = layer != null && Layers.Contains(layer) ? PaintEngine.CoverageBounds(m_Stroke) : null;
            if (uv == null) { Composite(); return null; }

            var rect = PaintEngine.PixelRect(uv.Value, Width, Height, 1);
            if (rect.width <= 0 || rect.height <= 0) { Composite(); return null; }

            var before = PaintEngine.CopyRegion(layer.rt, rect);
            PaintEngine.ApplyStroke(layer.rt, m_Spare, Args(layer, true));
            (layer.rt, m_Spare) = (m_Spare, layer.rt);
            var after = PaintEngine.CopyRegion(layer.rt, rect);

            Dirty = true;
            NotifyChanged();
            return PaintHistory.PixelStep(this, layer, rect, before, after);
        }

        static double s_LastNotice;

        internal static void LockedLayerNotice(PaintLayer layer)
        {
            if (EditorApplication.timeSinceStartup - s_LastNotice < 2) return;
            s_LastNotice = EditorApplication.timeSinceStartup;
            string msg = $"\"{layer.name}\" ({(layer.SourceNote ?? "masked layer").ToLowerInvariant()}) comes from the Avatar Painter. " +
                         "Pick or add a paint layer, or change this one in Tools > Avi Creator Essentials > Avatar Painter.";
            if (SceneView.lastActiveSceneView != null) SceneView.lastActiveSceneView.ShowNotification(new GUIContent(msg), 3);
            else Debug.Log("Avi Tools: " + msg);
        }

        public void CancelStroke()
        {
            m_InStroke = false;
            m_StrokeLayer = null;
            Composite();
        }

        // ------------------------------------------------------------------ layers

        public PaintLayer NewLayer(string name)
        {
            var layer = new PaintLayer { name = name, rt = PaintEngine.NewColor(Width, Height, Material.name + " " + name) };
            PaintEngine.Clear(layer.rt, Color.clear);
            return layer;
        }

        public string NextLayerName()
        {
            for (int i = Layers.Count; ; i++)
            {
                string n = "Layer " + i;
                if (!Layers.Exists(l => l.name == n)) return n;
            }
        }

        public void Dispose()
        {
            foreach (var l in Layers) l.Dispose();
            Layers.Clear();
            PaintEngine.Release(ref Display);
            PaintEngine.Release(ref Cover);
            PaintEngine.Release(ref StrokeRaw);
            PaintEngine.Release(ref m_Stroke);
            PaintEngine.Release(ref m_CompA);
            PaintEngine.Release(ref m_CompB);
            PaintEngine.Release(ref m_Spare);
            PaintEngine.Release(ref m_Sel);
            PaintEngine.Release(ref m_SelRaw);
        }
    }
}
