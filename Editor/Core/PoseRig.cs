using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// The avatar's deforming bones as a tree, with a head and tail per bone for drawing and picking.
    ///
    /// Besides the body's armature this takes in what is attached to it: bones of clothing and accessories parented
    /// under the avatar's bones, rigid objects (props, hats) parented to a bone, and clothing armatures joined by a
    /// VRCFury Armature Link or Modular Avatar Merge Armature. Linked bones are shown where they hang after the build:
    /// a clothing bone that merges into an avatar bone isn't drawn (the avatar bone stands for it) but follows it while
    /// posing, and its unmatched bones (skirts, tails, hoods) hang from the avatar bone and follow it too.
    /// </summary>
    public sealed class PoseRig
    {
        public sealed class Bone
        {
            public Transform t;
            public Bone parent;
            public readonly List<Bone> children = new List<Bone>();
            public Bone tailChild;      // child the bone points at (null for leaf bones)
            public int descendants;
            public bool hidden;         // follows another bone and isn't drawn or picked (merged clothing bones)
            public Transform follow;    // the avatar bone this one is linked to: posing that bone carries this one along
            internal Vector3 followPos;
            internal Quaternion followRot = Quaternion.identity;
        }

        public readonly Transform Avatar;
        public readonly List<Bone> Bones = new List<Bone>();
        readonly Dictionary<Transform, Bone> m_ByTransform = new Dictionary<Transform, Bone>();
        readonly List<Bone> m_Followers = new List<Bone>();

        public PoseRig(Transform avatar)
        {
            Avatar = avatar;
            var links = ArmatureLinks.Find(avatar.gameObject);

            var used = new HashSet<Transform>();
            foreach (var smr in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                foreach (var b in smr.bones)
                    if (b != null && b.IsChildOf(avatar) && b != avatar) used.Add(b);

            // Outfits often carry their own copy of the armature. When the avatar is humanoid, only the body's
            // armature and what is linked to it are shown, so loose duplicate bones don't stack on top of each other.
            Transform armature = null;
            var animator = avatar.GetComponent<Animator>();
            if (animator != null && animator.isHuman)
            {
                var hips = animator.GetBoneTransform(HumanBodyBones.Hips);
                if (hips != null) armature = hips.parent != null && hips.parent != avatar ? hips.parent : hips;
            }

            bool Linked(Transform t)
            {
                for (; t != null && t != avatar; t = t.parent)
                    if (links.Merged.ContainsKey(t) || links.Reparented.ContainsKey(t)) return true;
                return false;
            }
            bool Keep(Transform t) => armature == null || t.IsChildOf(armature) || Linked(t);

            foreach (var t in used)
                if (Keep(t)) Add(t);

            // Rigid objects parented to a bone (a hat, a prop in the hand) pose as a bone of their own.
            foreach (var mr in avatar.GetComponentsInChildren<MeshRenderer>(true))
            {
                var t = mr.transform;
                if (t == avatar || m_ByTransform.ContainsKey(t) || !Keep(t)) continue;
                if (HasBoneAbove(t) || links.Reparented.ContainsKey(t)) Add(t);
            }

            // Linked objects: each follows the avatar bone it joins. Merged ones are the avatar bone after the build,
            // so only the avatar bone is drawn; reparented ones (whole props, "merge as children") stay their own bone
            // unless they sit right on the avatar bone.
            foreach (var kv in links.Reparented)
            {
                var to = links.Resolve(kv.Value);
                if (kv.Key == null || to == null || !kv.Key.IsChildOf(avatar)) continue;
                bool shown = m_ByTransform.TryGetValue(kv.Key, out var bone);
                if (!shown) bone = Add(kv.Key);
                bone.follow = to;
                bone.hidden = !shown || (kv.Key.position - to.position).sqrMagnitude < 1e-6f;
            }
            foreach (var kv in links.Merged)
            {
                var to = links.Resolve(kv.Value);
                if (kv.Key == null || to == null || !kv.Key.IsChildOf(avatar)) continue;
                if (!m_ByTransform.TryGetValue(kv.Key, out var bone)) bone = Add(kv.Key);
                bone.follow = to;
                bone.hidden = true;
            }

            // Tree of the shown bones, joined the way they hang after linking.
            foreach (var bone in Bones)
            {
                if (bone.hidden) continue;
                int guard = 0;
                for (var p = links.Parent(bone.t); p != null && p != avatar && guard < 256; p = links.Parent(p), guard++)
                    if (m_ByTransform.TryGetValue(p, out var pb) && !pb.hidden && pb != bone) { bone.parent = pb; pb.children.Add(bone); break; }
            }

            // Parents before children, so applying a pose top-down is stable.
            var treeDepth = new Dictionary<Bone, int>();
            int TreeDepth(Bone b)
            {
                int d = 0;
                for (var p = b.parent; p != null && d < 1024; p = p.parent) d++;
                return d;
            }
            foreach (var b in Bones) treeDepth[b] = TreeDepth(b);
            Bones.Sort((a, b) =>
            {
                int c = treeDepth[a].CompareTo(treeDepth[b]);
                return c != 0 ? c : Depth(a.t).CompareTo(Depth(b.t));
            });
            for (int i = Bones.Count - 1; i >= 0; i--)
            {
                var b = Bones[i];
                foreach (var c in b.children) b.descendants += 1 + c.descendants;
                // Point at the bone's own chain first: linked clothing bones hanging from it (a hood on the head, a
                // skirt on the hips) shouldn't turn it.
                Bone best = null;
                bool bestOwn = false;
                foreach (var c in b.children)
                {
                    bool own = c.t.IsChildOf(b.t);
                    if (best == null || (own && !bestOwn) || (own == bestOwn && c.descendants > best.descendants))
                    {
                        best = c;
                        bestOwn = own;
                    }
                }
                b.tailChild = best;
            }

            foreach (var b in Bones)
                if (b.follow != null) m_Followers.Add(b);
            // A linked bone inside another linked bone is placed after it.
            m_Followers.Sort((a, b) => Depth(a.t).CompareTo(Depth(b.t)));
            Bind();
        }

        Bone Add(Transform t)
        {
            var bone = new Bone { t = t };
            m_ByTransform[t] = bone;
            Bones.Add(bone);
            return bone;
        }

        bool HasBoneAbove(Transform t)
        {
            for (var p = t.parent; p != null && p != Avatar; p = p.parent)
                if (m_ByTransform.ContainsKey(p)) return true;
            return false;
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

        /// <summary>
        /// Remembers where each linked bone sits relative to the avatar bone it follows. Call after a pose is applied
        /// (undo, reset) and after a linked bone itself was posed.
        /// </summary>
        public void Bind()
        {
            foreach (var b in m_Followers) Bind(b);
        }

        public void Bind(Bone b)
        {
            if (b == null || b.t == null || b.follow == null) return;
            b.followPos = b.follow.InverseTransformPoint(b.t.position);
            b.followRot = Quaternion.Inverse(b.follow.rotation) * b.t.rotation;
        }

        /// <summary>Moves the linked bones along with the avatar bones they follow, as they would move in VRChat.</summary>
        public void Follow()
        {
            foreach (var b in m_Followers)
            {
                if (b.t == null || b.follow == null) continue;
                var pos = b.follow.TransformPoint(b.followPos);
                var rot = b.follow.rotation * b.followRot;
                if ((b.t.position - pos).sqrMagnitude < 1e-12f && Quaternion.Angle(b.t.rotation, rot) < 1e-3f) continue;
                Undo.RecordObject(b.t, "Pose Bone");
                b.t.SetPositionAndRotation(pos, rot);
                PrefabUtility.RecordPrefabInstancePropertyModifications(b.t);
            }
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
