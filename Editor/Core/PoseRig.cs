using System.Collections.Generic;
using UnityEngine;

namespace AviTools
{
    /// <summary>The avatar's deforming bones as a tree, with a head and tail per bone for drawing and picking.</summary>
    public sealed class PoseRig
    {
        public sealed class Bone
        {
            public Transform t;
            public Bone parent;
            public readonly List<Bone> children = new List<Bone>();
            public Bone tailChild;      // child the bone points at (null for leaf bones)
            public int descendants;
        }

        public readonly Transform Avatar;
        public readonly List<Bone> Bones = new List<Bone>();
        readonly Dictionary<Transform, Bone> m_ByTransform = new Dictionary<Transform, Bone>();

        public PoseRig(Transform avatar)
        {
            Avatar = avatar;
            var used = new HashSet<Transform>();
            foreach (var smr in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                foreach (var b in smr.bones)
                    if (b != null && b.IsChildOf(avatar) && b != avatar) used.Add(b);

            // Outfits often carry their own copy of the armature. When the avatar is humanoid, only the body's
            // armature is shown, so duplicate bones from clothing don't stack on top of each other.
            Transform armature = null;
            var animator = avatar.GetComponent<Animator>();
            if (animator != null && animator.isHuman)
            {
                var hips = animator.GetBoneTransform(HumanBodyBones.Hips);
                if (hips != null) armature = hips.parent != null && hips.parent != avatar ? hips.parent : hips;
            }

            foreach (var t in used)
            {
                if (armature != null && !t.IsChildOf(armature)) continue;
                var bone = new Bone { t = t };
                m_ByTransform[t] = bone;
                Bones.Add(bone);
            }

            foreach (var bone in Bones)
            {
                for (var p = bone.t.parent; p != null && p != avatar; p = p.parent)
                    if (m_ByTransform.TryGetValue(p, out var pb)) { bone.parent = pb; pb.children.Add(bone); break; }
            }

            // Parents before children, so applying a pose top-down is stable.
            Bones.Sort((a, b) => Depth(a.t).CompareTo(Depth(b.t)));
            for (int i = Bones.Count - 1; i >= 0; i--)
            {
                var b = Bones[i];
                foreach (var c in b.children) b.descendants += 1 + c.descendants;
                Bone best = null;
                foreach (var c in b.children)
                    if (best == null || c.descendants > best.descendants) best = c;
                b.tailChild = best;
            }
        }

        static int Depth(Transform t)
        {
            int d = 0;
            for (; t != null; t = t.parent) d++;
            return d;
        }

        public bool TryGet(Transform t, out Bone bone)
        {
            bone = null;
            return t != null && m_ByTransform.TryGetValue(t, out bone);
        }

        public Vector3 Head(Bone b) => b.t.position;

        public Vector3 Tail(Bone b)
        {
            if (b.tailChild != null)
            {
                var tail = b.tailChild.t.position;
                if ((tail - b.t.position).sqrMagnitude > 1e-8f) return tail;
            }
            // Leaf: continue in the parent's direction for half of the parent's length.
            if (b.parent != null)
            {
                var dir = b.t.position - b.parent.t.position;
                float len = dir.magnitude;
                if (len > 1e-5f) return b.t.position + dir / len * Mathf.Max(len * 0.5f, 0.01f);
            }
            return b.t.position + b.t.up * 0.05f;
        }
    }
}
