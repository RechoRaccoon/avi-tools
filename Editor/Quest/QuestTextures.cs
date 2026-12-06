using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Texture copies for a Quest variant. The PC textures are never changed: each Quest texture is a new file in the
    /// variant's folder, and only that copy gets the Android settings. The Android size is picked per texture by
    /// measuring how much detail it really has (a texture that looks the same at half size is stored at half size),
    /// and the ASTC block size is picked by what the texture is used for.
    /// </summary>
    static class QuestTextures
    {
        public enum Role { Color, Normal, Emission, Mask }
        public enum Quality { Sharp, Balanced, Small }

        static readonly HashSet<string> s_ImageExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".tga", ".psd", ".tif", ".tiff", ".bmp", ".exr", ".hdr", ".gif", ".iff", ".pict",
        };

        static Material s_Bake;

        public static Material BakeMaterial
        {
            get
            {
                if (s_Bake == null)
                {
                    var shader = Shader.Find("Hidden/AviTools/QuestBake");
                    if (shader == null) throw new InvalidOperationException("The Avi Tools bake shader is missing. Reimport the Avi Tools package.");
                    s_Bake = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                }
                return s_Bake;
            }
        }

        // ------------------------------------------------------------------ copies

        /// <summary>A copy of <paramref name="src"/> in <paramref name="folder"/>, made once per texture and role.</summary>
        public static Texture2D Copy(Texture src, Role role, string folder, Dictionary<(Texture, Role), Texture2D> cache)
        {
            if (src == null) return null;
            if (cache.TryGetValue((src, role), out var done)) return done;

            Texture2D result = null;
            string path = AssetDatabase.GetAssetPath(src);
            string ext = Path.GetExtension(path);
            bool standalone = !string.IsNullOrEmpty(path) && s_ImageExt.Contains(ext) && AssetDatabase.LoadMainAssetAtPath(path) == src;
            if (standalone)
            {
                string dst = AssetDatabase.GenerateUniqueAssetPath(folder + "/" + ProjectIO.Safe(src.name) + ext);
                if (AssetDatabase.CopyAsset(path, dst))
                {
                    AssetDatabase.ImportAsset(dst, ImportAssetOptions.ForceSynchronousImport);
                    result = AssetDatabase.LoadAssetAtPath<Texture2D>(dst);
                }
            }
            if (result == null)
            {
                // Built into a model, a package asset that can't be copied, or a render texture: write what it shows.
                int w = Mathf.Max(4, src.width), h = Mathf.Max(4, src.height);
                var tex = Render(src, w, h, role == Role.Normal ? 1 : 0, role == Role.Normal);
                string dst = AssetDatabase.GenerateUniqueAssetPath(folder + "/" + ProjectIO.Safe(src.name) + ".png");
                File.WriteAllBytes(dst, tex.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(tex);
                AssetDatabase.ImportAsset(dst, ImportAssetOptions.ForceSynchronousImport);
                var imp = AssetImporter.GetAtPath(dst) as TextureImporter;
                if (imp != null)
                {
                    imp.sRGBTexture = role != Role.Normal && role != Role.Mask;
                    imp.mipmapEnabled = true;
                    imp.maxTextureSize = NextPow2(Mathf.Max(w, h), 8192);
                    imp.SaveAndReimport();
                }
                result = AssetDatabase.LoadAssetAtPath<Texture2D>(dst);
            }
            if (result != null && role == Role.Normal)
            {
                var imp = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(result)) as TextureImporter;
                if (imp != null && imp.textureType != TextureImporterType.NormalMap)
                {
                    imp.textureType = TextureImporterType.NormalMap;
                    imp.SaveAndReimport();
                    result = AssetDatabase.LoadAssetAtPath<Texture2D>(AssetDatabase.GetAssetPath(result));
                }
            }
            cache[(src, role)] = result;
            return result;
        }

        /// <summary>Writes a texture made on the GPU as a PNG in the folder and imports it.</summary>
        public static Texture2D SavePng(Texture2D tex, string folder, string name, Role role)
        {
            string dst = AssetDatabase.GenerateUniqueAssetPath(folder + "/" + ProjectIO.Safe(name) + ".png");
            File.WriteAllBytes(dst, tex.EncodeToPNG());
            AssetDatabase.ImportAsset(dst, ImportAssetOptions.ForceSynchronousImport);
            var imp = AssetImporter.GetAtPath(dst) as TextureImporter;
            if (imp != null)
            {
                imp.textureType = role == Role.Normal ? TextureImporterType.NormalMap : TextureImporterType.Default;
                imp.sRGBTexture = role == Role.Color || role == Role.Emission;
                imp.alphaSource = TextureImporterAlphaSource.None;
                imp.mipmapEnabled = true;
                imp.streamingMipmaps = true;
                imp.maxTextureSize = NextPow2(Mathf.Max(tex.width, tex.height), 8192);
                imp.textureCompression = TextureImporterCompression.CompressedHQ;
                imp.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(dst);
        }

        // ------------------------------------------------------------------ Android settings

        /// <summary>
        /// Sets the copy's Android override: the smallest size (at most <paramref name="maxSize"/>) that keeps the
        /// texture looking the same, and an ASTC block size that suits its role. Returns the Android size in bytes.
        /// </summary>
        public static long OptimizeForAndroid(Texture2D tex, Role role, Quality quality, int maxSize)
        {
            if (tex == null) return 0;
            var imp = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(tex)) as TextureImporter;
            if (imp == null) return 0;

            int size = PickSize(tex, role, quality, maxSize);
            var format = Format(role, quality);
            var s = imp.GetPlatformTextureSettings("Android");
            s.overridden = true;
            s.maxTextureSize = size;
            s.format = format;
            s.compressionQuality = 100;          // best ASTC encoding: sharper at the same file size
            s.resizeAlgorithm = TextureResizeAlgorithm.Mitchell;
            s.crunchedCompression = false;
            imp.SetPlatformTextureSettings(s);
            imp.SaveAndReimport();

            int w = tex.width, h = tex.height;
            float k = Mathf.Min(1f, size / (float)Mathf.Max(w, h));
            return AstcBytes(Mathf.Max(1, Mathf.RoundToInt(w * k)), Mathf.Max(1, Mathf.RoundToInt(h * k)), Block(format), true);
        }

        public static TextureImporterFormat Format(Role role, Quality q)
        {
            switch (role)
            {
                case Role.Normal: return q == Quality.Sharp ? TextureImporterFormat.ASTC_4x4 : q == Quality.Balanced ? TextureImporterFormat.ASTC_5x5 : TextureImporterFormat.ASTC_6x6;
                case Role.Emission:
                case Role.Mask: return q == Quality.Sharp ? TextureImporterFormat.ASTC_6x6 : q == Quality.Balanced ? TextureImporterFormat.ASTC_8x8 : TextureImporterFormat.ASTC_10x10;
                default: return q == Quality.Sharp ? TextureImporterFormat.ASTC_5x5 : q == Quality.Balanced ? TextureImporterFormat.ASTC_6x6 : TextureImporterFormat.ASTC_8x8;
            }
        }

        public static int Block(TextureImporterFormat f)
        {
            switch (f)
            {
                case TextureImporterFormat.ASTC_4x4: return 4;
                case TextureImporterFormat.ASTC_5x5: return 5;
                case TextureImporterFormat.ASTC_6x6: return 6;
                case TextureImporterFormat.ASTC_8x8: return 8;
                case TextureImporterFormat.ASTC_10x10: return 10;
                case TextureImporterFormat.ASTC_12x12: return 12;
                default: return 6;
            }
        }

        public static long AstcBytes(int w, int h, int block, bool mips)
        {
            long total = 0;
            do
            {
                total += (long)((w + block - 1) / block) * ((h + block - 1) / block) * 16;
                w = Mathf.Max(1, w / 2);
                h = Mathf.Max(1, h / 2);
                if (!mips) break;
            } while (w > 1 || h > 1);
            return total + 16;
        }

        /// <summary>
        /// Halves the texture until it would visibly change: each candidate size is scaled back up and compared with
        /// the full texture (PSNR). Flat colors end up tiny, painted detail keeps its resolution.
        /// </summary>
        static int PickSize(Texture2D tex, Role role, Quality quality, int maxSize)
        {
            int native = NextPow2(Mathf.Max(tex.width, tex.height), 8192);
            int top = Mathf.Min(native, maxSize);
            if (top <= 64) return top;

            float threshold = role == Role.Normal ? 38f : role == Role.Emission || role == Role.Mask ? 36f : 40f;
            threshold += quality == Quality.Sharp ? 4f : quality == Quality.Small ? -4f : 0f;

            float aspect = tex.height / (float)Mathf.Max(1, tex.width);
            int rw = tex.width >= tex.height ? top : Mathf.Max(4, Mathf.RoundToInt(top / aspect));
            int rh = tex.width >= tex.height ? Mathf.Max(4, Mathf.RoundToInt(top * aspect)) : top;
            bool linear = role == Role.Normal || role == Role.Mask;
            int pass = role == Role.Normal ? 1 : 0;

            var prev = RenderTexture.active;
            var temps = new List<RenderTexture>();
            try
            {
                var rwMode = linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB;
                var reference = Temp(rw, rh, rwMode, temps);
                BlitPass(tex, reference, pass);
                var refPixels = Read(reference, linear);

                int best = top;
                var level = reference;
                int lw = rw, lh = rh;
                var up = Temp(rw, rh, rwMode, temps);
                for (int size = top / 2; size >= 64; size /= 2)
                {
                    lw = Mathf.Max(2, lw / 2);
                    lh = Mathf.Max(2, lh / 2);
                    var half = Temp(lw, lh, rwMode, temps);
                    Graphics.Blit(level, half);          // exact half: bilinear = 2x2 box filter
                    level = half;
                    Graphics.Blit(level, up);
                    var pixels = Read(up, linear);
                    if (Psnr(refPixels, pixels, role == Role.Normal) < threshold) break;
                    best = size;
                }
                return best;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Avi Tools: couldn't measure the detail of \"{tex.name}\", keeping it at {top}.\n{e.Message}", tex);
                return top;
            }
            finally
            {
                RenderTexture.active = prev;
                foreach (var t in temps) RenderTexture.ReleaseTemporary(t);
            }
        }

        static double Psnr(Color32[] a, Color32[] b, bool normal)
        {
            double sum = 0;
            int n = Mathf.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g;
                sum += dr * dr + dg * dg;
                if (!normal) { int db = a[i].b - b[i].b; sum += db * db; }
            }
            double mse = sum / Math.Max(1, n * (normal ? 2 : 3));
            return mse < 1e-6 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
        }

        // ------------------------------------------------------------------ GPU helpers

        static RenderTexture Temp(int w, int h, RenderTextureReadWrite rw, List<RenderTexture> temps)
        {
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, rw);
            rt.filterMode = FilterMode.Bilinear;
            rt.wrapMode = TextureWrapMode.Clamp;
            temps.Add(rt);
            return rt;
        }

        static void BlitPass(Texture src, RenderTexture dst, int pass)
        {
            var m = BakeMaterial;
            m.SetTexture("_MainTex", src);
            m.SetTexture("_MaskTex", Texture2D.whiteTexture);
            m.SetColor("_Color", Color.white);
            m.SetVector("_ST", new Vector4(1, 1, 0, 0));
            m.SetVector("_MaskST", new Vector4(1, 1, 0, 0));
            m.SetVector("_Pad", new Vector4(0, 0, 1, 1));
            m.SetFloat("_Scale", 1f);
            Graphics.Blit(src, dst, m, pass);
        }

        static Color32[] Read(RenderTexture rt, bool linear)
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var t = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false, linear);
            t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
            RenderTexture.active = prev;
            var px = t.GetPixels32();
            UnityEngine.Object.DestroyImmediate(t);
            return px;
        }

        /// <summary>The texture as it shows (pass 0) or as plain RGB normals (pass 1), at the given size, readable.</summary>
        public static Texture2D Render(Texture src, int w, int h, int pass, bool linear)
        {
            var prev = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB);
            try
            {
                if (pass == 0) Graphics.Blit(src, rt);
                else BlitPass(src, rt, pass);
                RenderTexture.active = rt;
                var t = new Texture2D(w, h, TextureFormat.RGBA32, false, linear);
                t.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                t.Apply(false);
                return t;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        /// <summary>Red channel of a texture at a small size, for sampling masks per vertex on the CPU.</summary>
        public static float[] ReadMask(Texture src, int size, out int w, out int h)
        {
            w = h = size;
            var t = Render(src, size, size, 0, true);
            var px = t.GetPixels32();
            UnityEngine.Object.DestroyImmediate(t);
            var r = new float[px.Length];
            for (int i = 0; i < px.Length; i++) r[i] = px[i].r / 255f;
            return r;
        }

        public static int NextPow2(int v, int max)
        {
            int p = 32;
            while (p < v && p < max) p *= 2;
            return p;
        }
    }
}
