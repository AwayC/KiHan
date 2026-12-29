using System;
using UnityEngine;

namespace KiHan.View.Effects
{
    public enum FxCurveType
    {
        Position,
        Rotation,
        Scale,
        Color,
        TextureUV,
        MeshColor,
    }

    [Serializable]
    public class FxCurve
    {
        public FxCurveType type;

        [Tooltip("作用分量：位置/旋转/缩放为 xyz，颜色为 rgba，贴图偏移为 xy")]
        public bool x, y, z, w;

        [Tooltip("曲线值倍率 (颜色类不使用)")]
        public float valueScale = 1f;

        public Color from = Color.white;
        public Color to = Color.white;

        [Tooltip("横轴为归一化时间 0~1")]
        public AnimationCurve curve = AnimationCurve.Linear(0f, 0f, 1f, 1f);
    }

    /// <summary>
    /// 原版 FXMaker NcCurveAnimation 的还原 (按原版源码的计算方式)：按归一化时间 (延迟后经过时间 / 时长) 采样各曲线
    /// - 位置 / 旋转 (欧拉角)：原值 + 曲线值 × 倍率
    /// - 缩放：原值 × (1 + Σ 曲线值 × 倍率) (原版 GetNextScale；倍率为负即收缩，如 -1 时曲线到 1 缩为 0)
    /// - 颜色：勾选通道 = 材质原色 + (目标色 - 材质原色) × 曲线值，多条曲线相加 (from 色与倍率不使用)
    /// - 网格颜色：_NcMeshColor = from→to 按曲线值插值 (全部通道)
    /// - 贴图 UV：改同节点 UV 动画的滚动速度 (原速度 + 曲线值 × 倍率)，偏移由 UV 动画积分
    /// 播完且 autoDestruct 时隐藏本节点及子节点 (原版销毁节点)
    /// </summary>
    public sealed class FxCurveAnimation : FxAnimatedBase
    {
        public float delay;
        public float duration = 1f;
        public bool loop;
        public int loopCount;
        public bool autoDestruct;
        public FxCurve[] curves = Array.Empty<FxCurve>();

        private bool _captured;
        private Vector3 _position;
        private Vector3 _euler;
        private Vector3 _scale;

        /// <summary>
        /// autoDestruct 影响的渲染状态 (子树固定，首次使用时收集) 与已写入的结束标记 (只在变化时写入，避免每帧遍历子树并分配数组)
        /// </summary>
        private FxRendererState[] _destroyTargets;
        private bool _destroyedApplied;

        private void ApplyDestroyed(bool destroyed, bool force)
        {
            if (!force && destroyed == _destroyedApplied) return;
            _destroyedApplied = destroyed;
            if (_destroyTargets == null) _destroyTargets = GetComponentsInChildren<FxRendererState>(true);
            for (int i = 0; i < _destroyTargets.Length; i++) _destroyTargets[i].Destroyed = destroyed;
        }

        private void Capture()
        {
            if (_captured) return;
            _captured = true;
            _position = transform.localPosition;
            _euler = transform.localEulerAngles;
            _scale = transform.localScale;
        }

        protected override void Restart()
        {
            Capture();
            transform.localPosition = _position;
            transform.localEulerAngles = _euler;
            transform.localScale = _scale;
            if (autoDestruct) ApplyDestroyed(false, true);
        }

        protected override void Sample(float time)
        {
            Capture();
            float local = Mathf.Max(0f, time - delay);
            float rate;
            bool finished;
            if (duration <= 0f)
            {
                rate = 1f;
                finished = true;
            }
            else if (loop)
            {
                int cycle = Mathf.FloorToInt(local / duration);
                finished = loopCount > 0 && cycle >= loopCount;
                rate = finished ? 1f : (local - cycle * duration) / duration;
            }
            else
            {
                rate = Mathf.Clamp01(local / duration);
                finished = local >= duration;
            }
            // 原版贴图速度曲线在 delay 之前不生效 (颜色曲线在 delay 前仍按 rate=0 采样，用于淡入前隐藏)；
            // 若这里提前累加 UV 速度，会多滚 delay × 曲线初速度（如 90081303 qiliu、90081305 火环）。
            // 当前帧的速度是在本帧末尾采样的，若恰好等于 delay 会把速度错误地用于 delay 之前的步进区间。
            bool textureUvActive = time > delay + 1e-5f;

            Vector3 position = _position;
            Vector3 euler = _euler;
            Vector3 scaleFactor = Vector3.one;
            bool moved = false, rotated = false, scaled = false;
            FxRendererState state = State;
            Vector2 uvSpeed = Vector2.zero;
            bool uvCurve = false;
            foreach (FxCurve c in curves)
            {
                float v = c.curve.Evaluate(rate);
                switch (c.type)
                {
                    case FxCurveType.Position:
                        position += Mask(c, v * c.valueScale);
                        moved = true;
                        break;
                    case FxCurveType.Rotation:
                        euler += Mask(c, v * c.valueScale);
                        rotated = true;
                        break;
                    case FxCurveType.Scale:
                        scaleFactor += Mask(c, v * c.valueScale);
                        scaled = true;
                        break;
                    case FxCurveType.Color:
                        if (state == null) break;
                        // 原版：勾选通道 += (目标 - 材质原色) × 曲线值 (不乘倍率)
                        Color diff = c.to - state.BaseTint;
                        Vector4 delta = state.CurveColorDelta;
                        if (c.x) delta.x += diff.r * v;
                        if (c.y) delta.y += diff.g * v;
                        if (c.z) delta.z += diff.b * v;
                        if (c.w) delta.w += diff.a * v;
                        state.CurveColorDelta = delta;
                        break;
                    case FxCurveType.MeshColor:
                        if (state == null) break;
                        // 原版：网格颜色整体设为 from→to 按曲线值插值 (插值限制在 0~1，不看勾选通道)
                        state.MeshColor = Color.Lerp(c.from, c.to, v);
                        state.MeshColorSet = true;
                        break;
                    case FxCurveType.TextureUV:
                        // 原版：改 NcUvAnimation 的滚动速度 (原速度 + 曲线值 × 倍率)
                        if (textureUvActive) uvSpeed += (Vector2)Mask(c, v * c.valueScale);
                        uvCurve = true;
                        break;
                }
            }
            if (uvCurve && Uv != null) Uv.SpeedDelta = uvSpeed;

            if (moved) transform.localPosition = position;
            if (rotated) transform.localEulerAngles = euler;
            if (scaled) transform.localScale = Vector3.Scale(_scale, scaleFactor);
            if (autoDestruct) ApplyDestroyed(finished, false);
        }

        private FxUvAnimation _uv;
        private bool _uvResolved;

        /// <summary>
        /// 同节点的 UV 动画 (贴图曲线需要它，原版没有时曲线无效)
        /// </summary>
        private FxUvAnimation Uv
        {
            get
            {
                if (_uvResolved) return _uv;
                _uvResolved = true;
                _uv = GetComponent<FxUvAnimation>();
                return _uv;
            }
        }

        private static Vector3 Mask(FxCurve c, float v)
        {
            return new Vector3(c.x ? v : 0f, c.y ? v : 0f, c.z ? v : 0f);
        }
    }
}
