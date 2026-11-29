using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>The avatar's materials, listed like the layers. Picking one makes it the material being painted.</summary>
    sealed class MaterialList : VisualElement
    {
        const int k_Row = 30;

        readonly ListView m_List;
        readonly List<Material> m_Materials = new List<Material>();
        readonly Action m_Chosen;
        IVisualElementScheduledItem m_Poll;

        public MaterialList(Action chosen)
        {
            m_Chosen = chosen;
            style.flexGrow = 1;

            m_List = new ListView(m_Materials, k_Row, MakeItem, BindItem)
            {
                selectionType = SelectionType.Single,
                showBorder = true,
            };
            m_List.style.marginLeft = 0;
            m_List.style.marginRight = 2;   // the list's border sits past the fields' right edge otherwise
            m_List.style.minHeight = k_Row * 3 + 2;
            m_List.style.maxHeight = k_Row * 9 + 2;
            Add(m_List);

            UIUtil.WhileAttached(this, () =>
            {
                AvatarSession.AvatarChanged += Rebuild;
                AvatarSession.MeshesChanged += RebuildIfMaterialsChanged;
                PaintSession.ActiveChanged += RefreshState;
                PaintDoc.AnyChanged += OnDocChanged;
                Rebuild();
            }, () =>
            {
                AvatarSession.AvatarChanged -= Rebuild;
                AvatarSession.MeshesChanged -= RebuildIfMaterialsChanged;
                PaintSession.ActiveChanged -= RefreshState;
                PaintDoc.AnyChanged -= OnDocChanged;
                m_Poll?.Pause();
            });
        }

        void OnDocChanged(PaintDoc _) => RefreshState();

        void RebuildIfMaterialsChanged()
        {
            var mats = AvatarSession.Materials();
            if (mats.Count == m_Materials.Count && mats.TrueForAll(m_Materials.Contains)) return;
            Rebuild();
        }

        void Rebuild()
        {
            m_Materials.Clear();
            m_Materials.AddRange(AvatarSession.Materials());
            if (PaintSession.ActiveMaterial == null && m_Materials.Count > 0) PaintSession.ActiveMaterial = m_Materials[0];
            RefreshState();

            // Unity renders material previews asynchronously; swap them in as they arrive.
            m_Poll?.Pause();
            int tries = 0;
            m_Poll = schedule.Execute(() =>
            {
                bool pending = false;
                foreach (var m in m_Materials)
                    if (m != null && AssetPreview.GetAssetPreview(m) == null && AssetPreview.IsLoadingAssetPreview(m.GetInstanceID())) pending = true;
                m_List.RefreshItems();
                if ((!pending || ++tries > 40) && m_Poll != null) m_Poll.Pause();
            }).Every(250);
        }

        void RefreshState()
        {
            m_List.RefreshItems();
            int index = m_Materials.IndexOf(PaintSession.ActiveMaterial);
            if (index >= 0)
            {
                if (m_List.selectedIndex != index) m_List.SetSelectionWithoutNotify(new[] { index });
            }
            else m_List.ClearSelection();
        }

        static Texture Preview(Material m)
        {
            var p = AssetPreview.GetAssetPreview(m);
            return p != null ? p : AssetPreview.GetMiniThumbnail(m);
        }

        VisualElement MakeItem()
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.height = k_Row;
            row.style.paddingLeft = 4;
            row.style.paddingRight = 6;

            var thumb = new Image { name = "thumb", scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
            thumb.style.width = thumb.style.height = k_Row - 6;
            thumb.style.marginRight = 6;
            row.Add(thumb);

            var label = new Label { name = "name", pickingMode = PickingMode.Ignore };
            label.style.flexGrow = 1;
            label.style.flexShrink = 1;
            label.style.overflow = Overflow.Hidden;
            label.style.textOverflow = TextOverflow.Ellipsis;
            row.Add(label);

            // Unsaved paint on this material.
            var dot = new VisualElement { name = "dot", pickingMode = PickingMode.Ignore };
            dot.style.width = dot.style.height = 6;
            dot.style.flexShrink = 0;
            dot.style.borderTopLeftRadius = dot.style.borderTopRightRadius = dot.style.borderBottomLeftRadius = dot.style.borderBottomRightRadius = 3;
            dot.style.backgroundColor = new Color(1f, 0.72f, 0.2f);
            row.Add(dot);

            row.RegisterCallback<PointerUpEvent>(e =>
            {
                if (e.button != 0 || !(row.userData is Material material)) return;
                PaintSession.ActiveMaterial = material;
                m_Chosen?.Invoke();
            });
            row.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button == 0 && e.clickCount == 2 && row.userData is Material material) EditorGUIUtility.PingObject(material);
            });
            return row;
        }

        void BindItem(VisualElement row, int index)
        {
            if (index < 0 || index >= m_Materials.Count) return;
            var material = m_Materials[index];
            row.userData = material;
            row.tooltip = material != null ? material.name : "";
            row.Q<Image>("thumb").image = material != null ? Preview(material) : null;
            row.Q<Label>("name").text = material != null ? material.name : "";
            var doc = PaintSession.Find(material);
            row.Q("dot").style.display = doc != null && doc.Dirty ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
