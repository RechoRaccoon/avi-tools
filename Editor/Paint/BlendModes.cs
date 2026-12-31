namespace AviTools
{
    /// <summary>
    /// Converts between Avi Tools' blend mode numbers (saved in layers.json, first five kept from older versions) and
    /// the Avatar Painter's (saved in its projects, and used by both paint shaders).
    /// </summary>
    public static class BlendModes
    {
        // Avatar Painter order: Normal, Multiply, Screen, Overlay, SoftLight, HardLight, Darken, Lighten, ColorDodge,
        // ColorBurn, Add, Subtract, Difference, Hue, Saturation, Color, Luminosity, NormalCombine.
        static readonly LayerBlend[] s_FromEssentials =
        {
            LayerBlend.Normal, LayerBlend.Multiply, LayerBlend.Screen, LayerBlend.Overlay, LayerBlend.SoftLight,
            LayerBlend.HardLight, LayerBlend.Darken, LayerBlend.Lighten, LayerBlend.ColorDodge, LayerBlend.ColorBurn,
            LayerBlend.Add, LayerBlend.Subtract, LayerBlend.Difference, LayerBlend.Hue, LayerBlend.Saturation,
            LayerBlend.Color, LayerBlend.Luminosity, LayerBlend.NormalCombine,
        };

        public static LayerBlend FromEssentials(int mode) =>
            mode >= 0 && mode < s_FromEssentials.Length ? s_FromEssentials[mode] : LayerBlend.Normal;

        public static int ToEssentials(LayerBlend blend)
        {
            for (int i = 0; i < s_FromEssentials.Length; i++)
                if (s_FromEssentials[i] == blend) return i;
            return 0;
        }

        /// <summary>A blend number read from an Avi Tools file, made safe for files written by a newer version.</summary>
        public static LayerBlend FromSaved(int value) =>
            value >= 0 && value <= (int)LayerBlend.NormalCombine ? (LayerBlend)value : LayerBlend.Normal;
    }
}
