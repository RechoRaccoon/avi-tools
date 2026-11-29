using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Docks a window beside another as a split (the way dragging a tab to a window's edge does). Unity has no public
    /// API for this, so it drives the editor's own drop logic by reflection and reports failure instead of throwing.
    /// </summary>
    static class SplitDock
    {
        const BindingFlags k_Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags k_Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        public static bool DockRight(EditorWindow window, EditorWindow nextTo)
        {
            try
            {
                var asm = typeof(EditorWindow).Assembly;
                var dockAreaType = asm.GetType("UnityEditor.DockArea");
                var splitType = asm.GetType("UnityEditor.SplitView");
                var viewType = asm.GetType("UnityEditor.View");
                var dropInfoType = asm.GetType("UnityEditor.DropInfo");
                var parentField = typeof(EditorWindow).GetField("m_Parent", k_Any);
                var viewParent = viewType?.GetProperty("parent", k_Any);
                var dragSource = dockAreaType?.GetField("s_OriginalDragSource", k_Static);
                var dragOver = splitType?.GetMethod("DragOver", k_Any, null, new[] { typeof(EditorWindow), typeof(Vector2) }, null);
                var performDrop = splitType?.GetMethod("PerformDrop", k_Any, null, new[] { typeof(EditorWindow), dropInfoType, typeof(Vector2) }, null);
                if (parentField == null || viewParent == null || dragSource == null || dragOver == null || performDrop == null) return false;

                var targetArea = parentField.GetValue(nextTo);
                var split = targetArea != null ? viewParent.GetValue(targetArea) : null;
                var sourceArea = parentField.GetValue(window);
                if (split == null || !splitType.IsInstanceOfType(split) || sourceArea == null || !dockAreaType.IsInstanceOfType(sourceArea)) return false;

                var r = nextTo.position;
                var point = new Vector2(r.xMax - 12f, r.center.y);
                dragSource.SetValue(null, sourceArea);
                var drop = dragOver.Invoke(split, new object[] { window, point });
                if (drop == null || dropInfoType.GetField("userData")?.GetValue(drop) == null) return false;
                performDrop.Invoke(split, new[] { window, drop, point });
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("Avi Tools: couldn't dock the texture view, it opens as a floating window instead.\n" + e.Message);
                return false;
            }
        }
    }
}
