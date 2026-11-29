using System;
using System.Collections.Generic;
using UnityEngine;

namespace AviTools
{
    /// <summary>Undo-able storage behind <see cref="PolySelection"/>.</summary>
    public sealed class PolySelectionState : ScriptableObject
    {
        public List<Renderer> renderers = new List<Renderer>();
        [NonSerialized] public List<byte[]> masks = new List<byte[]>();
        [SerializeField] List<Mask> m_Serialized = new List<Mask>();

        [Serializable] struct Mask { public byte[] bits; }

        public void Pack()
        {
            m_Serialized.Clear();
            foreach (var m in masks) m_Serialized.Add(new Mask { bits = m ?? Array.Empty<byte>() });
        }

        public void Unpack()
        {
            masks.Clear();
            foreach (var m in m_Serialized) masks.Add(m.bits);
            while (masks.Count < renderers.Count) masks.Add(null);
        }
    }
}
