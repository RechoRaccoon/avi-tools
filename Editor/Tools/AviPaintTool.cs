using UnityEngine;

namespace AviTools
{
    /// <summary>Paint straight onto the avatar in the Scene view.</summary>
    public sealed class AviPaintTool : AviBrushTool
    {
        protected override Texture2D Icon => Icons.Paint;
        protected override string Title => "Paint";
        protected override bool Erasing => false;
    }
}
