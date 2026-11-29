using System;
using UnityEngine;

namespace AviTools
{
    public enum LayerBlend { Normal, Multiply, Screen, Overlay, Add }

    public sealed class PaintLayer : IDisposable
    {
        public string name;
        public RenderTexture rt;
        public bool visible = true;
        public float opacity = 1f;
        public LayerBlend blend = LayerBlend.Normal;

        public void Dispose() => PaintEngine.Release(ref rt);
    }
}
