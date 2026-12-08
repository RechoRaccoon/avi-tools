using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Works out how clothing and accessories join the avatar's armature at build time, so an export can put them on
    /// the avatar's own bones the way they move in VRChat. Reads VRCFury Armature Link and Modular Avatar Merge
    /// Armature components by reflection (neither package has to be installed) and never changes the scene.
    ///
    /// The result is two maps:
    /// <list type="bullet">
    /// <item><see cref="Merged"/>: a clothing bone that becomes an avatar bone (same name under the linked bone). Its
    /// skin weights move onto the avatar bone and its children hang from the avatar bone.</item>
    /// <item><see cref="Reparented"/>: a clothing bone or object that stays its own bone but is parented to an avatar
    /// bone (unmatched bones in "merge as children" mode, or the whole linked object in "reparent root" mode).</item>
    /// </list>
    /// </summary>
    sealed class ArmatureLinks
    {
        public readonly Dictionary<Transform, Transform> Merged = new Dictionary<Transform, Transform>();
        public readonly Dictionary<Transform, Transform> Reparented = new Dictionary<Transform, Transform>();
        public readonly List<string> Notes = new List<string>();
        public int Links { get; private set; }

        readonly Transform m_Root;
        readonly Animator m_Animator;

        ArmatureLinks(Transform root)
        {
            m_Root = root;
            m_Animator = root.GetComponent<Animator>();
        }

        /// <summary>The bone <paramref name="t"/> ends up as once merged bones are folded into the avatar's.</summary>
        public Transform Resolve(Transform t)
        {
            for (int guard = 0; t != null && guard < 64 && Merged.TryGetValue(t, out var to); guard++) t = to;
            return t;
        }

        /// <summary>The parent of <paramref name="t"/> after linking, already resolved.</summary>
        public Transform Parent(Transform t)
        {
            if (t == null) return null;
            var p = Reparented.TryGetValue(t, out var rp) ? rp : t.parent;
            return Resolve(p);
        }

        public static ArmatureLinks Find(GameObject avatar)
        {
            var links = new ArmatureLinks(avatar.transform);
            foreach (var mb in avatar.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                var type = mb.GetType();
                try
                {
                    if (type.Name == "VRCFury")
                        foreach (var feature in VrcFuryFeatures(mb))
                            if (feature != null && feature.GetType().Name == "ArmatureLink")
                                links.AddVrcFury(mb.transform, feature);
                    if (type.Name == "ModularAvatarMergeArmature")
                        links.AddModularAvatar(mb);
                }
                catch (Exception e)
                {
                    links.Notes.Add(mb.name + ": couldn't read link (" + e.Message + ")");
                }
            }
            return links;
        }

        // ------------------------------------------------------------------ VRCFury

        static IEnumerable<object> VrcFuryFeatures(MonoBehaviour mb)
        {
            // Current VRCFury: one feature per component in "content". Older: config.features list.
            var content = Get(mb, "content");
            if (content != null) yield return content;
            var config = Get(mb, "config");
            if (Get(config, "features") is IEnumerable list)
                foreach (var f in list) yield return f;
        }

        void AddVrcFury(Transform owner, object link)
        {
            var from = AsTransform(Get(link, "propBone")) ?? owner;
            if (from == null || !from.IsChildOf(m_Root)) return;

            Transform to = null;
            var linkTo = Get(link, "linkTo");
            if (linkTo is IEnumerable targets && !(linkTo is string))
            {
                // Several targets are fallbacks: the first one found on this avatar wins.
                foreach (var target in targets)
                {
                    to = LinkTarget(target);
                    if (to != null) break;
                }
            }
            else if (linkTo != null) to = LinkTarget(linkTo);
            if (to == null)
            {
                // Older versions: boneOnAvatar (humanoid bone) or bonePathOnAvatar.
                string path = Get(link, "bonePathOnAvatar") as string;
                if (!string.IsNullOrEmpty(path)) to = m_Root.Find(path);
                if (to == null && Get(link, "boneOnAvatar") is HumanBodyBones hb) to = Bone(hb);
            }
            if (to == null)
            {
                Notes.Add(from.name + ": Armature Link has no target bone on this avatar");
                return;
            }
            if (to == from || to.IsChildOf(from)) return;

            string mode = Get(link, "linkMode")?.ToString() ?? "Auto";
            string remove = Get(link, "removeBoneSuffix") as string;
            Link(from, to, mode, remove);
        }

        static Transform Matching(Transform from, string name, int depth)
        {
            if (from.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 || depth <= 0) return from;
            for (int i = 0; i < from.childCount; i++)
            {
                var c = from.GetChild(i);
                if (c.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) return c;
            }
            for (int i = 0; i < from.childCount; i++)
            {
                var found = Matching(from.GetChild(i), name, depth - 1);
                if (found != from.GetChild(i)) return found;
            }
            return from;
        }

        Transform LinkTarget(object target)
        {
            if (target == null) return null;
            Transform t = null;
            bool useBone = Get(target, "useBone") is bool ub && ub;
            bool useObj = Get(target, "useObj") is bool uo && uo;
            if (useBone && Get(target, "bone") is HumanBodyBones hb) t = Bone(hb);
            if (t == null && (useObj || !useBone)) t = AsTransform(Get(target, "obj"));
            string offset = Get(target, "offset") as string;
            if (t != null && !string.IsNullOrEmpty(offset)) t = t.Find(offset);
            return t != null && t.IsChildOf(m_Root) ? t : null;
        }

        // ------------------------------------------------------------------ Modular Avatar

        void AddModularAvatar(MonoBehaviour mb)
        {
            var from = mb.transform;
            var reference = Get(mb, "mergeTarget");
            Transform to = null;
            string path = Get(reference, "referencePath") as string;
            if (!string.IsNullOrEmpty(path)) to = m_Root.Find(path);
            if (to == null) to = AsTransform(Get(reference, "targetObject"));
            if (to == null || to == from || to.IsChildOf(from) || !to.IsChildOf(m_Root))
            {
                if (to == null) Notes.Add(from.name + ": Merge Armature has no target on this avatar");
                return;
            }
            string prefix = Get(mb, "prefix") as string ?? "";
            string suffix = Get(mb, "suffix") as string ?? "";
            // Merge Armature folds the root into the target and each same-named child (after prefix/suffix) into its
            // match, like VRCFury's skin rewrite.
            Links++;
            Merged[from] = to;
            MatchChildren(from, to, n => Strip(n, prefix, suffix), true);
        }

        static string Strip(string n, string prefix, string suffix)
        {
            if (prefix.Length > 0 && n.StartsWith(prefix, StringComparison.Ordinal)) n = n.Substring(prefix.Length);
            if (suffix.Length > 0 && n.EndsWith(suffix, StringComparison.Ordinal)) n = n.Substring(0, n.Length - suffix.Length);
            return n;
        }

        // ------------------------------------------------------------------ linking

        void Link(Transform from, Transform to, string mode, string remove)
        {
            Links++;
            if (mode == "ReparentRoot")
            {
                // The whole object moves under the bone, keeping its own bones.
                Reparented[from] = to;
                return;
            }

            // "Link From" is sometimes the clothing's root or its Armature object rather than the bone that matches
            // the target (Shirt/Armature instead of Shirt/Armature/Hips): step down to the matching bone.
            from = Matching(from, to.name, 3);

            // Bone names in the prop carry a suffix or prefix ("Hips.Shirt", "Shirt_Hips"). VRCFury guesses it from
            // the difference between the linked object's name and the target's when it's left empty.
            if (string.IsNullOrEmpty(remove))
            {
                int at = from.name.IndexOf(to.name, StringComparison.Ordinal);
                if (at >= 0 && from.name.Length > to.name.Length)
                    remove = from.name.Remove(at, to.name.Length);
            }
            string Clean(string n) => string.IsNullOrEmpty(remove) ? n : n.Replace(remove, "");

            bool merge = mode != "MergeAsChildren";
            if (merge) Merged[from] = to; else Reparented[from] = to;
            MatchChildren(from, to, Clean, merge);
        }

        /// <summary>
        /// Pairs each child of <paramref name="from"/> with the child of <paramref name="to"/> of the same (cleaned)
        /// name, recursively. Matched bones merge into their match (or sit under it when <paramref name="merge"/> is
        /// off); unmatched ones keep hanging from their parent, which has itself been merged or reparented.
        /// </summary>
        void MatchChildren(Transform from, Transform to, Func<string, string> clean, bool merge)
        {
            for (int i = 0; i < from.childCount; i++)
            {
                var child = from.GetChild(i);
                var match = FindChild(to, clean(child.name));
                if (match == null || match == child || match.IsChildOf(child)) continue;
                if (merge) Merged[child] = match; else Reparented[child] = match;
                MatchChildren(child, match, clean, merge);
            }
        }

        static Transform FindChild(Transform parent, string name)
        {
            Transform loose = null;
            for (int i = 0; i < parent.childCount; i++)
            {
                var c = parent.GetChild(i);
                if (c.name == name) return c;
                if (loose == null && string.Equals(c.name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)) loose = c;
            }
            return loose;
        }

        Transform Bone(HumanBodyBones b)
        {
            if (m_Animator == null || !m_Animator.isHuman || b < 0 || b >= HumanBodyBones.LastBone) return null;
            return m_Animator.GetBoneTransform(b);
        }

        // ------------------------------------------------------------------ reflection

        static Transform AsTransform(object o)
        {
            if (o is GameObject go) return go != null ? go.transform : null;
            if (o is Component c) return c != null ? c.transform : null;
            return null;
        }

        static object Get(object o, string name)
        {
            if (o == null) return null;
            for (var type = o.GetType(); type != null; type = type.BaseType)
            {
                var f = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (f != null) return f.GetValue(o);
                var p = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (p != null && p.GetIndexParameters().Length == 0)
                {
                    try { return p.GetValue(o); } catch (Exception) { return null; }
                }
            }
            return null;
        }
    }
}
