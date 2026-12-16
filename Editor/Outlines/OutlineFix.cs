using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AviTools
{
    /// <summary>
    /// Fixes Poiyomi's inverted-hull outlines with one right-click (GameObject > Fix Outlines), by baking the
    /// direction each vertex's outline is pushed into the mesh's vertex colors, on a copy of the mesh, and turning on
    /// Poiyomi's "Vertex Color Normals" to read it:
    /// <list type="bullet">
    /// <item>Smoothed normals, so hard edges (a bell's rim, any low-poly piece) no longer split the outline open.</item>
    /// <item>Where the mesh touches or sinks into another mesh (a scarf's hem on the body), the outline is bent to run
    /// along that surface instead of into it, so it isn't hidden there. Its width stays the material's own.</item>
    /// </list>
    /// Other meshes of the avatar sharing an outlined material are baked too, since a material that reads vertex
    /// colors as normals would draw a broken outline on a mesh without them.
    /// </summary>
    static class OutlineFix
    {
        const string k_Folder = "Assets/Avi Tools/Outline Fix";
        const string k_Tag = "AviTools.OutlineFix:";
        const string k_Title = "Fix Outlines";
        const float k_MaxDepth = 0.06f;   // further behind another surface than this is not "clipping into it"

        public sealed class Part
        {
            public Renderer renderer;
            public string name;
            public bool fixedAlready;
            public bool isBody;          // the biggest mesh: by default its outline isn't pulled over what rests on it
            public string problem;       // why it can't be fixed, or null
            public int vertices;
        }

        const string k_Menu = "GameObject/Fix Outlines";
        const float k_Touch = 0.008f;   // metres: this close to another surface counts as touching it

        [MenuItem(k_Menu, false, 2)]
        static void Menu(MenuCommand cmd)
        {
            // A context-menu command runs once per selected object: only act once.
            if (cmd.context != null && Selection.gameObjects.Length > 1 && cmd.context != Selection.activeGameObject) return;
            var picked = new List<GameObject>(Selection.gameObjects);
            if (picked.Count == 0 && cmd.context is GameObject go) picked.Add(go);
            Fix(picked);
        }

        [MenuItem(k_Menu, true)]
        static bool MenuValid()
        {
            foreach (var go in Selection.gameObjects)
                if (!EditorUtility.IsPersistent(go)) return true;
            return false;
        }

        /// <summary>
        /// Fixes the outlines of the picked objects and everything under them. Other meshes of the avatar that share
        /// an outlined material with them are baked too (without drawing over anything), or their outline would break.
        /// </summary>
        public static void Fix(List<GameObject> picked)
        {
            if (Application.isPlaying) return;
            var byAvatar = new Dictionary<Transform, List<GameObject>>();
            foreach (var go in picked)
            {
                if (go == null || EditorUtility.IsPersistent(go)) continue;
                var avatar = AvatarSession.FindAvatarRoot(go.transform);
                if (!byAvatar.TryGetValue(avatar, out var list)) byAvatar[avatar] = list = new List<GameObject>();
                list.Add(go);
            }

            var fixedNames = new List<string>();
            var problems = new List<string>();
            foreach (var kv in byAvatar)
            {
                var avatar = kv.Key;
                var selected = new HashSet<Renderer>();
                var direct = new HashSet<Renderer>();
                foreach (var go in kv.Value)
                {
                    foreach (var r in go.GetComponentsInChildren<Renderer>(true)) selected.Add(r);
                    if (go.TryGetComponent(out Renderer own)) direct.Add(own);
                }
                var all = Find(avatar);
                var wanted = new HashSet<Material>();
                foreach (var p in all)
                    if (selected.Contains(p.renderer))
                        foreach (var m in p.renderer.sharedMaterials) if (IsOutlined(m)) wanted.Add(m);
                var todo = all.FindAll(p =>
                {
                    if (selected.Contains(p.renderer)) return true;
                    foreach (var m in p.renderer.sharedMaterials) if (wanted.Contains(m)) return true;
                    return false;
                });
                if (todo.Count == 0) continue;

                // The body's outline isn't drawn over what rests on it, unless the body itself was picked.
                var pullOver = new HashSet<Renderer>();
                foreach (var p in todo)
                    if (selected.Contains(p.renderer) && (!p.isBody || direct.Contains(p.renderer))) pullOver.Add(p.renderer);

                string msg = Run(avatar, todo, pullOver, k_Touch, out bool ok);
                Debug.Log("Avi Tools: " + msg, avatar);
                if (!ok) { problems.Add(msg); continue; }
                foreach (var p in todo)
                    if (selected.Contains(p.renderer))
                    {
                        if (p.problem != null) problems.Add("Skipped " + p.name + ": " + p.problem + ".");
                        else fixedNames.Add(p.name);
                    }
            }

            if (fixedNames.Count == 0 && problems.Count == 0) problems.Add("Nothing here uses a Poiyomi material with outlines turned on.");
            if (problems.Count > 0) EditorUtility.DisplayDialog(k_Title, string.Join("\n\n", problems), "OK");
            if (fixedNames.Count > 0 && SceneView.lastActiveSceneView != null)
                SceneView.lastActiveSceneView.ShowNotification(new GUIContent("Outlines fixed: " + string.Join(", ", fixedNames)), 3f);
        }

        // ------------------------------------------------------------------ finding what to fix

        static Mesh MeshOf(Renderer r) =>
            r is SkinnedMeshRenderer smr ? smr.sharedMesh :
            r is MeshRenderer && r.TryGetComponent(out MeshFilter mf) ? mf.sharedMesh : null;

        static void SetMesh(Renderer r, Mesh m)
        {
            if (r is SkinnedMeshRenderer smr)
            {
                Undo.RecordObject(smr, k_Title);
                smr.sharedMesh = m;
                PrefabUtility.RecordPrefabInstancePropertyModifications(smr);
            }
            else if (r.TryGetComponent(out MeshFilter mf))
            {
                Undo.RecordObject(mf, k_Title);
                mf.sharedMesh = m;
                PrefabUtility.RecordPrefabInstancePropertyModifications(mf);
            }
        }

        /// <summary>A Poiyomi material (locked or not) with its outline turned on.</summary>
        public static bool IsOutlined(Material m)
        {
            if (m == null || m.shader == null) return false;
            return m.HasProperty("_OutlineUseVertexColorNormals") && m.HasProperty("_EnableOutlines") && m.GetFloat("_EnableOutlines") > 0.5f;
        }

        static bool IsLocked(Material m) => m.shader != null && m.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal);

        /// <summary>Material features that already use the mesh's vertex colors for how it looks.</summary>
        static string UsesVertexColors(Material m)
        {
            if (m == null) return null;
            bool On(string p) => m.HasProperty(p) && m.GetFloat(p) > 0.5f;
            if (On("_MainVertexColoringEnabled") && (On("_MainVertexColoring") || On("_MainUseVertexColorAlpha"))) return "main color";
            if (On("_DissolveUseVertexColors")) return "dissolve";
            if (On("_EmissionScrollingVertexColor")) return "emission";
            return null;
        }

        /// <summary>Every renderer of the avatar that draws with an outlined Poiyomi material.</summary>
        public static List<Part> Find(Transform avatar)
        {
            var parts = new List<Part>();
            if (avatar == null) return parts;
            int most = -1;
            Part biggest = null;
            foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
            {
                var mesh = MeshOf(r);
                if (mesh == null) continue;
                bool outlined = false;
                string uses = null;
                foreach (var m in r.sharedMaterials)
                {
                    if (IsOutlined(m)) outlined = true;
                    uses = uses ?? UsesVertexColors(m);
                }
                if (!outlined) continue;
                var p = new Part
                {
                    renderer = r,
                    name = r.name,
                    vertices = mesh.vertexCount,
                    fixedAlready = OriginalOf(mesh) != null,
                };
                if (uses != null) p.problem = "its material uses vertex colors for its " + uses + ", so they can't hold outline data";
                parts.Add(p);
                if (r is SkinnedMeshRenderer && mesh.vertexCount > most) { most = mesh.vertexCount; biggest = p; }
            }
            if (biggest != null) biggest.isBody = true;
            return parts;
        }

        // ------------------------------------------------------------------ the original mesh, remembered on the copy

        /// <summary>The mesh a fixed copy was made from, or null when <paramref name="mesh"/> isn't a fixed copy.</summary>
        public static Mesh OriginalOf(Mesh mesh)
        {
            if (mesh == null) return null;
            string path = AssetDatabase.GetAssetPath(mesh);
            if (string.IsNullOrEmpty(path) || !path.StartsWith(k_Folder + "/", StringComparison.Ordinal)) return null;
            var importer = AssetImporter.GetAtPath(path);
            if (importer == null || importer.userData == null || !importer.userData.StartsWith(k_Tag, StringComparison.Ordinal)) return null;
            var bits = importer.userData.Substring(k_Tag.Length).Split(':');
            if (bits.Length != 2 || !long.TryParse(bits[1], out long id)) return null;
            string srcPath = AssetDatabase.GUIDToAssetPath(bits[0]);
            if (string.IsNullOrEmpty(srcPath)) return null;
            foreach (var o in AssetDatabase.LoadAllAssetsAtPath(srcPath))
                if (o is Mesh m && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(m, out string _, out long lid) && lid == id) return m;
            return null;
        }

        static void Remember(Mesh copy, Mesh original)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(original, out string guid, out long id)) return;
            var importer = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(copy));
            if (importer == null) return;
            importer.userData = k_Tag + guid + ":" + id;
            importer.SaveAndReimport();
        }

        // ------------------------------------------------------------------ fixing

        /// <param name="pullOver">Renderers whose outline is drawn over the surfaces it touches or sinks into.</param>
        /// <param name="touch">How close (metres) to another surface counts as touching it.</param>
        public static string Run(Transform avatar, List<Part> parts, HashSet<Renderer> pullOver, float touch, out bool ok)
        {
            ok = false;
            var todo = parts.FindAll(p => p.problem == null && p.renderer != null);
            if (todo.Count == 0) return "Nothing to fix: no outlined Poiyomi mesh that can be changed.";

            // ---- materials first: they must be editable (and unlocked) before anything changes
            var materials = new List<Material>();
            foreach (var p in todo)
                foreach (var m in p.renderer.sharedMaterials)
                    if (IsOutlined(m) && !materials.Contains(m)) materials.Add(m);
            var notEditable = materials.FindAll(m => !AssetDatabase.GetAssetPath(m).EndsWith(".mat", StringComparison.OrdinalIgnoreCase));
            if (notEditable.Count > 0)
                return "Can't change " + Names(notEditable) + ": the material is inside a model or package. Give it its own .mat file first.";
            var locked = materials.FindAll(IsLocked);
            if (locked.Count > 0 && !Unlock(locked))
                return "Unlock " + Names(locked) + " in Poiyomi first (the lock at the top of the material), then run Fix Outlines again.";

            Undo.SetCurrentGroupName(k_Title);
            int group = Undo.GetCurrentGroup();
            var done = new List<string>();
            var touching = new List<string>();
            try
            {
                // ---- every visible surface of the avatar in its current pose, to find where meshes touch
                EditorUtility.DisplayProgressBar(k_Title, "Reading the avatar", 0f);
                var worldPos = new List<Vector3>();
                var worldTris = new List<int>();
                var owner = new List<int>();
                var ownerOf = new Dictionary<Renderer, int>();
                var faceNormals = new List<Vector3>();
                foreach (var r in avatar.GetComponentsInChildren<Renderer>(false))
                {
                    var mesh = MeshOf(r);
                    if (mesh == null || !r.enabled) continue;
                    if (!(r is SkinnedMeshRenderer) && !(r is MeshRenderer)) continue;
                    int id = ownerOf.Count;
                    ownerOf[r] = id;
                    using (var am = new AvatarMesh(r, mesh))
                    {
                        am.Refresh(true);
                        int baseV = worldPos.Count;
                        worldPos.AddRange(am.WorldVertices);
                        var t = am.Triangles;
                        for (int i = 0; i + 2 < t.Length; i += 3)
                        {
                            worldTris.Add(baseV + t[i]); worldTris.Add(baseV + t[i + 1]); worldTris.Add(baseV + t[i + 2]);
                            owner.Add(id);
                            var a = am.WorldVertices[t[i]]; var b = am.WorldVertices[t[i + 1]]; var c = am.WorldVertices[t[i + 2]];
                            faceNormals.Add(Vector3.Cross(b - a, c - a).normalized);
                        }
                    }
                }
                TriangleGrid grid = worldTris.Count > 0 ? new TriangleGrid(worldPos, worldTris, owner.ToArray()) : null;

                string folder = ProjectIO.EnsureFolder(k_Folder);
                for (int k = 0; k < todo.Count; k++)
                {
                    var p = todo[k];
                    var r = p.renderer;
                    var current = MeshOf(r);
                    var original = OriginalOf(current) ?? current;
                    EditorUtility.DisplayProgressBar(k_Title, r.name, (float)k / todo.Count);

                    var dirs = SmoothDirections(original);
                    if (dirs == null) continue;
                    int bent = 0;
                    if (grid != null && pullOver.Contains(r) && ownerOf.TryGetValue(r, out int self))
                        bent = BendAlongTouching(r, current, dirs, grid, worldTris, faceNormals, worldPos, self, touch);

                    var built = Bake(original, dirs);
                    if (built == null) continue;

                    // Re-running updates the same copy, so everything pointing at it keeps working.
                    if (current != original)
                    {
                        Undo.RecordObject(current, k_Title);
                        EditorUtility.CopySerialized(built, current);
                        current.name = built.name;
                        Object.DestroyImmediate(built);
                        EditorUtility.SetDirty(current);
                    }
                    else
                    {
                        string path = AssetDatabase.GenerateUniqueAssetPath(folder + "/" + ProjectIO.Safe(avatar.name + " " + r.name) + ".asset");
                        AssetDatabase.CreateAsset(built, path);
                        Remember(built, original);
                        SetMesh(r, AssetDatabase.LoadAssetAtPath<Mesh>(path));
                    }
                    done.Add(r.name);
                    if (bent > 0) touching.Add(r.name);
                }

                foreach (var m in materials)
                {
                    Undo.RecordObject(m, k_Title);
                    m.SetFloat("_OutlineUseVertexColorNormals", 1f);
                    if (m.HasProperty("_OutlineVertexColorMask")) m.SetFloat("_OutlineVertexColorMask", 0f);   // the colors aren't a mask any more
                    // Undo the Z offset an earlier version set: it pulled whole outlines forward, more the further away.
                    if (m.HasProperty("_OutlineZOffsetVertexColor") && m.GetFloat("_OutlineZOffsetVertexColor") > 3.5f)
                    {
                        m.SetFloat("_OutlineZOffsetVertexColor", 0f);
                        if (m.HasProperty("_Offset_Z")) m.SetFloat("_Offset_Z", 0f);
                    }
                    EditorUtility.SetDirty(m);
                }
                AssetDatabase.SaveAssets();
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Undo.CollapseUndoOperations(group);
            }
            AvatarSession.MarkDirty();
            ok = true;

            string msg = "Fixed the outlines of " + string.Join(", ", done) + ".";
            if (touching.Count > 0) msg += " Bent along the body where they touch it: " + string.Join(", ", touching) + ".";
            var skipped = parts.FindAll(p => p.problem != null);
            foreach (var s in skipped) msg += "\nSkipped " + s.name + ": " + s.problem + ".";
            return msg;
        }

        // ------------------------------------------------------------------ baking

        /// <summary>
        /// Smoothed normals of <paramref name="source"/>, already in the tangent space Poiyomi reads them in. Null for
        /// an empty mesh.
        /// </summary>
        static Vector3[] SmoothDirections(Mesh source)
        {
            int n = source.vertexCount;
            if (n == 0) return null;
            var pos = new List<Vector3>(); source.GetVertices(pos);
            var nrm = new List<Vector3>(); source.GetNormals(nrm);
            var tan = new List<Vector4>(); source.GetTangents(tan);
            if (nrm.Count != n || tan.Count != n)
            {
                var tmp = Object.Instantiate(source);
                if (nrm.Count != n) tmp.RecalculateNormals();
                tmp.RecalculateTangents();
                tmp.GetNormals(nrm);
                tmp.GetTangents(tan);
                Object.DestroyImmediate(tmp);
            }
            var smooth = SmoothNormals(source, pos, nrm);
            var dirs = new Vector3[n];
            for (int i = 0; i < n; i++) dirs[i] = ToShaderTangentSpace(smooth[i], nrm[i], tan[i]);
            return dirs;
        }

        /// <summary>A copy of <paramref name="source"/> with the outline directions (tangent space) in its vertex colors.</summary>
        static Mesh Bake(Mesh source, Vector3[] dirs)
        {
            var mesh = Object.Instantiate(source);
            mesh.name = source.name + " (outlines)";
            int n = mesh.vertexCount;
            var check = new List<Vector3>();
            mesh.GetNormals(check);
            if (check.Count != n) mesh.RecalculateNormals();
            var tan = new List<Vector4>();
            mesh.GetTangents(tan);
            if (tan.Count != n) mesh.RecalculateTangents();   // the same tangents SmoothDirections used

            var colors = new Color[n];
            for (int i = 0; i < n; i++)
            {
                var d = dirs[i];
                colors[i] = new Color(Mathf.Clamp01(d.x * 0.5f + 0.5f), Mathf.Clamp01(d.y * 0.5f + 0.5f), Mathf.Clamp01(d.z * 0.5f + 0.5f), 1f);
            }
            mesh.colors = colors;
            return mesh;
        }

        /// <summary>
        /// For each vertex, the angle-weighted average of the faces around its spot that face its way. Faces facing the
        /// other way at the same spot (the back side of double-sided cloth) are left out, so they don't cancel out.
        /// </summary>
        static Vector3[] SmoothNormals(Mesh mesh, List<Vector3> pos, List<Vector3> nrm)
        {
            int n = pos.Count;
            var weld = new int[n];
            var ids = new Dictionary<Vector3Int, int>();
            const float q = 1e4f;   // 0.1 mm
            for (int i = 0; i < n; i++)
            {
                var p = pos[i];
                var key = new Vector3Int(Mathf.RoundToInt(p.x * q), Mathf.RoundToInt(p.y * q), Mathf.RoundToInt(p.z * q));
                if (!ids.TryGetValue(key, out int id)) { id = ids.Count; ids[key] = id; }
                weld[i] = id;
            }

            var around = new List<Vector3>[ids.Count];   // weighted face normals at each spot
            var tris = new List<int>();
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                mesh.GetTriangles(tris, s);
                for (int i = 0; i + 2 < tris.Count; i += 3)
                {
                    int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                    var face = Vector3.Cross(pos[b] - pos[a], pos[c] - pos[a]);
                    if (face.sqrMagnitude < 1e-20f) continue;
                    face.Normalize();
                    void Add(int v, int v1, int v2)
                    {
                        float angle = Vector3.Angle(pos[v1] - pos[v], pos[v2] - pos[v]) * Mathf.Deg2Rad;
                        if (angle <= 0f || float.IsNaN(angle)) return;
                        var list = around[weld[v]] ?? (around[weld[v]] = new List<Vector3>(6));
                        list.Add(face * angle);
                    }
                    Add(a, b, c); Add(b, c, a); Add(c, a, b);
                }
            }

            var result = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var own = nrm[i].sqrMagnitude > 1e-12f ? nrm[i].normalized : Vector3.up;
                var sum = Vector3.zero;
                var list = around[weld[i]];
                if (list != null)
                    foreach (var f in list)
                        if (Vector3.Dot(f, own) > -0.2f * f.magnitude) sum += f;
                result[i] = sum.sqrMagnitude > 1e-12f ? sum.normalized : own;
            }
            return result;
        }

        /// <summary>
        /// The direction as Poiyomi reads it back: colour.rgb * 2 - 1 times (tangent, binormal, normal), with the
        /// binormal built the way the shader builds it, so the outline goes exactly along <paramref name="dir"/>.
        /// </summary>
        static Vector3 ToShaderTangentSpace(Vector3 dir, Vector3 normal, Vector4 tangent)
        {
            var N = normal;
            var T = new Vector3(tangent.x, tangent.y, tangent.z);
            float w = tangent.w < 0f ? -1f : 1f;
            var B = Vector3.Cross(N, T).normalized * (w * N.magnitude);
            // Solve dir = x T + y B + z N.
            float det = Vector3.Dot(T, Vector3.Cross(B, N));
            if (Mathf.Abs(det) < 1e-6f)
            {
                // No usable tangent: an orthonormal frame around the normal still reads back correctly if the
                // shader's tangent is the same, which it isn't; the best guess is to go straight along the normal.
                return new Vector3(0f, 0f, 1f);
            }
            float x = Vector3.Dot(dir, Vector3.Cross(B, N)) / det;
            float y = Vector3.Dot(dir, Vector3.Cross(N, T)) / det;
            float z = Vector3.Dot(dir, Vector3.Cross(T, B)) / det;
            return new Vector3(x, y, z);
        }

        // ------------------------------------------------------------------ where a mesh touches the others

        /// <summary>
        /// Where the mesh touches or sinks into another visible mesh (a scarf's hem on the body), an outline pushed
        /// along the mesh's own normal goes into that surface and is hidden. There the outline is bent to run along
        /// the surface it touches instead, lifted just above it, so it shows as a line on top of it at the outline's
        /// normal width, from every angle and distance. Works in the current pose. Returns how many vertices bent.
        /// </summary>
        static int BendAlongTouching(Renderer r, Mesh mesh, Vector3[] dirs, TriangleGrid grid, List<int> tris,
            List<Vector3> faceNormals, List<Vector3> worldPos, int self, float touch)
        {
            int bent = 0;
            using (var am = new AvatarMesh(r, mesh))
            {
                am.Refresh(true);
                var wv = am.WorldVertices;
                var posed = am.Baked;
                var nrm = new List<Vector3>(); posed.GetNormals(nrm);
                var tan = new List<Vector4>(); posed.GetTangents(tan);
                int n = Mathf.Min(wv.Length, dirs.Length);
                if (nrm.Count < n || tan.Count < n) return 0;
                var m = am.Matrix;
                float reach = Mathf.Max(touch * 2f, k_MaxDepth);

                for (int i = 0; i < n; i++)
                {
                    var p = wv[i];
                    if (!grid.Nearest(p, out int tri, out var bary, out float dist, self, reach) || dist > reach) continue;
                    var q = worldPos[tris[tri * 3]] * bary.x + worldPos[tris[tri * 3 + 1]] * bary.y + worldPos[tris[tri * 3 + 2]] * bary.z;
                    var up = faceNormals[tri];
                    float signed = Vector3.Dot(p - q, up) < 0f ? -dist : dist;   // negative: inside it
                    float near;
                    if (signed < -k_MaxDepth) continue;
                    if (signed <= touch) near = 1f;
                    else near = 1f - Mathf.Clamp01((signed - touch) / touch);
                    if (near <= 0f) continue;

                    // The vertex's frame in the current pose, the same way the shader builds it.
                    var N = m.MultiplyVector(nrm[i]).normalized;
                    var T = m.MultiplyVector(new Vector3(tan[i].x, tan[i].y, tan[i].z)).normalized;
                    var B = Vector3.Cross(N, T).normalized * (tan[i].w < 0f ? -1f : 1f);
                    var d = dirs[i];
                    var world = (d.x * T + d.y * B + d.z * N).normalized;

                    // Facing away from the surface already (lying flat on it): the outline shows as it is.
                    float facing = Vector3.Dot(world, up);
                    if (facing >= 0.7f) continue;
                    var along = world - up * facing;
                    if (along.sqrMagnitude < 0.09f) continue;   // pointing straight into it: no side to bend towards
                    along.Normalize();
                    // Mostly along the surface, lifted off it enough to stay in front of it.
                    var target = along * 0.75f + up * 0.75f;
                    float amount = near * Mathf.Clamp01((0.7f - facing) / 0.7f);
                    var result = Vector3.Lerp(world, target, amount);

                    dirs[i] = ToShaderTangentSpace(result, N, new Vector4(T.x, T.y, T.z, tan[i].w));
                    bent++;
                }
            }
            return bent;
        }

        // ------------------------------------------------------------------ helpers

        static string Names(List<Material> ms)
        {
            var names = new List<string>();
            foreach (var m in ms) names.Add("\"" + m.name + "\"");
            return string.Join(", ", names);
        }

        /// <summary>Unlocks Poiyomi materials through Thry's ShaderOptimizer when it's installed. False if it couldn't.</summary>
        static bool Unlock(List<Material> materials)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var type = asm.GetType("Thry.ThryEditor.ShaderOptimizer") ?? asm.GetType("Thry.ShaderOptimizer");
                    if (type == null) continue;
                    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (method.Name != "UnlockMaterials") continue;
                        var ps = method.GetParameters();
                        if (ps.Length == 0 || !ps[0].ParameterType.IsAssignableFrom(typeof(Material[]))) continue;
                        var args = new object[ps.Length];
                        args[0] = materials.ToArray();
                        for (int i = 1; i < ps.Length; i++)
                            args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue
                                : ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;
                        method.Invoke(null, args);
                        return !materials.Exists(IsLocked);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("Avi Tools: couldn't unlock the Poiyomi materials.\n" + e.Message);
            }
            return false;
        }
    }
}
