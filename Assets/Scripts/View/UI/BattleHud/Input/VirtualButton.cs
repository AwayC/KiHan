using UnityEngine;
using UnityEngine.EventSystems;
using Managers;
using KiHan.Logic;

namespace View.UI
{
    /// <summary>
    /// 虚拟按键组件：按下 / 松开写入 InputManager；按压的 Q 弹缩放由同节点的 UIPressBounce 负责 (没有时自动添加，挂了 UIPressBounceIgnore 则不加)
    /// </summary>
    public class VirtualButton : MonoBehaviour, IPointerDownHandler, IPointerUpHandler
    {
        [Tooltip("对应协议中的 ButtonMask 位")]
        public ButtonMask Action;

        private bool _pressed;
        private int _pointerId = int.MinValue;

        private void Awake()
        {
            if (!TryGetComponent(out UIPressBounce _) && !TryGetComponent(out UIPressBounceIgnore _)) gameObject.AddComponent<UIPressBounce>();
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            _pressed = true;
            _pointerId = eventData.pointerId;
            if (InputManager.Instance != null) InputManager.Instance.SetVirtualButton(Action, true);
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (_pressed && eventData.pointerId == _pointerId) Release();
        }

        private void Update()
        {
            if (!_pressed) return;
            if (!IsPointerStillDown(_pointerId)) Release();
        }

        private void OnDisable()
        {
            Release();
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus) Release();
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused) Release();
        }

        private void Release()
        {
            if (!_pressed) return;
            _pressed = false;
            _pointerId = int.MinValue;
            if (InputManager.Instance != null) InputManager.Instance.SetVirtualButton(Action, false);
        }

        internal static bool IsPointerStillDown(int pointerId)
        {
            if (pointerId == -1) return Input.GetMouseButton(0);
            if (pointerId == -2) return Input.GetMouseButton(1);
            if (pointerId == -3) return Input.GetMouseButton(2);
            if (pointerId >= 0)
            {
                int count = Input.touchCount;
                for (int i = 0; i < count; i++)
                {
                    Touch t = Input.GetTouch(i);
                    if (t.fingerId == pointerId)
                        return t.phase != TouchPhase.Ended && t.phase != TouchPhase.Canceled;
                }
                return false;
            }
            return true;
        }
    }
}
