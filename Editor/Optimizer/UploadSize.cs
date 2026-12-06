using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AviTools
{
    /// <summary>
    /// Measures an avatar's upload size the way the VRChat SDK does: the avatar is built into an asset bundle for
    /// the platform, and the download size is that compressed file's size, while the uncompressed size is the same
    /// bundle stored without compression (what VRChat unpacks on download). Like the SDK, EditorOnly objects are
    /// left out and the SDK's build steps (VRCFury, Modular Avatar / NDMF...) run first when the SDK is installed.
    /// Limits (creators.vrchat.com/avatars/avatar-size-limits): Android 10 MB download / 40 MB uncompressed,
    /// PC 200 MB / 500 MB.
    /// </summary>
    static class UploadSize
    {
        public sealed class Result
        {
            public long compressed, uncompressed;
            public BuildTarget target;
            public DateTime when;
            public string error;
        }

        public const long AndroidCompressedLimit = 10L * 1024 * 1024, AndroidUncompressedLimit = 40L * 1024 * 1024;
        public const long PcCompressedLimit = 200L * 1024 * 1024, PcUncompressedLimit = 500L * 1024 * 1024;

        const string k_TempAssets = "Assets/__AviToolsSizeCheck";
        const string k_TempBuild = "Temp/AviToolsSizeCheck";

        public static bool CanBuild(BuildTarget target) =>
            BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target);

        public static Result Measure(GameObject avatar, BuildTarget target, bool runSdkSteps)
        {
            var result = new Result { target = target, when = DateTime.Now };
            GameObject clone = null;
            string prefabPath = k_TempAssets + "/avatar.prefab";
            try
            {
                EditorUtility.DisplayProgressBar("Upload size", "Preparing " + avatar.name, 0.05f);
                clone = Object.Instantiate(avatar);
                clone.name = avatar.name;
                clone.SetActive(true);
                foreach (var t in clone.GetComponentsInChildren<Transform>(true))
                    if (t != null && t != clone.transform && t.CompareTag("EditorOnly")) Object.DestroyImmediate(t.gameObject);

                if (runSdkSteps) RunSdkPreprocess(clone);

                ProjectIO.EnsureFolder(k_TempAssets);
                PrefabUtility.SaveAsPrefabAsset(clone, prefabPath);

                Directory.CreateDirectory(k_TempBuild);
                var builds = new[] { new AssetBundleBuild { assetBundleName = "avatar.vrca", assetNames = new[] { prefabPath } } };

                EditorUtility.DisplayProgressBar("Upload size", "Building compressed bundle (" + target + ")", 0.3f);
                var m1 = BuildPipeline.BuildAssetBundles(k_TempBuild, builds, BuildAssetBundleOptions.ForceRebuildAssetBundle, target);
                if (m1 == null) throw new Exception("Unity couldn't build the bundle. The Console says why.");
                result.compressed = new FileInfo(Path.Combine(k_TempBuild, "avatar.vrca")).Length;

                EditorUtility.DisplayProgressBar("Upload size", "Building uncompressed bundle (" + target + ")", 0.7f);
                var m2 = BuildPipeline.BuildAssetBundles(k_TempBuild, builds,
                    BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.UncompressedAssetBundle, target);
                if (m2 == null) throw new Exception("Unity couldn't build the uncompressed bundle. The Console says why.");
                result.uncompressed = new FileInfo(Path.Combine(k_TempBuild, "avatar.vrca")).Length;
            }
            catch (Exception e)
            {
                result.error = e.Message;
                Debug.LogException(e);
            }
            finally
            {
                if (clone != null) Object.DestroyImmediate(clone);
                AssetDatabase.DeleteAsset(k_TempAssets);
                try { if (Directory.Exists(k_TempBuild)) Directory.Delete(k_TempBuild, true); } catch (Exception) { }
                EditorUtility.ClearProgressBar();
            }
            return result;
        }

        /// <summary>Calls the SDK's own avatar build callbacks (VRCBuildPipelineCallbacks.OnPreprocessAvatar) on the copy, when the SDK is there.</summary>
        static void RunSdkPreprocess(GameObject clone)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = asm.GetType("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks", false);
                var method = type?.GetMethod("OnPreprocessAvatar", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(GameObject) }, null);
                if (method == null) continue;
                try { method.Invoke(null, new object[] { clone }); }
                catch (Exception e) { Debug.LogWarning("Avi Tools: the SDK's build steps failed on the size-check copy, so it was measured without them.\n" + (e.InnerException ?? e).Message); }
                return;
            }
        }

        public static string Mb(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("0.00") + " MB";
    }
}
