using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace KiHan.View.Render
{
    /// <summary>
    /// 3D 角色模型 (角色包清单 model 引用的预制体根节点，原版 VPlayerActor.A3D 角色，如外道魔像 50373)：
    /// 动作的动画名 (AnimationFrameData.ModelClip) 对应片段名，ActorView 每个渲染帧按当前动画帧采样 (手动驱动的 PlayableGraph，不走 Animator 状态机)。
    /// 朝向由水平镜像 localScale.x 控制 (朝左取负，朝右取正)
    /// </summary>
    public sealed class ActorModel : MonoBehaviour
    {
        [Serializable]
        public struct ClipEntry
        {
            [Tooltip("动画名 (AnimationFrameData.ModelClip)")]
            public string name;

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

        /// <summary>
        /// 按动画名与朝向采样到 time 秒 (超出片段长度时停在末帧；朝左水平镜像)；没有该动画时保持上一个姿势
        /// </summary>
        public void Sample(string animName, bool facingLeft, float time)
        {
            if (!_graph.IsValid()) return;
            int index = Find(animName);
            if (index < 0 || !_playables[index].IsValid()) return;

            if (index != _current)
            {
                _output.SetSourcePlayable(_playables[index]);
                _current = index;
            }

            Vector3 scale = transform.localScale;
            float x = facingLeft ? -_baseScaleX : _baseScaleX;
            if (scale.x != x)
            {
                scale.x = x;
                transform.localScale = scale;
            }

            AnimationClip clip = clips[index].clip;
            _playables[index].SetTime(Mathf.Clamp(time, 0f, clip.length));
            _graph.Evaluate();
        }

        private int Find(string animName)
        {
            for (int i = 0; i < clips.Length; i++)
            {
                if (string.Equals(clips[i].name, animName, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return -1;
        }

        private void OnDestroy()
        {
            if (_graph.IsValid()) _graph.Destroy();
        }
    }
}
