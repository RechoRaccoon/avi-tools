using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace AviTools
{
    /// <summary>
    /// Undo/redo for the pose and blendshapes only, independent of painting and everything else in Unity's undo
    /// stack. Steps are whole snapshots, so stepping back is exact even if something else moved bones in between.
    /// </summary>
    [InitializeOnLoad]
    public static class PoseHistory
    {
        const int k_MaxSteps = 100;
        static readonly List<PoseSnapshot> s_Steps = new List<PoseSnapshot>();
        static int s_Index = -1;
        static PoseRig s_Rig;

        public static event Action Changed;

        static PoseHistory()
        {
            AvatarSession.AvatarChanged += () =>
            {
                s_Rig = null;
                s_Steps.Clear();
                s_Index = -1;
                Changed?.Invoke();
            };
            EditorApplication.hierarchyChanged += () => s_Rig = null;
        }

        public static PoseRig Rig
        {
            get
            {
                var avatar = AvatarSession.Avatar;
                if (avatar == null) return null;
                if (s_Rig == null || s_Rig.Avatar != avatar) s_Rig = new PoseRig(avatar);
                return s_Rig;
            }
        }

        public static bool CanUndo => s_Index > 0;
        public static bool CanRedo => s_Index >= 0 && s_Index < s_Steps.Count - 1;

        static void EnsureBase()
        {
            if (s_Index >= 0 || Rig == null) return;
            s_Steps.Add(PoseSnapshot.Capture(Rig));
            s_Index = 0;
        }

        /// <summary>Call when the avatar is first shown, so the starting pose is the first step.</summary>
        public static void Begin() => EnsureBase();

        /// <summary>Records the current pose as a new step (ignored when nothing changed).</summary>
        public static void Push()
        {
            if (Rig == null) return;
            EnsureBase();
            var snap = PoseSnapshot.Capture(Rig);
            if (s_Steps[s_Index].SameAs(snap)) return;
            s_Steps.RemoveRange(s_Index + 1, s_Steps.Count - s_Index - 1);
            s_Steps.Add(snap);
            if (s_Steps.Count > k_MaxSteps) s_Steps.RemoveAt(0);
            s_Index = s_Steps.Count - 1;
            Changed?.Invoke();
        }

        public static void Undo() => Step(-1, "Undo Pose");
        public static void Redo() => Step(+1, "Redo Pose");

        static void Step(int dir, string name)
        {
            if (Rig == null) return;
            EnsureBase();
            // Anything changed since the last step (e.g. with Unity's own tools) becomes a step first, so it isn't lost.
            if (dir < 0) Push();
            int target = s_Index + dir;
            if (target < 0 || target >= s_Steps.Count) return;
            s_Index = target;
            s_Steps[target].Apply(name);
            Rig.Bind();
            Notify();
        }

        public static void ResetPose()
        {
            if (Rig == null) return;
            Push();
            PoseSnapshot.Rest(Rig).Apply("Reset Pose");
            Rig.Bind();
            Push();
            Notify();
        }

        static void Notify()
        {
            AvatarSession.Refresh();
            SceneView.RepaintAll();
            Changed?.Invoke();
        }
    }
}
