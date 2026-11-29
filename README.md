# Avi Tools

Scene view tools for VRChat avatar creation in Unity 2022.3.

## Install

Add the listing to the VRChat Creator Companion:

**https://rechoraccoon.github.io/avi-tools/index.json**

(or open https://rechoraccoon.github.io/avi-tools and press *Add to VRChat Creator Companion*), then add **Avi Tools** to your project.

## Tools

The tools appear in the Scene view Tools strip, after Move/Rotate/Scale. The side panel on the right shows the selected tool's options.

| Tool | Use |
| --- | --- |
| Paint | Paint on the avatar in the Scene view or in the Texture view. `[` / `]` change the brush size. |
| Fill | Click a mesh island to fill it with the current color. |
| Polygon select | Click or drag over mesh islands to select or deselect them. `L` selects the island under the cursor, `Shift+L` deselects it. Painting is limited to the selection. |
| Armature | Click a bone to rotate it. The pose stays when you switch tools. Blendshapes, undo/redo and reset pose are in the panel. |

### Texture view

- Scroll to zoom, middle/right mouse or Alt+left mouse to pan, `F` to fit.

### Saving

Painted textures are saved when you save the scene (Ctrl+S) or press the save button in the layers panel. Each material's texture is written to `Assets/Avi Tools/<Avatar>/<Material>.png`, with its layers kept beside it so painting can continue later. Unsaved work survives script reloads.

## License

GPL-3.0
