using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace AviTools
{
    /// <summary>Materials and Layers tabs. Picking a material switches to its layers.</summary>
    sealed class PaintTabs : VisualElement
    {
        const string k_Key = "AviTools.PaintTab";

        readonly ToolbarToggle m_MaterialsTab, m_LayersTab;
        readonly MaterialList m_Materials;
        readonly LayerSection m_Layers;

        public PaintTabs()
        {
            style.marginTop = 6;
            style.flexGrow = 1;

            var bar = new Toolbar();
            // Unity's toolbar sits 2 px wider than the fields around it; pull it in to their edges.
            bar.style.marginLeft = bar.style.marginRight = 2;
            m_MaterialsTab = Tab("Materials", 0);
            m_LayersTab = Tab("Layers", 1);
            bar.Add(m_MaterialsTab);
            bar.Add(m_LayersTab);
            Add(bar);

            m_Materials = new MaterialList(() => Show(1));
            m_Materials.style.marginTop = 4;
            Add(m_Materials);
            m_Layers = new LayerSection();
            Add(m_Layers);

            Show(SessionState.GetInt(k_Key, 1));
        }

        ToolbarToggle Tab(string text, int index)
        {
            var t = new ToolbarToggle { text = text };
            t.style.flexGrow = 1;
            t.style.unityTextAlign = UnityEngine.TextAnchor.MiddleCenter;
            t.RegisterValueChangedCallback(e => Show(index));
            return t;
        }

        void Show(int index)
        {
            SessionState.SetInt(k_Key, index);
            m_MaterialsTab.SetValueWithoutNotify(index == 0);
            m_LayersTab.SetValueWithoutNotify(index == 1);
            m_Materials.style.display = index == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            m_Layers.style.display = index == 1 ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
