using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace YARG.Menu.Navigation
{
    public sealed class NavigatableButton : NavigatableBehaviour
    {
        [SerializeField]
        private Button.ButtonClickedEvent _onClick = new();

        public override void OnPointerDown(PointerEventData eventData)
        {
            base.OnPointerDown(eventData);
            Confirm();
        }

        public override void Confirm()
        {
            _onClick.Invoke();
        }

        public void RemoveOnClickListeners()
        {
            _onClick.RemoveAllListeners();
        }

        /// <summary>Like <see cref="SetOnClickEvent"/>, but also mutes the listeners set in the inspector (for cloned buttons).</summary>
        public void ReplaceOnClickEvent(UnityAction a)
        {
            for (int i = 0; i < _onClick.GetPersistentEventCount(); i++)
            {
                _onClick.SetPersistentListenerState(i, UnityEventCallState.Off);
            }

            SetOnClickEvent(a);
        }

        public void SetOnClickEvent(UnityAction a)
        {
            _onClick.RemoveAllListeners();
            _onClick.AddListener(a);
        }
    }
}