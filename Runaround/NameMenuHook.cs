using System.Reflection;
using Model;
using TMPro;
using UI.ContextMenu;
using UI.EngineControls;
using UnityEngine;
using UnityEngine.EventSystems;

namespace Runaround
{
    // Watches for the Selected Locomotive window's name label and attaches a right-click
    // trigger to it. Coexists with ETA's hover handler on the same label.
    internal sealed class NameMenuHook : MonoBehaviour
    {
        private const float PollInterval = 1f;

        private static readonly FieldInfo NameLabelField =
            typeof(LocomotiveControlsUIAdapter).GetField("nameLabel", BindingFlags.Instance | BindingFlags.NonPublic);

        private TMP_Text _name;
        private LocoNameMenuTrigger _trigger;
        private float _nextCheck;

        private void Update()
        {
            if (_trigger != null && _name != null)
                return;
            if (Time.unscaledTime < _nextCheck)
                return;
            _nextCheck = Time.unscaledTime + PollInterval;
            EnsureHook();
        }

        private void OnDestroy()
        {
            if (_trigger != null)
                Destroy(_trigger);
            _trigger = null;
            _name = null;
        }

        private void EnsureHook()
        {
            if (NameLabelField == null)
                return;
            LocomotiveControlsUIAdapter adapter = FindFirstObjectByType<LocomotiveControlsUIAdapter>(FindObjectsInactive.Include);
            if (adapter == null)
                return;
            _name = NameLabelField.GetValue(adapter) as TMP_Text;
            if (_name == null)
                return;
            _name.raycastTarget = true;
            _trigger = _name.gameObject.GetComponent<LocoNameMenuTrigger>()
                ?? _name.gameObject.AddComponent<LocoNameMenuTrigger>();
        }
    }

    // Added to the Selected Locomotive window's designation label (e.g. "D&RGW 101").
    // Right-click opens a single-option context menu: "Runaround".
    internal sealed class LocoNameMenuTrigger : MonoBehaviour, IPointerClickHandler
    {
        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData.button == PointerEventData.InputButton.Right)
            {
                BaseLocomotive loco = TrainController.Shared?.SelectedLocomotive;
                if (loco != null)
                    ShowMenu(loco);
                return;
            }
            if (transform.parent != null)
                ExecuteEvents.ExecuteHierarchy(transform.parent.gameObject, eventData, ExecuteEvents.pointerClickHandler);
        }

        private static void ShowMenu(BaseLocomotive loco)
        {
            UI.ContextMenu.ContextMenu menu = UI.ContextMenu.ContextMenu.Shared;
            if (menu == null)
                return;
            if (UI.ContextMenu.ContextMenu.IsShown)
                menu.Hide();
            menu.Clear();
            menu.AddButton(ContextMenuQuadrant.General, "Runaround", () => RunaroundRunner.StartRunaround(loco));
            menu.Show(loco.DisplayName);
        }
    }
}
