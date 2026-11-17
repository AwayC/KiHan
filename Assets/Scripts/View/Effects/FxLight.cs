using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 原版特效里的方向光：启用期间把方向与颜色 (× 强度) 写入全局 _FxLightDir / _FxLightColor，供卡通 3D 物件 Shader
    /// (KiHan/Effect/Cartoon) 使用；停用时清除。同时只有一个方向光生效 (后启用的覆盖)
    /// </summary>
    public sealed class FxLight : MonoBehaviour
    {
        private static readonly int DirId = Shader.PropertyToID("_FxLightDir");
        private static readonly int ColorId = Shader.PropertyToID("_FxLightColor");
        private static FxLight _active;

        public Color color = Color.white;
        public float intensity = 1f;

        private void OnEnable()
        {
            _active = this;
            Apply();
        }

        private void LateUpdate()
        {
            if (_active == this) Apply();
        }

        private void OnDisable()
        {
            if (_active != this) return;
            _active = null;
            Shader.SetGlobalVector(DirId, Vector4.zero);
        }

        private void Apply()
        {
            Vector3 dir = transform.forward;
            Shader.SetGlobalVector(DirId, new Vector4(dir.x, dir.y, dir.z, 1f));
            Shader.SetGlobalVector(ColorId, (Vector4)(color * intensity));
        }
    }
}
