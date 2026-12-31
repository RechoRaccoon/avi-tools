using System.Collections.Generic;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>Layers of the selected material: blend mode and opacity of the active layer, the stack, and layer actions.</summary>
    sealed class LayerSection : VisualElement
    {
        const int k_Row = 30;

        readonly EnumField m_Blend;
        IntegerField m_Opacity;
        readonly ListView m_List;
        readonly List<PaintLayer> m_View = new List<PaintLayer>();   // top layer first
        readonly Button m_Merge, m_Delete;
        PaintDoc m_Doc;

        public LayerSection()
        {
            style.flexGrow = 1;

            m_List = new ListView(m_View, k_Row, MakeItem, BindItem)
            {
                reorderable = true,
                reorderMode = ListViewReorderMode.Simple,   // drag rows to reorder, without a handle column
                selectionType = SelectionType.Single,
                showBorder = true,
            };
            m_List.style.marginTop = 2;
            m_List.style.marginLeft = 0;
            m_List.style.marginRight = 2;   // the list's border sits past the fields' right edge otherwise
            m_List.style.minHeight = k_Row * 3 + 2;
            m_List.style.maxHeight = k_Row * 7 + 2;
            m_List.selectedIndicesChanged += indices =>
            {
                if (m_Doc == null) return;
                foreach (int i in indices)
                {
                    int layer = m_Doc.Layers.Count - 1 - i;
                    if (layer != m_Doc.ActiveIndex) m_Doc.ActiveIndex = layer;
                    break;
                }
            };
            m_List.itemIndexChanged += (from, to) =>
            {
                if (m_Doc == null) return;
                int n = m_Doc.Layers.Count;
                LayerOps.Move(m_Doc, n - 1 - from, n - 1 - to);
            };
            Add(m_List);

            var foot = UIUtil.Row();
            foot.Add(UIUtil.IconButton(Icons.BuiltIn("Toolbar Plus"), "New layer", () => { if (m_Doc != null) LayerOps.Add(m_Doc); }, "+"));
            foot.Add(UIUtil.IconButton(Icons.BuiltIn("TreeEditor.Duplicate"), "Duplicate layer", () => { if (m_Doc != null) LayerOps.Duplicate(m_Doc); }, "D"));
            m_Merge = UIUtil.IconButton(Icons.Merge, "Merge down", () => { if (m_Doc != null) LayerOps.MergeDown(m_Doc); }, "M");
            foot.Add(m_Merge);
            m_Blend = new EnumField(LayerBlend.Normal) { tooltip = "Blend mode" };
            m_Blend.style.width = 84;
            m_Blend.style.flexShrink = 0;
            m_Blend.style.marginLeft = 2;
            m_Blend.style.marginRight = 4;
            m_Blend.RegisterValueChangedCallback(e => { if (m_Doc != null) LayerOps.SetBlend(m_Doc, m_Doc.Active, (LayerBlend)e.newValue); });
            foot.Add(m_Blend);
            var spacer = new VisualElement();
            spacer.style.flexGrow = 1;
            foot.Add(spacer);
            var opacity = OpacityBlock();
            opacity.style.marginRight = 2;
            foot.Add(opacity);
            m_Delete = UIUtil.IconButton(Icons.BuiltIn("TreeEditor.Trash"), "Delete layer", () => { if (m_Doc != null) LayerOps.Delete(m_Doc); }, "-");
            m_Delete.style.marginRight = 0;
            foot.Add(m_Delete);
            Add(foot);

            UIUtil.WhileAttached(this, () =>
            {
                PaintSession.ActiveChanged += OnActiveChanged;
                PaintDoc.AnyChanged += OnAnyChanged;
                OnActiveChanged();
            }, () =>
            {
                PaintSession.ActiveChanged -= OnActiveChanged;
                PaintDoc.AnyChanged -= OnAnyChanged;
                m_Doc = null;
            });
        }

        void OnAnyChanged(PaintDoc doc)
        {
            if (doc == m_Doc) Refresh();
        }

        void OnActiveChanged()
        {
            m_Doc = PaintSession.ActiveDoc;
            Refresh();
        }

        void Refresh()
        {
            var doc = m_Doc;
            SetEnabled(doc != null);
            m_View.Clear();
            if (doc != null)
                for (int i = doc.Layers.Count - 1; i >= 0; i--) m_View.Add(doc.Layers[i]);
            m_List.RefreshItems();
            if (doc == null) return;

            int display = doc.Layers.Count - 1 - doc.ActiveIndex;
            if (m_List.selectedIndex != display) m_List.SetSelectionWithoutNotify(new[] { display });
            m_Blend.SetValueWithoutNotify(doc.Active.blend);
            m_Opacity.SetValueWithoutNotify(Mathf.RoundToInt(doc.Active.opacity * 100f));
            m_Merge.SetEnabled(doc.ActiveIndex > 0 && doc.Active.Editable && doc.Active.mask == null &&
                               doc.Layers[doc.ActiveIndex - 1].Editable && doc.Layers[doc.ActiveIndex - 1].mask == null);
            m_Delete.SetEnabled(doc.Layers.Count > 1);
        }

        /// <summary>Layer opacity as a block like the blend mode dropdown: "Opacity", then the percentage box (drag the label to scrub).</summary>
        VisualElement OpacityBlock()
        {
            m_Opacity = new IntegerField("Opacity") { isDelayed = false, tooltip = "Layer opacity (%)" };
            m_Opacity.AddToClassList("unity-base-popup-field__input");
            m_Opacity.style.flexShrink = 0;
            m_Opacity.style.height = 20;
            m_Opacity.style.marginLeft = m_Opacity.style.marginRight = 0;
            m_Opacity.style.paddingLeft = 6;
            m_Opacity.style.paddingRight = 2;
            m_Opacity.labelElement.style.minWidth = 0;
            m_Opacity.labelElement.style.width = StyleKeyword.Auto;
            m_Opacity.labelElement.style.paddingLeft = 0;
            m_Opacity.labelElement.style.marginRight = 4;
            var input = m_Opacity.Q(className: "unity-base-text-field__input") ?? m_Opacity.Q(className: "unity-base-field__input");
            if (input != null)
            {
                input.style.width = 30;
                input.style.flexGrow = 0;
                input.style.minWidth = 0;
            }
            m_Opacity.RegisterValueChangedCallback(e =>
            {
                int v = Mathf.Clamp(e.newValue, 0, 100);
                if (v != e.newValue) m_Opacity.SetValueWithoutNotify(v);
                if (m_Doc != null) LayerOps.SetOpacity(m_Doc, m_Doc.Active, v / 100f);
            });
            return m_Opacity;
        }

        VisualElement MakeItem()
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.height = k_Row;
            row.style.paddingLeft = 2;

            // A plain icon, not a Button: a button draws its own box behind the eye on the selected row.
            var eye = new Image { name = "eye", tooltip = "Show / hide", scaleMode = ScaleMode.ScaleToFit };
            eye.style.width = eye.style.height = 16;
            eye.style.marginLeft = 2;
            eye.style.marginRight = 2;
            eye.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                if (m_Doc != null && eye.userData is PaintLayer l) LayerOps.SetVisible(m_Doc, l, !l.visible);
                e.StopPropagation();
            });
            row.Add(eye);

            var thumb = new Image { name = "thumb", scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
            thumb.style.width = thumb.style.height = k_Row - 6;
            thumb.style.marginLeft = 2;
            thumb.style.marginRight = 6;
            thumb.style.backgroundColor = EditorGUIUtility.isProSkin ? new Color(0.16f, 0.16f, 0.16f) : new Color(0.75f, 0.75f, 0.75f);
            row.Add(thumb);

            var label = new Label { name = "name", pickingMode = PickingMode.Ignore };
            label.style.flexGrow = 1;
            label.style.overflow = Overflow.Hidden;
            label.style.textOverflow = TextOverflow.Ellipsis;
            row.Add(label);

            var field = new TextField { name = "rename", isDelayed = true };
            field.style.flexGrow = 1;
            field.style.display = DisplayStyle.None;
            field.RegisterValueChangedCallback(e =>
            {
                if (m_Doc != null && field.userData is PaintLayer l) LayerOps.Rename(m_Doc, l, e.newValue.Trim());
                field.style.display = DisplayStyle.None;
                label.style.display = DisplayStyle.Flex;
            });
            field.RegisterCallback<FocusOutEvent>(_ => { field.style.display = DisplayStyle.None; label.style.display = DisplayStyle.Flex; });
            row.Add(field);

            row.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.clickCount != 2 || !(field.userData is PaintLayer l)) return;
                label.style.display = DisplayStyle.None;
                field.style.display = DisplayStyle.Flex;
                field.SetValueWithoutNotify(l.name);
                field.Focus();
                field.SelectAll();
            });
            return row;
        }

        void BindItem(VisualElement row, int index)
        {
            if (index < 0 || index >= m_View.Count) return;
            var layer = m_View[index];
            var eye = row.Q<Image>("eye");
            eye.userData = layer;
            eye.image = Icons.BuiltIn(layer.visible ? "animationvisibilitytoggleon" : "animationvisibilitytoggleoff");
            row.Q<Image>("thumb").image = layer.rt;
            var note = layer.SourceNote ?? (layer.mask != null ? "Masked" : null);
            var nameLabel = row.Q<Label>("name");
            nameLabel.text = note != null ? $"{layer.name}  ({note.ToLowerInvariant()})" : layer.name;
            nameLabel.tooltip = note != null ? "From the Avatar Painter (Avi Creator Essentials). " +
                (layer.Editable ? "Its mask is changed there." : "Change it there; it can't be painted here.") : null;
            row.Q<TextField>("rename").userData = layer;
            row.style.opacity = layer.visible ? 1f : 0.55f;
        }
    }
}
