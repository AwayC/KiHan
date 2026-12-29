using System;
using System.Collections.Generic;
using UnityEngine;

namespace KiHan.Logic
{
    /// <summary>
    /// 整数帧动画播放器 (纯逻辑)：推进动画帧、提供判定盒与锚点查询
    /// 不涉及任何渲染，表现层 (ActorView) 读取 CurrentAnimData / CurrentStepIndex 自行绘制
    /// </summary>
    public class FrameAnimator : MonoBehaviour
    {
        // 动画资源字典: animKey -> AnimationFrameData
        private readonly Dictionary<string, AnimationFrameData> _animDict = new(StringComparer.OrdinalIgnoreCase);

        // ------------------ 整数帧运行时状态 ------------------
        /// <summary>
        /// 当前播放的动画标识名
        /// </summary>
        public string CurrentAnimKey { get; private set; } = string.Empty;

        /// <summary>
        /// 当前动画资源引用
        /// </summary>
        public AnimationFrameData CurrentAnimData { get; private set; }

        /// <summary>
        /// 当前动作已播放的整数帧数 (0 到 TotalFrames)
        /// </summary>
        public int ElapsedFrames { get; private set; } = 0;

        /// <summary>
        /// 当前动作的总逻辑帧数 (由各个 Step.Duration 累加得出)
        /// </summary>
        public int TotalFrames { get; private set; } = 0;

        /// <summary>
        /// 当前激活的切片步索引 (Step Index)
        /// </summary>
        public int CurrentStepIndex { get; private set; } = 0;

        /// <summary>
        /// 当前切片步在内部流逝的帧数
        /// </summary>
        public int CurrentStepElapsedTicks { get; private set; } = 0;

        /// <summary>
        /// 当前动作是否播放完毕
        /// </summary>
        public bool IsFinished => ElapsedFrames >= TotalFrames;

        /// <summary>
        /// 每个逻辑帧推进的动画帧数 (素材 30fps / 同步 30fps = 1；同步帧率低于素材帧率时 > 1，跳过显示的帧仍参与逻辑处理)
        /// </summary>
        public const int FRAMES_PER_TICK = GameConfig.ANIM_FRAMES_PER_TICK;

        /// <summary>
        /// 本逻辑帧处理过的动画帧区间 [TickFromFrame, TickToFrame)
        /// 正常推进时包含 FRAMES_PER_TICK 帧；刚切换动作或已播完时为空区间
        /// 判定盒检测、攻击阶段、jump、附加加速度等按帧配置的逻辑统一以此区间为准，保证每个动画帧恰好被处理一次
        /// </summary>
        public int TickFromFrame { get; private set; } = 0;
        public int TickToFrame { get; private set; } = 0;

        /// <summary>
        /// 定格：Tick 不再推进动画帧 (本逻辑帧处理区间为空)，判定盒停留在当前切片步；Play 切换动画时自动解除
        /// </summary>
        public bool Held { get; set; }

        #region 动画资源注册与管理

        /// <summary>
        /// 注册单个动作切片资源
        /// </summary>
        public void RegisterAnim(string animKey, AnimationFrameData animData)
        {
            if (string.IsNullOrEmpty(animKey) || animData == null) return;
            _animDict[animKey] = animData;
        }

        /// <summary>
        /// 批量注册动作切片资源
        /// </summary>
        public void RegisterAnims(Dictionary<string, AnimationFrameData> anims)
        {
            if (anims == null) return;
            foreach (var kvp in anims)
            {
                RegisterAnim(kvp.Key, kvp.Value);
            }
        }

        public bool HasAnim(string animKey) => _animDict.ContainsKey(animKey);

        /// <summary>
        /// 已注册的全部动画资源 (表现层加载阶段用于预建渲染节点)
        /// </summary>
        public Dictionary<string, AnimationFrameData>.ValueCollection Anims => _animDict.Values;

        #endregion

        #region 动作播放与切换控制 (整数帧控制)

        /// <summary>
        /// 播放指定动作 (支持指定起始整数帧)
        /// </summary>
        /// <param name="animKey">动作名称</param>
        /// <param name="startFromFrame">从第几帧开始播放 (用于跳过前摇)</param>
        public void Play(string animKey, int startFromFrame = 0)
        {
            if (!_animDict.TryGetValue(animKey, out var animData))
            {
                Debug.LogWarning($"[FrameAnimator] 找不到动画资源: {animKey}");
                return;
            }

            CurrentAnimKey = animKey;
            Held = false;
            CurrentAnimData = animData;
            TotalFrames = CalculateTotalFrames(animData);

            // 定位到起始帧
            startFromFrame = Mathf.Clamp(startFromFrame, 0, Mathf.Max(0, TotalFrames - 1));
            ElapsedFrames = startFromFrame;
            TickFromFrame = startFromFrame;
            TickToFrame = startFromFrame;

            LocateStepByElapsedFrames(startFromFrame);
        }

        /// <summary>
        /// 切换动作接口 (兼容 ACT 动作框架)
        /// 2D 序列帧下，无论过渡帧是否为 0，均直接硬切至目标动作指定帧
        /// </summary>
        /// <param name="animKey">动作名称</param>
        /// <param name="transitionFrames">过渡融合帧 (2D切片硬切为0)</param>
        /// <param name="startFromFrame">跳过前摇的起始整数帧</param>
        public void CrossFade(string animKey, int transitionFrames = 0, int startFromFrame = 0)
        {
            Play(animKey, startFromFrame);
        }

        /// <summary>
        /// 核心驱动：由外部逻辑帧时钟每个逻辑帧显式调用一次，推进 FRAMES_PER_TICK 个动画帧 (最多推进到动作末尾)
        /// </summary>
        public void Tick()
        {
            TickFromFrame = ElapsedFrames;
            if (CurrentAnimData != null && TotalFrames > 0 && !Held)
            {
                for (int i = 0; i < FRAMES_PER_TICK && !IsFinished; i++)
                {
                    AdvanceOneFrame();
                }
            }
            TickToFrame = ElapsedFrames;
        }

        private void AdvanceOneFrame()
        {
            // 1. 推进总整数帧数
            ElapsedFrames++;

            // 2. 推进当前 Step 的流逝帧数并步进切片
            if (CurrentAnimData.Steps != null && CurrentAnimData.Steps.Count > 0)
            {
                CurrentStepElapsedTicks++;
                var currentStep = CurrentAnimData.Steps[CurrentStepIndex];
                int stepDuration = Mathf.Max(1, currentStep.Duration);

                if (CurrentStepElapsedTicks >= stepDuration)
                {
                    CurrentStepElapsedTicks = 0;
                    if (CurrentStepIndex < CurrentAnimData.Steps.Count - 1)
                    {
                        CurrentStepIndex++;
                    }
                }
            }
        }

        private void LocateStepByElapsedFrames(int targetFrame)
        {
            CurrentStepIndex = 0;
            CurrentStepElapsedTicks = 0;

            if (CurrentAnimData == null || CurrentAnimData.Steps == null) return;

            int accumulated = 0;
            for (int i = 0; i < CurrentAnimData.Steps.Count; i++)
            {
                int duration = Mathf.Max(1, CurrentAnimData.Steps[i].Duration);
                if (targetFrame < accumulated + duration)
                {
                    CurrentStepIndex = i;
                    CurrentStepElapsedTicks = targetFrame - accumulated;
                    return;
                }
                accumulated += duration;
            }

            CurrentStepIndex = CurrentAnimData.Steps.Count - 1;
            CurrentStepElapsedTicks = 0;
        }

        private int CalculateTotalFrames(AnimationFrameData animData)
        {
            if (animData == null || animData.Steps == null) return 0;
            int total = 0;
            for (int i = 0; i < animData.Steps.Count; i++)
            {
                total += Mathf.Max(1, animData.Steps[i].Duration);
            }
            return total;
        }

        #endregion

        #region 判定盒 API (整数帧)

        /// <summary>
        /// 获取当前切片步激活的受击盒列表 (HurtBoxes)
        /// </summary>
        public List<LogicBox> GetCurrentHurtBoxes()
        {
            if (CurrentAnimData == null) return null;
            return CurrentAnimData.GetHurtBoxes(CurrentStepIndex);
        }

        /// <summary>
        /// 获取当前切片步激活的攻击盒列表 (HitBoxes)
        /// </summary>
        public List<LogicBox> GetCurrentHitBoxes()
        {
            if (CurrentAnimData == null) return null;
            return CurrentAnimData.GetHitBoxes(CurrentStepIndex);
        }

        /// <summary>
        /// 获取指定动画帧上的攻击盒列表 (用于逐帧检测本逻辑帧处理过的每一个动画帧)
        /// </summary>
        public List<LogicBox> GetHitBoxesAtFrame(int frame)
        {
            if (CurrentAnimData == null) return null;
            return CurrentAnimData.GetHitBoxes(StepIndexOfFrame(frame));
        }

        /// <summary>
        /// 动画帧号 -> 切片步索引 (超出范围时夹取到首尾步)
        /// </summary>
        public int StepIndexOfFrame(int frame) => StepIndexOfFrame(CurrentAnimData, frame);

        private static int StepIndexOfFrame(AnimationFrameData animData, int frame)
        {
            if (animData == null || animData.Steps == null || animData.Steps.Count == 0) return 0;

            int accumulated = 0;
            for (int i = 0; i < animData.Steps.Count; i++)
            {
                accumulated += Mathf.Max(1, animData.Steps[i].Duration);
                if (frame < accumulated) return i;
            }
            return animData.Steps.Count - 1;
        }

        /// <summary>
        /// 获取当前动画指定动画帧上的指定名称锚点 (整数像素，相对脚底，未镜像)
        /// </summary>
        public bool TryGetAnchorAtFrame(int frame, string anchorName, out Vector2Int position)
        {
            return TryGetAnchor(CurrentAnimData, frame, anchorName, out position);
        }

        /// <summary>
        /// 获取指定动画指定动画帧上的指定名称锚点 (用于加载时校验配置)
        /// </summary>
        public bool TryGetAnchorAtFrame(string animKey, int frame, string anchorName, out Vector2Int position)
        {
            position = Vector2Int.zero;
            return animKey != null && _animDict.TryGetValue(animKey, out AnimationFrameData animData) &&
                   TryGetAnchor(animData, frame, anchorName, out position);
        }

        /// <summary>
        /// 指定动画的总帧数，动画未注册时返回 0
        /// </summary>
        public int GetTotalFrames(string animKey)
        {
            return animKey != null && _animDict.TryGetValue(animKey, out AnimationFrameData animData) ? CalculateTotalFrames(animData) : 0;
        }

        /// <summary>
        /// 指定动画第 step 个切片步 (0 起) 的起始帧号，超出范围时夹取到首尾步；动画未注册时返回 0
        /// </summary>
        public int FirstFrameOfStep(string animKey, int step)
        {
            if (step <= 0 || animKey == null || !_animDict.TryGetValue(animKey, out AnimationFrameData animData) ||
                animData.Steps == null || animData.Steps.Count == 0) return 0;

            int last = Mathf.Min(step, animData.Steps.Count - 1);
            int frame = 0;
            for (int i = 0; i < last; i++) frame += Mathf.Max(1, animData.Steps[i].Duration);
            return frame;
        }

        private static bool TryGetAnchor(AnimationFrameData animData, int frame, string anchorName, out Vector2Int position)
        {
            position = Vector2Int.zero;
            if (animData == null) return false;

            SpriteFrameData frameData = animData.GetCurrentFrameData(StepIndexOfFrame(animData, frame));
            if (frameData == null || frameData.EffectAnchors == null) return false;

            for (int i = 0; i < frameData.EffectAnchors.Count; i++)
            {
                EffectAnchorInfo anchor = frameData.EffectAnchors[i];
                if (anchor != null && anchor.Name == anchorName)
                {
                    position = anchor.Position;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 重置动画状态
        /// </summary>
        public void Reset()
        {
            CurrentAnimKey = string.Empty;
            CurrentAnimData = null;
            ElapsedFrames = 0;
            TotalFrames = 0;
            CurrentStepIndex = 0;
            CurrentStepElapsedTicks = 0;
            TickFromFrame = 0;
            TickToFrame = 0;
            Held = false;
        }

        #endregion
    }
}
