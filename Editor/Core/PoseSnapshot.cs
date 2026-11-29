using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>A complete pose: local transforms of every bone plus every blendshape weight.</summary>
    public sealed class PoseSnapshot
    {
        Transform[] m_Bones;
        Vector3[] m_Pos;
        Quaternion[] m_Rot;
        Vector3[] m_Scale;
        SkinnedMeshRenderer[] m_Renderers;
        float[][] m_Weights;

        public static PoseSnapshot Capture(PoseRig rig)
        {
            var s = new PoseSnapshot();
            int n = rig.Bones.Count;
            s.m_Bones = new Transform[n];
            s.m_Pos = new Vector3[n];
            s.m_Rot = new Quaternion[n];
            s.m_Scale = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var t = rig.Bones[i].t;
                s.m_Bones[i] = t;
                if (t == null) continue;
                s.m_Pos[i] = t.localPosition;
                s.m_Rot[i] = t.localRotation;
                s.m_Scale[i] = t.localScale;
            }
            var smrs = BlendshapeRenderers(rig.Avatar);
            s.m_Renderers = smrs.ToArray();
            s.m_Weights = new float[smrs.Count][];
            for (int r = 0; r < smrs.Count; r++)
            {
                var w = new float[smrs[r].sharedMesh.blendShapeCount];
                for (int i = 0; i < w.Length; i++) w[i] = smrs[r].GetBlendShapeWeight(i);
                s.m_Weights[r] = w;
            }
            return s;
        }

        /// <summary>
        /// The rest pose: the prefab's own values when the avatar is a prefab instance, otherwise the bind pose
        /// stored in the meshes. Blendshapes come from the prefab, or zero.
        /// </summary>
        public static PoseSnapshot Rest(PoseRig rig)
        {
            var s = Capture(rig);
            var restWorld = BindPoseWorld(rig.Avatar);
            for (int i = 0; i < s.m_Bones.Length; i++)
            {
                var t = s.m_Bones[i];
                if (t == null) continue;
                var source = PrefabUtility.GetCorrespondingObjectFromSource(t);
                if (source != null)
                {
                    s.m_Pos[i] = source.localPosition;
                    s.m_Rot[i] = source.localRotation;
                    s.m_Scale[i] = source.localScale;
                    continue;
                }
                if (!restWorld.TryGetValue(t, out var world)) continue;
                var parentWorld = t.parent == null ? Matrix4x4.identity
                    : restWorld.TryGetValue(t.parent, out var pw) ? pw : t.parent.localToWorldMatrix;
                var local = parentWorld.inverse * world;
                s.m_Pos[i] = local.GetColumn(3);
                s.m_Rot[i] = local.rotation;
            }
            for (int r = 0; r < s.m_Renderers.Length; r++)
            {
                var smr = s.m_Renderers[r];
                var source = PrefabUtility.GetCorrespondingObjectFromSource(smr);
                var w = s.m_Weights[r];
                var mesh = smr.sharedMesh;
                for (int i = 0; i < w.Length; i++)
                {
                    string name = mesh.GetBlendShapeName(i);
                    // Hidden polygons stay hidden; a swapped mesh (polygons deleted or hidden) matches its prefab by name.
                    if (name == PolygonEdit.ShapeName) continue;
                    int si = source == null || source.sharedMesh == null ? -1
                        : source.sharedMesh == mesh ? i : source.sharedMesh.GetBlendShapeIndex(name);
                    w[i] = si >= 0 ? source.GetBlendShapeWeight(si) : 0f;
                }
            }
            return s;
        }

        static Dictionary<Transform, Matrix4x4> BindPoseWorld(Transform avatar)
        {
            var result = new Dictionary<Transform, Matrix4x4>();
            foreach (var smr in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mesh = smr.sharedMesh;
                if (mesh == null) continue;
                var bones = smr.bones;
                var bind = mesh.bindposes;
                var meshToWorld = smr.transform.localToWorldMatrix;
                for (int i = 0; i < bones.Length && i < bind.Length; i++)
                    if (bones[i] != null && !result.ContainsKey(bones[i]))
                        result[bones[i]] = meshToWorld * bind[i].inverse;
            }
            return result;
        }

        public static List<SkinnedMeshRenderer> BlendshapeRenderers(Transform avatar)
        {
            var list = new List<SkinnedMeshRenderer>();
            foreach (var smr in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (smr.sharedMesh != null && smr.sharedMesh.blendShapeCount > 0) list.Add(smr);
            return list;
        }

        public bool SameAs(PoseSnapshot o)
        {
            if (o == null || o.m_Bones.Length != m_Bones.Length || o.m_Renderers.Length != m_Renderers.Length) return false;
            for (int i = 0; i < m_Bones.Length; i++)
                if (o.m_Bones[i] != m_Bones[i] || o.m_Pos[i] != m_Pos[i] || o.m_Rot[i] != m_Rot[i] || o.m_Scale[i] != m_Scale[i]) return false;
            for (int r = 0; r < m_Renderers.Length; r++)
            {
                if (o.m_Renderers[r] != m_Renderers[r] || o.m_Weights[r].Length != m_Weights[r].Length) return false;
                for (int i = 0; i < m_Weights[r].Length; i++)
                    if (!Mathf.Approximately(o.m_Weights[r][i], m_Weights[r][i])) return false;
            }
            return true;
        }

        /// <summary>Applies the pose as one Unity undo step (keys every change while the Animation window records).</summary>
        public void Apply(string undoName)
        {
            var objs = new List<Object>();
            foreach (var t in m_Bones) if (t != null) objs.Add(t);
            foreach (var r in m_Renderers) if (r != null) objs.Add(r);
            Undo.RecordObjects(objs.ToArray(), undoName);

            for (int i = 0; i < m_Bones.Length; i++)
            {
                var t = m_Bones[i];
                if (t == null) continue;
                if (t.localPosition != m_Pos[i]) t.localPosition = m_Pos[i];
                if (t.localRotation != m_Rot[i]) t.localRotation = m_Rot[i];
                if (t.localScale != m_Scale[i]) t.localScale = m_Scale[i];
            }
            for (int r = 0; r < m_Renderers.Length; r++)
            {
                var smr = m_Renderers[r];
                if (smr == null) continue;
                var w = m_Weights[r];
                for (int i = 0; i < w.Length && i < smr.sharedMesh.blendShapeCount; i++)
                    if (!Mathf.Approximately(smr.GetBlendShapeWeight(i), w[i])) smr.SetBlendShapeWeight(i, w[i]);
            }
            foreach (var o in objs) PrefabUtility.RecordPrefabInstancePropertyModifications(o);
        }
    }
}
