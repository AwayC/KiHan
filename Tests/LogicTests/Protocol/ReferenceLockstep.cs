using System;
using System.Collections.Generic;
using KiHan.Logic;

/// <summary>
/// 对照基准：基线 server-base-v1 中 LockstepManager 的节奏部分逐行转写 (StartGame / Update / Step / SendInputs / TryExecuteNext / AddServerFrame)，
/// 去掉 Unity 依赖 (Time.unscaledDeltaTime 改为参数、Mathf 改为 Math)，发送输入改为回调。
/// 用于证明 LockstepCore 与原 LockstepManager 节奏一致。不要随 LockstepCore 修改：它代表抽取前的行为
/// </summary>
sealed class ReferenceLockstep
{
    private const int MaxBufferedFrames = 2;
    private const int MaxFramesPerStep = 3;
    private const int MaxStepsPerUpdate = 4;
    private static readonly double StepSeconds = 1.0 / GameConfig.LOGIC_FPS;

    private uint _currFrameId;
    private uint _nextSendFrameId = 1;
    private double _accumulator;
    private bool _gameStarted;
    private double _clock;
    private double _lastTickClock;
    private readonly SortedList<uint, RoomFrame> _serverFrames = new SortedList<uint, RoomFrame>();

    public Action<RoomFrame> OnExecuteFrame;
    public Action<uint> SendInput;
    public int InputDelayFrames { get; private set; }
    public uint CurrentFrameId => _currFrameId;
    public int BufferedFrames => _serverFrames.Count;
    public float TickAlpha => _gameStarted ? Math.Clamp((float)((_clock - _lastTickClock) / StepSeconds), 0f, 1f) : 1f;
    public int StalledSteps { get; private set; }

    public void Init(int inputDelayFrames)
    {
        InputDelayFrames = Math.Max(0, inputDelayFrames);
    }

    public void StartGame()
    {
        _gameStarted = true;
        _currFrameId = 0;
        _nextSendFrameId = 1;
        _accumulator = 0;
        _clock = 0;
        _lastTickClock = 0;
        StalledSteps = 0;
        _serverFrames.Clear();
    }

    public void StopGame()
    {
        _gameStarted = false;
        _serverFrames.Clear();
        _currFrameId = 0;
        _nextSendFrameId = 1;
        _accumulator = 0;
    }

    public void Update(double dt)
    {
        if (!_gameStarted) return;

        _clock += dt;
        _accumulator += dt;
        int steps = 0;
        bool ticked = false;
        while (_gameStarted && _accumulator >= StepSeconds && steps < MaxStepsPerUpdate)
        {
            _accumulator -= StepSeconds;
            if (Step())
            {
                ticked = true;
                _lastTickClock = _clock - _accumulator;
            }
            steps++;
        }
        if (_accumulator >= StepSeconds)
        {
            _accumulator = 0;
            if (ticked) _lastTickClock = _clock;
        }
    }

    private bool Step()
    {
        SendInputs();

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
        return true;
    }

    private void SendInputs()
    {
        uint target = _currFrameId + 1 + (uint)InputDelayFrames;
        while (_nextSendFrameId <= target && _gameStarted)
        {
            SendInput?.Invoke(_nextSendFrameId);
            _nextSendFrameId++;
        }
    }

    private bool TryExecuteNext()
    {
        uint next = _currFrameId + 1;
        if (!_serverFrames.TryGetValue(next, out RoomFrame frame)) return false;

        _serverFrames.Remove(next);
        _currFrameId = next;
        OnExecuteFrame?.Invoke(frame);
        return true;
    }

    public void AddServerFrame(RoomFrame frame)
    {
        if (frame == null || frame.FrameId <= _currFrameId || _serverFrames.ContainsKey(frame.FrameId)) return;
        _serverFrames.Add(frame.FrameId, frame);
    }
}
