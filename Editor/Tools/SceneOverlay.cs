using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// Shades the avatar in the Scene view: everything outside the polygon selection is dimmed while an Avi
    /// painting tool is active, and the part under the pointer is highlighted for the selection and fill tools.
    /// </summary>
    [InitializeOnLoad]
    public static class SceneOverlay
    {
        static Material s_Mat;
        static readonly List<Mesh> s_Dim = new List<Mesh>();
        static int s_DimSelVersion = -1, s_DimGeoVersion = -1;
        static Mesh s_Hover;
        static (AvatarMesh mesh, int island) s_HoverKey;
        static int s_HoverGeoVersion = -1;
        static readonly List<Vector3> s_Verts = new List<Vector3>();
        static readonly List<int> s_Idx = new List<int>();

        static readonly Color k_Dim = new Color(0.07f, 0.07f, 0.08f, 0.66f);
        static readonly Color k_HoverAdd = new Color(1f, 1f, 1f, 0.22f);
        static readonly Color k_HoverRemove = new Color(0f, 0f, 0f, 0.35f);

        /// <summary>Set by a tool each frame it wants a part highlighted; cleared with <see cref="ClearHover"/>.</summary>
        public static bool HoverRemoves;

        static SceneOverlay()
        {
            SceneView.duringSceneGui += OnSceneGUI;
            PolySelection.Changed += SceneView.RepaintAll;
        }

        static Material Mat
        {
            get
            {
                if (s_Mat == null) s_Mat = new Material(Shader.Find("Hidden/AviTools/Overlay")) { hideFlags = HideFlags.HideAndDontSave };
                return s_Mat;
            }
        }

        public static void SetHover(AvatarMesh mesh, int triangle)
        {
            int island = mesh.Islands[triangle];
            if (s_HoverKey.mesh == mesh && s_HoverKey.island == island && s_HoverGeoVersion == AvatarSession.GeometryVersion) return;
            s_HoverKey = (mesh, island);
            s_HoverGeoVersion = AvatarSession.GeometryVersion;
            var islands = mesh.Islands;
            Build(ref s_Hover, mesh, t => islands[t] == island);
            SceneView.RepaintAll();
        }

        public static void ClearHover()
        {
            if (s_HoverKey.mesh == null) return;
            s_HoverKey = default;
            SceneView.RepaintAll();
        }

        static bool ShowDim =>
            AviTool.IsActive<AviPaintTool>() || AviTool.IsActive<AviFillTool>() || AviTool.IsActive<AviPolygonTool>();

        static void OnSceneGUI(SceneView sv)
        {
            if (Event.current.type != EventType.Repaint || AvatarSession.Avatar == null) return;
            bool dim = ShowDim && PolySelection.HasSelection;
            bool hover = s_HoverKey.mesh != null && (AviTool.IsActive<AviPolygonTool>() || AviTool.IsActive<AviFillTool>());
            if (!dim && !hover) return;

            AvatarSession.Refresh();
            if (dim)
            {
                if (s_DimSelVersion != PolySelection.Version || s_DimGeoVersion != AvatarSession.GeometryVersion) RebuildDim();
                Mat.SetColor("_Color", k_Dim);
                Mat.SetPass(0);
                foreach (var m in s_Dim) Graphics.DrawMeshNow(m, Matrix4x4.identity);
            }
            if (hover && s_Hover != null)
            {
                if (s_HoverGeoVersion != AvatarSession.GeometryVersion)
                {
                    var key = s_HoverKey;
                    s_HoverKey = default;
                    if (key.mesh.Renderer != null) SetHover(key.mesh, System.Array.IndexOf(key.mesh.Islands, key.island));
                }
                Mat.SetColor("_Color", HoverRemoves ? k_HoverRemove : k_HoverAdd);
                Mat.SetPass(0);
                Graphics.DrawMeshNow(s_Hover, Matrix4x4.identity);
            }
        }

        static void RebuildDim()
        {
            s_DimSelVersion = PolySelection.Version;
            s_DimGeoVersion = AvatarSession.GeometryVersion;
            int used = 0;
            foreach (var mesh in AvatarSession.Meshes)
            {
                if (!mesh.Pickable) continue;
                var mask = PolySelection.MaskOf(mesh);
                if (used == s_Dim.Count) s_Dim.Add(null);
                var m = s_Dim[used];
                bool any = Build(ref m, mesh, t => mask == null || mask[t] == 0);
                s_Dim[used] = m;
                if (any) used++;
            }
            for (int i = s_Dim.Count - 1; i >= used; i--)
            {
                if (s_Dim[i] != null) Object.DestroyImmediate(s_Dim[i]);
                s_Dim.RemoveAt(i);
            }
        }

        /// <summary>Fills a mesh with the posed world-space triangles that pass the filter. False when none do.</summary>
        static bool Build(ref Mesh target, AvatarMesh mesh, System.Func<int, bool> include)
        {
            s_Idx.Clear();
            var tris = mesh.Triangles;
            for (int t = 0; t < mesh.TriangleCount; t++)
            {
                if (!include(t)) continue;
                s_Idx.Add(tris[t * 3]); s_Idx.Add(tris[t * 3 + 1]); s_Idx.Add(tris[t * 3 + 2]);
            }
            if (target == null) target = new Mesh { hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
            target.Clear();
            if (s_Idx.Count == 0) return false;
            s_Verts.Clear();
            s_Verts.AddRange(mesh.WorldVertices);
            target.SetVertices(s_Verts);
            target.SetTriangles(s_Idx, 0, true);
            return true;
        }
    }
}
