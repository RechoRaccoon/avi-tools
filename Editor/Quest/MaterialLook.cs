using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// What a material looks like, read the same way whatever shader it uses (Poiyomi, lilToon, VRChat Toon Standard,
    /// Unity Standard, UTS and most others): base texture and tint, normal map, emission as it really shows, and outline.
    /// </summary>
    sealed class MaterialLook
    {
        public enum Family { Generic, Poiyomi, LilToon, ToonStandard, Uts }

        public Material material;
        public Family family;

        public Texture mainTex;
        public Vector2 mainScale = Vector2.one, mainOffset;
        public Color color = Color.white;

        public Texture normalTex;
        public float normalScale = 1f;
        public Vector2 normalTexScale = Vector2.one, normalTexOffset;

        /// <summary>True only when the emission actually shows on the PC material.</summary>
        public bool emission;
        public Texture emissionTex;
        public Vector2 emissionScale = Vector2.one, emissionOffset;
        public Texture emissionMask;
        public Vector2 emissionMaskScale = Vector2.one, emissionMaskOffset;
        /// <summary>The emission's final color (HDR: tint times strength).</summary>
        public Color emissionColor = Color.black;

        public bool outline;
        public Color outlineColor = Color.black;
        /// <summary>Outline width in metres.</summary>
        public float outlineWidth;
        public Texture outlineMask;
        public Vector2 outlineMaskScale = Vector2.one, outlineMaskOffset;
        /// <summary>Which channel of the width mask the shader reads (0 R, 1 G, 2 B, 3 A) and which UV set.</summary>
        public int outlineMaskChannel, outlineMaskUV;
        /// <summary>
        /// True when the shader pushes the outline out in object space after skinning (Poiyomi's Local space), so it
        /// scales with the renderer's root bone but not the mesh's bones. False: outlineWidth is a real length in metres.
        /// </summary>
        public bool outlineLocal;
        /// <summary>Poiyomi Fixed Size Over Distance: width follows camera distance, clamped to the max distance.</summary>
        public bool outlineFixedSize;
        public float outlineMaxDistance = 1f, outlineFixWidth = 0.5f;
        /// <summary>Vertex color channel that scales the width (0 off, 1 R, 2 G, 3 B, 4 A) and how strongly.</summary>
        public int outlineVertexMask;
        public float outlineVertexMaskStrength = 1f;
        /// <summary>Why a material with an outline toggle ended up with none, for the report (null if not applicable).</summary>
        public string outlineSkipped;

        public bool cutout, transparent;
        /// <summary>Culling as UnityEngine.Rendering.CullMode (2 = back faces hidden, 0 = double-sided).</summary>
        public int cull = (int)CullMode.Back;

        public static MaterialLook Read(Material m)
        {
            var l = new MaterialLook { material = m };
            if (m == null || m.shader == null) return l;
            string shaderName = m.shader.name.ToLowerInvariant();
            l.family = shaderName.Contains("poiyomi") ? Family.Poiyomi
                : shaderName.Contains("liltoon") || shaderName.Contains("/lil") || shaderName.StartsWith("lil") ? Family.LilToon
                : shaderName.Contains("toon standard") ? Family.ToonStandard
                : shaderName.Contains("unitychantoon") || shaderName.Contains("toon_") ? Family.Uts
                : Family.Generic;

            // Base color
            string mainProp = FirstTex(m, "_MainTex", "_BaseMap", "_BaseColorMap", "_Albedo", "_MainTexture");
            if (mainProp != null)
            {
                l.mainTex = m.GetTexture(mainProp);
                l.mainScale = m.GetTextureScale(mainProp);
                l.mainOffset = m.GetTextureOffset(mainProp);
            }
            else if (m.mainTexture != null)
            {
                l.mainTex = m.mainTexture;
                l.mainScale = m.mainTextureScale;
                l.mainOffset = m.mainTextureOffset;
            }
            l.color = ColorOf(m, Color.white, "_Color", "_BaseColor", "_MainColor");
            l.color.a = 1f;

            // Normal map
            bool normalOn = l.family != Family.LilToon || FloatOf(m, 1f, "_UseBumpMap") > 0.5f;
            string nProp = FirstTex(m, "_BumpMap", "_NormalMap", "_NormalTex", "_MainNormalTex", "_Normal");
            if (normalOn && nProp != null)
            {
                l.normalTex = m.GetTexture(nProp);
                l.normalTexScale = m.GetTextureScale(nProp);
                l.normalTexOffset = m.GetTextureOffset(nProp);
                l.normalScale = FloatOf(m, 1f, "_BumpScale", "_NormalStrength", "_NormalScale", "_BumpStrength");
                if (Mathf.Abs(l.normalScale) < 0.001f) l.normalTex = null;
            }

            ReadEmission(m, l);
            ReadOutline(m, l, shaderName);

            string rt = m.GetTag("RenderType", true, "");
            l.transparent = rt == "Transparent" || m.renderQueue >= 2900;
            l.cutout = !l.transparent && (rt == "TransparentCutout" || m.renderQueue >= 2450);
            string cullProp = CullProperty(m.shader);
            if (cullProp != null) l.cull = Mathf.Clamp(Mathf.RoundToInt(m.GetFloat(cullProp)), 0, 2);
            else if (m.doubleSidedGI) l.cull = (int)CullMode.Off;
            return l;
        }

        static void ReadEmission(Material m, MaterialLook l)
        {
            bool on;
            float toggle = FloatOf(m, -1f, "_UseEmission", "_EnableEmission", "_EmissionEnabled", "_EmissionOn");
            if (toggle >= 0f) on = toggle > 0.5f;
            else if (HasKeyword(m.shader, "_EMISSION")) on = m.IsKeywordEnabled("_EMISSION");
            else on = Has(m, "_EmissionColor", "_EmissiveColor", "_Emission_Color") || FirstTex(m, "_EmissionMap") != null;
            if (!on) return;

            string mapProp = FirstTex(m, "_EmissionMap", "_EmissiveColorMap", "_EmissionTex", "_Emissive_Tex");
            if (mapProp != null)
            {
                l.emissionTex = m.GetTexture(mapProp);
                l.emissionScale = m.GetTextureScale(mapProp);
                l.emissionOffset = m.GetTextureOffset(mapProp);
            }
            string maskProp = FirstTex(m, "_EmissionMask", "_EmissionBlendMask");
            if (maskProp != null)
            {
                l.emissionMask = m.GetTexture(maskProp);
                l.emissionMaskScale = m.GetTextureScale(maskProp);
                l.emissionMaskOffset = m.GetTextureOffset(maskProp);
            }
            // Poiyomi can use the base color as the emission map.
            if (l.emissionTex == null && FloatOf(m, 0f, "_EmissionBaseColorAsMap") > 0.5f && l.mainTex != null)
            {
                l.emissionTex = l.mainTex;
                l.emissionScale = l.mainScale;
                l.emissionOffset = l.mainOffset;
            }
            if (l.emissionTex == null && l.emissionMask != null)
            {
                l.emissionTex = l.emissionMask;
                l.emissionScale = l.emissionMaskScale;
                l.emissionOffset = l.emissionMaskOffset;
                l.emissionMask = null;
            }

            Color c = ColorOf(m, Color.black, "_EmissionColor", "_EmissiveColor", "_Emission_Color");
            float strength = 1f;
            if (Has(m, "_EmissionStrength")) strength *= Mathf.Max(0f, m.GetFloat("_EmissionStrength"));
            if (Has(m, "_EmissionIntensity")) strength *= Mathf.Max(0f, m.GetFloat("_EmissionIntensity"));
            if (l.family == Family.LilToon && Has(m, "_EmissionBlend")) strength *= Mathf.Clamp01(m.GetFloat("_EmissionBlend"));
            c *= strength * (c.a > 0f ? c.a : 1f);
            c.a = 1f;
            l.emissionColor = c;
            l.emission = c.maxColorComponent > 0.004f;
            if (!l.emission) { l.emissionTex = null; l.emissionMask = null; l.emissionColor = Color.black; }
        }

        static void ReadOutline(Material m, MaterialLook l, string shaderName)
        {
            bool on = shaderName.Contains("outline") && !shaderName.Contains("nooutline") && !shaderName.Contains("no outline");
            float toggle = FloatOf(m, -1f, "_EnableOutlines", "_UseOutline", "_OutlineEnabled", "_EnableOutline");
            if (toggle >= 0f) on = toggle > 0.5f || (on && l.family == Family.LilToon);
            if (!on) return;

            l.outlineColor = ColorOf(m, Color.black, "_OutlineColor", "_LineColor", "_Outline_Color", "_OutlineCol");
            float width;
            if (l.family == Family.Uts) width = FloatOf(m, 0f, "_Outline_Width") * 0.001f;
            else if (Has(m, "_LineWidth"))
            {
                // Poiyomi: centimetres along the normal, in the mesh's own space unless Outline Space is World.
                width = m.GetFloat("_LineWidth") * 0.01f;
                l.outlineLocal = FloatOf(m, 0f, "_OutlineSpace") < 0.5f;
                // Fixed Size Over Distance (on by default): applied per renderer by the outline builder, because in
                // Local space the shader divides the distance by the object's scale.
                l.outlineFixedSize = FloatOf(m, 0f, "_OutlineFixedSize") > 0.5f;
                l.outlineMaxDistance = Mathf.Max(0f, FloatOf(m, 1f, "_OutlinesMaxDistance"));
                l.outlineFixWidth = Mathf.Clamp01(FloatOf(m, 0.5f, "_OutlineFixWidth"));
                l.outlineMaskChannel = Mathf.Clamp(Mathf.RoundToInt(FloatOf(m, 0f, "_OutlineMaskChannel")), 0, 3);
                l.outlineMaskUV = Mathf.Clamp(Mathf.RoundToInt(FloatOf(m, 0f, "_OutlineMaskUV")), 0, 3);
                l.outlineVertexMask = Mathf.Clamp(Mathf.RoundToInt(FloatOf(m, 0f, "_OutlineVertexColorMask")), 0, 4);
                l.outlineVertexMaskStrength = Mathf.Clamp01(FloatOf(m, 1f, "_OutlineVertexColorMaskStrength"));
            }
            else width = FloatOf(m, 0f, "_OutlineWidth", "_Outline_Width", "_OutlineSize") * 0.01f; // lilToon and most others, centimetres
            l.outlineWidth = Mathf.Max(0f, width);

            string maskProp = FirstTex(m, "_OutlineWidthMask", "_OutlineMask", "_Outline_Sampler", "_OutlineTexMask");
            if (maskProp != null)
            {
                l.outlineMask = m.GetTexture(maskProp);
                l.outlineMaskScale = m.GetTextureScale(maskProp);
                l.outlineMaskOffset = m.GetTextureOffset(maskProp);
            }
            l.outline = l.outlineWidth > 0.00001f && l.outlineColor.a > 0.01f;
            if (!l.outline) l.outlineSkipped = l.outlineWidth <= 0.00001f ? "outline size is 0" : "outline color is fully transparent";
            l.outlineColor.a = 1f;
        }

        // ------------------------------------------------------------------ property helpers

        /// <summary>The shader's culling property (_Cull, _Culling, _CullMode... but not an outline's own culling).</summary>
        public static string CullProperty(Shader s)
        {
            foreach (var n in new[] { "_Cull", "_Culling", "_CullMode", "_CullOption", "_MainCull" })
            {
                int i = s.FindPropertyIndex(n);
                if (i >= 0 && IsNumber(s.GetPropertyType(i))) return n;
            }
            for (int i = 0; i < s.GetPropertyCount(); i++)
            {
                string n = s.GetPropertyName(i);
                string lower = n.ToLowerInvariant();
                if (lower.Contains("cull") && !lower.Contains("outline") && !lower.Contains("shadow") && IsNumber(s.GetPropertyType(i))) return n;
            }
            return null;
        }

        static bool IsNumber(ShaderPropertyType t) => t == ShaderPropertyType.Float || t == ShaderPropertyType.Range || t == ShaderPropertyType.Int;

        public static bool Has(Material m, params string[] names)
        {
            foreach (var n in names) if (m.HasProperty(n)) return true;
            return false;
        }

        /// <summary>The first of the names that is a texture property holding a texture.</summary>
        public static string FirstTex(Material m, params string[] names)
        {
            foreach (var n in names)
                if (m.HasProperty(n) && IsTexProp(m.shader, n) && m.GetTexture(n) != null) return n;
            return null;
        }

        static bool IsTexProp(Shader s, string name)
        {
            int i = s.FindPropertyIndex(name);
            return i >= 0 && s.GetPropertyType(i) == ShaderPropertyType.Texture;
        }

        public static float FloatOf(Material m, float fallback, params string[] names)
        {
            foreach (var n in names)
            {
                if (!m.HasProperty(n)) continue;
                int i = m.shader.FindPropertyIndex(n);
                if (i < 0) continue;
                var t = m.shader.GetPropertyType(i);
                if (t == ShaderPropertyType.Float || t == ShaderPropertyType.Range) return m.GetFloat(n);
                if (t == ShaderPropertyType.Int) return m.GetInteger(n);
            }
            return fallback;
        }

        public static Color ColorOf(Material m, Color fallback, params string[] names)
        {
            foreach (var n in names)
            {
                if (!m.HasProperty(n)) continue;
                int i = m.shader.FindPropertyIndex(n);
                if (i >= 0 && (m.shader.GetPropertyType(i) == ShaderPropertyType.Color || m.shader.GetPropertyType(i) == ShaderPropertyType.Vector))
                    return m.GetColor(n);
            }
            return fallback;
        }

        public static bool HasKeyword(Shader s, string keyword)
        {
            try
            {
                foreach (var k in s.keywordSpace.keywordNames)
                    if (k == keyword) return true;
            }
            catch (Exception) { }
            return false;
        }
    }
}
