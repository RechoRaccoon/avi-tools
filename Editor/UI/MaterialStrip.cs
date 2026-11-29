using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>The avatar's materials as a horizontal strip of material previews; the selected one's layers show below.</summary>
    sealed class MaterialStrip : VisualElement
    {
        const int k_Item = 54;
        const int k_Preview = 42;

        readonly ScrollView m_Scroll;
        readonly List<(Material material, VisualElement item, Image image, VisualElement dot)> m_Items = new List<(Material, VisualElement, Image, VisualElement)>();
        IVisualElementScheduledItem m_Poll;

        public MaterialStrip()
        {
            style.marginTop = 6;
            m_Scroll = new ScrollView(ScrollViewMode.Horizontal);
            m_Scroll.style.height = k_Item + 22;
            m_Scroll.horizontalScrollerVisibility = ScrollerVisibility.Auto;
            m_Scroll.verticalScrollerVisibility = ScrollerVisibility.Hidden;
            m_Scroll.contentContainer.style.flexDirection = FlexDirection.Row;
            Add(m_Scroll);

            UIUtil.WhileAttached(this, () =>
            {
                AvatarSession.AvatarChanged += Rebuild;
                AvatarSession.GeometryChanged += RebuildIfMaterialsChanged;
                PaintSession.ActiveChanged += RefreshState;
                PaintDoc.AnyChanged += OnDocChanged;
                Rebuild();
            }, () =>
            {
                AvatarSession.AvatarChanged -= Rebuild;
                AvatarSession.GeometryChanged -= RebuildIfMaterialsChanged;
                PaintSession.ActiveChanged -= RefreshState;
                PaintDoc.AnyChanged -= OnDocChanged;
                m_Poll?.Pause();
            });
        }

        void OnDocChanged(PaintDoc _) => RefreshState();

        void RebuildIfMaterialsChanged()
        {
            var mats = AvatarSession.Materials();
            if (mats.Count == m_Items.Count && mats.TrueForAll(m => m_Items.Exists(i => i.material == m))) return;
            Rebuild();
        }

        void Rebuild()
        {
            m_Scroll.Clear();
            m_Items.Clear();
            var mats = AvatarSession.Materials();
            foreach (var mat in mats)
            {
                var material = mat;
                var item = new VisualElement { tooltip = material.name };
                item.style.width = k_Item;
                item.style.alignItems = Align.Center;
                item.style.paddingTop = 3;
                item.style.paddingBottom = 2;
                item.style.marginRight = 2;
                item.style.borderTopLeftRadius = item.style.borderTopRightRadius = item.style.borderBottomLeftRadius = item.style.borderBottomRightRadius = 3;

                var img = new Image { scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
                img.style.width = img.style.height = k_Preview;
                img.image = Preview(material);
                item.Add(img);

                var dot = new VisualElement { pickingMode = PickingMode.Ignore };
                dot.style.position = Position.Absolute;
                dot.style.right = 5;
                dot.style.top = 4;
                dot.style.width = dot.style.height = 6;
                dot.style.borderTopLeftRadius = dot.style.borderTopRightRadius = dot.style.borderBottomLeftRadius = dot.style.borderBottomRightRadius = 3;
                dot.style.backgroundColor = new Color(1f, 0.72f, 0.2f);
                item.Add(dot);

                var label = new Label(material.name) { pickingMode = PickingMode.Ignore };
                label.style.fontSize = 9;
                label.style.width = k_Item - 4;
                label.style.overflow = Overflow.Hidden;
                label.style.textOverflow = TextOverflow.Ellipsis;
                label.style.whiteSpace = WhiteSpace.NoWrap;
                label.style.unityTextAlign = TextAnchor.UpperCenter;
                label.style.marginTop = 2;
                item.Add(label);

                item.RegisterCallback<PointerDownEvent>(e =>
                {
                    if (e.button != 0) return;
                    PaintSession.ActiveMaterial = material;
                    if (e.clickCount == 2) EditorGUIUtility.PingObject(material);
                });
                m_Scroll.Add(item);
                m_Items.Add((material, item, img, dot));
            }

            if (PaintSession.ActiveMaterial == null && mats.Count > 0) PaintSession.ActiveMaterial = mats[0];
            RefreshState();

            // Unity renders material previews asynchronously; swap them in as they arrive.
            m_Poll?.Pause();
            int tries = 0;
            m_Poll = schedule.Execute(() =>
            {
                bool pending = false;
                foreach (var it in m_Items)
                {
                    var p = AssetPreview.GetAssetPreview(it.material);
                    if (p != null) it.image.image = p;
                    else if (AssetPreview.IsLoadingAssetPreview(it.material.GetInstanceID())) pending = true;
                }
                if ((!pending || ++tries > 40) && m_Poll != null) m_Poll.Pause();
            }).Every(250);
        }

        static Texture Preview(Material m)
        {
            var p = AssetPreview.GetAssetPreview(m);
            return p != null ? p : AssetPreview.GetMiniThumbnail(m);
        }

        void RefreshState()
        {
            var active = PaintSession.ActiveMaterial;
            var selected = EditorGUIUtility.isProSkin ? new Color(0.17f, 0.36f, 0.53f) : new Color(0.23f, 0.47f, 0.73f, 0.5f);
            foreach (var (material, item, _, dot) in m_Items)
            {
                item.style.backgroundColor = material == active ? selected : new StyleColor(StyleKeyword.Null);
                var doc = PaintSession.Find(material);
                dot.style.display = doc != null && doc.Dirty ? DisplayStyle.Flex : DisplayStyle.None;
                if (material == active) m_Scroll.ScrollTo(item);
            }
        }
    }
}
