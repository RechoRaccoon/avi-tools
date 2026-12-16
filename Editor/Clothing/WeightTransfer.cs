using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AviTools
{
    /// <summary>
    /// Hierarchy right-click > Weight Paint From Body: skins a piece of clothing (a scarf, a shirt, a hat) to the
    /// avatar by copying the skin weights of the nearest body surface onto every vertex, so it bends with the body
    /// exactly where the body bends. Works on plain meshes (they become skinned meshes) and on skinned ones (their old
    /// weights are replaced). Only the avatar's body meshes are copied from, never hair, ears or other accessories.
    /// Parts picked with Select Polygons follow the body and the rest moves stiffly with what it's joined to; without
    /// a pick, parts sticking out from the body are found on their own. Bones can be left out (see
    /// <see cref="WeightPaintWindow"/>). One undo step.
    /// </summary>
    static class WeightTransfer
    {
        const string k_Menu = "GameObject/Weight Paint From Body…";
        const string k_Title = "Weight Paint From Body";
        const string k_Folder = "Assets/Avi Tools/Weighted Clothing";
        const int k_MaxInfluences = 4;
        const int k_SmoothPasses = 2;
        const float k_MinWeight = 0.02f;

        [MenuItem(k_Menu, false, 1)]
        static void Menu(MenuCommand cmd)
        {
            // A context-menu command runs once per selected object: only act once.
            if (cmd.context != null && Selection.gameObjects.Length > 1 && cmd.context != Selection.activeGameObject) return;
            var go = MeshObject(Selection.activeGameObject);
            if (!CanRun(go)) go = MeshObject(cmd.context as GameObject);
            if (CanRun(go)) WeightPaintWindow.Open(go);
        }

        [MenuItem(k_Menu, true)]
        static bool MenuValid()
        {
            foreach (var go in Selection.gameObjects)
                if (CanRun(MeshObject(go))) return true;
            return false;
        }

        /// <summary>
        /// The object holding the clothing's mesh: the object itself, or for a clothing prefab's top object (an
        /// Armature and a mesh under it) the mesh inside it, the biggest one if there are several.
        /// </summary>
        static GameObject MeshObject(GameObject go)
        {
            if (go == null || MeshOf(go) != null) return go;
            GameObject best = null;
            int most = -1;
            foreach (var r in go.GetComponentsInChildren<Renderer>(true))
            {
                var m = MeshOf(r.gameObject);
                if (m != null && m.vertexCount > most) { most = m.vertexCount; best = r.gameObject; }
            }
            return best;
        }

        static Mesh MeshOf(GameObject go)
        {
            if (go.TryGetComponent(out SkinnedMeshRenderer smr)) return smr.sharedMesh;
            if (go.TryGetComponent(out MeshRenderer _) && go.TryGetComponent(out MeshFilter mf)) return mf.sharedMesh;
            return null;
        }

        internal static bool CanRun(GameObject go) =>
            go != null && !EditorUtility.IsPersistent(go) && !Application.isPlaying && MeshOf(go) != null;

        /// <summary>Weights the clothing; bones in <paramref name="excluded"/> hand their share to their nearest kept parent.</summary>
        public static void Run(List<GameObject> targets, HashSet<Transform> excluded = null)
        {
            if (targets.Count == 0) return;
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(k_Title);
            int group = Undo.GetCurrentGroup();
            var problems = new List<string>();
            var done = new List<string>();
            try
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    EditorUtility.DisplayProgressBar(k_Title, targets[i].name, (float)i / targets.Count);
                    try
                    {
                        string problem = Transfer(targets[i], targets, excluded, null);
                        if (problem != null) problems.Add(targets[i].name + ": " + problem);
                        else done.Add(targets[i].name);
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                        problems.Add(targets[i].name + ": " + e.Message);
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Undo.CollapseUndoOperations(group);
                AvatarSession.MarkDirty();
            }

            if (done.Count > 0)
            {
                string msg = "Weight painted " + string.Join(", ", done) + " from the body";
                Debug.Log("Avi Tools: " + msg + ".");
                SceneView.lastActiveSceneView?.ShowNotification(new GUIContent(msg), 2.5);
            }
            if (problems.Count > 0)
                EditorUtility.DisplayDialog(k_Title, string.Join("\n\n", problems), "OK");
        }

        // ------------------------------------------------------------------ the transfer

        struct Source
        {
            public SkinnedMeshRenderer smr;
            public Transform[] bones;   // resolved through Armature Links
            public float humanoid;      // share of the weight on humanoid bones
        }

        /// <summary>
        /// The bones the body would give this clothing, strongest first, with the most weight each gets on any vertex.
        /// Nothing in the scene changes.
        /// </summary>
        public static List<(Transform bone, float weight)> Preview(GameObject go, out string problem)
        {
            var list = new List<(Transform, float)>();
            try { problem = Transfer(go, new List<GameObject> { go }, null, list); }
            catch (Exception e) { Debug.LogException(e); problem = e.Message; }
            finally { EditorUtility.ClearProgressBar(); }
            return list;
        }

        /// <summary>
        /// Weights one clothing object. Returns why it couldn't, or null when it worked. With <paramref name="preview"/>
        /// it only lists the bones it would use and changes nothing.
        /// </summary>
        static string Transfer(GameObject go, List<GameObject> skip, HashSet<Transform> excluded, List<(Transform, float)> preview)
        {
            var avatar = FindAvatar(go.transform, skip, out bool outside);
            if (avatar == null) return "no avatar found. Put the clothing inside the avatar in the Hierarchy and try again.";

            var sources = BodySources(avatar, skip);
            if (sources.Count == 0) return "the avatar has no visible skinned body mesh to copy weights from.";

            if (outside && preview == null)
            {
                // The weights point at the avatar's bones, so the clothing has to live inside the avatar to upload with it.
                Undo.SetTransformParent(go.transform, avatar, k_Title);
            }

            // ---- the body surface in its current pose, with each vertex's weights on avatar bones
            var bodyBones = new HashSet<Transform>();
            foreach (var s in sources)
            {
                foreach (var t in s.smr.bones) if (t != null) bodyBones.Add(t);
                foreach (var t in s.bones) if (t != null) bodyBones.Add(t);
            }
            var bones = new List<Transform>();
            var boneIndex = new Dictionary<Transform, int>();
            var srcPos = new List<Vector3>();
            var srcW = new List<(int b0, int b1, int b2, int b3, float w0, float w1, float w2, float w3)>();
            var srcTris = new List<int>();
            foreach (var s in sources)
            {
                var mesh = s.smr.sharedMesh;
                using (var am = new AvatarMesh(s.smr, mesh))
                {
                    am.Refresh(true);
                    var wv = am.WorldVertices;
                    var bw = mesh.boneWeights;
                    if (bw.Length != wv.Length) continue;
                    int baseV = srcPos.Count;
                    int Bone(int i, float w)
                    {
                        if (w <= 0f || i < 0 || i >= s.bones.Length || s.bones[i] == null) return -1;
                        var t = s.bones[i];
                        // A bone left out hands its share to its nearest parent that's kept (the avatar root at worst).
                        if (excluded != null)
                            while (t != null && t != avatar && excluded.Contains(t)) t = t.parent;
                        if (t == null) t = avatar;
                        if (!boneIndex.TryGetValue(t, out int id)) { id = bones.Count; bones.Add(t); boneIndex[t] = id; }
                        return id;
                    }
                    for (int v = 0; v < wv.Length; v++)
                    {
                        var w = bw[v];
                        srcPos.Add(wv[v]);
                        srcW.Add((Bone(w.boneIndex0, w.weight0), Bone(w.boneIndex1, w.weight1), Bone(w.boneIndex2, w.weight2), Bone(w.boneIndex3, w.weight3),
                            w.weight0, w.weight1, w.weight2, w.weight3));
                    }
                    var tris = am.Triangles;
                    for (int i = 0; i < tris.Length; i++) srcTris.Add(baseV + tris[i]);
                }
            }
            if (srcTris.Count == 0 || bones.Count == 0) return "the avatar's body mesh has no skin weights to copy.";

            // ---- the clothing as it looks now (blendshapes at zero, so their deltas can be rebuilt on top)
            var renderer = go.GetComponent<Renderer>();
            var clothSmr = renderer as SkinnedMeshRenderer;
            // Run again on clothing done before: start from the prefab's own mesh and bones, so parts on the clothing's
            // own bones (a leaf's physics chain) get those weights back even if an earlier run replaced them.
            if (clothSmr != null && preview == null) UseOriginal(clothSmr);
            var clothMesh = MeshOf(go);
            int shapeCount = clothSmr != null ? clothMesh.blendShapeCount : 0;
            var savedShapes = new float[shapeCount];
            for (int i = 0; i < shapeCount; i++) { savedShapes[i] = clothSmr.GetBlendShapeWeight(i); clothSmr.SetBlendShapeWeight(i, 0f); }

            Mesh built;
            Transform[] usedBones;
            var follows = new List<(Transform bone, float[] weights)>();
            Transform[] oldBones = null;
            Vector3[] clothWorld;
            try
            {
                using (var cloth = new AvatarMesh(renderer, clothMesh))
                {
                    cloth.Refresh(true);
                    clothWorld = cloth.WorldVertices;
                    int n = clothWorld.Length;
                    if (n == 0) return "the mesh has no vertices.";

                    // Vertices on a UV or hard-edge seam sit on top of each other: they get one shared weight so seams never tear.
                    var weld = Weld(clothWorld, out int welded, out var weldPos);
                    var adjacency = Adjacency(cloth.Triangles, weld, welded);

                    // The clothing's own bones (a leaf's physics chain): parts weighted to them keep those weights.
                    oldBones = clothSmr != null ? clothSmr.bones : null;
                    var oldWeights = clothSmr != null ? clothMesh.boneWeights : null;
                    float[] own = null;
                    var firstOf = new int[welded];
                    for (int i = n - 1; i >= 0; i--) firstOf[weld[i]] = i;
                    if (oldBones != null && oldWeights != null && oldWeights.Length == n)
                    {
                        var isOwn = new bool[oldBones.Length];
                        bool anyOwn = false;
                        for (int i = 0; i < oldBones.Length; i++)
                        {
                            isOwn[i] = oldBones[i] != null && !bodyBones.Contains(oldBones[i]) && !IsAncestorOfAny(oldBones[i], bones);
                            anyOwn |= isOwn[i];
                        }
                        if (anyOwn)
                        {
                            own = new float[welded];
                            float On(int i, float w) => i >= 0 && i < isOwn.Length && isOwn[i] ? w : 0f;
                            for (int v = 0; v < welded; v++)
                            {
                                var w = oldWeights[firstOf[v]];
                                own[v] = On(w.boneIndex0, w.weight0) + On(w.boneIndex1, w.weight1) + On(w.boneIndex2, w.weight2) + On(w.boneIndex3, w.weight3);
                            }
                        }
                    }

                    // ---- nearest body point for every clothing vertex, its weights blended across the body triangle
                    int B = bones.Count;
                    var dense = new float[welded * B];
                    var grid = new TriangleGrid(srcPos, srcTris);
                    var gap = new float[welded];
                    for (int v = 0; v < welded; v++)
                    {
                        if ((v & 255) == 0) EditorUtility.DisplayProgressBar(k_Title, go.name + ": reading the body", (float)v / welded);
                        if (!grid.Nearest(weldPos[v], out int tri, out var bary, out gap[v])) continue;
                        for (int k = 0; k < 3; k++)
                        {
                            float f = bary[k];
                            if (f <= 0f) continue;
                            var w = srcW[srcTris[tri * 3 + k]];
                            int o = v * B;
                            if (w.b0 >= 0) dense[o + w.b0] += f * w.w0;
                            if (w.b1 >= 0) dense[o + w.b1] += f * w.w1;
                            if (w.b2 >= 0) dense[o + w.b2] += f * w.w2;
                            if (w.b3 >= 0) dense[o + w.b3] += f * w.w3;
                        }
                    }

                    if (preview != null)
                    {
                        var max = new float[B];
                        for (int v = 0; v < welded; v++)
                            for (int b = 0; b < B; b++) max[b] = Mathf.Max(max[b], dense[v * B + b]);
                        for (int b = 0; b < B; b++)
                            if (max[b] >= k_MinWeight) preview.Add((bones[b], max[b]));
                        preview.Sort((x, y) => y.Item2.CompareTo(x.Item2));
                        return null;
                    }

                    // ---- parts picked with Select Polygons follow the body; without a pick, parts away from it are found
                    bool[] follow = null;
                    var mask = PolySelection.MaskOf(cloth);
                    if (mask != null && Array.IndexOf(mask, (byte)1) >= 0)
                    {
                        follow = new bool[welded];
                        var ct = cloth.Triangles;
                        for (int t = 0; t < mask.Length; t++)
                            if (mask[t] != 0)
                                for (int k = 0; k < 3; k++) follow[weld[ct[t * 3 + k]]] = true;
                    }

                    // ---- the other parts move as one piece with where they attach
                    var kept = new bool[welded];
                    var anchors = new List<(List<int> verts, float[] weights)>();
                    Stiffen(dense, B, gap, adjacency, weldPos, grid.Size, follow, own, kept, anchors);

                    // ---- a light blend with neighbours, so a fold that jumps between two body parts doesn't crease
                    var next = new float[dense.Length];
                    for (int pass = 0; pass < k_SmoothPasses; pass++)
                    {
                        for (int v = 0; v < welded; v++)
                        {
                            int o = v * B;
                            var nb = adjacency[v];
                            if (nb.Count == 0) { Array.Copy(dense, o, next, o, B); continue; }
                            float inv = 0.5f / nb.Count;
                            for (int b = 0; b < B; b++)
                            {
                                float sum = 0f;
                                foreach (int u in nb) sum += dense[u * B + b];
                                next[o + b] = dense[o + b] * 0.5f + sum * inv;
                            }
                        }
                        (dense, next) = (next, dense);
                    }

                    // ---- strongest four bones per vertex, normalized; only the bones actually used go on the renderer
                    var weights = new BoneWeight[welded];
                    var used = new Dictionary<Transform, int>();
                    var order = new List<Transform>();
                    int SlotOf(Transform bt)
                    {
                        if (!used.TryGetValue(bt, out int id)) { id = order.Count; order.Add(bt); used[bt] = id; }
                        return id;
                    }
                    var top = new int[k_MaxInfluences];
                    var topW = new float[k_MaxInfluences];
                    for (int v = 0; v < welded; v++)
                    {
                        if (kept[v])
                        {
                            // Rides its own bones, exactly as weighted before.
                            var ow = oldWeights[firstOf[v]];
                            int Old(int i, float w) => w > 0f && i >= 0 && i < oldBones.Length && oldBones[i] != null ? SlotOf(oldBones[i]) : 0;
                            weights[v] = new BoneWeight
                            {
                                boneIndex0 = Old(ow.boneIndex0, ow.weight0), weight0 = ow.weight0,
                                boneIndex1 = Old(ow.boneIndex1, ow.weight1), weight1 = ow.weight1,
                                boneIndex2 = Old(ow.boneIndex2, ow.weight2), weight2 = ow.weight2,
                                boneIndex3 = Old(ow.boneIndex3, ow.weight3), weight3 = ow.weight3,
                            };
                            continue;
                        }
                        int o = v * B;
                        for (int k = 0; k < k_MaxInfluences; k++) { top[k] = -1; topW[k] = 0f; }
                        for (int b = 0; b < B; b++)
                        {
                            float w = dense[o + b];
                            if (w <= topW[k_MaxInfluences - 1]) continue;
                            int k = k_MaxInfluences - 1;
                            while (k > 0 && w > topW[k - 1]) { top[k] = top[k - 1]; topW[k] = topW[k - 1]; k--; }
                            top[k] = b; topW[k] = w;
                        }
                        float total = 0f;
                        for (int k = 0; k < k_MaxInfluences; k++) total += topW[k];
                        for (int k = 0; k < k_MaxInfluences; k++)
                            if (top[k] < 0 || topW[k] < k_MinWeight * total) { top[k] = -1; topW[k] = 0f; }
                        total = 0f;
                        for (int k = 0; k < k_MaxInfluences; k++) total += topW[k];
                        if (total <= 0f) { top[0] = 0; topW[0] = 1f; total = 1f; }   // nothing found: ride the first bone
                        int Slot(int k) => top[k] < 0 ? 0 : SlotOf(bones[top[k]]);
                        weights[v] = new BoneWeight
                        {
                            boneIndex0 = Slot(0), weight0 = topW[0] / total,
                            boneIndex1 = Slot(1), weight1 = topW[1] / total,
                            boneIndex2 = Slot(2), weight2 = topW[2] / total,
                            boneIndex3 = Slot(3), weight3 = topW[3] / total,
                        };
                    }
                    if (order.Count == 0) order.Add(bones[0]);
                    usedBones = order.ToArray();

                    // Each own bone chain's top bone follows the band where its part touches, through a Parent Constraint.
                    foreach (var (verts, aw) in anchors)
                    {
                        var chain = new HashSet<Transform>();
                        foreach (int v in verts)
                        {
                            var ow = oldWeights[firstOf[v]];
                            void Use(int i, float w) { if (w > 0f && i >= 0 && i < oldBones.Length && oldBones[i] != null && !bodyBones.Contains(oldBones[i])) chain.Add(oldBones[i]); }
                            Use(ow.boneIndex0, ow.weight0); Use(ow.boneIndex1, ow.weight1); Use(ow.boneIndex2, ow.weight2); Use(ow.boneIndex3, ow.weight3);
                        }
                        foreach (var head in chain)
                        {
                            bool hasParentInChain = false;
                            for (var pp = head.parent; pp != null && !hasParentInChain; pp = pp.parent) hasParentInChain = chain.Contains(pp);
                            if (!hasParentInChain) follows.Add((head, aw));
                        }
                    }

                    built = Build(go.transform, clothMesh, cloth, clothSmr, weld, weights, usedBones);
                }
            }
            finally
            {
                for (int i = 0; i < shapeCount; i++) clothSmr.SetBlendShapeWeight(i, savedShapes[i]);
            }

            // ---- save the mesh and put it on a skinned renderer
            string folder = ProjectIO.EnsureFolder(k_Folder);
            AssetDatabase.CreateAsset(built, AssetDatabase.GenerateUniqueAssetPath(folder + "/" + ProjectIO.Safe(go.name) + ".asset"));

            var animator = avatar.GetComponent<Animator>();
            Transform rootBone = animator != null && animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Hips) : null;
            if (rootBone == null) rootBone = sources[0].smr.rootBone != null ? sources[0].smr.rootBone : avatar;

            var smr = clothSmr;
            if (smr == null)
            {
                var mr = (MeshRenderer)renderer;
                var mats = mr.sharedMaterials;
                var shadows = mr.shadowCastingMode;
                bool receive = mr.receiveShadows;
                var probes = mr.lightProbeUsage;
                var anchor = mr.probeAnchor;
                bool enabled = mr.enabled;
                Undo.DestroyObjectImmediate(mr);
                if (go.TryGetComponent(out MeshFilter mf)) Undo.DestroyObjectImmediate(mf);
                smr = Undo.AddComponent<SkinnedMeshRenderer>(go);
                smr.sharedMaterials = mats;
                smr.shadowCastingMode = shadows;
                smr.receiveShadows = receive;
                smr.lightProbeUsage = probes;
                smr.probeAnchor = anchor;
                smr.enabled = enabled;
            }
            else Undo.RecordObject(smr, k_Title);

            smr.sharedMesh = built;
            smr.bones = usedBones;
            smr.rootBone = rootBone;
            for (int i = 0; i < shapeCount && i < built.blendShapeCount; i++) smr.SetBlendShapeWeight(i, savedShapes[i]);
            var toRoot = rootBone.worldToLocalMatrix;
            var bounds = new Bounds(toRoot.MultiplyPoint3x4(clothWorld[0]), Vector3.zero);
            foreach (var p in clothWorld) bounds.Encapsulate(toRoot.MultiplyPoint3x4(p));
            bounds.Expand(bounds.size.magnitude * 0.1f);
            smr.localBounds = bounds;
            PrefabUtility.RecordPrefabInstancePropertyModifications(smr);

            // A Parent Constraint on a bone that a PhysBone swings would hold it still: follow with the first bone above
            // the swinging ones instead (the chain's root), and take away constraints an earlier run put on the chain.
            var swung = PhysBoneDriven(avatar);
            if (oldBones != null)
                foreach (var b in oldBones)
                    for (var t = b; t != null && t != avatar && !bodyBones.Contains(t); t = t.parent)
                        if (t.TryGetComponent(out ParentConstraint old) && OnlyFollows(old, bodyBones)) Undo.DestroyObjectImmediate(old);
            var merged = new Dictionary<Transform, float[]>();
            foreach (var (bone, fw) in follows)
            {
                var t = bone;
                while (t != null && swung.Contains(t)) t = t.parent;
                if (t == null || t == avatar || bodyBones.Contains(t) || go.transform.IsChildOf(t)) continue;
                if (merged.TryGetValue(t, out var sum)) for (int b = 0; b < sum.Length; b++) sum[b] += fw[b];
                else merged[t] = (float[])fw.Clone();
            }
            foreach (var kv in merged) Follow(kv.Key, kv.Value, bones);
            return null;
        }

        /// <summary>
        /// The avatar the clothing belongs to: the one it sits in, or (when it sits outside every avatar) the avatar
        /// picked in the Avi tools, or the only avatar in the scene.
        /// </summary>
        static Transform FindAvatar(Transform t, List<GameObject> skip, out bool outside)
        {
            outside = false;
            var root = AvatarSession.FindAvatarRoot(t);
            if (root != t && BodySources(root, skip).Count > 0) return root;

            outside = true;
            var picked = AvatarSession.Avatar;
            if (picked != null && !t.IsChildOf(picked)) return picked;
            Transform only = null;
            foreach (var animator in Object.FindObjectsOfType<Animator>())
            {
                var r = AvatarSession.FindAvatarRoot(animator.transform);
                if (r == only || t.IsChildOf(r)) continue;
                if (only != null) return null;
                only = r;
            }
            return only;
        }

        /// <summary>
        /// The visible skinned meshes of the avatar that are mostly weighted to humanoid bones: the body (and head, if
        /// it's a separate mesh, and clothing worn under this one). Hair, ears, tails and props, which ride their own
        /// bones, are left out.
        /// </summary>
        static List<Source> BodySources(Transform avatar, List<GameObject> skip)
        {
            var humanoid = new HashSet<Transform>();
            var animator = avatar.GetComponent<Animator>();
            if (animator != null && animator.isHuman)
                for (var hb = HumanBodyBones.Hips; hb < HumanBodyBones.LastBone; hb++)
                {
                    var b = animator.GetBoneTransform(hb);
                    if (b != null) humanoid.Add(b);
                }
            var links = ArmatureLinks.Find(avatar.gameObject);

            var all = new List<Source>();
            foreach (var smr in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(false))
            {
                if (!smr.enabled || smr.sharedMesh == null || smr.bones.Length == 0) continue;
                bool skipped = false;
                foreach (var s in skip) if (s != null && smr.transform.IsChildOf(s.transform)) skipped = true;
                if (skipped) continue;
                var bw = smr.sharedMesh.boneWeights;
                if (bw.Length == 0) continue;

                var raw = smr.bones;
                var resolved = new Transform[raw.Length];
                var isHuman = new bool[raw.Length];
                for (int i = 0; i < raw.Length; i++)
                {
                    resolved[i] = raw[i] != null ? links.Resolve(raw[i]) : null;
                    isHuman[i] = resolved[i] != null && humanoid.Contains(resolved[i]);
                }
                double on = 0, total = 0;
                foreach (var w in bw)
                {
                    void Add(int i, float f) { total += f; if (i >= 0 && i < isHuman.Length && isHuman[i]) on += f; }
                    Add(w.boneIndex0, w.weight0); Add(w.boneIndex1, w.weight1); Add(w.boneIndex2, w.weight2); Add(w.boneIndex3, w.weight3);
                }
                all.Add(new Source { smr = smr, bones = resolved, humanoid = total > 0 ? (float)(on / total) : 0f });
            }
            if (humanoid.Count == 0) return all;   // not a humanoid avatar: every skinned mesh counts

            var body = all.FindAll(s => s.humanoid >= 0.5f);
            if (body.Count == 0 && all.Count > 0)
            {
                var best = all[0];
                foreach (var s in all) if (s.humanoid > best.humanoid) best = s;
                if (best.humanoid > 0f) body.Add(best);
            }
            return body;
        }

        // ------------------------------------------------------------------ mesh building

        static Mesh Build(Transform t, Mesh source, AvatarMesh cloth, SkinnedMeshRenderer clothSmr, int[] weld, BoneWeight[] welded, Transform[] bones)
        {
            var mesh = Object.Instantiate(source);
            mesh.name = source.name + " (weighted)";
            int n = source.vertexCount;

            var weights = new BoneWeight[n];
            for (int i = 0; i < n; i++) weights[i] = welded[weld[i]];

            if (clothSmr != null)
            {
                // A skinned mesh's vertices were in its old bind pose: store them as they look now, in the object's own space.
                var toLocal = t.worldToLocalMatrix * cloth.Matrix;
                var baked = cloth.Baked;
                var pos = baked.vertices;
                var nrm = baked.normals;
                var tan = baked.tangents;
                for (int i = 0; i < pos.Length; i++) pos[i] = toLocal.MultiplyPoint3x4(pos[i]);
                for (int i = 0; i < nrm.Length; i++) nrm[i] = toLocal.MultiplyVector(nrm[i]).normalized;
                for (int i = 0; i < tan.Length; i++)
                {
                    var d = toLocal.MultiplyVector(tan[i]).normalized;
                    tan[i] = new Vector4(d.x, d.y, d.z, tan[i].w);
                }
                mesh.vertices = pos;
                if (nrm.Length == n) mesh.normals = nrm;
                if (tan.Length == n) mesh.tangents = tan;

                // Blendshapes: each frame baked on its own and stored as the difference, in the same space.
                int shapes = source.blendShapeCount;
                if (shapes > 0)
                {
                    mesh.ClearBlendShapes();
                    var tmp = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                    try
                    {
                        for (int s = 0; s < shapes; s++)
                        {
                            string name = source.GetBlendShapeName(s);
                            for (int f = 0, frames = source.GetBlendShapeFrameCount(s); f < frames; f++)
                            {
                                float fw = source.GetBlendShapeFrameWeight(s, f);
                                clothSmr.SetBlendShapeWeight(s, fw);
                                clothSmr.BakeMesh(tmp, true);
                                clothSmr.SetBlendShapeWeight(s, 0f);
                                var sp = tmp.vertices;
                                var sn = tmp.normals;
                                var dv = new Vector3[n];
                                var dn = sn.Length == n && nrm.Length == n ? new Vector3[n] : null;
                                for (int i = 0; i < n; i++)
                                {
                                    dv[i] = toLocal.MultiplyPoint3x4(sp[i]) - pos[i];
                                    if (dn != null) dn[i] = toLocal.MultiplyVector(sn[i]).normalized - nrm[i];
                                }
                                mesh.AddBlendShapeFrame(name, fw, dv, dn, null);
                            }
                        }
                    }
                    finally { Object.DestroyImmediate(tmp); }
                }
            }

            mesh.boneWeights = weights;
            var bind = new Matrix4x4[bones.Length];
            var meshToWorld = t.localToWorldMatrix;
            for (int i = 0; i < bones.Length; i++) bind[i] = bones[i].worldToLocalMatrix * meshToWorld;
            mesh.bindposes = bind;
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>
        /// Vertices well away from the body (a flap, a knot's tail, a bow) would otherwise mix the weights of whatever
        /// body parts happen to be closest and warp as those bend. Each connected stretch of such vertices instead takes
        /// one set of weights: the average of the attached vertices it hangs from, or, for a loose piece that touches
        /// nothing attached, the weights of the attached vertex nearest to it. So it moves rigidly with its root.
        /// </summary>
        static void Stiffen(float[] dense, int B, float[] gap, List<int>[] adjacency, List<Vector3> pos, float cell, bool[] follow,
            float[] own, bool[] kept, List<(List<int>, float[])> anchors)
        {
            int n = gap.Length;
            if (follow != null)
            {
                var unpicked = new bool[n];
                for (int v = 0; v < n; v++) unpicked[v] = !follow[v];
                Rigid(dense, B, unpicked, adjacency, pos, own, kept, anchors);
                return;
            }
            var sorted = (float[])gap.Clone();
            Array.Sort(sorted);
            float median = sorted[n / 2];
            // "Away from the body": clearly further out than the cloth typically sits, ignoring the body mesh's own detail.
            float limit = Mathf.Max(median * 2.5f, cell * 0.5f);
            var loose = new bool[n];
            bool any = false, anyAttached = false;
            for (int v = 0; v < n; v++)
            {
                loose[v] = gap[v] > limit;
                any |= loose[v];
                anyAttached |= !loose[v];
            }
            if (!anyAttached) return;

            // Only the main piece that hugs the body counts as attached. A few vertices of a flap that happen to brush
            // the body (a leaf resting on the shoulder) would otherwise pin that bit of the flap to the arm and bend it.
            var part = new int[n];
            for (int v = 0; v < n; v++) part[v] = -1;
            var sizes = new List<int>();
            var walk = new Stack<int>();
            for (int v0 = 0; v0 < n; v0++)
            {
                if (loose[v0] || part[v0] >= 0) continue;
                int id = sizes.Count, size = 0;
                part[v0] = id; walk.Push(v0);
                while (walk.Count > 0)
                {
                    int v = walk.Pop(); size++;
                    foreach (int u in adjacency[v])
                        if (!loose[u] && part[u] < 0) { part[u] = id; walk.Push(u); }
                }
                sizes.Add(size);
            }
            // Per connected piece of the mesh, so separate pieces (two gloves in one mesh) each keep their own.
            var island = new int[n];
            for (int v = 0; v < n; v++) island[v] = -1;
            int islands = 0;
            for (int v0 = 0; v0 < n; v0++)
            {
                if (island[v0] >= 0) continue;
                island[v0] = islands; walk.Push(v0);
                while (walk.Count > 0)
                    foreach (int u in adjacency[walk.Pop()])
                        if (island[u] < 0) { island[u] = islands; walk.Push(u); }
                islands++;
            }
            var biggest = new int[islands];
            for (int v = 0; v < n; v++)
                if (!loose[v]) biggest[island[v]] = Math.Max(biggest[island[v]], sizes[part[v]]);
            for (int v = 0; v < n; v++)
                if (!loose[v] && sizes[part[v]] < biggest[island[v]] * 0.25f) { loose[v] = true; any = true; }
            if (!any) return;
            Rigid(dense, B, loose, adjacency, pos, own, kept, anchors);
        }

        static void Rigid(float[] dense, int B, bool[] loose, List<int>[] adjacency, List<Vector3> pos,
            float[] own, bool[] kept, List<(List<int>, float[])> anchors)
        {
            int n = loose.Length;
            bool anyAttached = false;
            for (int v = 0; v < n && !anyAttached; v++) anyAttached = !loose[v];
            if (!anyAttached) return;

            var seen = new bool[n];
            var region = new List<int>();
            var roots = new HashSet<int>();
            var stack = new Stack<int>();
            var avg = new float[B];
            for (int start = 0; start < n; start++)
            {
                if (!loose[start] || seen[start]) continue;
                region.Clear(); roots.Clear();
                stack.Push(start); seen[start] = true;
                while (stack.Count > 0)
                {
                    int v = stack.Pop();
                    region.Add(v);
                    foreach (int u in adjacency[v])
                    {
                        if (!loose[u]) roots.Add(u);
                        else if (!seen[u]) { seen[u] = true; stack.Push(u); }
                    }
                }

                if (roots.Count == 0)
                {
                    // A separate piece: hang it from the attached vertices it touches or pokes through, meaning the ones
                    // about as close to it as the closest one (within a couple of edge lengths).
                    var near = new float[n];
                    float best = float.MaxValue;
                    double edges = 0; int edgeCount = 0;
                    foreach (int v in region)
                        foreach (int u in adjacency[v]) { edges += (pos[u] - pos[v]).magnitude; edgeCount++; }
                    float touch = edgeCount > 0 ? (float)(edges / edgeCount) * 2f : 0f;
                    for (int u = 0; u < n; u++)
                    {
                        near[u] = float.MaxValue;
                        if (loose[u]) continue;
                        foreach (int v in region) near[u] = Mathf.Min(near[u], (pos[u] - pos[v]).sqrMagnitude);
                        best = Mathf.Min(best, near[u]);
                    }
                    if (best == float.MaxValue) continue;
                    float reach = Mathf.Sqrt(best) + touch;
                    reach *= reach;
                    for (int u = 0; u < n; u++)
                        if (!loose[u] && near[u] <= reach) roots.Add(u);
                }

                Array.Clear(avg, 0, B);
                foreach (int r in roots)
                    for (int b = 0; b < B; b++) avg[b] += dense[r * B + b];
                float inv = 1f / roots.Count;
                foreach (int v in region)
                    for (int b = 0; b < B; b++) dense[v * B + b] = avg[b] * inv;

                // Weighted to the clothing's own bones (physics): it keeps them, and their top bone follows instead.
                if (own != null)
                {
                    float share = 0f;
                    foreach (int v in region) share += own[v];
                    if (share > region.Count * 0.5f)
                    {
                        foreach (int v in region) kept[v] = true;
                        var aw = new float[B];
                        for (int b = 0; b < B; b++) aw[b] = avg[b] * inv;
                        anchors.Add((new List<int>(region), aw));
                    }
                }
            }
        }

        /// <summary>
        /// When the skinned clothing is a prefab instance whose mesh was replaced (by an earlier run), puts the prefab's
        /// mesh, bones and root bone back on it (recorded for undo) so this run reads the original weights.
        /// </summary>
        static void UseOriginal(SkinnedMeshRenderer smr)
        {
            var src = PrefabUtility.GetCorrespondingObjectFromSource(smr);
            if (src == null || src.sharedMesh == null || src.sharedMesh == smr.sharedMesh) return;
            if (smr.sharedMesh != null && src.sharedMesh.vertexCount != smr.sharedMesh.vertexCount) return;
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(smr);
            if (root == null) return;
            var map = new Dictionary<Transform, Transform>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                var a = PrefabUtility.GetCorrespondingObjectFromSource(t);
                if (a != null && !map.ContainsKey(a)) map[a] = t;
            }
            var srcBones = src.bones;
            var bonesNow = new Transform[srcBones.Length];
            for (int i = 0; i < srcBones.Length; i++)
            {
                if (srcBones[i] == null) continue;
                if (!map.TryGetValue(srcBones[i], out bonesNow[i])) return;   // a bone that isn't in the scene: leave it be
            }
            Undo.RecordObject(smr, k_Title);
            smr.sharedMesh = src.sharedMesh;
            smr.bones = bonesNow;
            if (src.rootBone != null && map.TryGetValue(src.rootBone, out var rb)) smr.rootBone = rb;
        }

        static bool OnlyFollows(ParentConstraint pc, HashSet<Transform> body)
        {
            if (pc.sourceCount == 0) return false;
            for (int i = 0; i < pc.sourceCount; i++)
                if (!body.Contains(pc.GetSource(i).sourceTransform)) return false;
            return true;
        }

        /// <summary>Every transform a VRChat PhysBone moves: each PhysBone's root and everything below it, minus its ignored branches.</summary>
        static HashSet<Transform> PhysBoneDriven(Transform avatar)
        {
            var set = new HashSet<Transform>();
            foreach (var mb in avatar.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null || mb.GetType().Name != "VRCPhysBone") continue;
                var type = mb.GetType();
                var root = type.GetField("rootTransform")?.GetValue(mb) as Transform;
                if (root == null) root = mb.transform;
                var ignore = new HashSet<Transform>();
                if (type.GetField("ignoreTransforms")?.GetValue(mb) is System.Collections.IEnumerable list)
                    foreach (var o in list) if (o is Transform it && it != null) ignore.Add(it);
                // PhysBones turn their root bone too, so a constraint there would hold the whole chain still.
                set.Add(root);
                void Walk(Transform t)
                {
                    for (int i = 0; i < t.childCount; i++)
                    {
                        var c = t.GetChild(i);
                        if (ignore.Contains(c)) continue;
                        set.Add(c);
                        Walk(c);
                    }
                }
                Walk(root);
            }
            return set;
        }

        static bool IsAncestorOfAny(Transform t, List<Transform> of)
        {
            foreach (var o in of)
                if (o != null && o != t && o.IsChildOf(t)) return true;
            return false;
        }

        /// <summary>
        /// Makes <paramref name="bone"/> follow the given body bones (blended by weight) with a Parent Constraint, held
        /// where it is now. Its children, and any PhysBone on it, still move on their own.
        /// </summary>
        static void Follow(Transform bone, float[] w, List<Transform> bones)
        {
            float max = 0f;
            foreach (var f in w) max = Mathf.Max(max, f);
            if (max <= 0f) return;
            var picks = new List<(Transform t, float w)>();
            for (int b = 0; b < w.Length; b++)
                if (w[b] >= max * 0.1f && bones[b] != null && bones[b] != bone && !bones[b].IsChildOf(bone)) picks.Add((bones[b], w[b]));
            picks.Sort((x, y) => y.w.CompareTo(x.w));
            if (picks.Count > 4) picks.RemoveRange(4, picks.Count - 4);
            if (picks.Count == 0) return;

            var pc = bone.GetComponent<ParentConstraint>();
            if (pc == null) pc = Undo.AddComponent<ParentConstraint>(bone.gameObject);
            else Undo.RecordObject(pc, k_Title);
            while (pc.sourceCount > 0) pc.RemoveSource(0);
            pc.translationAtRest = bone.localPosition;
            pc.rotationAtRest = bone.localEulerAngles;
            float total = 0f;
            foreach (var p in picks) total += p.w;
            for (int i = 0; i < picks.Count; i++)
            {
                var src = picks[i].t;
                pc.AddSource(new ConstraintSource { sourceTransform = src, weight = picks[i].w / total });
                pc.SetTranslationOffset(i, src.InverseTransformPoint(bone.position));
                pc.SetRotationOffset(i, (Quaternion.Inverse(src.rotation) * bone.rotation).eulerAngles);
            }
            pc.weight = 1f;
            pc.locked = true;
            pc.constraintActive = true;
            PrefabUtility.RecordPrefabInstancePropertyModifications(pc);
        }

        /// <summary>Gives vertices at the same spot one shared id.</summary>
        static int[] Weld(Vector3[] pos, out int count, out List<Vector3> weldPos)
        {
            var map = new int[pos.Length];
            var seen = new Dictionary<Vector3Int, int>();
            weldPos = new List<Vector3>();
            const float q = 1e5f;   // 0.01 mm
            for (int i = 0; i < pos.Length; i++)
            {
                var p = pos[i];
                var key = new Vector3Int(Mathf.RoundToInt(p.x * q), Mathf.RoundToInt(p.y * q), Mathf.RoundToInt(p.z * q));
                if (!seen.TryGetValue(key, out int id)) { id = weldPos.Count; weldPos.Add(p); seen[key] = id; }
                map[i] = id;
            }
            count = weldPos.Count;
            return map;
        }

        static List<int>[] Adjacency(int[] tris, int[] weld, int count)
        {
            var sets = new HashSet<int>[count];
            for (int i = 0; i < count; i++) sets[i] = new HashSet<int>();
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                int a = weld[tris[i]], b = weld[tris[i + 1]], c = weld[tris[i + 2]];
                if (a != b) { sets[a].Add(b); sets[b].Add(a); }
                if (b != c) { sets[b].Add(c); sets[c].Add(b); }
                if (a != c) { sets[a].Add(c); sets[c].Add(a); }
            }
            var lists = new List<int>[count];
            for (int i = 0; i < count; i++) lists[i] = new List<int>(sets[i]);
            return lists;
        }

        // ------------------------------------------------------------------ nearest point on the body

        /// <summary>Triangles bucketed in a uniform grid, searched in growing shells around the query point.</summary>
        sealed class TriangleGrid
        {
            readonly List<Vector3> m_Pos;
            readonly List<int> m_Tris;
            readonly Dictionary<long, List<int>> m_Cells = new Dictionary<long, List<int>>();
            readonly Vector3 m_Min;
            readonly float m_Size;
            public float Size => m_Size;
            readonly Vector3Int m_Dims;
            readonly int[] m_Stamp;
            int m_Query;

            public TriangleGrid(List<Vector3> pos, List<int> tris)
            {
                m_Pos = pos;
                m_Tris = tris;
                int triCount = tris.Count / 3;
                m_Stamp = new int[triCount];

                var bounds = new Bounds(pos[tris[0]], Vector3.zero);
                double edges = 0;
                for (int i = 0; i < tris.Count; i += 3)
                {
                    var a = pos[tris[i]]; var b = pos[tris[i + 1]]; var c = pos[tris[i + 2]];
                    bounds.Encapsulate(a); bounds.Encapsulate(b); bounds.Encapsulate(c);
                    edges += (a - b).magnitude + (b - c).magnitude + (c - a).magnitude;
                }
                float avgEdge = (float)(edges / Math.Max(1, tris.Count));
                float diag = bounds.size.magnitude;
                m_Size = Mathf.Max(avgEdge * 2f, diag / 256f, 1e-4f);
                m_Min = bounds.min;
                var size = bounds.size;
                m_Dims = new Vector3Int(Mathf.FloorToInt(size.x / m_Size) + 1, Mathf.FloorToInt(size.y / m_Size) + 1, Mathf.FloorToInt(size.z / m_Size) + 1);

                for (int t = 0; t < triCount; t++)
                {
                    var a = pos[tris[t * 3]]; var b = pos[tris[t * 3 + 1]]; var c = pos[tris[t * 3 + 2]];
                    var lo = Cell(Vector3.Min(a, Vector3.Min(b, c)));
                    var hi = Cell(Vector3.Max(a, Vector3.Max(b, c)));
                    for (int x = lo.x; x <= hi.x; x++)
                        for (int y = lo.y; y <= hi.y; y++)
                            for (int z = lo.z; z <= hi.z; z++)
                            {
                                long key = Key(x, y, z);
                                if (!m_Cells.TryGetValue(key, out var list)) m_Cells[key] = list = new List<int>();
                                list.Add(t);
                            }
                }
            }

            Vector3Int Cell(Vector3 p) => new Vector3Int(
                Mathf.FloorToInt((p.x - m_Min.x) / m_Size), Mathf.FloorToInt((p.y - m_Min.y) / m_Size), Mathf.FloorToInt((p.z - m_Min.z) / m_Size));

            static long Key(int x, int y, int z) => ((long)x << 42) | ((long)y << 21) | (long)z;

            public bool Nearest(Vector3 p, out int bestTri, out Vector3 bestBary, out float distance)
            {
                distance = float.MaxValue;
                bestTri = -1;
                bestBary = default;
                float best = float.MaxValue;
                m_Query++;
                var c = Cell(p);
                // Shells that lie wholly outside the grid hold nothing: start at the first one that reaches it.
                int outside = Mathf.Max(0, Mathf.Max(-c.x, c.x - (m_Dims.x - 1)), Mathf.Max(Mathf.Max(-c.y, c.y - (m_Dims.y - 1)), Mathf.Max(-c.z, c.z - (m_Dims.z - 1))));
                int maxR = outside + Mathf.Max(m_Dims.x, Mathf.Max(m_Dims.y, m_Dims.z)) + 1;
                for (int r = outside; r <= maxR; r++)
                {
                    for (int dx = -r; dx <= r; dx++)
                        for (int dy = -r; dy <= r; dy++)
                        {
                            bool edge = Math.Abs(dx) == r || Math.Abs(dy) == r;
                            for (int dz = -r; dz <= r; dz += edge || r == 0 ? 1 : 2 * r)
                                Visit(c.x + dx, c.y + dy, c.z + dz, p, ref best, ref bestTri, ref bestBary);
                        }
                    // Every cell further out is at least r cells away from the point.
                    if (bestTri >= 0 && Mathf.Sqrt(best) <= r * m_Size) break;
                }
                if (bestTri >= 0) distance = Mathf.Sqrt(best);
                return bestTri >= 0;
            }

            void Visit(int x, int y, int z, Vector3 p, ref float best, ref int bestTri, ref Vector3 bestBary)
            {
                if (x < 0 || y < 0 || z < 0 || x >= m_Dims.x || y >= m_Dims.y || z >= m_Dims.z) return;
                if (!m_Cells.TryGetValue(Key(x, y, z), out var list)) return;
                foreach (int t in list)
                {
                    if (m_Stamp[t] == m_Query) continue;
                    m_Stamp[t] = m_Query;
                    var q = Closest(p, m_Pos[m_Tris[t * 3]], m_Pos[m_Tris[t * 3 + 1]], m_Pos[m_Tris[t * 3 + 2]], out var bary);
                    float d = (q - p).sqrMagnitude;
                    if (d < best) { best = d; bestTri = t; bestBary = bary; }
                }
            }

            /// <summary>Closest point on triangle abc to p, with its barycentric weights (Ericson, Real-Time Collision Detection 5.1.5).</summary>
            static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out Vector3 bary)
            {
                var ab = b - a; var ac = c - a; var ap = p - a;
                float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
                if (d1 <= 0f && d2 <= 0f) { bary = new Vector3(1, 0, 0); return a; }
                var bp = p - b;
                float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
                if (d3 >= 0f && d4 <= d3) { bary = new Vector3(0, 1, 0); return b; }
                float vc = d1 * d4 - d3 * d2;
                if (vc <= 0f && d1 >= 0f && d3 <= 0f)
                {
                    float v = d1 / (d1 - d3);
                    bary = new Vector3(1 - v, v, 0);
                    return a + v * ab;
                }
                var cp = p - c;
                float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
                if (d6 >= 0f && d5 <= d6) { bary = new Vector3(0, 0, 1); return c; }
                float vb = d5 * d2 - d1 * d6;
                if (vb <= 0f && d2 >= 0f && d6 <= 0f)
                {
                    float w = d2 / (d2 - d6);
                    bary = new Vector3(1 - w, 0, w);
                    return a + w * ac;
                }
                float va = d3 * d6 - d5 * d4;
                if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
                {
                    float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                    bary = new Vector3(0, 1 - w, w);
                    return b + w * (c - b);
                }
                float denom = 1f / (va + vb + vc);
                float vv = vb * denom, ww = vc * denom;
                if (float.IsNaN(vv) || float.IsNaN(ww)) { bary = new Vector3(1, 0, 0); return a; }   // degenerate triangle
                bary = new Vector3(1 - vv - ww, vv, ww);
                return a + ab * vv + ac * ww;
            }
        }
    }
}
