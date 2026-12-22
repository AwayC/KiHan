using System;
using System.Collections.Generic;
using UnityEngine;
using KiHan.Logic;
using KiHan.Network;
using KiHan.Network.Battle;
using Managers;

/// <summary>
/// 帧同步驱动 (客户端定时器驱动)：Unity 侧适配层，节奏与协议由共享的 LockstepClient / LockstepCore 实现 (无头客户端用同一份代码)
///
/// 客户端自己的定时器按真实时间以 1/30 秒步进 (累加器，与渲染帧率无关)，每一步：
/// 1. 采样本机输入：目标帧号 = 当前帧 + 1 + InputDelayFrames (输入延迟用于吸收网络往返)，以 2004 冗余包上报 (含服务器尚未确认的输入)
/// 2. 执行下一个确认帧 (服务器合成的全体玩家输入，2005)；未到达时本步等待 (不执行、不预测，逻辑只吃确认帧)
/// 3. 追帧：已到达未执行的确认帧超过 MaxBufferedFrames 时同一步多执行几帧，把积压的延迟追回来
///
/// 服务器只负责把各玩家同一帧号的输入合成确认帧下发，不驱动客户端节奏；
/// 单机训练场由 VirtualNetworkManager 收到输入后立即回送确认帧 (输入延迟 0)。
/// 单次 Update 最多走 MaxStepsPerUpdate 步，落后更多 (断点 / 长时间卡顿) 时丢弃积累的时间，不连续快进。
/// 联机另外：每 500ms 测一次延迟 (OnPingUpdated)，每 30 帧上报一次状态哈希 (2014，服务器校验用)
/// </summary>
public class LockstepManager : UnitySingleton<LockstepManager>
{
    /// <summary>
    /// 联机默认输入延迟 (逻辑帧)：约 66ms，覆盖常见网络往返
    /// </summary>
    public const int OnlineInputDelayFrames = LockstepCore.OnlineInputDelayFrames;

    private readonly LockstepClient _client = new LockstepClient();
    private readonly Dictionary<int, int> _pings = new Dictionary<int, int>(2);
    private bool _wired;

    public Action<RoomFrame> OnExecuteFrame;
    public Action OnGameStart;
    public byte MyGameId => _client.MyGameId;

    /// <summary>进入的房间号 (EnterRoomRsp)</summary>
    public int RoomId => _client.RoomId;

    /// <summary>联机进房成功 (EnterRoomRsp)：之后由选人界面提交阵容并准备 (SubmitLineup)</summary>
    public Action OnRoomEntered;

    /// <summary>进房失败 (EnterRoomRsp 错误码，如 -3005 逻辑版本 / 数据与服务器不一致)</summary>
    public Action<int> OnEnterRoomFailed;

    /// <summary>收到双方阵容 (LineupNtf，2011)</summary>
    public Action OnLineupReceived;

    /// <summary>收到表情 (EmojiNtf，2009)：(game_id, 表情 id)，发送者自己也会收到</summary>
    public Action<int, int> OnEmojiReceived;

    /// <summary>双方延迟 (毫秒) 更新：(game_id, ms)。本机为自己测得的延迟，对方取服务器转发的值</summary>
    public Action<int, int> OnPingUpdated;

    /// <summary>服务器裁定结束 (GameOverNtf，2007)：参数为胜者 uid (0 平局)</summary>
    public Action<uint> OnServerGameOver;

    /// <summary>服务器裁定结束 (GameOverNtf，2007) 的完整内容：胜者 game_id、结束原因 (GameOverReason)</summary>
    public Action<GameOverNtf> OnServerGameResult;

    /// <summary>与战斗服的连接断开 (超时 / 对端断开)</summary>
    public Action<string> OnDisconnected;

    /// <summary>
    /// 状态哈希来源 (每 30 帧上报一次，服务器校验用)；由 BattleManager 在开战时设置
    /// </summary>
    public StateHashSource StateHashSource
    {
        get => _client.StateHash;
        set => _client.StateHash = value;
    }

    /// <summary>
    /// 最近一次收到的双方阵容 (game_id → 按出战顺序的成员)；进房时清空
    /// </summary>
    public Dictionary<int, List<LineupMember>> Lineups => _client.Lineups;

    /// <summary>
    /// 本机输入延迟 (逻辑帧)，由 Init 指定
    /// </summary>
    public int InputDelayFrames => _client.Core.InputDelayFrames;

    /// <summary>
    /// 已执行的最后一个逻辑帧
    /// </summary>
    public uint CurrentFrameId => _client.Core.CurrentFrameId;

    /// <summary>
    /// 已到达、尚未执行的确认帧数
    /// </summary>
    public int BufferedFrames => _client.Core.BufferedFrames;

    /// <summary>
    /// 距最近一次逻辑帧的进度 [0, 1] (按定时器相位，与渲染帧率无关)：表现层在上一帧与当前帧快照之间插值用
    /// 逻辑帧在渲染帧中的执行时机有抖动，不能用 Time.time 记录执行时刻；等待确认帧时停在 1 (保持当前帧快照，不回退)
    /// </summary>
    public float TickAlpha => (float)_client.Core.TickProgress;

    /// <summary>
    /// 因确认帧未到达而等待的步数 (开局起累计，用于观察网络状况)
    /// </summary>
    public int StalledSteps => _client.Core.StalledSteps;

    /// <summary>
    /// 帧同步客户端 (统计：追帧、冗余、延迟等)
    /// </summary>
    public LockstepClient Client => _client;

    private INetworkChannel _netChannel;

    public void Init(INetworkChannel channel, int inputDelayFrames)
    {
        Wire();
        if (_netChannel != null)
        {
            _netChannel.OnMessageReceived -= HandleNetworkMessage;
        }

        _netChannel = channel;
        _client.Channel = channel;
        _client.Core.InputDelayFrames = Mathf.Max(0, inputDelayFrames);

        if (_netChannel != null)
        {
            _netChannel.OnMessageReceived += HandleNetworkMessage;
        }
    }

    private void Wire()
    {
        if (_wired) return;
        _wired = true;
        _client.CaptureLocalInput = CaptureLocalInput;
        _client.ExecuteFrame = ExecuteFrame;
        _client.RoomEntered = HandleRoomEntered;
        _client.ReadyAcked = _ => Debug.Log("[Lockstep] PlayerReadyRsp");
        _client.GameStarted = HandleGameStarted;
        _client.LineupReceived = _ => OnLineupReceived?.Invoke();
        _client.EmojiReceived = ntf => OnEmojiReceived?.Invoke(ntf.game_id, ntf.emoji_id);
        _client.GameOverAcked = rsp => Debug.Log($"[Lockstep] GameOverRsp: err_code={rsp.err_code}");
        _client.GameOver = HandleGameOver;
        _client.PingUpdated = ReportPing;
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();
        if (_netChannel != null)
        {
            _netChannel.OnMessageReceived -= HandleNetworkMessage;
        }
    }

    /// <summary>
    /// 联机进房 (2001)：连接凭证由网关签发 (conn_id / conn_key)，同时上报本端逻辑版本与数据哈希
    /// </summary>
    public void EnterRoom(int roomId, uint connId, uint connKey)
    {
        _pings.Clear();
        _client.EnterRoom(roomId, connId, connKey);
    }

    public void StartGame()
    {
        Debug.Log($"[Lockstep] 帧同步启动 (客户端定时器驱动，输入延迟 {InputDelayFrames} 帧)");
        _client.StartGame();
        OnGameStart?.Invoke();
    }

    public void StopGame()
    {
        Debug.Log("[Lockstep] 停止帧同步");
        _client.Stop();
        _pings.Clear();

        if (_netChannel != null)
        {
            _netChannel.OnMessageReceived -= HandleNetworkMessage;
            _netChannel = null;
        }
        _client.Channel = null;
    }

    private void Update()
    {
        _client.Update(Time.unscaledDeltaTime);
    }

    private void CaptureLocalInput(uint frameId, InputFrame input)
    {
        // 使用统筹后的 InputManager 获取 8 方向编码和按键掩码
        input.JoyStickDir = InputManager.Instance.GetJoystickDir();
        input.Buttons = InputManager.Instance.GetCombinedButtons();
    }

    private void ExecuteFrame(RoomFrame frame)
    {
        OnExecuteFrame?.Invoke(frame);
    }

    /// <summary>
    /// 本地服务器 (单机) 直接递交确认帧；已执行或重复的帧忽略 (内容被拷贝)
    /// </summary>
    public void InjectLocalFrame(RoomFrame frame)
    {
        _client.InjectFrame(frame);
    }

    /// <summary>
    /// 联机提交出战阵容并准备 (2010 + 2002)；服务器收齐双方阵容后广播 2011，全员准备后下发 2003 开局
    /// </summary>
    public void SubmitLineup(List<LineupMember> members)
    {
        if (_netChannel == null) return;
        _client.SubmitLineup(members);
    }

    /// <summary>
    /// 发送表情 (2008)；联机才有意义，单机虚拟网络忽略
    /// </summary>
    public void SendEmoji(int emojiId)
    {
        _client.SendEmoji(emojiId);
    }

    /// <summary>
    /// 上报对局结果 (2006)：winnerGameId 为获胜方 game_id，0 平局
    /// </summary>
    public void ReportGameOver(int winnerGameId, int p1Hp, int p2Hp)
    {
        _client.ReportGameOver(winnerGameId, p1Hp, p2Hp);
    }

    /// <summary>
    /// 延迟测量结果 (前端接口：网络层测得某个 game_id 的延迟后调用，界面通过 OnPingUpdated 显示)
    /// </summary>
    public void ReportPing(int gameId, int milliseconds)
    {
        _pings[gameId] = milliseconds;
        OnPingUpdated?.Invoke(gameId, milliseconds);
    }

    /// <summary>
    /// 最近一次测得的指定槽位延迟 (毫秒)，尚未测得返回 -1
    /// </summary>
    public int GetPing(int gameId)
    {
        return _pings.TryGetValue(gameId, out int ms) ? ms : -1;
    }

    /// <summary>
    /// 战斗通道断开 (KcpNetworkManager 回调)
    /// </summary>
    public void NotifyDisconnected(string reason)
    {
        Debug.LogWarning($"[Lockstep] 与战斗服断开: {reason}");
        OnDisconnected?.Invoke(reason);
    }

    private void HandleNetworkMessage(ushort cmdId, ArraySegment<byte> payload)
    {
        if (_netChannel is KcpNetworkManager kcp && kcp.LastPacketReceivedMs >= 0)
            _client.HandleMessage(cmdId, payload, kcp.LastPacketReceivedMs);
        else
            _client.HandleMessage(cmdId, payload);
    }

    private void HandleRoomEntered(EnterRoomRsp rsp)
    {
        if (rsp.err_code != 0)
        {
            Debug.LogError($"[Lockstep] EnterRoomRsp 失败: err_code={rsp.err_code}");
            OnEnterRoomFailed?.Invoke(rsp.err_code);
            return;
        }
        Debug.Log($"[Lockstep] EnterRoomRsp: MyGameId={MyGameId}, Snapshot={rsp.snapshot?.player_list_json}");
        // 准备 (2002) 在选人确认后随阵容一起发送 (SubmitLineup)；单机虚拟网络不需要准备
        OnRoomEntered?.Invoke();
    }

    private void HandleGameStarted(GameStartNtf ntf)
    {
        Debug.Log($"[Lockstep] GameStartNtf");
        Debug.Log($"[Lockstep] 帧同步启动 (客户端定时器驱动，输入延迟 {InputDelayFrames} 帧)");
        OnGameStart?.Invoke();
    }

    private void HandleGameOver(GameOverNtf ntf)
    {
        Debug.Log($"[Lockstep] GameOverNtf received, winner uid={ntf.winner_uid}, game_id={ntf.winner_game_id}, reason={ntf.reason}");
        OnServerGameResult?.Invoke(ntf);
        OnServerGameOver?.Invoke(ntf.winner_uid);
    }
}
