using System.Collections.Generic;
using KiHan.Logic;
using UnityEngine;

namespace KiHan.View.Render
{
    /// <summary>
    /// 角色残影 (动作事件 Afterimage)：复制本角色当前帧主精灵 (位置、朝向、缩放) 为世界空间的淡出副本，
    /// 透明度与缩放按每秒速度变化，到时隐藏；可按间隔连续留。副本放在角色身后一点，被角色本体遮挡。
    /// 副本节点按需创建后复用 (局内只增不减，上限 MaxGhosts)
    /// </summary>
    public sealed class ActorAfterimages
    {
        private const int MaxGhosts = 16;

        /// <summary>
        /// 残影整体透明度系数：原版录像里残影都是半透明 (数据里起始透明度多为 1) [推断]
        /// </summary>
        private const float GhostOpacity = 0.5f;

        /// <summary>
        /// 残影相对角色的世界 Z 后移 (角色精灵写深度，残影画在其后)
        /// </summary>
        private const float BehindOffset = 0.02f;

        private struct Ghost
        {
            public SpriteRenderer Renderer;
            public float Age;
            public Color Color;
            public float Scale;
            public float ScaleSpeed;
            public float AlphaSpeed;
            public float Duration;
            public Vector3 BaseScale;
        }

        private static Material _material;

        private readonly SpriteRenderer _source;
        private readonly Transform _root;
        private readonly List<Ghost> _ghosts = new List<Ghost>(MaxGhosts);

        // 连续残影
        private bool _emitting;
        private AfterimageEventInfo _info;
        private float _emitTime;
        private float _nextEmit;
        private int _emitted;

        public ActorAfterimages(SpriteRenderer source, Transform owner)
        {
            _source = source;
            _root = new GameObject($"{owner.name}_Afterimages").transform;
        }

        private static Material Material
        {
            get
            {
                if (_material == null) _material = new Material(Shader.Find("Sprites/Default"));
                return _material;
            }
        }

        public void Start(in AfterimageEventInfo info)
        {
            _info = info;
            Spawn();
            float interval = info.interval.AsFloat();
            _emitting = interval > 0f && info.repeatSec.AsFloat() > 0f && info.maxCount > 1;
            _emitTime = 0f;
            _nextEmit = interval;
            _emitted = 1;
        }

        public void Tick(float dt)
        {
            if (_emitting)
            {
                _emitTime += dt;
                if (_emitTime > _info.repeatSec.AsFloat() || _emitted >= _info.maxCount)
                {
                    _emitting = false;
                }
                else if (_emitTime >= _nextEmit)
                {
                    Spawn();
                    _emitted++;
                    _nextEmit += _info.interval.AsFloat();
                }
            }

            for (int i = 0; i < _ghosts.Count; i++)
            {
                Ghost g = _ghosts[i];
                if (!g.Renderer.enabled) continue;
                g.Age += dt;
                float alpha = g.Color.a + g.AlphaSpeed * g.Age;
                if (g.Age >= g.Duration || alpha <= 0f)
                {
                    g.Renderer.enabled = false;
                    _ghosts[i] = g;
                    continue;
                }
                Color c = g.Color;
                c.a = Mathf.Min(1f, alpha) * GhostOpacity;
                g.Renderer.color = c;
                g.Renderer.transform.localScale = g.BaseScale * Mathf.Max(0f, g.Scale + g.ScaleSpeed * g.Age);
                _ghosts[i] = g;
            }
        }

        public void Clear()
        {
            _emitting = false;
            for (int i = 0; i < _ghosts.Count; i++) _ghosts[i].Renderer.enabled = false;
        }

        public void Destroy()
        {
            if (_root != null) Object.Destroy(_root.gameObject);
        }

        private void Spawn()
        {
            if (_source == null || !_source.enabled || _source.sprite == null) return;
            int index = FreeIndex();
            if (index < 0) return;

            Ghost g = _ghosts[index];
            SpriteRenderer r = g.Renderer;
            Transform t = _source.transform;
            r.sprite = _source.sprite;
            r.flipX = _source.flipX;
            r.transform.SetPositionAndRotation(t.position + new Vector3(0f, 0f, BehindOffset), t.rotation);
            g.BaseScale = t.lossyScale;
            g.Age = 0f;
            g.Color = _info.color;
            g.Scale = _info.scale.AsFloat();
            g.ScaleSpeed = _info.scaleSpeed.AsFloat();
            g.AlphaSpeed = _info.alphaSpeed.AsFloat();
            g.Duration = _info.duration.AsFloat();
            r.color = new Color(g.Color.r, g.Color.g, g.Color.b, Mathf.Min(1f, g.Color.a) * GhostOpacity);
            r.transform.localScale = g.BaseScale * g.Scale;
            r.enabled = true;
            _ghosts[index] = g;
        }

        /// <summary>
        /// 空闲副本下标 (没有则新建，满了复用最老的)
        /// </summary>
        private int FreeIndex()
        {
            int oldest = -1;
            float oldestAge = -1f;
            for (int i = 0; i < _ghosts.Count; i++)
            {
                if (!_ghosts[i].Renderer.enabled) return i;
                if (_ghosts[i].Age > oldestAge)
                {
                    oldestAge = _ghosts[i].Age;
                    oldest = i;
                }
            }
            if (_ghosts.Count < MaxGhosts)
            {
                var go = new GameObject("Afterimage");
                go.transform.SetParent(_root, false);
                var sr = go.AddComponent<SpriteRenderer>();
                sr.sharedMaterial = Material;
                sr.enabled = false;
                _ghosts.Add(new Ghost { Renderer = sr });
                return _ghosts.Count - 1;
            }
            return oldest;
        }
    }
}
