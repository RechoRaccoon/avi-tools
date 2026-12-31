using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>Camera data a 3D stroke needs: where the brush projects from and what the camera can see.</summary>
    public struct StrokeView
    {
        public Vector3 camPos;
        public Vector3 camFwd;
        public bool ortho;
        public Matrix4x4 view;
        public Matrix4x4 viewProj;   // GL convention
        public float pixelAngle;     // world size of one pixel at distance 1 (perspective) or absolute (ortho)
        public RenderTexture depth;
    }

    /// <summary>All GPU work of the painter. Stateless apart from cached resources.</summary>
    public static class PaintEngine
    {
        public const int PassSeg3D = 0, PassSeg2D = 1, PassSolid = 2, PassDilate = 3, PassComposite = 4, PassApply = 5,
            PassCopy = 6, PassSource = 7, PassDepth = 8, PassCopyRegion = 9, PassPasteRegion = 10, PassWire = 11, PassSelDim = 12, PassReduce = 13, PassWireShow = 14;

        public const int MaxSegments = 16;

        static Material s_Mat;
        static Mesh s_Quad;
        static CommandBuffer s_Cmd;
        static MaterialPropertyBlock s_Props;
        static readonly Vector4[] s_SegA = new Vector4[MaxSegments];
        static readonly Vector4[] s_SegB = new Vector4[MaxSegments];

        static class Id
        {
            public static readonly int MainTex = Shader.PropertyToID("_MainTex");
            public static readonly int Linear = Shader.PropertyToID("_AviLinear");
            public static readonly int SegA = Shader.PropertyToID("_SegA");
            public static readonly int SegB = Shader.PropertyToID("_SegB");
            public static readonly int SegCount = Shader.PropertyToID("_SegCount");
            public static readonly int Radius = Shader.PropertyToID("_Radius");
            public static readonly int Hardness = Shader.PropertyToID("_Hardness");
            public static readonly int CamPos = Shader.PropertyToID("_CamPos");
            public static readonly int CamFwd = Shader.PropertyToID("_CamFwd");
            public static readonly int Ortho = Shader.PropertyToID("_Ortho");
            public static readonly int DepthVP = Shader.PropertyToID("_DepthVP");
            public static readonly int DepthV = Shader.PropertyToID("_DepthV");
            public static readonly int DepthTex = Shader.PropertyToID("_DepthTex");
            public static readonly int PixelAngle = Shader.PropertyToID("_PixelAngle");
            public static readonly int Block = Shader.PropertyToID("_Block");
            public static readonly int Rect = Shader.PropertyToID("_Rect");
            public static readonly int Seg2D = Shader.PropertyToID("_Seg2D");
            public static readonly int TexSize = Shader.PropertyToID("_TexSize");
            public static readonly int Color = Shader.PropertyToID("_Color");
            public static readonly int CoverTex = Shader.PropertyToID("_CoverTex");
            public static readonly int SelTex = Shader.PropertyToID("_SelTex");
            public static readonly int UseSel = Shader.PropertyToID("_UseSel");
            public static readonly int LayerTex = Shader.PropertyToID("_LayerTex");
            public static readonly int StrokeTex = Shader.PropertyToID("_StrokeTex");
            public static readonly int StrokeColor = Shader.PropertyToID("_StrokeColor");
            public static readonly int StrokeOpacity = Shader.PropertyToID("_StrokeOpacity");
            public static readonly int StrokeMode = Shader.PropertyToID("_StrokeMode");
            public static readonly int Opacity = Shader.PropertyToID("_Opacity");
            public static readonly int Mode = Shader.PropertyToID("_Mode");
            public static readonly int LayerMaskTex = Shader.PropertyToID("_LayerMaskTex");
            public static readonly int UseLayerMask = Shader.PropertyToID("_UseLayerMask");
            public static readonly int SrcIsData = Shader.PropertyToID("_SrcIsData");
        }

        public static Material Mat
        {
            get
            {
                if (s_Mat != null) return s_Mat;
                var shader = Shader.Find("Hidden/AviTools/Paint");
                s_Mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                return s_Mat;
            }
        }

        static CommandBuffer Cmd
        {
            get
            {
                if (s_Cmd == null) s_Cmd = new CommandBuffer { name = "Avi Tools Paint" };
                s_Cmd.Clear();
                return s_Cmd;
            }
        }

        static MaterialPropertyBlock Props
        {
            get
            {
                if (s_Props == null) s_Props = new MaterialPropertyBlock();
                s_Props.Clear();
                return s_Props;
            }
        }

        static Mesh Quad
        {
            get
            {
                if (s_Quad != null) return s_Quad;
                s_Quad = new Mesh { hideFlags = HideFlags.HideAndDontSave, name = "Avi Tools Quad" };
                s_Quad.vertices = new[] { new Vector3(0, 0), new Vector3(1, 0), new Vector3(1, 1), new Vector3(0, 1) };
                s_Quad.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                s_Quad.bounds = new Bounds(Vector3.zero, Vector3.one * 1e4f);
                return s_Quad;
            }
        }

        public static bool LinearProject => QualitySettings.activeColorSpace == ColorSpace.Linear;

        static void Globals() => Shader.SetGlobalFloat(Id.Linear, LinearProject ? 1f : 0f);

        // ------------------------------------------------------------------ render textures

        public static RenderTexture NewColor(int w, int h, string name, bool mips = false)
        {
            var desc = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGB32, 0)
            {
                sRGB = true,
                useMipMap = mips,
                autoGenerateMips = mips,
                msaaSamples = 1,
            };
            var rt = new RenderTexture(desc) { name = name, hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Repeat };
            if (mips) rt.anisoLevel = 4;
            rt.Create();
            return rt;
        }

        public static RenderTexture NewMask(int w, int h, string name)
        {
            var format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.R8) ? RenderTextureFormat.R8 : RenderTextureFormat.ARGB32;
            var rt = new RenderTexture(new RenderTextureDescriptor(w, h, format, 0) { sRGB = false, msaaSamples = 1 })
            {
                name = name, hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
            };
            rt.Create();
            return rt;
        }

        public static void Release(ref RenderTexture rt)
        {
            if (rt == null) return;
            rt.Release();
            Object.DestroyImmediate(rt);
            rt = null;
        }

        public static void Clear(RenderTexture rt, Color c)
        {
            var cmd = Cmd;
            cmd.SetRenderTarget(rt);
            cmd.ClearRenderTarget(false, true, c);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        // ------------------------------------------------------------------ full-screen passes

        static void Blit(Texture src, RenderTexture dst, int pass)
        {
            Globals();
            Graphics.Blit(src, dst, Mat, pass);
        }

        public static void Copy(Texture src, RenderTexture dst) => Blit(src, dst, PassCopy);

        /// <summary>Copies any texture into a color layer, decoding it the way the material sees it.</summary>
        public static void FromSource(Texture src, RenderTexture dst)
        {
            bool srgb = GraphicsFormatUtility.IsSRGBFormat(src.graphicsFormat);
            Mat.SetFloat(Id.SrcIsData, LinearProject && !srgb ? 1f : 0f);
            Blit(src, dst, PassSource);
        }

        public static void Dilate(RenderTexture raw, RenderTexture dst, RenderTexture cover, RenderTexture sel)
        {
            Mat.SetTexture(Id.CoverTex, cover);
            Mat.SetTexture(Id.SelTex, sel != null ? sel : (Texture)Texture2D.whiteTexture);
            Mat.SetFloat(Id.UseSel, sel != null ? 1f : 0f);
            Blit(raw, dst, PassDilate);
        }

        public struct LayerBlendArgs
        {
            public RenderTexture layer;
            public float opacity;
            public LayerBlend blend;
            public RenderTexture mask;      // optional layer mask (white shows the layer)
            public RenderTexture stroke;
            public Color strokeColor;
            public float strokeOpacity;
            public int strokeMode;   // 0 none, 1 paint, 2 erase
        }

        static void SetLayerArgs(in LayerBlendArgs a)
        {
            var m = Mat;
            m.SetTexture(Id.LayerTex, a.layer);
            m.SetFloat(Id.Opacity, a.opacity);
            m.SetFloat(Id.Mode, BlendShaderMode(a.blend));
            m.SetTexture(Id.LayerMaskTex, a.mask != null ? a.mask : (Texture)Texture2D.whiteTexture);
            m.SetFloat(Id.UseLayerMask, a.mask != null ? 1f : 0f);
            m.SetTexture(Id.StrokeTex, a.stroke != null ? a.stroke : (Texture)Texture2D.blackTexture);
            m.SetColor(Id.StrokeColor, a.strokeColor);
            m.SetFloat(Id.StrokeOpacity, a.strokeOpacity);
            m.SetFloat(Id.StrokeMode, a.stroke != null ? a.strokeMode : 0);
        }

        /// <summary>The shader's number for a blend mode (the Avatar Painter's numbering).</summary>
        static float BlendShaderMode(LayerBlend b) => BlendModes.ToEssentials(b);

        /// <summary>dst = src with the layer blended on top.</summary>
        public static void CompositeLayer(RenderTexture below, RenderTexture dst, in LayerBlendArgs a)
        {
            SetLayerArgs(a);
            Blit(below, dst, PassComposite);
        }

        /// <summary>dst = the layer with the stroke merged into it.</summary>
        public static void ApplyStroke(RenderTexture layer, RenderTexture dst, in LayerBlendArgs a)
        {
            SetLayerArgs(a);
            Blit(layer, dst, PassApply);
        }

        public static void SelectionShade(RenderTexture sel, RenderTexture dst) => Blit(sel, dst, PassSelDim);

        // ------------------------------------------------------------------ geometry passes

        /// <summary>Evaluates brush segments on the posed surface of the given parts, written at their UVs (max blend).</summary>
        public static void Segments3D(RenderTexture target, List<(AvatarMesh mesh, int submesh)> parts,
            List<(Vector3 a, Vector3 b)> segments, float radius, float hardness, in StrokeView view)
        {
            Globals();
            for (int start = 0; start < segments.Count; start += MaxSegments)
            {
                int n = Mathf.Min(MaxSegments, segments.Count - start);
                for (int i = 0; i < n; i++)
                {
                    s_SegA[i] = segments[start + i].a;
                    s_SegB[i] = segments[start + i].b;
                }
                var p = Props;
                p.SetVectorArray(Id.SegA, s_SegA);
                p.SetVectorArray(Id.SegB, s_SegB);
                p.SetFloat(Id.SegCount, n);
                p.SetFloat(Id.Radius, Mathf.Max(radius, 1e-6f));
                p.SetFloat(Id.Hardness, hardness);
                p.SetVector(Id.CamPos, view.camPos);
                p.SetVector(Id.CamFwd, view.camFwd);
                p.SetFloat(Id.Ortho, view.ortho ? 1f : 0f);
                p.SetMatrix(Id.DepthVP, view.viewProj);
                p.SetMatrix(Id.DepthV, view.view);
                p.SetTexture(Id.DepthTex, view.depth);
                p.SetFloat(Id.PixelAngle, view.pixelAngle);

                var cmd = Cmd;
                cmd.SetRenderTarget(target);
                foreach (var (mesh, submesh) in parts)
                    cmd.DrawMesh(mesh.Baked, mesh.Matrix, Mat, submesh, PassSeg3D, p);
                Graphics.ExecuteCommandBuffer(cmd);
            }
        }

        /// <summary>A brush segment in texture space (texture view), in texels.</summary>
        public static void Segment2D(RenderTexture target, Vector2 a, Vector2 b, float radius, float hardness)
        {
            Globals();
            float w = target.width, h = target.height;
            var min = Vector2.Min(a, b) - Vector2.one * (radius + 1f);
            var max = Vector2.Max(a, b) + Vector2.one * (radius + 1f);
            var p = Props;
            p.SetVector(Id.Rect, new Vector4(min.x / w, min.y / h, (max.x - min.x) / w, (max.y - min.y) / h));
            p.SetVector(Id.Seg2D, new Vector4(a.x, a.y, b.x, b.y));
            p.SetVector(Id.TexSize, new Vector4(w, h, 0, 0));
            p.SetFloat(Id.Radius, Mathf.Max(radius, 0.5f));
            p.SetFloat(Id.Hardness, hardness);
            var cmd = Cmd;
            cmd.SetRenderTarget(target);
            cmd.DrawMesh(Quad, Matrix4x4.identity, Mat, 0, PassSeg2D, p);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        /// <summary>Writes 1 into every texel covered by a UV mesh's submesh (max blend).</summary>
        public static void Solid(RenderTexture target, Mesh uvMesh, int submesh)
        {
            Globals();
            var cmd = Cmd;
            cmd.SetRenderTarget(target);
            cmd.DrawMesh(uvMesh, Matrix4x4.identity, Mat, submesh, PassSolid);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        /// <summary>Draws the UV edges of a line mesh (positions = UVs).</summary>
        public static void Wire(RenderTexture target, Mesh lines, Color color)
        {
            Globals();
            var p = Props;
            p.SetColor(Id.Color, color);
            var cmd = Cmd;
            cmd.SetRenderTarget(target);
            cmd.DrawMesh(lines, Matrix4x4.identity, Mat, 0, PassWire, p);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        static Material s_WireShowMat;

        /// <summary>Draws a UV line mask over a texture in the GUI, dark over light texels and light over dark ones.</summary>
        public static void DrawWire(Rect rect, Texture lines, Texture under)
        {
            if (s_WireShowMat == null) s_WireShowMat = new Material(Mat) { hideFlags = HideFlags.HideAndDontSave };
            Globals();
            s_WireShowMat.SetTexture("_BgTex", under);
            Graphics.DrawTexture(rect, lines, s_WireShowMat, PassWireShow);
        }

        static RenderTexture s_ToneTex;
        static int s_ToneX = -1, s_ToneY = -1;
        static bool s_TonePending, s_ToneDark;

        /// <summary>
        /// A neutral cursor color that stands out on the texel under <paramref name="uv"/>: near black on light
        /// texels, white on dark ones. The texel is read back asynchronously, so the answer trails by a frame.
        /// </summary>
        public static Color CursorTone(RenderTexture tex, Vector2 uv)
        {
            if (tex != null && SystemInfo.supportsAsyncGPUReadback && !s_TonePending)
            {
                int x = Mathf.Clamp(Mathf.FloorToInt(Mathf.Repeat(uv.x, 1f) * tex.width), 0, tex.width - 1);
                int y = Mathf.Clamp(Mathf.FloorToInt(Mathf.Repeat(uv.y, 1f) * tex.height), 0, tex.height - 1);
                if (tex != s_ToneTex || x != s_ToneX || y != s_ToneY)
                {
                    s_ToneTex = tex; s_ToneX = x; s_ToneY = y;
                    s_TonePending = true;
                    AsyncGPUReadback.Request(tex, 0, x, 1, y, 1, 0, 1, TextureFormat.RGBA32, req =>
                    {
                        s_TonePending = false;
                        if (req.hasError || req.layerCount == 0) return;
                        var c = req.GetData<Color32>()[0];
                        float a = c.a / 255f;
                        float l = (0.299f * c.r + 0.587f * c.g + 0.114f * c.b) / 255f * a + 0.75f * (1f - a);
                        bool dark = s_ToneDark ? l > 0.45f : l > 0.55f;
                        if (dark == s_ToneDark) return;
                        s_ToneDark = dark;
                        UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
                    });
                }
            }
            return s_ToneDark ? new Color(0.08f, 0.08f, 0.09f) : Color.white;
        }

        /// <summary>Linear eye depth of the avatar as the camera sees it, for occlusion-aware painting.</summary>
        public static void RenderDepth(Camera cam, IReadOnlyList<AvatarMesh> meshes, ref RenderTexture rt, out StrokeView view)
        {
            int w = Mathf.Max(1, cam.pixelWidth), h = Mathf.Max(1, cam.pixelHeight);
            if (rt == null || rt.width != w || rt.height != h)
            {
                Release(ref rt);
                rt = new RenderTexture(w, h, 24, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
                {
                    name = "Avi Tools Depth", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point,
                };
                rt.Create();
            }

            var v = cam.worldToCameraMatrix;
            var proj = cam.projectionMatrix;
            var cmd = Cmd;
            cmd.SetRenderTarget(rt);
            cmd.ClearRenderTarget(true, true, new Color(1e8f, 0, 0, 0));
            cmd.SetViewProjectionMatrices(v, proj);
            foreach (var m in meshes)
            {
                if (!m.Pickable) continue;
                for (int s = 0; s < m.SubmeshCount; s++)
                    cmd.DrawMesh(m.Baked, m.Matrix, Mat, s, PassDepth);
            }
            Graphics.ExecuteCommandBuffer(cmd);

            view = new StrokeView
            {
                camPos = cam.transform.position,
                camFwd = cam.transform.forward,
                ortho = cam.orthographic,
                view = v,
                viewProj = proj * v,
                pixelAngle = cam.orthographic ? 2f * cam.orthographicSize / h : 2f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / h,
                depth = rt,
            };
        }

        // ------------------------------------------------------------------ region copies for undo

        /// <summary>A copy of a pixel rectangle of a texture (same format).</summary>
        public static RenderTexture CopyRegion(RenderTexture src, RectInt r)
        {
            var desc = src.descriptor;
            desc.width = r.width;
            desc.height = r.height;
            desc.useMipMap = false;
            desc.autoGenerateMips = false;
            var dst = new RenderTexture(desc) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, name = "Avi Tools Undo" };
            dst.Create();
            Mat.SetVector(Id.Rect, new Vector4((float)r.x / src.width, (float)r.y / src.height, (float)r.width / src.width, (float)r.height / src.height));
            Blit(src, dst, PassCopyRegion);
            return dst;
        }

        /// <summary>Writes a region copy back to where it came from.</summary>
        public static void PasteRegion(RenderTexture region, RenderTexture dst, RectInt r)
        {
            Globals();
            var p = Props;
            p.SetTexture(Id.MainTex, region);
            p.SetVector(Id.Rect, new Vector4((float)r.x / dst.width, (float)r.y / dst.height, (float)r.width / dst.width, (float)r.height / dst.height));
            var cmd = Cmd;
            cmd.SetRenderTarget(dst);
            cmd.DrawMesh(Quad, Matrix4x4.identity, Mat, 0, PassPasteRegion, p);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        /// <summary>Pixel rectangle covering a UV rectangle, padded and clamped to the texture.</summary>
        public static RectInt PixelRect(Rect uv, int width, int height, int pad)
        {
            int x0 = Mathf.Clamp(Mathf.FloorToInt(uv.xMin * width) - pad, 0, width);
            int y0 = Mathf.Clamp(Mathf.FloorToInt(uv.yMin * height) - pad, 0, height);
            int x1 = Mathf.Clamp(Mathf.CeilToInt(uv.xMax * width) + pad, 0, width);
            int y1 = Mathf.Clamp(Mathf.CeilToInt(uv.yMax * height) + pad, 0, height);
            return new RectInt(x0, y0, Mathf.Max(0, x1 - x0), Mathf.Max(0, y1 - y0));
        }

        // ------------------------------------------------------------------ changed area

        const int k_BoundsGrid = 64;

        /// <summary>
        /// The UV rectangle where a coverage mask is non-zero, found on the GPU (max-reduced to a 64x64 grid, one tiny
        /// readback). Null when the mask is empty.
        /// </summary>
        public static Rect? CoverageBounds(RenderTexture mask)
        {
            var src = mask;
            var temps = new List<RenderTexture>();
            while (src.width > k_BoundsGrid || src.height > k_BoundsGrid)
            {
                int bx = Mathf.Min(16, Mathf.CeilToInt((float)src.width / k_BoundsGrid));
                int by = Mathf.Min(16, Mathf.CeilToInt((float)src.height / k_BoundsGrid));
                int w = Mathf.CeilToInt((float)src.width / bx), h = Mathf.CeilToInt((float)src.height / by);
                var dst = RenderTexture.GetTemporary(new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGB32, 0) { sRGB = false });
                dst.filterMode = FilterMode.Point;
                Mat.SetVector(Id.Block, new Vector4(bx, by, src.width, src.height));
                Blit(src, dst, PassReduce);
                temps.Add(dst);
                src = dst;
            }

            Texture2D tex;
            if (src == mask)
            {
                var copy = RenderTexture.GetTemporary(new RenderTextureDescriptor(mask.width, mask.height, RenderTextureFormat.ARGB32, 0) { sRGB = false });
                Mat.SetVector(Id.Block, new Vector4(1, 1, mask.width, mask.height));
                Blit(mask, copy, PassReduce);
                temps.Add(copy);
                src = copy;
            }
            tex = ReadBack(src);
            var px = tex.GetPixels32();
            int gw = tex.width, gh = tex.height;
            Object.DestroyImmediate(tex);
            foreach (var t in temps) RenderTexture.ReleaseTemporary(t);

            int x0 = gw, y0 = gh, x1 = -1, y1 = -1;
            for (int y = 0; y < gh; y++)
                for (int x = 0; x < gw; x++)
                {
                    if (px[y * gw + x].r == 0) continue;
                    if (x < x0) x0 = x;
                    if (y < y0) y0 = y;
                    if (x > x1) x1 = x;
                    if (y > y1) y1 = y;
                }
            if (x1 < 0) return null;
            return Rect.MinMaxRect((float)x0 / gw, (float)y0 / gh, (float)(x1 + 1) / gw, (float)(y1 + 1) / gh);
        }

        // ------------------------------------------------------------------ CPU readback

        public static Texture2D ReadBack(RenderTexture rt)
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false, !rt.sRGB);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
            tex.Apply(false);
            RenderTexture.active = prev;
            return tex;
        }
    }
}
