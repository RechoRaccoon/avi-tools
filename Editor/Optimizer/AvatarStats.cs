using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace AviTools
{
    /// <summary>
    /// VRChat's performance stats for an avatar, counted the way the ranking docs define them, with the mobile
    /// (Quest) and PC rank limits. The VRChat SDK is optional: its components are found by type name.
    /// </summary>
    sealed class AvatarStats
    {
        public enum Rank { Excellent, Good, Medium, Poor, VeryPoor }

        public sealed class PhysBoneInfo
        {
            public Component component;
            public int transforms;
            public int colliders;
            public int checks;
        }

        public sealed class Row
        {
            public string label;
            public double value;
            public string text;
            public Rank rank;
            public double hardCap;   // mobile: over this, VRChat removes every component of the kind (0 = none)
        }

        public int triangles, skinnedMeshes, meshes, materialSlots, bones, animators;
        public int pbComponents, pbTransforms, pbColliders, pbChecks, contacts, constraints;
        public int particleSystems, trailRenderers, lineRenderers, lights, audioSources, cloths, rigidbodies, physicsColliders;
        public Bounds bounds;
        public long textureBytes;
        public readonly List<PhysBoneInfo> physBones = new List<PhysBoneInfo>();
        public readonly List<Row> rows = new List<Row>();
        public Rank overall;

        // ------------------------------------------------------------------ limits (creators.vrchat.com/avatars/avatar-performance-ranking-system)

        struct Limit
        {
            public string label;
            public double[] mobile, pc;
            public double hardCap;
            public Func<AvatarStats, double> get;
            public Func<double, string> fmt;
        }

        static readonly Limit[] s_Limits =
        {
            L("Triangles", s => s.triangles, new double[] { 7500, 10000, 15000, 20000 }, new double[] { 32000, 70000, 70000, 70000 }),
            L("Texture memory", s => s.textureBytes / (1024.0 * 1024.0), new double[] { 10, 18, 25, 40 }, new double[] { 40, 75, 110, 150 }, 0, v => v.ToString("0.0") + " MB"),
            L("Skinned meshes", s => s.skinnedMeshes, new double[] { 1, 1, 2, 2 }, new double[] { 1, 2, 8, 16 }),
            L("Basic meshes", s => s.meshes, new double[] { 1, 1, 2, 2 }, new double[] { 4, 8, 16, 24 }),
            L("Material slots", s => s.materialSlots, new double[] { 1, 1, 2, 4 }, new double[] { 4, 8, 16, 32 }),
            L("Bones", s => s.bones, new double[] { 75, 90, 150, 150 }, new double[] { 75, 150, 256, 400 }),
            L("Animators", s => s.animators, new double[] { 1, 1, 1, 2 }, new double[] { 1, 4, 16, 32 }),
            L("PhysBone components", s => s.pbComponents, new double[] { 0, 4, 6, 8 }, new double[] { 4, 8, 16, 32 }, 8),
            L("PhysBone transforms", s => s.pbTransforms, new double[] { 0, 16, 32, 64 }, new double[] { 16, 64, 128, 256 }, 64),
            L("PhysBone colliders", s => s.pbColliders, new double[] { 0, 4, 8, 16 }, new double[] { 4, 8, 16, 32 }, 16),
            L("PhysBone collision checks", s => s.pbChecks, new double[] { 0, 16, 32, 64 }, new double[] { 32, 128, 256, 512 }, 64),
            L("Contacts", s => s.contacts, new double[] { 2, 4, 8, 16 }, new double[] { 8, 16, 24, 32 }, 16),
            L("Constraints", s => s.constraints, new double[] { 30, 60, 120, 150 }, new double[] { 100, 250, 300, 350 }, 150),
            L("Particle systems", s => s.particleSystems, new double[] { 0, 0, 0, 2 }, new double[] { 0, 4, 8, 16 }),
            L("Trail renderers", s => s.trailRenderers, new double[] { 0, 0, 0, 1 }, new double[] { 1, 2, 4, 8 }),
            L("Line renderers", s => s.lineRenderers, new double[] { 0, 0, 0, 1 }, new double[] { 1, 2, 4, 8 }),
            L("Lights", s => s.lights, null, new double[] { 0, 0, 0, 1 }),
            L("Audio sources", s => s.audioSources, null, new double[] { 1, 4, 8, 8 }),
            L("Cloths", s => s.cloths, null, new double[] { 0, 1, 1, 1 }),
            L("Rigidbodies", s => s.rigidbodies, null, new double[] { 0, 1, 8, 8 }),
            L("Physics colliders", s => s.physicsColliders, null, new double[] { 0, 1, 8, 8 }),
        };

        static Limit L(string label, Func<AvatarStats, double> get, double[] mobile, double[] pc, double hardCap = 0, Func<double, string> fmt = null) =>
            new Limit { label = label, get = get, mobile = mobile, pc = pc, hardCap = hardCap, fmt = fmt ?? (v => ((long)v).ToString("N0")) };

        public static string RankName(Rank r) => r == Rank.VeryPoor ? "Very Poor" : r.ToString();

        // ------------------------------------------------------------------ counting

        static readonly Dictionary<Type, (FieldInfo root, FieldInfo ignore, FieldInfo colliders, FieldInfo endpoint)> s_PbFields =
            new Dictionary<Type, (FieldInfo, FieldInfo, FieldInfo, FieldInfo)>();

        public static AvatarStats Compute(Transform avatar, bool mobile)
        {
            var s = new AvatarStats();
            if (avatar == null) return s;

            var boneSet = new HashSet<Transform>();
            var textures = new HashSet<Texture>();
            bool first = true;
            foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
            {
                if (EditorOnly(r.transform, avatar)) continue;
                Mesh mesh = null;
                if (r is SkinnedMeshRenderer smr)
                {
                    s.skinnedMeshes++;
                    mesh = smr.sharedMesh;
                    foreach (var b in smr.bones) if (b != null) boneSet.Add(b);
                }
                else if (r is MeshRenderer)
                {
                    s.meshes++;
                    var mf = r.GetComponent<MeshFilter>();
                    mesh = mf != null ? mf.sharedMesh : null;
                }
                else if (r is TrailRenderer) s.trailRenderers++;
                else if (r is LineRenderer) s.lineRenderers++;
                else if (r is ParticleSystemRenderer) { }
                else continue;

                if (mesh != null)
                    for (int i = 0; i < mesh.subMeshCount; i++)
                        if (mesh.GetTopology(i) == MeshTopology.Triangles) s.triangles += (int)(mesh.GetIndexCount(i) / 3);
                if (r is SkinnedMeshRenderer || r is MeshRenderer)
                {
                    s.materialSlots += r.sharedMaterials.Length;
                    if (first) { s.bounds = r.bounds; first = false; }
                    else s.bounds.Encapsulate(r.bounds);
                }
                foreach (var m in r.sharedMaterials) CollectTextures(m, textures);
            }
            s.bones = boneSet.Count;
            foreach (var t in textures) s.textureBytes += TextureBytes(t, mobile);

            s.animators = Count<Animator>(avatar);
            s.particleSystems = Count<ParticleSystem>(avatar);
            s.lights = Count<Light>(avatar);
            s.audioSources = Count<AudioSource>(avatar);
            s.cloths = Count<Cloth>(avatar);
            s.rigidbodies = Count<Rigidbody>(avatar);
            s.physicsColliders = Count<Collider>(avatar);

            foreach (var c in avatar.GetComponentsInChildren<Component>(true))
            {
                if (c == null || EditorOnly(c.transform, avatar)) continue;
                var type = c.GetType();
                string name = type.Name;
                if (c is IConstraint) s.constraints++;
                else if (name == "VRCPhysBone") s.physBones.Add(PhysBone(c, type));
                else if (name == "VRCPhysBoneCollider") s.pbColliders++;
                else if (name == "VRCContactSender" || name == "VRCContactReceiver") s.contacts++;
                else if (name.StartsWith("VRC") && name.EndsWith("Constraint")) s.constraints++;
            }
            s.pbComponents = s.physBones.Count;
            foreach (var pb in s.physBones)
            {
                s.pbTransforms += pb.transforms;
                s.pbChecks += pb.checks;
            }
            s.physBones.Sort((a, b) => b.transforms.CompareTo(a.transforms));

            s.Evaluate(mobile);
            return s;
        }

        void Evaluate(bool mobile)
        {
            rows.Clear();
            overall = Rank.Excellent;
            foreach (var l in s_Limits)
            {
                var limits = mobile ? l.mobile : l.pc;
                double v = l.get(this);
                if (limits == null)
                {
                    // Not allowed on mobile at all (lights, audio, cloth, physics): VRChat strips them there.
                    if (v > 0) rows.Add(new Row { label = l.label, value = v, text = l.fmt(v) + " (removed on Quest)", rank = Rank.VeryPoor });
                    continue;
                }
                var rank = Rank.VeryPoor;
                for (int i = 0; i < 4; i++) if (v <= limits[i]) { rank = (Rank)i; break; }
                if (v == 0 && rank == Rank.Excellent && !IsCore(l.label)) continue;
                rows.Add(new Row { label = l.label, value = v, text = l.fmt(v), rank = rank, hardCap = mobile ? l.hardCap : 0 });
                if (rank > overall) overall = rank;
            }

            // Bounds: 2.5 m cube, 4 m cube, 5 x 6 x 5 m.
            var size = bounds.size;
            var br = size.x <= 2.5f && size.y <= 2.5f && size.z <= 2.5f ? Rank.Excellent
                : size.x <= 4f && size.y <= 4f && size.z <= 4f ? Rank.Good
                : size.x <= 5f && size.y <= 6f && size.z <= 5f ? Rank.Medium : Rank.VeryPoor;
            rows.Insert(1, new Row { label = "Bounds", text = $"{size.x:0.0} x {size.y:0.0} x {size.z:0.0} m", rank = br });
            if (br > overall) overall = br;
        }

        static bool IsCore(string label) =>
            label == "Triangles" || label == "Texture memory" || label == "Skinned meshes" || label == "Basic meshes" ||
            label == "Material slots" || label == "Bones" || label.StartsWith("PhysBone");

        static int Count<T>(Transform avatar) where T : Component
        {
            int n = 0;
            foreach (var c in avatar.GetComponentsInChildren<T>(true))
                if (!EditorOnly(c.transform, avatar)) n++;
            return n;
        }

        /// <summary>Objects tagged EditorOnly (or under one) are stripped from uploads.</summary>
        static bool EditorOnly(Transform t, Transform avatar)
        {
            for (var p = t; p != null; p = p.parent)
            {
                if (p.CompareTag("EditorOnly")) return true;
                if (p == avatar) break;
            }
            return false;
        }

        static PhysBoneInfo PhysBone(Component c, Type type)
        {
            if (!s_PbFields.TryGetValue(type, out var f))
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
                f = (type.GetField("rootTransform", flags), type.GetField("ignoreTransforms", flags), type.GetField("colliders", flags), type.GetField("endpointPosition", flags));
                s_PbFields[type] = f;
            }
            var root = f.root?.GetValue(c) as Transform;
            if (root == null) root = c.transform;
            var ignore = new HashSet<Transform>();
            if (f.ignore?.GetValue(c) is System.Collections.IEnumerable ig)
                foreach (var o in ig) if (o is Transform t && t != null) ignore.Add(t);
            int colliders = 0;
            if (f.colliders?.GetValue(c) is System.Collections.IEnumerable cols)
                foreach (var o in cols) if (o is UnityEngine.Object uo && uo != null) colliders++;
            bool endpoint = f.endpoint != null && f.endpoint.GetValue(c) is Vector3 ep && ep != Vector3.zero;

            int transforms = CountChain(root, ignore, endpoint);
            return new PhysBoneInfo { component = c, transforms = transforms, colliders = colliders, checks = transforms * colliders };
        }

        /// <summary>The root and everything under it that isn't ignored, plus one end point per tip when an end point is set.</summary>
        static int CountChain(Transform t, HashSet<Transform> ignore, bool endpoint)
        {
            int n = 1, kids = 0;
            for (int i = 0; i < t.childCount; i++)
            {
                var c = t.GetChild(i);
                if (ignore.Contains(c)) continue;
                kids++;
                n += CountChain(c, ignore, endpoint);
            }
            if (kids == 0 && endpoint) n++;
            return n;
        }

        // ------------------------------------------------------------------ textures

        static void CollectTextures(Material m, HashSet<Texture> into)
        {
            if (m == null || m.shader == null) return;
            var shader = m.shader;
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                if (shader.GetPropertyType(i) != ShaderPropertyType.Texture) continue;
                var t = m.GetTexture(shader.GetPropertyNameId(i));
                if (t != null) into.Add(t);
            }
        }

        /// <summary>GPU memory of a texture on the platform: the loaded format for the open platform, import settings for the other one.</summary>
        public static long TextureBytes(Texture t, bool mobile)
        {
            if (t == null) return 0;
            bool activeIsMobile = EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android || EditorUserBuildSettings.activeBuildTarget == BuildTarget.iOS;
            if (activeIsMobile == mobile || !(t is Texture2D))
                return FromFormat(t.width, t.height, t.mipmapCount, t.graphicsFormat, t is Cubemap ? 6 : 1);

            var imp = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(t)) as TextureImporter;
            if (imp == null) return FromFormat(t.width, t.height, t.mipmapCount, t.graphicsFormat, 1);
            var ps = imp.GetPlatformTextureSettings(mobile ? "Android" : "Standalone");
            int max = ps.overridden ? ps.maxTextureSize : imp.maxTextureSize;
            imp.GetSourceTextureWidthAndHeight(out int sw, out int sh);
            float k = Mathf.Min(1f, max / (float)Mathf.Max(1, Mathf.Max(sw, sh)));
            int w = Mathf.Max(1, Mathf.RoundToInt(sw * k)), h = Mathf.Max(1, Mathf.RoundToInt(sh * k));
            bool mips = imp.mipmapEnabled;
            var fmt = ps.overridden ? ps.format : TextureImporterFormat.Automatic;
            var comp = ps.overridden ? ps.textureCompression : imp.textureCompression;

            double bpp;
            if (mobile)
            {
                int block = fmt == TextureImporterFormat.Automatic
                    ? (comp == TextureImporterCompression.Uncompressed ? 0 : comp == TextureImporterCompression.CompressedHQ ? 4 : comp == TextureImporterCompression.CompressedLQ ? 8 : 6)
                    : QuestTextures.Block(fmt);
                if (block == 0 || fmt == TextureImporterFormat.RGBA32) bpp = 32;
                else return QuestTextures.AstcBytes(w, h, block, mips);
            }
            else
            {
                bool alpha = imp.DoesSourceTextureHaveAlpha() && imp.alphaSource != TextureImporterAlphaSource.None;
                bpp = comp == TextureImporterCompression.Uncompressed ? 32
                    : comp == TextureImporterCompression.CompressedHQ || alpha || imp.textureType == TextureImporterType.NormalMap ? 8 : 4;
            }
            double bytes = w * (double)h * bpp / 8.0;
            return (long)(mips ? bytes * 4.0 / 3.0 : bytes);
        }

        static long FromFormat(int w, int h, int mips, GraphicsFormat f, int faces)
        {
            long total = 0;
            for (int i = 0; i < Mathf.Max(1, mips); i++)
            {
                total += (long)GraphicsFormatUtility.ComputeMipmapSize(Mathf.Max(1, w >> i), Mathf.Max(1, h >> i), f);
            }
            return total * faces;
        }

        static readonly Dictionary<Mesh, long> s_ShapeBytes = new Dictionary<Mesh, long>();

        // ------------------------------------------------------------------ mesh size estimate

        public static long MeshBytes(Transform avatar)
        {
            long total = 0;
            var seen = new HashSet<Mesh>();
            foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
            {
                Mesh mesh = r is SkinnedMeshRenderer smr ? smr.sharedMesh : r is MeshRenderer ? r.GetComponent<MeshFilter>()?.sharedMesh : null;
                if (mesh == null || !seen.Add(mesh)) continue;
                long bytes = 0;
                for (int s = 0; s < mesh.vertexBufferCount; s++) bytes += (long)mesh.GetVertexBufferStride(s) * mesh.vertexCount;
                for (int s = 0; s < mesh.subMeshCount; s++) bytes += (long)mesh.GetIndexCount(s) * (mesh.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32 ? 4 : 2);
                if (mesh.blendShapeCount > 0)
                {
                    if (!s_ShapeBytes.TryGetValue(mesh, out long shapes))
                    {
                        var dv = new Vector3[mesh.vertexCount];
                        var dn = new Vector3[mesh.vertexCount];
                        var dt = new Vector3[mesh.vertexCount];
                        for (int s = 0; s < mesh.blendShapeCount; s++)
                            for (int f = 0; f < mesh.GetBlendShapeFrameCount(s); f++)
                            {
                                mesh.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                                for (int v = 0; v < dv.Length; v++)
                                    if (dv[v].sqrMagnitude > 0f || dn[v].sqrMagnitude > 0f) shapes += 40;
                            }
                        s_ShapeBytes[mesh] = shapes;
                    }
                    bytes += shapes;
                }
                total += bytes;
            }
            return total;
        }
    }
}
