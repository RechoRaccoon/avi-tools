using UnityEngine;

namespace AviTools
{
    /// <summary>Lets Unity's undo stack drive <see cref="PolygonTransform"/>: each transform drag records its number here.</summary>
    public sealed class PolygonTransformProxy : ScriptableObject
    {
        public int step;
    }
}
