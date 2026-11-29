using UnityEngine;

namespace AviTools
{
    /// <summary>Lets Unity's undo stack drive <see cref="PaintHistory"/>: each paint step records the step number here.</summary>
    public sealed class PaintHistoryProxy : ScriptableObject
    {
        public int step;
    }
}
