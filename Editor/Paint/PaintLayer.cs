using System;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// How a layer is blended onto the ones below it. The first five are the original Avi Tools modes and keep their
    /// numbers (they are saved as numbers); the rest match the Avatar Painter (Avi Creator Essentials) so its layers
    /// look the same here.
    /// </summary>
    public enum LayerBlend
    {
        Normal, Multiply, Screen, Overlay, Add,
        SoftLight, HardLight, Darken, Lighten, ColorDodge, ColorBurn, Subtract, Difference,
        Hue, Saturation, Color, Luminosity,
        NormalCombine,   // Avatar Painter normal-map detail; shown as Normal here
    }

    /// <summary>
    /// What a layer holds. Avi Tools paints Paint layers; the others come from the Avatar Painter and are shown here
    /// (Fill and Image as their pixels, Adjustment not at all) but edited there. The numbers match the Avatar
    /// Painter's own layer kinds.
    /// </summary>
    public enum LayerSource { Paint, Fill, Image, Adjustment }

    public sealed class PaintLayer : IDisposable
    {
        /// <summary>Stays the same across saves and across both painters, so each can find its own layers again.</summary>
        public string id = Guid.NewGuid().ToString("N");
        public string name;
        public RenderTexture rt;
        public bool visible = true;
        public float opacity = 1f;
        public LayerBlend blend = LayerBlend.Normal;
        public LayerSource source = LayerSource.Paint;
        /// <summary>Optional layer mask from the Avatar Painter (white shows the layer).</summary>
        public RenderTexture mask;

        /// <summary>Only paint layers can be painted on here.</summary>
        public bool Editable => source == LayerSource.Paint;

        /// <summary>A short note for layers that are edited in the Avatar Painter, or null.</summary>
        public string SourceNote => source switch
        {
            LayerSource.Fill => "Fill layer",
            LayerSource.Image => "Image layer",
            LayerSource.Adjustment => "Adjustment layer",
            _ => null,
        };

        public void Dispose()
        {
            PaintEngine.Release(ref rt);
            PaintEngine.Release(ref mask);
        }
    }
}
