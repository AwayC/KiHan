using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace KiHan.View.Render
{
    /// <summary>
    /// 3D 角色模型 (角色包清单 model 引用的预制体根节点，原版 VPlayerActor.A3D 角色，如外道魔像 50373)：
    /// 动作的动画名 (AnimationFrameData 资源名) 对应片段名，ActorView 每个渲染帧按当前动画帧采样 (手动驱动的 PlayableGraph，不走 Animator 状态机)。
    ///
    /// 模型面朝相机 (原版站桩 BOSS 的朝向)：同名片段可按出招方向分左右两份 (原版 *_l / *_r)，朝向与片段方向相反且没有对应方向的片段时左右镜像；
    /// 不分方向的片段 (Side.None) 两个朝向共用、不镜像
    /// </summary>
    public sealed class ActorModel : MonoBehaviour
    {
        public enum Side
        {
            None,
            Right,
            Left,
        }

        [Serializable]
        public struct ClipEntry
        {
            [Tooltip("动画名 (AnimationFrameData 资源名)")]
            public string name;

            [Tooltip("片段的出招方向 (画面左右)；None 为不分方向")]
            public Side side;

            public AnimationClip clip;
        }

        [Tooltip("挂 Animator 的骨骼根节点 (片段的绑定路径相对此节点)")]
        public Animator animator;

        public ClipEntry[] clips = Array.Empty<ClipEntry>();

        private PlayableGraph _graph;
        private AnimationPlayableOutput _output;
        private AnimationClipPlayable[] _playables;
        private int _current = -1;
        private float _baseScaleX = 1f;

        /// <summary>
        /// 建立采样图 (每个片段一个 Playable，局内只切换不新建)
        /// </summary>
        public void Init()
        {
            if (_graph.IsValid() || animator == null) return;
            _baseScaleX = Mathf.Abs(transform.localScale.x);
            _graph = PlayableGraph.Create($"{name}_ActorModel");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            _output = AnimationPlayableOutput.Create(_graph, "Model", animator);
            _playables = new AnimationClipPlayable[clips.Length];
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i].clip == null) continue;
                AnimationClipPlayable playable = AnimationClipPlayable.Create(_graph, clips[i].clip);
                playable.SetApplyFootIK(false);
                playable.Pause();
                _playables[i] = playable;
            }
        }

        public bool HasClip(string animName) => Find(animName, Side.Right, out _) >= 0;

        /// <summary>
        /// 按动画名与朝向采样到 time 秒 (超出片段长度时停在末帧)；没有该动画时保持上一个姿势
        /// </summary>
        public void Sample(string animName, bool facingLeft, float time)
        {
            if (!_graph.IsValid()) return;
            int index = Find(animName, facingLeft ? Side.Left : Side.Right, out bool mirror);
            if (index < 0 || !_playables[index].IsValid()) return;

            if (index != _current)
            {
                _output.SetSourcePlayable(_playables[index]);
                _current = index;
            }

            Vector3 scale = transform.localScale;
            float x = mirror ? -_baseScaleX : _baseScaleX;
            if (scale.x != x)
            {
                scale.x = x;
                transform.localScale = scale;
            }

            AnimationClip clip = clips[index].clip;
            _playables[index].SetTime(Mathf.Clamp(time, 0f, clip.length));
            _graph.Evaluate();
        }

        /// <summary>
        /// 查找片段：同方向 → 不分方向 → 反方向 (镜像)
        /// </summary>
        private int Find(string animName, Side facing, out bool mirror)
        {
            mirror = false;
            int neutral = -1, opposite = -1;
            for (int i = 0; i < clips.Length; i++)
            {
                if (!string.Equals(clips[i].name, animName, StringComparison.OrdinalIgnoreCase)) continue;
                if (clips[i].side == facing) return i;
                if (clips[i].side == Side.None) neutral = i;
                else opposite = i;
            }
            if (neutral >= 0) return neutral;
            mirror = opposite >= 0;
            return opposite;
        }

        private void OnDestroy()
        {
            if (_graph.IsValid()) _graph.Destroy();
        }
    }
}
