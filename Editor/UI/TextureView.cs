using System.Collections.Generic;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// The selected material's texture, flat. Opens beside the Scene view with the paint tool. Paint here as well
    /// (same brush, same physical size); scroll to zoom, middle- or right-drag to pan, F to fit.
    /// </summary>
    public sealed class TextureView : EditorWindow
    {
        static bool s_AutoOpened;

        [SerializeField] float m_Zoom = 1f;
        [SerializeField] Vector2 m_Pan;

        PaintDoc m_WireDoc;
        int m_WireGeo = -1;
        RenderTexture m_Wire;
        Mesh m_Lines;
        RenderTexture m_Shade;
        PaintDoc m_ShadeDoc;
        int m_ShadeVersion = -1;
        bool m_Painting;
        Vector2 m_Mouse;

        /// <summary>
        /// Opens the view split beside the Scene view, unless the Scene view is maximized (then either view can be
        /// maximized on its own to focus on it).
        /// </summary>
        public static void OpenBesideScene()
        {
            if (!AviTool.PaintingActive || HasOpenInstances<TextureView>()) return;
            var scene = SceneView.lastActiveSceneView;
            if (scene == null || scene.maximized) return;
            EnsureMaterial();
            var w = CreateInstance<TextureView>();
            w.titleContent = new GUIContent("Texture", Icons.Paint);
            w.Show();
            if (!SplitDock.DockRight(w, scene))
            {
                var r = scene.position;
                w.position = new Rect(r.xMax - r.width * 0.4f, r.y, r.width * 0.4f, r.height);
            }
            s_AutoOpened = true;
            w.m_FreshFrames = 30;
            scene.Focus();
        }

        static bool s_WasMaximized;

        /// <summary>A painting tool picked while the Scene view was maximized gets its texture view once it is restored.</summary>
        [InitializeOnLoadMethod]
        static void WatchMaximize()
        {
            EditorApplication.update += () =>
            {
                var sv = SceneView.lastActiveSceneView;
                bool maximized = sv != null && sv.maximized;
                if (s_WasMaximized && !maximized && sv != null) EditorApplication.delayCall += OpenBesideScene;
                s_WasMaximized = maximized;
            };
        }

        /// <summary>Something to show from the start: the first material of the avatar when none is picked yet.</summary>
        static void EnsureMaterial()
        {
            if (PaintSession.ActiveMaterial != null || AvatarSession.Avatar == null) return;
            var mats = AvatarSession.Materials();
            if (mats.Count > 0) PaintSession.ActiveMaterial = mats[0];
        }

        int m_FreshFrames;

        void OnEnable()
        {
            wantsMouseMove = true;
            titleContent = new GUIContent("Texture", Icons.Paint);
            PaintSession.ActiveChanged += Repaint;
            PaintDoc.AnyChanged += OnDocChanged;
            PolySelection.Changed += Repaint;
            ToolManager.activeToolChanged += OnToolChanged;
            EditorApplication.update += Tick;
        }

        void OnDisable()
        {
            PaintSession.ActiveChanged -= Repaint;
            PaintDoc.AnyChanged -= OnDocChanged;
            PolySelection.Changed -= Repaint;
            ToolManager.activeToolChanged -= OnToolChanged;
            EditorApplication.update -= Tick;
            PaintEngine.Release(ref m_Wire);
            PaintEngine.Release(ref m_Shade);
            if (m_Lines != null) DestroyImmediate(m_Lines);
            if (m_Painting) Strokes.End();
        }

        void OnDocChanged(PaintDoc _) => Repaint();

        // Keeps the view live while painting in the Scene view, and for a moment after opening (the docked view
        // otherwise stays blank until the first event reaches it).
        void Tick()
        {
            if (m_FreshFrames > 0) { m_FreshFrames--; Repaint(); }
            else if (Strokes.Active) Repaint();
        }

        void OnToolChanged()
        {
            // Opened automatically with the paint tool: close again once painting is over.
            if (!s_AutoOpened) return;
            if (AviTool.PaintingActive) return;
            s_AutoOpened = false;
            Close();
        }

        Rect TextureRect(PaintDoc doc)
        {
            var area = new Rect(0, 0, position.width, position.height);
            float fit = Mathf.Min(area.width / doc.Width, area.height / doc.Height) * 0.96f;
            float scale = fit * m_Zoom;
            var size = new Vector2(doc.Width * scale, doc.Height * scale);
            return new Rect(area.center - size * 0.5f + m_Pan, size);
        }

        static Vector2 ToUV(Rect r, Vector2 p) => new Vector2((p.x - r.x) / r.width, 1f - (p.y - r.y) / r.height);

        void OnGUI()
        {
            var e = Event.current;
            var bg = EditorGUIUtility.isProSkin ? new Color(0.16f, 0.16f, 0.16f) : new Color(0.62f, 0.62f, 0.62f);
            if (e.type == EventType.Repaint) EditorGUI.DrawRect(new Rect(0, 0, position.width, position.height), bg);

            if (PaintSession.ActiveMaterial == null) EnsureMaterial();
            var doc = PaintSession.ActiveDoc;
            if (doc == null) return;
            var r = TextureRect(doc);

            if (e.type == EventType.Repaint)
            {
                EditorGUI.DrawTextureTransparent(r, doc.Display, ScaleMode.StretchToFill);
                var sel = Shade(doc);
                if (sel != null) GUI.DrawTexture(r, sel, ScaleMode.StretchToFill, true);
                var wire = Wire(doc);
                if (wire != null) GUI.DrawTexture(r, wire, ScaleMode.StretchToFill, true);
                if (Paintable && r.Contains(m_Mouse)) DrawCursor(doc, r);
            }

            HandleInput(doc, r, e);
        }

        static bool Paintable => ToolManager.activeToolType == typeof(AviPaintTool) || ToolManager.activeToolType == typeof(AviEraseTool);

        void HandleInput(PaintDoc doc, Rect r, Event e)
        {
            int id = GUIUtility.GetControlID(FocusType.Passive);
            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseMove:
                    m_Mouse = e.mousePosition;
                    Repaint();
                    break;

                case EventType.ScrollWheel:
                {
                    float old = m_Zoom;
                    m_Zoom = Mathf.Clamp(m_Zoom * (e.delta.y > 0 ? 1f / 1.15f : 1.15f), 0.25f, 32f);
                    // Zoom about the pointer.
                    var center = new Vector2(position.width, position.height) * 0.5f + m_Pan;
                    m_Pan += (e.mousePosition - center) * (1f - m_Zoom / old);
                    e.Use();
                    Repaint();
                    break;
                }

                case EventType.MouseDown:
                    if (e.button == 2 || e.button == 1 || (e.button == 0 && e.alt))
                    {
                        GUIUtility.hotControl = id;
                        e.Use();
                    }
                    else if (e.button == 0 && Paintable)
                    {
                        GUIUtility.hotControl = id;
                        m_Painting = true;
                        Strokes.Begin2D(doc, ToUV(r, e.mousePosition));
                        e.Use();
                    }
                    break;

                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id) break;
                    m_Mouse = e.mousePosition;
                    if (m_Painting) Strokes.Point2D(ToUV(r, e.mousePosition));
                    else m_Pan += e.delta;
                    e.Use();
                    Repaint();
                    break;

                case EventType.MouseUp:
                    if (GUIUtility.hotControl != id) break;
                    GUIUtility.hotControl = 0;
                    if (m_Painting) { m_Painting = false; Strokes.End(); }
                    e.Use();
                    break;

                case EventType.KeyDown:
                    if (e.keyCode == KeyCode.F) { m_Zoom = 1f; m_Pan = Vector2.zero; e.Use(); Repaint(); }
                    else if (AviPaintTool.BrushKeys(e)) { e.Use(); Repaint(); }
                    break;
            }
        }

        void DrawCursor(PaintDoc doc, Rect r)
        {
            float radius = PaintSettings.Size * 0.5f * doc.TexelsPerMeter * (r.width / doc.Width);
            var c = PaintSettings.Erase ? Color.white : PaintSettings.Color;
            Handles.color = new Color(0, 0, 0, 0.6f);
            Handles.DrawWireDisc(m_Mouse, Vector3.forward, radius + 1f);
            Handles.color = new Color(c.r, c.g, c.b, 1f);
            Handles.DrawWireDisc(m_Mouse, Vector3.forward, radius);
        }

        /// <summary>Darkens everything outside the polygon selection, like the Scene view does.</summary>
        Texture Shade(PaintDoc doc)
        {
            var sel = doc.Selection;
            if (sel == null) return null;
            if (m_ShadeDoc == doc && m_ShadeVersion == PolySelection.Version && m_Shade != null) return m_Shade;
            m_ShadeDoc = doc;
            m_ShadeVersion = PolySelection.Version;
            int w = Mathf.Min(doc.Width, 2048), h = Mathf.Min(doc.Height, 2048);
            if (m_Shade == null || m_Shade.width != w || m_Shade.height != h)
            {
                PaintEngine.Release(ref m_Shade);
                m_Shade = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { hideFlags = HideFlags.HideAndDontSave };
            }
            PaintEngine.SelectionShade(sel, m_Shade);
            return m_Shade;
        }

        /// <summary>The UV layout of the material, drawn once per material at up to 2048 px.</summary>
        Texture Wire(PaintDoc doc)
        {
            if (m_WireDoc == doc && m_WireGeo == AvatarSession.GeometryVersion && m_Wire != null) return m_Wire;
            m_WireDoc = doc;
            m_WireGeo = AvatarSession.GeometryVersion;

            var edges = new HashSet<long>();
            var verts = new List<Vector3>();
            var idx = new List<int>();
            foreach (var (mesh, s) in doc.Parts())
            {
                var tris = mesh.Triangles;
                for (int t = mesh.SubmeshStart(s), end = mesh.SubmeshEnd(s); t < end; t++)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        int a = tris[t * 3 + k], b = tris[t * 3 + (k + 1) % 3];
                        var ua = mesh.UV[a]; var ub = mesh.UV[b];
                        long ka = Key(ua), kb = Key(ub);
                        long key = ka < kb ? ka * 1000003L + kb : kb * 1000003L + ka;
                        if (!edges.Add(key)) continue;
                        idx.Add(verts.Count); verts.Add(ua);
                        idx.Add(verts.Count); verts.Add(ub);
                    }
                }
            }
            if (m_Lines == null) m_Lines = new Mesh { hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
            m_Lines.Clear();
            m_Lines.SetVertices(verts);
            m_Lines.SetIndices(idx, MeshTopology.Lines, 0, false);
            m_Lines.bounds = new Bounds(Vector3.zero, Vector3.one * 1e4f);

            int w = Mathf.Min(doc.Width, 2048), h = Mathf.Min(doc.Height, 2048);
            if (m_Wire == null || m_Wire.width != w || m_Wire.height != h)
            {
                PaintEngine.Release(ref m_Wire);
                m_Wire = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    hideFlags = HideFlags.HideAndDontSave, useMipMap = true, autoGenerateMips = true,
                };
            }
            PaintEngine.Clear(m_Wire, Color.clear);
            if (verts.Count > 0) PaintEngine.Wire(m_Wire, m_Lines, new Color(1f, 1f, 1f, 0.28f));
            return m_Wire;
        }

        static long Key(Vector2 uv) => ((long)Mathf.RoundToInt(uv.x * 65536f) << 24) ^ Mathf.RoundToInt(uv.y * 65536f);
    }
}
