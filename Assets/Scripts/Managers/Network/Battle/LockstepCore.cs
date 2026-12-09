using System;
using System.Collections.Generic;
using KiHan.Logic;

namespace KiHan.Network.Battle
{
    /// <summary>
    /// 帧同步驱动的核心 (纯 C#：Unity 的 LockstepManager 与无头客户端共用，保证节奏完全一致)
    ///
    /// 客户端自己的定时器按真实时间以 1/30 秒步进 (累加器，与渲染帧率无关)，每一步：
    /// 1. 采样本机输入：目标帧号 = 当前帧 + 1 + InputDelayFrames (输入延迟用于吸收网络往返)，补齐到目标帧 (开局一次登记延迟窗口内的帧；追帧后补登记跳过的帧)；
    ///    登记完后回调 StepInputsCaptured 一次 (联机在这里发 2004 冗余包)
    /// 2. 执行下一个确认帧 (服务器合成的全体玩家输入)；未到达时本步等待 (不执行、不预测，逻辑只吃确认帧)
    /// 3. 追帧：已到达未执行的确认帧超过 MaxBufferedFrames 时同一步多执行几帧 (每步最多 MaxFramesPerStep 帧)
    /// 单次 Update 最多走 MaxStepsPerUpdate 步，落后更多 (断点 / 长时间卡顿) 时丢弃积累的时间，不连续快进。
    /// 时间只用于决定何时走一步，不参与任何逻辑判定
    /// </summary>
    public sealed class LockstepCore
    {
        /// <summary>联机默认输入延迟 (逻辑帧)：约 66ms，覆盖常见网络往返</summary>
        public const int OnlineInputDelayFrames = 2;

        /// <summary>允许积压的确认帧数，超过后追帧</summary>
        public const int MaxBufferedFrames = 2;

        /// <summary>一步内最多执行的确认帧数 (含本步正常的 1 帧)</summary>
        public const int MaxFramesPerStep = 3;

        /// <summary>一次 Update 最多走的步数</summary>
        public const int MaxStepsPerUpdate = 4;

        public static readonly double StepSeconds = 1.0 / GameConfig.LOGIC_FPS;

        private uint _currFrameId;
        private uint _nextSendFrameId = 1;
        private double _accumulator;
        private bool _started;
        private int _inputDelayFrames;

        /// <summary>
        /// 定时器时钟 (开局起累计的真实时间) 与最近一次执行逻辑帧的名义时刻 (该步应发生的时刻 = 本步结束时的时钟 - 剩余累加量)
        /// </summary>
        private double _clock;
        private double _lastTickClock;

        /// <summary>
        /// 已到达未执行的确认帧 (按帧号查找，不依赖顺序)。用 Dictionary：增删查不分配 (.NET 的 SortedList.ContainsKey 每次分配)
        /// </summary>
        private readonly Dictionary<uint, RoomFrame> _serverFrames = new Dictionary<uint, RoomFrame>(64);

        /// <summary>采样并登记该帧号的本机输入 (按帧号从 1 起连续调用)</summary>
        public Action<uint> CaptureInput;

        /// <summary>每一步登记完输入后调用一次 (即使本步没有新输入)</summary>
        public Action StepInputsCaptured;

        /// <summary>执行一个确认帧</summary>
        public Action<RoomFrame> ExecuteFrame;

        /// <summary>本机输入延迟 (逻辑帧，不小于 0)</summary>
        public int InputDelayFrames
        {
            get => _inputDelayFrames;
            set => _inputDelayFrames = System.Math.Max(0, value);
        }

        public bool IsRunning => _started;

        /// <summary>已执行的最后一个逻辑帧</summary>
        public uint CurrentFrameId => _currFrameId;

        /// <summary>已登记的最后一个输入帧</summary>
        public uint LastInputFrame => _nextSendFrameId - 1;

        /// <summary>已到达、尚未执行的确认帧数</summary>
        public int BufferedFrames => _serverFrames.Count;

        /// <summary>
        /// 距最近一次逻辑帧的进度 [0, 1] (按定时器相位，与渲染帧率无关)：表现层在上一帧与当前帧快照之间插值用；等待确认帧时停在 1
        /// </summary>
        public double TickProgress
        {
            get
            {
                if (!_started) return 1.0;
                double t = (_clock - _lastTickClock) / StepSeconds;
                return t < 0.0 ? 0.0 : t > 1.0 ? 1.0 : t;
            }
        }

        /// <summary>因确认帧未到达而等待的步数 (开局起累计)</summary>
        public int StalledSteps { get; private set; }

        /// <summary>执行了不止 1 帧的步数 (追帧次数，开局起累计)</summary>
        public int CatchUpSteps { get; private set; }

        /// <summary>追帧多执行的帧数 (开局起累计)</summary>
        public int CatchUpFrames { get; private set; }

        /// <summary>落后过多丢弃积累时间的次数 (开局起累计)</summary>
        public int DroppedTimeCount { get; private set; }

        /// <summary>
        /// 开局：清空状态从第 1 帧开始
        /// </summary>
        public void Start()
        {
            _started = true;
            _currFrameId = 0;
            _nextSendFrameId = 1;
            _accumulator = 0;
            _clock = 0;
            _lastTickClock = 0;
            StalledSteps = 0;
            CatchUpSteps = 0;
            CatchUpFrames = 0;
            DroppedTimeCount = 0;
            _serverFrames.Clear();
        }

        public void Stop()
        {
            _started = false;
            _serverFrames.Clear();
            _currFrameId = 0;
            _nextSendFrameId = 1;
            _accumulator = 0;
        }

        /// <summary>
        /// 推进定时器 (秒)：按 1/30 秒步进，单次最多 MaxStepsPerUpdate 步
        /// </summary>
        public void Update(double deltaSeconds)
        {
            if (!_started) return;

            _clock += deltaSeconds;
            _accumulator += deltaSeconds;
            int steps = 0;
            bool ticked = false;
            while (_started && _accumulator >= StepSeconds && steps < MaxStepsPerUpdate)
            {
                _accumulator -= StepSeconds;
                if (Step())
                {
                    ticked = true;
                    _lastTickClock = _clock - _accumulator;
                }
                steps++;
            }
            // 落后超过一步以上 (断点 / 长时间卡顿)：丢弃积累的时间，从现在重新计时
            if (_accumulator >= StepSeconds)
            {
                _accumulator = 0;
                DroppedTimeCount++;
                if (ticked) _lastTickClock = _clock;
            }
        }

        /// <summary>
        /// 收到确认帧：已执行或重复的帧忽略
        /// </summary>
        public void AddServerFrame(RoomFrame frame)
        {
            if (frame == null || frame.FrameId <= _currFrameId || _serverFrames.ContainsKey(frame.FrameId)) return;
            _serverFrames.Add(frame.FrameId, frame);
        }

        /// <summary>
        /// 定时器的一步：登记输入 → 执行下一个确认帧 → 积压过多时追帧；返回是否执行了逻辑帧
        /// </summary>
        private bool Step()
        {
            CaptureInputs();

            if (!TryExecuteNext())
            {
                StalledSteps++;
                return false;
            }

            int executed = 1;
            while (executed < MaxFramesPerStep && _serverFrames.Count > MaxBufferedFrames && TryExecuteNext())
            {
                executed++;
            }
            if (executed > 1)
            {
                CatchUpSteps++;
                CatchUpFrames += executed - 1;
            }
            return true;
        }

        /// <summary>
        /// 输入领先执行帧 InputDelayFrames 帧：补齐到目标帧号
        /// </summary>
        private void CaptureInputs()
        {
            uint target = _currFrameId + 1 + (uint)_inputDelayFrames;
            while (_nextSendFrameId <= target && _started)
            {
                CaptureInput?.Invoke(_nextSendFrameId);
                _nextSendFrameId++;
            }
            if (_started) StepInputsCaptured?.Invoke();
        }

        private bool TryExecuteNext()
        {
            uint next = _currFrameId + 1;
            if (!_serverFrames.TryGetValue(next, out RoomFrame frame)) return false;

            _serverFrames.Remove(next);
            _currFrameId = next;
            ExecuteFrame?.Invoke(frame);
            return true;
        }
    }
}
