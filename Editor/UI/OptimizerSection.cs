using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>
    /// The Optimizer panel: Open in Blender and Quest variant buttons, upload size (measured like the VRChat SDK,
    /// with a live estimate), every performance stat with its rank for Quest or PC, and every PhysBone with a remove
    /// button. Stats update as soon as something changes.
    /// </summary>
    sealed class OptimizerSection : VisualElement
    {
        static bool? s_Mobile;
        static UploadSize.Result s_LastMeasure;
        static GameObject s_LastMeasured;

        readonly Label m_Name;
        readonly Button m_Quest, m_Pc, m_Measure, m_Blender, m_Fbx, m_Shaded, m_Variant, m_Outlines, m_Textures;
        readonly Toggle m_SdkSteps;
        readonly VisualElement m_Size, m_Stats, m_Bones;
        readonly Label m_Overall, m_BonesHeader;
        IVisualElementScheduledItem m_Pending;

        public OptimizerSection()
        {
            style.marginTop = 2;

            var top = UIUtil.Row(0);
            m_Name = new Label();
            m_Name.style.unityFontStyleAndWeight = FontStyle.Bold;
            m_Name.style.flexGrow = 1;
            m_Name.style.flexShrink = 1;
            m_Name.style.overflow = Overflow.Hidden;
            m_Name.style.textOverflow = TextOverflow.Ellipsis;
            top.Add(m_Name);
            m_Quest = SmallButton("Quest", () => SetMobile(true));
            m_Pc = SmallButton("PC", () => SetMobile(false));
            top.Add(m_Quest);
            top.Add(m_Pc);
            Add(top);

            m_Variant = WideButton("Create Quest Compatible Variant", "Duplicates the avatar beside itself (on its left, the right side as you face it) as Name/Quest with Quest materials, textures and outlines. The PC avatar keeps its own.",
                () => { if (AvatarSession.Avatar != null) { var q = QuestVariant.Create(AvatarSession.Avatar.gameObject); if (q != null) AvatarSession.SetAvatarFrom(q.transform); Schedule(); } });
            Add(m_Variant);
            m_Outlines = WideButton("Add Quest Outlines", "Adds outlines to the Name/Quest avatar matching the outline width and color of the Name/PC avatar's materials, the same way Create Quest Compatible Variant does. Nothing else is converted. Running it again replaces the outlines.",
                () => { if (AvatarSession.Avatar != null) { QuestVariant.AddOutlines(AvatarSession.Avatar.gameObject); Schedule(); } });
            Add(m_Outlines);
            m_Textures = WideButton("Optimize Quest Textures", "Runs only the texture optimizing step of Create Quest Compatible Variant on this avatar's own textures: each texture gets the smallest Android size that keeps its detail, with ASTC compression picked by what it's for, then the least detailed ones shrink until they fit the Quest download budget (Quest Variant Settings). Nothing is copied or converted, and PC settings aren't changed, so it looks the same on PC. Ctrl+Z doesn't undo texture settings.",
                () => { if (AvatarSession.Avatar != null) { QuestVariant.OptimizeTextures(AvatarSession.Avatar.gameObject); Schedule(); } });
            Add(m_Textures);
            m_Blender = WideButton("Open in Blender", "Opens Blender with a new scene holding this avatar: meshes, armature, blend shapes and textures, set up with Blender materials. Clothing linked with VRCFury Armature Link sits on the avatar's own bones. Objects hidden in Unity stay hidden. Nothing in Unity changes.",
                () => { if (AvatarSession.Avatar != null) BlenderBridge.Open(AvatarSession.Avatar.gameObject); });
            Add(m_Blender);
            m_Fbx = WideButton("Export FBX (Blender / Resonite)", "Saves the avatar as an FBX in one click, built by Blender in the background: clothing and accessories linked with VRCFury Armature Link (or Modular Avatar Merge Armature) are joined to the avatar's own bones, and props parented under bones ride on them, so everything moves together for animating or in Resonite. Textures are embedded. Objects hidden in Unity are left out. Nothing in Unity changes.",
                () => { if (AvatarSession.Avatar != null) BlenderBridge.ExportFbx(AvatarSession.Avatar.gameObject); });
            Add(m_Fbx);
            var styleField = new EnumField("Style", BlenderBridge.CurrentStyle)
            {
                tooltip = "How the avatar's materials look in Blender, for both buttons above.\n\n" +
                          "Toon: live toon shading like Poiyomi, a two-tone light step with the material's shadow color, glow and outlines.\n\n" +
                          "Shaded: realistic shading, with light falloff, soft self-shadows, soft sheen on fur, hair and cloth, glow and outlines.\n\n" +
                          "An FBX keeps the textures, glow and how shiny each material is (it can't hold node setups or outlines).",
            };
            styleField.style.marginLeft = 0;
            styleField.style.marginRight = 0;
            styleField.style.marginTop = 4;
            styleField.labelElement.style.minWidth = 40;
            styleField.RegisterValueChangedCallback(e => BlenderBridge.CurrentStyle = (BlenderBridge.Style)e.newValue);
            Add(styleField);
            m_Shaded = WideButton("Convert to Shaded (VRChat)", "Gives this avatar new materials with the Shaded look, made for VRChat. Name/PC: the Avi Tools Shaded shader, with smooth light, a soft shine, sheen on soft surfaces, glow and outlines. Name/Quest: VRChat's Toon Standard with its Realistic Very Soft shading, the closest Quest allows. Avatars named neither way follow the PC / Quest switch above. The current materials aren't changed or deleted: new ones are made in Assets/Avi Tools/Shaded and put on the avatar, and Ctrl+Z puts the old ones back.",
                () => { if (AvatarSession.Avatar != null) ShadedConverter.Convert(AvatarSession.Avatar.gameObject, Mobile); });
            Add(m_Shaded);

            Add(UIUtil.Separator());
            Add(Header("Upload size"));
            m_Size = new VisualElement();
            Add(m_Size);
            var measureRow = UIUtil.Row(4);
            m_Measure = new Button(Measure) { text = "Measure exactly" };
            m_Measure.style.flexGrow = 1;
            m_Measure.style.marginLeft = 0;
            m_Measure.style.marginRight = 2;
            m_Measure.tooltip = "Builds the avatar into a bundle for the platform, as the VRChat SDK does before upload, and reads its size. Takes a few seconds (longer the first time for Quest).";
            measureRow.Add(m_Measure);
            Add(measureRow);
            m_SdkSteps = new Toggle("Run VRCFury / NDMF build steps") { value = EditorPrefs.GetBool("AviTools.Optimizer.SdkSteps", true) };
            m_SdkSteps.tooltip = "Measure the avatar as it is after the SDK's build steps (VRCFury, Modular Avatar and other NDMF tools), like an upload. They run on a temporary copy.";
            m_SdkSteps.style.marginLeft = 0;
            m_SdkSteps.RegisterValueChangedCallback(e => EditorPrefs.SetBool("AviTools.Optimizer.SdkSteps", e.newValue));
            Add(m_SdkSteps);

            Add(UIUtil.Separator());
            var rankRow = UIUtil.Row(2);
            var perf = Header("Performance");
            perf.style.flexGrow = 1;
            rankRow.Add(perf);
            m_Overall = new Label();
            m_Overall.style.unityFontStyleAndWeight = FontStyle.Bold;
            rankRow.Add(m_Overall);
            Add(rankRow);
            m_Stats = new VisualElement();
            Add(m_Stats);

            Add(UIUtil.Separator());
            m_BonesHeader = Header("PhysBones");
            Add(m_BonesHeader);
            m_Bones = new VisualElement();
            Add(m_Bones);

            UIUtil.WhileAttached(this, () =>
            {
                AvatarSession.AvatarChanged += Schedule;
                EditorApplication.hierarchyChanged += Schedule;
                Undo.undoRedoPerformed += Schedule;
                Undo.postprocessModifications += OnModified;
                Refresh();
            }, () =>
            {
                AvatarSession.AvatarChanged -= Schedule;
                EditorApplication.hierarchyChanged -= Schedule;
                Undo.undoRedoPerformed -= Schedule;
                Undo.postprocessModifications -= OnModified;
            });
        }

        UndoPropertyModification[] OnModified(UndoPropertyModification[] mods)
        {
            Schedule();
            return mods;
        }

        bool Mobile
        {
            get
            {
                if (s_Mobile.HasValue) return s_Mobile.Value;
                var a = AvatarSession.Avatar;
                if (a != null && a.name.EndsWith("/Quest", StringComparison.OrdinalIgnoreCase)) return true;
                if (a != null && a.name.EndsWith("/PC", StringComparison.OrdinalIgnoreCase)) return false;
                return EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android;
            }
        }

        void SetMobile(bool mobile)
        {
            s_Mobile = mobile;
            Refresh();
        }

        void Schedule()
        {
            m_Pending?.Pause();
            m_Pending = schedule.Execute(Refresh).StartingIn(150);
        }

        void Refresh()
        {
            var avatar = AvatarSession.Avatar;
            bool mobile = Mobile;
            UIUtil.SetOn(m_Quest, mobile);
            UIUtil.SetOn(m_Pc, !mobile);
            m_Name.text = avatar != null ? avatar.name : "Pick an avatar in the Scene view or Hierarchy";
            m_Blender.SetEnabled(avatar != null);
            m_Fbx.SetEnabled(avatar != null);
            m_Shaded.SetEnabled(avatar != null);
            m_Variant.SetEnabled(avatar != null);
            m_Variant.style.display = avatar != null && avatar.name.EndsWith("/Quest", StringComparison.OrdinalIgnoreCase) ? DisplayStyle.None : DisplayStyle.Flex;
            m_Outlines.style.display = avatar != null && (avatar.name.EndsWith("/Quest", StringComparison.OrdinalIgnoreCase) || avatar.name.EndsWith("/PC", StringComparison.OrdinalIgnoreCase)) ? DisplayStyle.Flex : DisplayStyle.None;
            m_Textures.SetEnabled(avatar != null);
            m_Measure.SetEnabled(avatar != null);
            m_Size.Clear();
            m_Stats.Clear();
            m_Bones.Clear();
            m_Overall.text = "";
            if (avatar == null) return;

            var stats = AvatarStats.Compute(avatar, mobile);

            // ---- size
            long cLimit = mobile ? UploadSize.AndroidCompressedLimit : UploadSize.PcCompressedLimit;
            long uLimit = mobile ? UploadSize.AndroidUncompressedLimit : UploadSize.PcUncompressedLimit;
            var target = mobile ? BuildTarget.Android : BuildTarget.StandaloneWindows64;
            var m = s_LastMeasure;
            if (m != null && s_LastMeasured == avatar.gameObject && m.target == target)
            {
                if (m.error != null) m_Size.Add(Note("Couldn't measure: " + m.error, true));
                else
                {
                    m_Size.Add(SizeRow("Download (compressed)", m.compressed, cLimit));
                    m_Size.Add(SizeRow("Uncompressed", m.uncompressed, uLimit));
                    m_Size.Add(Note($"Measured {m.when:HH:mm} for {(mobile ? "Quest" : "PC")}. Measure again after changes.", false));
                }
            }
            else
            {
                long estimate = stats.textureBytes + AvatarStats.MeshBytes(avatar);
                m_Size.Add(SizeRow("Uncompressed (estimate)", estimate, uLimit));
                m_Size.Add(Note("Download size needs a build: press Measure exactly.", false));
            }
            if (!UploadSize.CanBuild(target))
                m_Size.Add(Note(mobile ? "Unity's Android Build Support isn't installed, so the Quest size can't be measured." : "Unity's Windows Build Support isn't installed.", true));
            m_Measure.text = "Measure exactly (" + (mobile ? "Quest" : "PC") + ")";

            // ---- stats
            m_Overall.text = AvatarStats.RankName(stats.overall);
            m_Overall.style.color = RankColor(stats.overall);
            foreach (var r in stats.rows)
                if (!r.label.StartsWith("PhysBone")) m_Stats.Add(StatRow(r));

            // ---- physbones
            m_BonesHeader.text = $"PhysBones ({stats.pbComponents})";
            // Counts against Quest's limits (over these, Quest removes every PhysBone on the avatar).
            m_Bones.Add(LimitRow("Components", stats.pbComponents, 8));
            m_Bones.Add(LimitRow("Transforms", stats.pbTransforms, 64));
            m_Bones.Add(LimitRow("Colliders", stats.pbColliders, 16));
            m_Bones.Add(LimitRow("Collision checks", stats.pbChecks, 64));
            if (stats.physBones.Count > 0) m_Bones.Add(UIUtil.Separator());
            foreach (var pb in stats.physBones) m_Bones.Add(BoneRow(pb, avatar));
        }

        void Measure()
        {
            var avatar = AvatarSession.Avatar;
            if (avatar == null) return;
            var target = Mobile ? BuildTarget.Android : BuildTarget.StandaloneWindows64;
            if (!UploadSize.CanBuild(target)) { Refresh(); return; }
            s_LastMeasure = UploadSize.Measure(avatar.gameObject, target, m_SdkSteps.value);
            s_LastMeasured = avatar.gameObject;
            Refresh();
        }

        // ------------------------------------------------------------------ rows

        static VisualElement SizeRow(string label, long bytes, long limit)
        {
            var row = UIUtil.Row(2);
            var l = new Label(label);
            l.style.flexGrow = 1;
            row.Add(l);
            var v = new Label(UploadSize.Mb(bytes) + " / " + (limit / (1024 * 1024)) + " MB");
            v.style.color = bytes > limit ? RankColor(AvatarStats.Rank.VeryPoor) : bytes > limit * 0.85 ? RankColor(AvatarStats.Rank.Poor) : RankColor(AvatarStats.Rank.Excellent);
            row.Add(v);
            return row;
        }

        static VisualElement LimitRow(string label, int count, int questLimit)
        {
            var row = UIUtil.Row(1);
            var l = new Label(label);
            l.style.flexGrow = 1;
            row.Add(l);
            var v = new Label(count.ToString("N0") + " / " + questLimit.ToString("N0"));
            v.style.color = RankColor(count > questLimit ? AvatarStats.Rank.VeryPoor : count > questLimit * 0.75f ? AvatarStats.Rank.Poor : AvatarStats.Rank.Excellent);
            v.tooltip = "Quest limit: " + questLimit;
            row.Add(v);
            return row;
        }

        static VisualElement StatRow(AvatarStats.Row r)
        {
            var row = UIUtil.Row(1);
            var l = new Label(r.label);
            l.style.flexGrow = 1;
            l.style.flexShrink = 1;
            row.Add(l);
            var v = new Label(r.text);
            v.style.marginRight = 6;
            if (r.hardCap > 0 && r.value > r.hardCap)
            {
                v.style.color = RankColor(AvatarStats.Rank.VeryPoor);
                v.tooltip = $"Over Quest's hard limit of {r.hardCap:N0}: every component of this kind is removed on Quest.";
            }
            row.Add(v);
            var rank = new Label(AvatarStats.RankName(r.rank));
            rank.style.width = 62;
            rank.style.unityTextAlign = TextAnchor.MiddleRight;
            rank.style.color = RankColor(r.rank);
            row.Add(rank);
            return row;
        }

        VisualElement BoneRow(AvatarStats.PhysBoneInfo pb, Transform avatar)
        {
            var row = UIUtil.Row(2);
            var name = new Button(() =>
            {
                if (pb.component == null) return;
                EditorGUIUtility.PingObject(pb.component.gameObject);
            }) { text = pb.component.gameObject.name, tooltip = Path(pb.component.transform, avatar) + "\nClick to show it in the Hierarchy." };
            name.style.flexGrow = 1;
            name.style.flexShrink = 1;
            name.style.unityTextAlign = TextAnchor.MiddleLeft;
            name.style.marginLeft = 0;
            name.style.overflow = Overflow.Hidden;
            row.Add(name);
            var info = new Label($"{pb.transforms} bones" + (pb.colliders > 0 ? $" · {pb.colliders} col" : ""));
            info.style.marginRight = 4;
            info.style.flexShrink = 0;
            info.tooltip = $"{pb.transforms} transforms, {pb.colliders} colliders, {pb.checks} collision checks";
            row.Add(info);
            var remove = new Button(() =>
            {
                if (pb.component == null) return;
                Undo.DestroyObjectImmediate(pb.component);
                Refresh();
            }) { text = "Remove", tooltip = "Removes this PhysBone component (Ctrl+Z brings it back)." };
            remove.style.marginRight = 0;
            remove.style.flexShrink = 0;
            row.Add(remove);
            return row;
        }

        static string Path(Transform t, Transform root)
        {
            var parts = new List<string>();
            for (var p = t; p != null && p != root; p = p.parent) parts.Add(p.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        static Label Header(string text)
        {
            var l = new Label(text);
            l.style.unityFontStyleAndWeight = FontStyle.Bold;
            l.style.marginTop = 2;
            return l;
        }

        static Label Note(string text, bool warn)
        {
            var l = new Label(text);
            l.style.whiteSpace = WhiteSpace.Normal;
            l.style.marginTop = 2;
            l.style.fontSize = 11;
            l.style.color = warn ? RankColor(AvatarStats.Rank.Poor) : new StyleColor(EditorGUIUtility.isProSkin ? new Color(0.65f, 0.65f, 0.65f) : new Color(0.35f, 0.35f, 0.35f));
            return l;
        }

        static Button SmallButton(string text, Action onClick)
        {
            var b = new Button(onClick) { text = text };
            b.style.marginLeft = 2;
            b.style.marginRight = 0;
            b.style.minWidth = 44;
            return b;
        }

        static Button WideButton(string text, string tooltip, Action onClick)
        {
            var b = new Button(onClick) { text = text, tooltip = tooltip };
            b.style.marginLeft = 0;
            b.style.marginRight = 0;
            b.style.marginTop = 4;
            b.style.height = 24;
            return b;
        }

        static Color RankColor(AvatarStats.Rank r)
        {
            switch (r)
            {
                case AvatarStats.Rank.Excellent: return new Color(0.35f, 0.8f, 0.45f);
                case AvatarStats.Rank.Good: return new Color(0.55f, 0.8f, 0.35f);
                case AvatarStats.Rank.Medium: return new Color(0.9f, 0.78f, 0.3f);
                case AvatarStats.Rank.Poor: return new Color(0.95f, 0.55f, 0.25f);
                default: return new Color(0.95f, 0.35f, 0.3f);
            }
        }
    }
}
