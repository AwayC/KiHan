using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 原版 KH RandomRotation 的还原：每次播放时绕自身 Z 轴随机旋转 min~max 度 (纯表现，不影响逻辑)
    /// </summary>
    public sealed class FxRandomRotation : MonoBehaviour
    {
        public float minRotation;
        public float maxRotation = 360f;

        private bool _captured;
        private Quaternion _rotation;

        private void OnEnable()
        {
            if (!_captured)
            {
                _captured = true;
                _rotation = transform.localRotation;
            }
            transform.localRotation = _rotation * Quaternion.Euler(0f, 0f, Random.Range(minRotation, maxRotation));
        }
    }
}
