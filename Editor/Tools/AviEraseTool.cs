using UnityEngine;

namespace AviTools
{
    /// <summary>Erase paint from the active layer, straight on the avatar in the Scene view.</summary>
    public sealed class AviEraseTool : AviBrushTool
    {
        protected override Texture2D Icon => Icons.Eraser;
        protected override string Title => "Erase";
        protected override bool Erasing => true;
    }
}
