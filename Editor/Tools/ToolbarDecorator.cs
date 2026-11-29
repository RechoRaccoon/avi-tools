using UnityEditor;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// Groups the Avi buttons in the Scene view's Tools overlay: a small gap after Unity's transform tools, then
    /// Paint / Erase / Fill / Select Polygons / Armature as one strip. Unity rebuilds the strip on layout changes, so
    /// this re-applies itself whenever the buttons are recreated.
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
            var buttons = new VisualElement[AviToolContext.ToolTypes.Length];
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i] = strip.Q(AviToolContext.ToolTypes[i].Name);
                if (buttons[i] == null) return;
            }
            var first = buttons[0];
            var last = buttons[buttons.Length - 1];

            bool vertical = strip.resolvedStyle.flexDirection == FlexDirection.Column ||
                            strip.resolvedStyle.flexDirection == FlexDirection.ColumnReverse;
            bool upToDate = first.ClassListContains(k_Marker) && first.ClassListContains(k_Left) && last.ClassListContains(k_Right)
                            && (vertical ? first.style.marginTop.value.value == k_Gap : first.style.marginLeft.value.value == k_Gap)
                            && (vertical ? last.style.marginTop.value.value == 0f : last.style.marginLeft.value.value == 0f);
            if (upToDate) return;

            for (int i = 0; i < buttons.Length; i++)
            {
                Gap(buttons[i], vertical, i == 0 ? k_Gap : 0f);
                Shape(buttons[i], i == 0 ? k_Left : i == buttons.Length - 1 ? k_Right : k_Middle);
            }
            first.AddToClassList(k_Marker);

            // Unity's last transform button is now the end of its own group.
            int index = strip.IndexOf(first);
            if (index > 0)
            {
                var prev = strip[index - 1];
                if (prev.ClassListContains(k_Middle)) Shape(prev, k_Right);
                else if (prev.ClassListContains(k_Left)) Shape(prev, k_Alone);
            }
        }

        static void Gap(VisualElement e, bool vertical, float gap)
        {
            e.style.marginTop = vertical ? gap : 0f;
            e.style.marginLeft = vertical ? 0f : gap;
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
