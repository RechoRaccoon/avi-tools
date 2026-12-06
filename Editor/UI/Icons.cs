using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>Package icons (with light and dark skin variants) and Unity's own built-in icons.</summary>
    public static class Icons
    {
        // GUID of Icons/d_avi-paint.png: finds the icon folder wherever the package is installed.
        const string k_AnchorGuid = "aeb3b4cd29c64ae09ec52c59ad31a686";
        static string s_Folder;
        static readonly Dictionary<string, Texture2D> s_Cache = new Dictionary<string, Texture2D>();

        public static Texture2D Paint => Get("avi-paint");
        public static Texture2D Fill => Get("avi-fill");
        public static Texture2D Polygon => Get("avi-polygon");
        public static Texture2D Armature => Get("avi-armature");
        public static Texture2D Eraser => Get("avi-eraser");
        public static Texture2D Undo => Get("avi-undo");
        public static Texture2D Redo => Get("avi-redo");
        public static Texture2D Merge => Get("avi-merge");
        public static Texture2D Optimizer => Get("avi-optimizer");

        public static Texture2D Get(string name)
        {
            string key = (EditorGUIUtility.isProSkin ? "d_" : "") + name;
            if (s_Cache.TryGetValue(key, out var tex) && tex != null) return tex;
            if (s_Folder == null)
            {
                var anchor = AssetDatabase.GUIDToAssetPath(k_AnchorGuid);
                s_Folder = string.IsNullOrEmpty(anchor) ? "" : Path.GetDirectoryName(anchor)?.Replace('\\', '/');
            }
            tex = string.IsNullOrEmpty(s_Folder) ? null : AssetDatabase.LoadAssetAtPath<Texture2D>(s_Folder + "/" + key + ".png");
            s_Cache[key] = tex;
            return tex;
        }

        /// <summary>A built-in editor icon by name (skin variant first), or null without logging when it doesn't exist.</summary>
        public static Texture2D BuiltIn(string name)
        {
            string key = "builtin:" + name + EditorGUIUtility.isProSkin;
            if (s_Cache.TryGetValue(key, out var tex)) return tex;
            tex = (EditorGUIUtility.isProSkin ? EditorGUIUtility.FindTexture("d_" + name) : null) ?? EditorGUIUtility.FindTexture(name);
            s_Cache[key] = tex;
            return tex;
        }
    }
}
