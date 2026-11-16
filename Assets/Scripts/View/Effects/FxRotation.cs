using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 原版 FXMaker NcRotation 的还原：每秒按 speed (欧拉角，度) 旋转，worldSpace 为真时绕世界轴，否则绕自身轴
    /// </summary>
    public sealed class FxRotation : FxAnimatedBase
    {
        public Vector3 speed = new Vector3(0f, 360f, 0f);
        public bool worldSpace;

        private bool _captured;
        private Quaternion _rotation;

        protected override void Restart()
        {
            if (!_captured)
            {
                _captured = true;
                _rotation = transform.localRotation;
            }
            transform.localRotation = _rotation;
        }

        protected override void Sample(float time)
        {
            Restart();
            Quaternion delta = Quaternion.Euler(speed * time);
            if (worldSpace)
            {
                transform.rotation = delta * transform.rotation;
            }
            else
            {
                transform.localRotation = _rotation * delta;
            }
        }
    }
}
