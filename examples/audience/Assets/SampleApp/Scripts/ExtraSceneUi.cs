using UnityEngine;
using UnityEngine.UIElements;

namespace Immutable.Audience.Samples.SampleApp
{
    // Gives the extra scene a button of its own, so a click in it names that
    // scene instead of SampleApp. It floats over the sample's panel and leaves
    // that layout alone.
    public sealed class ExtraSceneUi : MonoBehaviour
    {
        internal const string ButtonName = "btn-extra-scene";

        private void Awake()
        {
            var panel = Resources.Load<PanelSettings>("AudienceSampleAppPanelSettings");
            if (panel == null)
            {
                Debug.LogError("[Audience Sample] missing Resources/AudienceSampleAppPanelSettings");
                return;
            }

            var document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = panel;
            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.style.position = Position.Absolute;
            root.style.left = root.style.top = root.style.right = root.style.bottom = 0;

            var button = new Button { name = ButtonName, text = "Button in the extra scene" };
            button.style.position = Position.Absolute;
            button.style.right = 16;
            button.style.bottom = 16;
            root.Add(button);
        }
    }
}
