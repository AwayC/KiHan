using System;
using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 原版 FXMaker NcUvAnimation 的还原：平铺 / 偏移直接代替材质 ST，偏移按滚动速度逐帧累加 (不取模，Clamp 贴图依赖原值)
    /// - 滚动速度 = scrollSpeed + 贴图曲线增量 (原版 NcCurveAnimation 的 TextureUV 曲线改的是滚动速度，不是偏移)
    /// - repeat 为 false 时滚过一个贴图周期后偏移停在末端并停止滚动
    /// </summary>
    public sealed class FxUvAnimation : FxAnimatedBase
    {
        public Vector2 scrollSpeed;
        public Vector2 tiling = Vector2.one;
        public Vector2 offset;
        public bool repeat = true;

        /// <summary>
        /// 本帧贴图曲线给出的滚动速度增量 (FxCurveAnimation 写入)
        /// </summary>
        [NonSerialized] public Vector2 SpeedDelta;

        private float _lastTime;
        private Vector2 _offset;
        private Vector2 _repeatOffset;
        private Vector2 _endOffset;
        private bool _stopped;

        /// <summary>
        /// 滚动按真实时间连续积分：中段重复回跳时贴图不跳回起点
        /// </summary>
        protected override bool FollowTimeWarp => false;

        protected override void Restart()
        {
            _lastTime = 0f;
            _offset = offset;
            _stopped = false;
            _repeatOffset = new Vector2(Frac(offset.x + tiling.x), Frac(offset.y + tiling.y));
            _endOffset = new Vector2(1f - Frac(tiling.x), 1f - Frac(tiling.y));
        }

        protected override void Sample(float time)
        {
            if (time < _lastTime) Restart();
            float dt = time - _lastTime;
            _lastTime = time;
            if (!_stopped && dt > 0f)
            {
                Vector2 speed = scrollSpeed + SpeedDelta;
                _offset += speed * dt;
                if (!repeat)
                {
                    _repeatOffset += speed * dt;
                    if (_repeatOffset.x < 0f || _repeatOffset.x > 1f)
                    {
                        _offset.x = _endOffset.x;
                        _stopped = true;
                    }
                    if (_repeatOffset.y < 0f || _repeatOffset.y > 1f)
                    {
                        _offset.y = _endOffset.y;
                        _stopped = true;
                    }
                }
            }

            FxRendererState state = State;
            if (state == null) return;
            state.UvSet = true;
            state.UvTiling = tiling;
            state.UvOffset = _offset;
        }

        /// <summary>
        /// 原版取小数部分的写法 (负数加 1)
        /// </summary>
        private static float Frac(float v)
        {
            float f = v - (int)v;
            return f < 0f ? f + 1f : f;
        }
    }
}
