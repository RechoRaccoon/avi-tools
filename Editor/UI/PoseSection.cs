using System.Collections.Generic;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>Pose undo / redo / reset, then every blendshape of the avatar (virtualized, so hundreds stay fast).</summary>
    sealed class PoseSection : VisualElement
    {
        struct Entry
        {
            public SkinnedMeshRenderer smr;
            public int index;     // -1 for a mesh header
            public string name;
        }

        const int k_Row = 20;

        readonly Button m_Undo, m_Redo;
        readonly ToolbarSearchField m_Search;
        readonly ListView m_List;
        readonly List<Entry> m_All = new List<Entry>();
        readonly List<Entry> m_Shown = new List<Entry>();
        IVisualElementScheduledItem m_PushLater;

        public PoseSection()
        {
            style.marginTop = 2;
            style.flexGrow = 1;

            var row = UIUtil.Row(0);
            m_Undo = UIUtil.IconButton(Icons.Undo, "Undo pose", PoseHistory.Undo, "<");
            m_Redo = UIUtil.IconButton(Icons.Redo, "Redo pose", PoseHistory.Redo, ">");
            row.Add(m_Undo);
            row.Add(m_Redo);
            var reset = UIUtil.IconButton(Icons.BuiltIn("Refresh"), "Reset pose", PoseHistory.ResetPose, "R");
            reset.style.marginLeft = 6;
            row.Add(reset);
            Add(row);

            m_Search = new ToolbarSearchField();
            m_Search.style.marginTop = 6;
            m_Search.style.marginLeft = m_Search.style.marginRight = 0;
            m_Search.style.width = StyleKeyword.Auto;
            m_Search.RegisterValueChangedCallback(_ => Filter());
            Add(m_Search);

            m_List = new ListView(m_Shown, k_Row, MakeItem, BindItem) { selectionType = SelectionType.None };
            m_List.style.marginTop = 2;
            m_List.style.flexGrow = 1;
            m_List.style.minHeight = k_Row * 6;
            m_List.style.maxHeight = k_Row * 22;
            Add(m_List);

            UIUtil.WhileAttached(this, () =>
            {
                AvatarSession.AvatarChanged += Rebuild;
                PoseHistory.Changed += Refresh;
                Undo.undoRedoPerformed += Refresh;
                Rebuild();
            }, () =>
            {
                AvatarSession.AvatarChanged -= Rebuild;
                PoseHistory.Changed -= Refresh;
                Undo.undoRedoPerformed -= Refresh;
                m_PushLater?.Pause();
            });
        }

        void Rebuild()
        {
            m_All.Clear();
            var avatar = AvatarSession.Avatar;
            if (avatar != null)
            {
                var smrs = PoseSnapshot.BlendshapeRenderers(avatar);
                foreach (var smr in smrs)
                {
                    if (smrs.Count > 1) m_All.Add(new Entry { smr = smr, index = -1, name = smr.name });
                    var mesh = smr.sharedMesh;
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                        m_All.Add(new Entry { smr = smr, index = i, name = mesh.GetBlendShapeName(i) });
                }
            }
            Filter();
        }

        void Filter()
        {
            m_Shown.Clear();
            string q = m_Search.value?.Trim();
            if (string.IsNullOrEmpty(q)) m_Shown.AddRange(m_All);
            else
            {
                foreach (var e in m_All)
                    if (e.index >= 0 && e.name.IndexOf(q, System.StringComparison.OrdinalIgnoreCase) >= 0) m_Shown.Add(e);
            }
            Refresh();
        }

        void Refresh()
        {
            m_Undo.SetEnabled(PoseHistory.CanUndo);
            m_Redo.SetEnabled(PoseHistory.CanRedo);
            m_List.RefreshItems();
        }

        VisualElement MakeItem()
        {
            var root = new VisualElement();
            root.style.height = k_Row;
            root.style.justifyContent = Justify.Center;

            var header = new Label { name = "header" };
            header.style.unityFontStyleAndWeight = FontStyle.Bold;
            header.style.paddingLeft = 2;
            root.Add(header);

            var slider = new Slider(0f, 100f) { name = "slider", showInputField = true };
            slider.style.marginLeft = 2;
            slider.style.marginRight = 0;
            slider.labelElement.style.minWidth = 96;
            slider.labelElement.style.width = 96;
            slider.labelElement.style.overflow = Overflow.Hidden;
            slider.labelElement.style.textOverflow = TextOverflow.Ellipsis;
            slider.RegisterValueChangedCallback(e =>
            {
                if (!(slider.userData is Entry entry) || entry.smr == null) return;
                Undo.RecordObject(entry.smr, "Blendshape " + entry.name);
                entry.smr.SetBlendShapeWeight(entry.index, e.newValue);
                PrefabUtility.RecordPrefabInstancePropertyModifications(entry.smr);
                SceneView.RepaintAll();
                // One pose step per adjustment, not one per slider tick.
                m_PushLater?.Pause();
                m_PushLater = schedule.Execute(PoseHistory.Push).StartingIn(350);
            });
            root.Add(slider);
            return root;
        }

        void BindItem(VisualElement root, int index)
        {
            if (index < 0 || index >= m_Shown.Count) return;
            var entry = m_Shown[index];
            var header = root.Q<Label>("header");
            var slider = root.Q<Slider>("slider");
            bool isHeader = entry.index < 0;
            header.style.display = isHeader ? DisplayStyle.Flex : DisplayStyle.None;
            slider.style.display = isHeader ? DisplayStyle.None : DisplayStyle.Flex;
            if (isHeader)
            {
                header.text = entry.name;
                return;
            }
            slider.userData = entry;
            slider.label = entry.name;
            slider.labelElement.tooltip = entry.name;
            if (entry.smr != null) slider.SetValueWithoutNotify(entry.smr.GetBlendShapeWeight(entry.index));
        }
    }
}
