using UnityEditor;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// Groups the Avi buttons in the Scene view's Tools overlay: a small gap after Unity's transform tools, then
    /// Paint / Fill / Select Polygons as one strip, another gap, then Armature on its own. Unity rebuilds the strip on
    /// layout changes, so this re-applies itself whenever the buttons are recreated.
    /// </summary>
    [InitializeOnLoad]
    static class ToolbarDecorator
    {
        const float k_Gap = 6f;
        const string k_Strip = "unity-editor-toolbar__button-strip-element";
        const string k_Left = k_Strip + "--left", k_Middle = k_Strip + "--middle", k_Right = k_Strip + "--right", k_Alone = k_Strip + "--alone";
        const string k_Marker = "avi-tools-decorated";

        static double s_Next;

        static ToolbarDecorator()
        {
            EditorApplication.update += Tick;
        }

        static void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < s_Next) return;
            s_Next = now + 0.3;
            foreach (SceneView sv in SceneView.sceneViews)
            {
                var root = sv.rootVisualElement?.panel?.visualTree;
                if (root != null) Decorate(root);
            }
        }

        static void Decorate(VisualElement root)
        {
            var paint = root.Q(nameof(AviPaintTool));
            if (paint == null) return;
            var strip = paint.parent;
            var fill = strip.Q(nameof(AviFillTool));
            var poly = strip.Q(nameof(AviPolygonTool));
            var bone = strip.Q(nameof(AviArmatureTool));
            if (fill == null || poly == null || bone == null) return;

            bool vertical = strip.resolvedStyle.flexDirection == FlexDirection.Column ||
                            strip.resolvedStyle.flexDirection == FlexDirection.ColumnReverse;
            bool upToDate = paint.ClassListContains(k_Marker) && paint.ClassListContains(k_Left) && bone.ClassListContains(k_Alone)
                            && (vertical ? paint.style.marginTop.value.value == k_Gap : paint.style.marginLeft.value.value == k_Gap);
            if (upToDate) return;

            Gap(paint, vertical);
            Gap(bone, vertical);
            Shape(paint, k_Left);
            Shape(fill, k_Middle);
            Shape(poly, k_Right);
            Shape(bone, k_Alone);
            paint.AddToClassList(k_Marker);

            // Unity's last transform button is now the end of its own group.
            int index = strip.IndexOf(paint);
            if (index > 0)
            {
                var prev = strip[index - 1];
                if (prev.ClassListContains(k_Middle)) Shape(prev, k_Right);
                else if (prev.ClassListContains(k_Left)) Shape(prev, k_Alone);
            }
        }

        static void Gap(VisualElement e, bool vertical)
        {
            e.style.marginTop = vertical ? k_Gap : 0f;
            e.style.marginLeft = vertical ? 0f : k_Gap;
        }

        static void Shape(VisualElement e, string cls)
        {
            e.RemoveFromClassList(k_Left);
            e.RemoveFromClassList(k_Middle);
            e.RemoveFromClassList(k_Right);
            e.RemoveFromClassList(k_Alone);
            e.AddToClassList(cls);
        }
    }
}
