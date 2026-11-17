using System;
using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 精灵序列帧特效：按 fps 依次切换 SpriteRenderer 的精灵 (循环或停在末帧)，每帧精灵按帧库偏移 (像素) 摆放。
    /// 用于把角色帧库里没有动作使用的片段 (如原版召唤物件播放的 90081 aoyi2) 当作特效播放
    /// </summary>
    [RequireComponent(typeof(SpriteRenderer))]
    public sealed class FxSpriteSequence : FxAnimatedBase
    {
        public Sprite[] frames = Array.Empty<Sprite>();

        /// <summary>
        /// 每帧精灵中心相对节点的偏移 (像素，未缩放)
        /// </summary>
        public Vector2[] offsets = Array.Empty<Vector2>();

        public float fps = 20f;
        public bool loop = true;

        /// <summary>
        /// 开始显示前的延迟 (秒)，延迟内隐藏
        /// </summary>
        public float delay;

        /// <summary>
        /// 显示后停在第一帧的时间 (秒)；不循环时播完停在末帧
        /// </summary>
        public float holdStart;

        private SpriteRenderer _renderer;
        private bool _visible;

        /// <summary>
        /// 对象池取出时 (EffectView.OnSpawn) 会重新打开全部精灵渲染器：渲染前按本帧采样结果再设一次
        /// </summary>
        private void LateUpdate()
        {
            if (_renderer != null && _renderer.enabled != _visible) _renderer.enabled = _visible;
        }

        protected override void Sample(float time)
        {
            if (frames.Length == 0) return;
            if (_renderer == null) _renderer = GetComponent<SpriteRenderer>();
            float local = time - delay;
            bool visible = local >= 0f;
            _visible = visible;
            if (_renderer.enabled != visible) _renderer.enabled = visible;
            if (!visible) return;
            int index = Mathf.FloorToInt(Mathf.Max(0f, local - holdStart) * fps);
            index = loop ? index % frames.Length : Mathf.Min(index, frames.Length - 1);
            if (_renderer.sprite != frames[index]) _renderer.sprite = frames[index];
            if (index < offsets.Length) transform.localPosition = (Vector3)(offsets[index] / 100f);
        }
    }
}
