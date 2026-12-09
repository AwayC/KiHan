using System;
using KiHan.Asset;
using KiHan.View.Effects;
using UnityEngine;
using UnityEngine.Playables;

namespace KiHan.View.Render
{
    /// <summary>
    /// 3D 纵深特效表现组件
    /// 核心职责：
    /// 1. 空间定位：独立特效放在 EffectData.WorldPos (已由 BattleViewSpace 映射)；跟随特效挂到 ActorView.Body
    /// 2. 全类型动画播放：无缝支持 3D ParticleSystem、2D 序列帧 Animator、Timeline PlayableDirector
    /// 3. 生命周期与对象池契约 (IPoolable)：播放结束全自动回收至 ObjectPoolManager；
    ///    播放检测在 Update 中按固定间隔轮询 (不使用协程与 WaitForSeconds，0 GC)
    /// </summary>
    public class EffectView : MonoBehaviour, IPoolable
    {
        /// <summary>
        /// 播放状态检测间隔 (秒)
        /// </summary>
        private const float CheckInterval = 0.1f;

        /// <summary>
        /// 自动检测模式下的防泄漏超时 (秒)
        /// </summary>
        private const float MaxLifetime = 5f;

        /// <summary>
        /// 开始播放后至少保留的时间 (秒)，避免首次检测时动画状态尚未刷新被误判为结束
        /// </summary>
        private const float MinLifetime = 0.15f;

        public int EffectId { get; private set; }
        public string PoolKey { get; set; }

        /// <summary>
        /// 回收时回调 (由 EffectManager 设置一次，用于移除活跃句柄)
        /// </summary>
        public Action<EffectView> Recycled { get; set; }

        [Header("自动回收时间保底 (<=0 则自动检测粒子/动画长度)")]
        [SerializeField] private float fallbackDuration = 0f;

        private Animator[] _animators;
        private PlayableDirector _director;
        private ParticleSystem[] _particles;
        private SpriteRenderer[] _spriteRenderers;
        private TrailRenderer[] _trails;

        /// <summary>
        /// 拖尾在预制体里的开关 (首次扫描记录，重启拖尾时按它恢复)
        /// </summary>
        private bool[] _trailEnabled;

        private bool _isRecycled = true;
        private bool _loop;
        private float _elapsed;
        private float _nextCheck;

        /// <summary>
        /// 中段重复 (根节点组件，首次扫描时添加；每次播放按 EffectData 设置)
        /// </summary>
        private FxTimeWarp _warp;

        /// <summary>
        /// 预制体自身的缩放 (x 取正，首次播放时记录)：脱离角色 (Detach) 后缩放会并入角色缩放，复用时按它复原
        /// </summary>
        private Vector3 _baseScale;
        private bool _hasBaseScale;

        /// <summary>
        /// 全部节点与其预制体图层 (首次扫描记录)：放进叠加层时整体改图层，复用为普通特效时按它复原
        /// </summary>
        private Transform[] _nodes;
        private int[] _nodeLayers;
        private int _appliedLayer;

        private void Awake()
        {
            ScanComponents();
        }

        private void ScanComponents()
        {
            if (_animators == null) _animators = GetComponentsInChildren<Animator>(true);
            if (_director == null) _director = GetComponentInChildren<PlayableDirector>(true);
            if (_particles == null) _particles = GetComponentsInChildren<ParticleSystem>(true);
            if (_spriteRenderers == null) _spriteRenderers = GetComponentsInChildren<SpriteRenderer>(true);
            if (_trails == null)
            {
                _trails = GetComponentsInChildren<TrailRenderer>(true);
                _trailEnabled = new bool[_trails.Length];
                for (int i = 0; i < _trails.Length; i++) _trailEnabled[i] = _trails[i].enabled;
            }
            if (_nodes == null)
            {
                _nodes = GetComponentsInChildren<Transform>(true);
                _nodeLayers = new int[_nodes.Length];
                for (int i = 0; i < _nodes.Length; i++) _nodeLayers[i] = _nodes[i].gameObject.layer;
            }
            if (_warp == null)
            {
                _warp = GetComponent<FxTimeWarp>();
                if (_warp == null) _warp = gameObject.AddComponent<FxTimeWarp>();
            }
        }

        #region IPoolable 生命周期

        public void OnSpawn()
        {
            _isRecycled = false;
            ScanComponents();

            // 恢复所有渲染器可见性
            if (_spriteRenderers != null)
            {
                for (int i = 0; i < _spriteRenderers.Length; i++)
                {
                    if (_spriteRenderers[i] != null) _spriteRenderers[i].enabled = true;
                }
            }

            if (_particles != null)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    if (_particles[i] != null)
                    {
                        _particles[i].Clear();
                    }
                }
            }
        }

        public void OnRecycle()
        {
            _isRecycled = true;

            if (_particles != null)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    if (_particles[i] != null)
                    {
                        _particles[i].Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    }
                }
            }

            Recycled?.Invoke(this);
        }

        #endregion

        /// <summary>
        /// 初始化并触发特效播放
        /// </summary>
        /// <param name="loop">循环播放：不做自动回收，必须由外部 (EffectManager.StopEffect) 停止</param>
        public void Init(int id, EffectData data, bool loop = false)
        {
            EffectId = id;
            _isRecycled = false;
            _loop = loop;
            _elapsed = 0f;
            _nextCheck = CheckInterval;
            _warp.Set(data.RepeatFrom, data.RepeatTo, data.Repeat);

            // 1. 面向翻转
            if (!_hasBaseScale)
            {
                Vector3 s = transform.localScale;
                _baseScale = new Vector3(Mathf.Abs(s.x), s.y, s.z);
                _hasBaseScale = true;
            }
            Vector3 scale = _baseScale;
            if (data.IsFacingLeft) scale.x = -scale.x;
            transform.localScale = scale;

            Vector3 offset = new Vector3(
                (data.IsFacingLeft ? -data.Offset.x : data.Offset.x) * BattleViewSpace.PixelToWorld,
                data.Offset.y * BattleViewSpace.PixelToWorld,
                0f);

            // 叠加层特效整体换图层；复用为普通特效时复原
            ApplyLayer(data.Layer);

            // 2. 空间定位：跟随角色 vs 独立世界坐标 (只绕视线轴转 Roll，默认不旋转)
            Quaternion rotation = data.Roll != 0f ? Quaternion.Euler(0f, 0f, data.Roll) : Quaternion.identity;
            if (data.BindView != null)
            {
                transform.SetParent(data.BindView.Body, false);
                transform.localPosition = offset;
                transform.localRotation = rotation;
            }
            else
            {
                transform.SetParent(null);
                transform.SetPositionAndRotation(data.WorldPos + offset, rotation);
            }

            // 拖尾按世界坐标记录轨迹，且从启用时的位置开始记录：对象池先在生成点启用、再挂到角色身上，不重启会从生成点拉出一条直线。
            // 独立特效此处已是最终位置，直接重启；跟随特效由 ActorView 对齐锚点 / 纵深后调用 RestartTrails
            if (data.BindView == null) RestartTrails();
            else SetTrailsEnabled(false);

            // 3. 触发全类型动画播放
            PlayAllAnimationDrivers();
        }

        /// <summary>
        /// 脱离跟随的角色：保持当前世界位置、朝向与缩放留在原地继续播放
        /// </summary>
        public void Detach()
        {
            transform.SetParent(null, true);
        }

        /// <summary>
        /// 在当前位置重新开始拖尾：先关闭再清空轨迹，再按预制体的开关打开 (重新启用时以当前位置为起点)
        /// </summary>
        public void RestartTrails()
        {
            SetTrailsEnabled(false);
            for (int i = 0; i < _trails.Length; i++)
            {
                _trails[i].Clear();
                _trails[i].enabled = _trailEnabled[i];
            }
        }

        private void SetTrailsEnabled(bool enabled)
        {
            for (int i = 0; i < _trails.Length; i++) _trails[i].enabled = enabled && _trailEnabled[i];
        }

        /// <summary>
        /// layer 大于 0 时全部节点改到该图层，否则复原为预制体图层 (没有变化时不遍历)
        /// </summary>
        private void ApplyLayer(int layer)
        {
            if (layer == _appliedLayer) return;
            _appliedLayer = layer;
            for (int i = 0; i < _nodes.Length; i++)
            {
                if (_nodes[i] != null) _nodes[i].gameObject.layer = layer > 0 ? layer : _nodeLayers[i];
            }
        }

        private void PlayAllAnimationDrivers()
        {
            // 激活中的 Animator 从头播放；隐藏节点上的 Animator 在节点被激活时自行从默认状态开始
            if (_animators != null)
            {
                for (int i = 0; i < _animators.Length; i++)
                {
                    Animator animator = _animators[i];
                    if (animator == null || animator.runtimeAnimatorController == null || !animator.isActiveAndEnabled) continue;
                    animator.Play(0, -1, 0f);
                    animator.Update(0f);
                }
            }

            if (_director != null && _director.playableAsset != null)
            {
                _director.time = 0;
                _director.Evaluate();
                _director.Play();
            }

            if (_particles != null)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    if (_particles[i] != null) _particles[i].Play();
                }
            }
        }

        private void Update()
        {
            if (_isRecycled || _loop) return;

            _elapsed += Time.deltaTime;

            // 优先根据配置的保底时间 (原版 KHEffectComponent 的 m_fLifeTime；中段重复多出的时间顺延)
            if (fallbackDuration > 0f)
            {
                if (_elapsed >= fallbackDuration + _warp.Extra) RecycleSelf();
                return;
            }

            if (_elapsed < _nextCheck) return;
            _nextCheck += CheckInterval;

            if (_elapsed >= MaxLifetime + _warp.Extra || (_elapsed > MinLifetime + _warp.Extra && !IsStillPlaying()))
            {
                RecycleSelf();
            }
        }

        /// <summary>
        /// 自动检测各组件的播放状态
        /// </summary>
        private bool IsStillPlaying()
        {
            // 3D 粒子系统
            if (_particles != null)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    if (_particles[i] != null && _particles[i].IsAlive(true)) return true;
                }
            }

            // Animator 动画完成度
            if (_animators != null)
            {
                for (int i = 0; i < _animators.Length; i++)
                {
                    Animator animator = _animators[i];
                    if (animator != null && animator.runtimeAnimatorController != null && animator.isActiveAndEnabled &&
                        animator.GetCurrentAnimatorStateInfo(0).normalizedTime < 1.0f)
                    {
                        return true;
                    }
                }
            }

            // PlayableDirector Timeline
            return _director != null && _director.playableAsset != null && _director.time < _director.duration;
        }

        /// <summary>
        /// 回收自身回对象池
        /// </summary>
        public void RecycleSelf()
        {
            if (_isRecycled) return;

            if (ObjectPoolManager.Instance != null)
            {
                ObjectPoolManager.Instance.Recycle(gameObject);
            }

            // 未经对象池登记 (Recycle 直接销毁、不回调 OnRecycle) 时补发回收回调
            if (!_isRecycled)
            {
                _isRecycled = true;
                Recycled?.Invoke(this);
            }
        }
    }
}
