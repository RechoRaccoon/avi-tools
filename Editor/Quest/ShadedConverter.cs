using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AviTools
{
    /// <summary>
    /// Convert to Shaded: gives the selected avatar new materials with the realistic "Shaded" look of the Blender
    /// export, made for VRChat. The avatar's original materials are not changed or deleted: new material files are
    /// made next to the other Avi Tools output and put on the avatar's renderers instead (Ctrl+Z puts the old ones
    /// back).
    /// <list type="bullet">
    /// <item>PC ("Name/PC", or the panel set to PC): the AviTools/Shaded shader, which draws the Shaded look itself
    /// (smooth light falloff, a soft shine, sheen on soft surfaces, emission and the material's outline).</item>
    /// <item>Quest ("Name/Quest", or the panel set to Quest): VRChat's Toon Standard (custom shaders aren't allowed
    /// on Quest) with its "Realistic Very Soft" shadow ramp, the closest it gets to the Shaded look. Outlines Avi Tools
    /// already added to the Quest avatar are kept.</item>
    /// </list>
    /// </summary>
    static class ShadedConverter
    {
        const string k_Title = "Convert to Shaded";
        const string k_Opaque = "AviTools/Shaded";
        const string k_Transparent = "AviTools/Shaded Transparent";

        /// <param name="questIfUnnamed">For an avatar named neither Name/PC nor Name/Quest: make Quest materials.</param>
        public static void Convert(GameObject picked, bool questIfUnnamed)
        {
            if (picked == null || EditorUtility.IsPersistent(picked) || Application.isPlaying) return;
            var root = AvatarSession.FindAvatarRoot(picked.transform).gameObject;
            QuestVariant.SplitName(root.name, out string baseName, out string suffix);
            bool quest = string.Equals(suffix, "Quest", StringComparison.OrdinalIgnoreCase) ||
                         (!string.Equals(suffix, "PC", StringComparison.OrdinalIgnoreCase) && questIfUnnamed);

            Shader opaque, transparent;
            Texture ramp = null;
            if (quest)
            {
                opaque = transparent = QuestConverter.FindToonStandard();
                if (opaque == null)
                {
                    EditorUtility.DisplayDialog(k_Title, "VRChat's Toon Standard shader wasn't found in this project. Update the VRChat SDK (3.8.1 or newer) in the Creator Companion, then try again.\n\nNothing was changed.", "OK");
                    return;
                }
                ramp = QuestConverter.FindRamp();
            }
            else
            {
                opaque = Shader.Find(k_Opaque);
                transparent = Shader.Find(k_Transparent);
                if (opaque == null || transparent == null)
                {
                    EditorUtility.DisplayDialog(k_Title, "The Avi Tools Shaded shader wasn't found. Reimport Avi Tools (right-click it in the Project window > Reimport), then try again.\n\nNothing was changed.", "OK");
                    return;
                }
            }

            string platform = quest ? "Quest" : "PC";
            string how = quest
                ? "Quest avatars can only use VRChat's own shaders, so the new materials use Toon Standard with its \"Realistic Very Soft\" shading."
                : "The new materials use the Avi Tools Shaded shader: smooth light, a soft shine, sheen on soft surfaces, glow and outlines.";
            if (!EditorUtility.DisplayDialog(k_Title,
                    $"Give \"{root.name}\" new Shaded materials for VRChat {platform}?\n\n{how}\n\n" +
                    "Your current materials aren't changed or deleted: new ones are made in Assets/Avi Tools/Shaded and put on the avatar. Ctrl+Z puts the old ones back.",
                    "Convert", "Cancel"))
                return;

            string folder = ProjectIO.EnsureFolder("Assets/Avi Tools/Shaded/" + ProjectIO.Safe(baseName) + " " + platform);
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(k_Title);
            int group = Undo.GetCurrentGroup();
            var made = new Dictionary<Material, Material>();
            var notes = new List<string>();
            int slots = 0;
            try
            {
                var renderers = root.GetComponentsInChildren<Renderer>(true);
                for (int ri = 0; ri < renderers.Length; ri++)
                {
                    var r = renderers[ri];
                    if (!(r is SkinnedMeshRenderer) && !(r is MeshRenderer)) continue;
                    var mats = r.sharedMaterials;
                    bool changed = false;
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var m = mats[i];
                        if (m == null || Skip(m, quest)) continue;
                        if (!made.TryGetValue(m, out var shaded))
                        {
                            EditorUtility.DisplayProgressBar(k_Title, m.name, ri / (float)Mathf.Max(1, renderers.Length));
                            shaded = quest ? MakeQuest(m, opaque, ramp, folder, notes) : MakePc(m, r, opaque, transparent, folder);
                            made[m] = shaded;
                        }
                        if (shaded == null) continue;
                        mats[i] = shaded;
                        changed = true;
                        slots++;
                    }
                    if (!changed) continue;
                    Undo.RecordObject(r, k_Title);
                    r.sharedMaterials = mats;
                    PrefabUtility.RecordPrefabInstancePropertyModifications(r);
                }
                AssetDatabase.SaveAssets();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.DisplayDialog(k_Title, "Something went wrong while converting:\n\n" + e.Message + "\n\nCtrl+Z undoes any part that was changed.", "OK");
                return;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Undo.CollapseUndoOperations(group);
            }

            int count = 0;
            foreach (var v in made.Values) if (v != null) count++;
            string msg = slots == 0
                ? $"{root.name} has no materials to convert (they may be Shaded already)."
                : $"{count} Shaded material{(count == 1 ? "" : "s")} made in {folder} and put on {slots} material slot{(slots == 1 ? "" : "s")} of {root.name}. The original materials are untouched; Ctrl+Z puts them back.";
            if (quest && slots > 0 && !HasQuestOutlines(root))
                notes.Add("This Quest avatar has no outlines yet. With its Name/PC twin in the scene, press Add Quest Outlines to add them.");
            if (notes.Count > 0) msg += "\n\n• " + string.Join("\n• ", notes);
            EditorUtility.DisplayDialog(k_Title, msg, "OK");
        }

        /// <summary>Materials left alone: already Shaded, and outline materials Avi Tools made (they stay as they are).</summary>
        static bool Skip(Material m, bool quest)
        {
            string shader = m.shader != null ? m.shader.name : "";
            if (shader.StartsWith(k_Opaque, StringComparison.Ordinal) || shader.StartsWith("AviTools/Outline", StringComparison.Ordinal)) return true;
            if (quest && IsQuestOutline(m)) return true;
            if (quest && m.name.EndsWith(" (Shaded)", StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>The single outline material Create Quest Compatible Variant / Add Quest Outlines puts on a Quest avatar.</summary>
        static bool IsQuestOutline(Material m)
        {
            if (!m.name.EndsWith(" Outline", StringComparison.Ordinal)) return false;
            var t = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
            return t != null && t.name.EndsWith("Outline Colors", StringComparison.Ordinal);
        }

        static bool HasQuestOutlines(GameObject root)
        {
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                foreach (var m in r.sharedMaterials)
                    if (m != null && IsQuestOutline(m)) return true;
            return false;
        }

        /// <summary>Hard parts (eyes, glass, claws...) get a tighter shine and no sheen; everything else is soft.</summary>
        static bool IsHard(Material m)
        {
            string n = m.name.ToLowerInvariant();
            foreach (var k in new[] { "eye", "iris", "pupil", "glass", "metal", "lens", "tooth", "teeth", "claw", "nail" })
                if (n.Contains(k)) return true;
            return false;
        }

        static string NewPath(string folder, Material m) =>
            AssetDatabase.GenerateUniqueAssetPath(folder + "/" + ProjectIO.Safe(m.name) + " (Shaded).mat");

        // ------------------------------------------------------------------ PC

        static Material MakePc(Material src, Renderer user, Shader opaque, Shader transparent, string folder)
        {
            var look = MaterialLook.Read(src);
            var m = new Material(look.transparent ? transparent : opaque) { name = src.name + " (Shaded)" };

            SetTex(m, "_MainTex", look.mainTex, look.mainScale, look.mainOffset);
            m.SetColor("_Color", look.color);
            if (look.cutout)
            {
                m.SetFloat("_Cutoff", Mathf.Clamp(MaterialLook.FloatOf(src, 0.5f, "_Cutoff", "_AlphaCutoff"), 0.01f, 1f));
                m.renderQueue = (int)RenderQueue.AlphaTest;
                m.SetOverrideTag("RenderType", "TransparentCutout");
            }
            else if (m.HasProperty("_Cutoff")) m.SetFloat("_Cutoff", 0f);

            if (look.normalTex != null)
            {
                SetTex(m, "_BumpMap", look.normalTex, look.normalTexScale, look.normalTexOffset);
                m.SetFloat("_BumpScale", look.normalScale);
            }

            bool hard = IsHard(src);
            m.SetFloat("_Roughness", hard ? 0.45f : 0.75f);
            m.SetFloat("_Specular", hard ? 0.45f : 0.25f);
            m.SetFloat("_Sheen", hard ? 0f : 0.6f);
            m.SetFloat("_SheenRoughness", 0.45f);

            // Emission: the material's main glow, and a second Poiyomi emission slot if it has one.
            m.SetColor("_EmissionColor", Color.black);
            m.SetColor("_EmissionColor2", Color.black);
            if (look.emission)
            {
                SetTex(m, "_EmissionMap", look.emissionTex, look.emissionScale, look.emissionOffset);
                SetTex(m, "_EmissionMask", look.emissionMask, look.emissionMaskScale, look.emissionMaskOffset);
                m.SetColor("_EmissionColor", look.emissionColor);
            }
            if (look.family == MaterialLook.Family.Poiyomi)
            {
                foreach (var n in new[] { "1", "2", "3" })
                {
                    if (MaterialLook.FloatOf(src, 0f, "_EnableEmission" + n) < 0.5f) continue;
                    var c = MaterialLook.ColorOf(src, Color.white, "_EmissionColor" + n) * Mathf.Max(0f, MaterialLook.FloatOf(src, 1f, "_EmissionStrength" + n));
                    c.a = 1f;
                    if (c.maxColorComponent < 0.004f) continue;
                    string map = MaterialLook.FirstTex(src, "_EmissionMap" + n);
                    string mask = MaterialLook.FirstTex(src, "_EmissionMask" + n);
                    if (map != null) SetTex(m, "_EmissionMap2", src.GetTexture(map), src.GetTextureScale(map), src.GetTextureOffset(map));
                    if (mask != null) SetTex(m, "_EmissionMask2", src.GetTexture(mask), src.GetTextureScale(mask), src.GetTextureOffset(mask));
                    m.SetColor("_EmissionColor2", c);
                    break;
                }
            }
            bool glow = m.GetColor("_EmissionColor").maxColorComponent > 0.004f || m.GetColor("_EmissionColor2").maxColorComponent > 0.004f;
            m.globalIlluminationFlags = glow ? MaterialGlobalIlluminationFlags.RealtimeEmissive : MaterialGlobalIlluminationFlags.EmissiveIsBlack;

            // Outline: the material's own outline color and width (Poiyomi Local space scales with the avatar).
            if (look.outline)
            {
                float scale = 1f;
                if (look.outlineLocal && user != null)
                {
                    var t = user is SkinnedMeshRenderer smr && smr.rootBone != null ? smr.rootBone : user.transform;
                    var ls = t.lossyScale;
                    scale = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                }
                m.SetFloat("_OutlineWidth", Mathf.Clamp(look.outlineWidth * scale, 0f, 0.02f));
                m.SetColor("_OutlineColor", look.outlineColor);
            }
            else m.SetFloat("_OutlineWidth", 0f);

            m.SetFloat("_Cull", look.cull);
            m.doubleSidedGI = look.cull == (int)CullMode.Off;
            AssetDatabase.CreateAsset(m, NewPath(folder, src));
            return m;
        }

        static void SetTex(Material m, string prop, Texture t, Vector2 scale, Vector2 offset)
        {
            if (t == null || !m.HasProperty(prop)) return;
            m.SetTexture(prop, t);
            m.SetTextureScale(prop, scale);
            m.SetTextureOffset(prop, offset);
        }

        // ------------------------------------------------------------------ Quest

        static Material MakeQuest(Material src, Shader toon, Texture ramp, string folder, List<string> notes)
        {
            var look = MaterialLook.Read(src);
            var m = new Material(toon) { name = src.name + " (Shaded)" };
            QuestConverter.Setup(m, look.mainTex, look.color, look.mainScale, look.mainOffset,
                look.normalTex, look.normalScale, look.normalTexScale, look.normalTexOffset,
                look.emission ? look.emissionTex : null, look.emission ? look.emissionColor : Color.black, look.emissionScale, look.emissionOffset,
                look.cull, ramp);
            if (look.emission && look.emissionMask != null)
                notes.Add($"\"{src.name}\" has an emission mask; Toon Standard has none, so its glow uses the emission map alone.");
            if (look.cutout || look.transparent)
                notes.Add($"\"{src.name}\" is {(look.transparent ? "transparent" : "cutout")}. Toon Standard is opaque, so it shows solid.");

            // A soft shine and a soft rim, where this version of Toon Standard has them (matched by property name).
            bool hard = IsHard(src);
            SetMatching(m, new[] { "rim" }, new[] { "intens", "strength" }, hard ? 0.1f : 0.25f);
            SetMatching(m, new[] { "gloss", "smooth" }, null, hard ? 0.55f : 0.25f);
            AssetDatabase.CreateAsset(m, NewPath(folder, src));
            return m;
        }

        /// <summary>Sets every float property whose name contains one of <paramref name="any"/> (and one of
        /// <paramref name="also"/>, when given) and isn't a texture scale or toggle-free enum.</summary>
        static void SetMatching(Material m, string[] any, string[] also, float value)
        {
            var s = m.shader;
            for (int i = 0; i < s.GetPropertyCount(); i++)
            {
                var type = s.GetPropertyType(i);
                if (type != ShaderPropertyType.Float && type != ShaderPropertyType.Range) continue;
                string n = s.GetPropertyName(i).ToLowerInvariant();
                bool hit = false;
                foreach (var a in any) if (n.Contains(a)) hit = true;
                if (!hit) continue;
                if (also != null)
                {
                    bool second = false;
                    foreach (var a in also) if (n.Contains(a)) second = true;
                    if (!second) continue;
                }
                float v = value;
                if (type == ShaderPropertyType.Range)
                {
                    var lim = s.GetPropertyRangeLimits(i);
                    v = Mathf.Clamp(v, lim.x, lim.y);
                }
                m.SetFloat(s.GetPropertyName(i), v);
            }
        }
    }
}
