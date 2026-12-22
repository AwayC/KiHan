using System;
using System.Collections.Generic;
using System.Diagnostics;
using KiHan.Logic;

namespace KiHan.Network.Battle
{
    /// <summary>
    /// 战斗通道 (发送侧)。通道由命令号决定 (BattleCmd.IsUnreliable)；实现须在 Send 返回前拷贝 payload
    /// </summary>
    public interface IBattleChannel
    {
        bool IsConnected { get; }

        void Send(ushort cmdId, ArraySegment<byte> payload);
    }

    /// <summary>
    /// 取第 frameId 帧执行完后的状态哈希 (BattleSession.ComputeStateHash)；本端没有执行该帧 (如会话未就绪) 返回 false，不上报
    /// </summary>
    public delegate bool StateHashSource(uint frameId, out ulong hash);

    /// <summary>
    /// 联机帧同步客户端 (纯 C#：Unity 的 LockstepManager 与无头客户端共用，节奏与协议行为完全一致)
    /// - 节奏：LockstepCore (1/30 秒定时器、输入延迟、确认帧未到停等、积压追帧)
    /// - 2004：每步一个输入包，从服务器未确认的最早一帧起最多 32 帧 (InputSendWindow)，捎带已连续收到的确认帧号
    /// - 2005：按帧号去重 (ConfirmedFrameReceiver)，新帧复用 RoomFrame 交给 LockstepCore；inputAck 裁剪输入冗余
    /// - 2012 / 2013：每 500ms 测一次往返延迟，回报本机与表中其他玩家的延迟
    /// - 2014：每 LOGIC_FPS 帧上报一次执行后的状态哈希
    /// - 2001 / 2002 / 2003 / 2007 / 2009 / 2011：解析后以回调交给上层
    /// 开局 (2003) 之前到达的 2005 直接丢弃 (不确认)，服务器按 ack 落后重发，开局时的清空不会丢帧。
    /// 所有回调都在调用 Update / HandleMessage 的线程上同步触发
    /// </summary>
    public sealed class LockstepClient
    {
        private const int SendBufferSize = 2048;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private readonly InputSendWindow _inputs = new InputSendWindow();
        private readonly ConfirmedFrameReceiver _receiver = new ConfirmedFrameReceiver();
        private readonly PingTracker _ping = new PingTracker();
        private readonly InputPacket _inputPacket = new InputPacket();
        private readonly FramePacket _framePacket = new FramePacket();
        private readonly PingReqPacket _pingReq = new PingReqPacket();
        private readonly PingNtfPacket _pingNtf = new PingNtfPacket();
        private readonly byte[] _sendBuffer = new byte[SendBufferSize];
        private readonly InputFrame _capture = new InputFrame();
        private readonly Stack<RoomFrame> _framePool = new Stack<RoomFrame>();
        private readonly Action<FramePacket, int> _deliverFrame;
        private bool _inRoom;
        private long _recvNowMs = -1;

        /// <summary>进程内单调毫秒时钟 (与默认 NowMs 同源，供网络线程在收包时打时间戳)</summary>
        public static long ClockMs => Clock.ElapsedMilliseconds;

        public LockstepCore Core { get; } = new LockstepCore();

        public IBattleChannel Channel { get; set; }

        /// <summary>毫秒时钟 (只用于延迟测量与观测，不参与逻辑)；默认进程内单调时钟</summary>
        public Func<long> NowMs { get; set; } = () => Clock.ElapsedMilliseconds;

        /// <summary>采样本机第 frameId 帧的输入：写入传入的 InputFrame (已清为无输入)</summary>
        public Action<uint, InputFrame> CaptureLocalInput;

        /// <summary>执行一个确认帧 (回调返回后 RoomFrame 会被复用，不要保留引用)</summary>
        public Action<RoomFrame> ExecuteFrame;

        /// <summary>状态哈希来源 (2014 上报用)；为空不上报</summary>
        public StateHashSource StateHash;

        public Action<EnterRoomRsp> RoomEntered;
        public Action<PlayerReadyRsp> ReadyAcked;
        public Action<GameStartNtf> GameStarted;
        public Action<LineupNtf> LineupReceived;
        public Action<EmojiNtf> EmojiReceived;
        public Action<GameOverRsp> GameOverAcked;
        public Action<GameOverNtf> GameOver;

        /// <summary>延迟更新：(game_id, 毫秒)。本机为自己测得的平滑值，其他玩家取服务器 2013 表中的值</summary>
        public Action<int, int> PingUpdated;

        /// <summary>非战斗协议或解析失败的消息</summary>
        public Action<ushort, ArraySegment<byte>> UnhandledMessage;

        public byte MyGameId { get; private set; }

        public int RoomId { get; private set; }

        /// <summary>对局人数 (来自 2005；开局前为 0)</summary>
        public int PlayerCount { get; private set; }

        /// <summary>最近一次收到的双方阵容 (game_id → 按出战顺序的成员)；进房时清空</summary>
        public Dictionary<int, List<LineupMember>> Lineups { get; } = new Dictionary<int, List<LineupMember>>();

        // ---- 统计 (开局起累计，用于观测网络状况) ----
        public int InputPacketsSent { get; private set; }
        public int FramePacketsReceived { get; private set; }
        public int InvalidPackets { get; private set; }
        public int EarlyFramePackets { get; private set; }
        public int HashReportsSent { get; private set; }
        public int MaxPendingInputs { get; private set; }
        public int DuplicateFrames => _receiver.DuplicateFrames;
        public uint ContiguousFrame => _receiver.ContiguousFrame;
        public uint InputAck => _inputs.ServerAck;
        public int SmoothedRttMs => _ping.SmoothedRttMs;
        public int LastRttMs => _ping.LastRttMs;

        public LockstepClient()
        {
            Core.CaptureInput = OnCaptureInput;
            Core.StepInputsCaptured = OnStepInputsCaptured;
            Core.ExecuteFrame = OnExecuteFrame;
            _deliverFrame = DeliverFrame;
        }

        /// <summary>
        /// 推进定时器 (秒)；进房后按间隔发送延迟测量
        /// </summary>
        public void Update(double deltaSeconds)
        {
            if (_inRoom && IsConnected && _ping.TryFillRequest(_pingReq, NowMs()))
            {
                int size = _pingReq.Write(_sendBuffer, 0);
                Channel.Send(BattleCmd.Ping, new ArraySegment<byte>(_sendBuffer, 0, size));
            }
            Core.Update(deltaSeconds);
        }

        /// <summary>
        /// 开局 (收到 2003，或单机直接开局)：清空输入窗口、确认帧接收与统计，从第 1 帧开始
        /// </summary>
        public void StartGame()
        {
            _inputs.Reset();
            _receiver.Reset();
            InputPacketsSent = 0;
            FramePacketsReceived = 0;
            InvalidPackets = 0;
            EarlyFramePackets = 0;
            HashReportsSent = 0;
            MaxPendingInputs = 0;
            Core.Start();
        }

        /// <summary>
        /// 停止帧同步并离开房间 (不再测延迟)
        /// </summary>
        public void Stop()
        {
            Core.Stop();
            _inRoom = false;
            _inputs.Reset();
            _receiver.Reset();
            _ping.Reset();
        }

        /// <summary>
        /// 直接递交一个确认帧 (本地服务器；内容被拷贝，调用方可复用实例)
        /// </summary>
        public void InjectFrame(RoomFrame frame)
        {
            if (frame == null || frame.InputFrames == null || frame.FrameId <= Core.CurrentFrameId) return;
            RoomFrame copy = RentFrame();
            copy.FrameId = frame.FrameId;
            copy.PlayerCount = frame.PlayerCount;
            copy.InputFrames.Clear();
            foreach (KeyValuePair<byte, InputFrame> kv in frame.InputFrames)
            {
                if (kv.Value == null) continue;
                copy.InputFrames[kv.Key] = new InputFrame { FrameId = frame.FrameId, JoyStickDir = kv.Value.JoyStickDir, Buttons = kv.Value.Buttons };
            }
            Core.AddServerFrame(copy);
        }

        // ======================= 发送 =======================

        private bool IsConnected => Channel != null && Channel.IsConnected;

        /// <summary>进房 (2001)：携带网关签发的连接凭证与本端逻辑身份 (逻辑版本、数据哈希)</summary>
        public void EnterRoom(int roomId, uint connId, uint connKey)
        {
            RoomId = roomId;
            SendProto(BattleCmd.EnterRoom, new EnterRoomReq
            {
                room_id = roomId,
                conn_id = connId,
                conn_key = connKey,
                logic_version = BattleIdentity.LogicVersion,
                data_hash = BattleIdentity.DataHash ?? string.Empty
            }.Serialize());
        }

        /// <summary>提交出战阵容并准备 (2010 + 2002)；服务器收齐双方阵容后广播 2011，全员准备后下发 2003</summary>
        public void SubmitLineup(List<LineupMember> members)
        {
            SendProto(BattleCmd.Lineup, new LineupReq { room_id = RoomId, members = members }.Serialize());
            SendProto(BattleCmd.PlayerReady, new PlayerReadyReq { room_id = RoomId }.Serialize());
        }

        /// <summary>表情 (2008)</summary>
        public void SendEmoji(int emojiId)
        {
            if (!IsConnected) return;
            SendProto(BattleCmd.Emoji, new EmojiReq { room_id = RoomId, emoji_id = emojiId }.Serialize());
        }

        /// <summary>上报本端算出的对局结果 (2006)：winnerGameId 为胜方 game_id，0 平局；服务器以自己的校验结果为准</summary>
        public void ReportGameOver(int winnerGameId, int p1Hp, int p2Hp)
        {
            if (!IsConnected) return;
            SendProto(BattleCmd.GameOver, new GameOverReq { room_id = RoomId, winner_game_id = winnerGameId, p1_hp = p1Hp, p2_hp = p2Hp }.Serialize());
        }

        private void SendProto(ushort cmd, byte[] payload)
        {
            Channel?.Send(cmd, new ArraySegment<byte>(payload ?? Array.Empty<byte>()));
        }

        private void OnCaptureInput(uint frameId)
        {
            InputFrame input = _capture;
            input.FrameId = frameId;
            input.JoyStickDir = JoystickDir.None;
            input.Buttons = ButtonMask.None;
            CaptureLocalInput?.Invoke(frameId, input);
            // 非法方向与「无方向」在逻辑上等价 (InputToCommand 按无方向处理)，这里归一化，避免服务器按非法包丢弃
            byte joystick = InputPacket.IsValidJoystick(input.JoyStickDir) ? input.JoyStickDir : JoystickDir.None;
            _inputs.Push(frameId, joystick, input.Buttons);
        }

        private void OnStepInputsCaptured()
        {
            if (_inputs.PendingCount > MaxPendingInputs) MaxPendingInputs = _inputs.PendingCount;
            if (!IsConnected || !_inputs.Fill(_inputPacket, _receiver.ContiguousFrame)) return;
            int size = _inputPacket.Write(_sendBuffer, 0);
            Channel.Send(BattleCmd.Input, new ArraySegment<byte>(_sendBuffer, 0, size));
            InputPacketsSent++;
        }

        private void OnExecuteFrame(RoomFrame frame)
        {
            ExecuteFrame?.Invoke(frame);
            uint frameId = frame.FrameId;
            if (frameId % BattleNetConfig.HashReportInterval == 0 && StateHash != null && IsConnected && StateHash(frameId, out ulong hash))
            {
                SendProto(BattleCmd.StateHash, new StateHashReport { frame_id = frameId, hash = hash }.Serialize());
                HashReportsSent++;
            }
            _framePool.Push(frame);
        }

        // ======================= 接收 =======================

        /// <summary>
        /// 处理一条战斗消息，并指定网络线程实际收包时刻 (ClockMs)，消除主线程帧间隔对延迟测量的影响
        /// </summary>
        public void HandleMessage(ushort cmdId, ArraySegment<byte> payload, long receivedMs)
        {
            _recvNowMs = receivedMs;
            try
            {
                HandleMessage(cmdId, payload);
            }
            finally
            {
                _recvNowMs = -1;
            }
        }

        /// <summary>
        /// 处理一条战斗消息 (payload 只在调用期间有效)
        /// </summary>
        public void HandleMessage(ushort cmdId, ArraySegment<byte> payload)
        {
            switch (cmdId)
            {
                case BattleCmd.Frames:
                    OnFrames(payload);
                    return;
                case BattleCmd.PingNtf:
                    OnPingNtf(payload);
                    return;
            }

            byte[] data = ToArray(payload);
            try
            {
                switch (cmdId)
                {
                    case BattleCmd.EnterRoom:
                        OnEnterRoomRsp(EnterRoomRsp.Deserialize(data));
                        return;
                    case BattleCmd.PlayerReady:
                        ReadyAcked?.Invoke(PlayerReadyRsp.Deserialize(data));
                        return;
                    case BattleCmd.GameStart:
                        GameStartNtf start = GameStartNtf.Deserialize(data);
                        StartGame();
                        GameStarted?.Invoke(start);
                        return;
                    case BattleCmd.GameOver:
                        GameOverAcked?.Invoke(GameOverRsp.Deserialize(data));
                        return;
                    case BattleCmd.GameOverNtf:
                        GameOver?.Invoke(GameOverNtf.Deserialize(data));
                        return;
                    case BattleCmd.EmojiNtf:
                        EmojiReceived?.Invoke(EmojiNtf.Deserialize(data));
                        return;
                    case BattleCmd.LineupNtf:
                        LineupNtf lineups = LineupNtf.Deserialize(data);
                        Lineups.Clear();
                        foreach (PlayerLineup lineup in lineups.lineups) Lineups[lineup.game_id] = lineup.members;
                        LineupReceived?.Invoke(lineups);
                        return;
                }
            }
            catch (System.IO.InvalidDataException)
            {
                InvalidPackets++;
            }
            UnhandledMessage?.Invoke(cmdId, payload);
        }

        private void OnEnterRoomRsp(EnterRoomRsp rsp)
        {
            if (rsp.err_code == 0)
            {
                MyGameId = (byte)rsp.my_game_id;
                if (rsp.snapshot != null && rsp.snapshot.room_id != 0) RoomId = rsp.snapshot.room_id;
                Lineups.Clear();
                _inRoom = true;
                _ping.Reset();
            }
            RoomEntered?.Invoke(rsp);
        }

        private void OnFrames(ArraySegment<byte> payload)
        {
            if (!_framePacket.TryRead(payload.Array, payload.Offset, payload.Count))
            {
                InvalidPackets++;
                return;
            }
            if (!Core.IsRunning)
            {
                // 开局前 (2003 尚未到达，不可靠通道可能先到)：不确认，等服务器重发
                EarlyFramePackets++;
                return;
            }
            FramePacketsReceived++;
            PlayerCount = _framePacket.PlayerCount;
            _receiver.Accept(_framePacket, _deliverFrame);
            _inputs.OnServerAck(_receiver.InputAck);
        }

        private void DeliverFrame(FramePacket packet, int index)
        {
            if (packet.FirstFrame + (uint)index <= Core.CurrentFrameId) return;
            RoomFrame frame = RentFrame();
            packet.CopyTo(index, frame);
            Core.AddServerFrame(frame);
        }

        private void OnPingNtf(ArraySegment<byte> payload)
        {
            if (!_pingNtf.TryRead(payload.Array, payload.Offset, payload.Count))
            {
                InvalidPackets++;
                return;
            }
            long nowMs = _recvNowMs >= 0 ? _recvNowMs : NowMs();
            int rtt = _ping.OnResponse(_pingNtf, nowMs);
            if (rtt >= 0 && MyGameId != 0) PingUpdated?.Invoke(MyGameId, rtt);
            for (int i = 0; i < _pingNtf.PlayerCount; i++)
            {
                int gameId = _pingNtf.GameIds[i];
                if (gameId != MyGameId) PingUpdated?.Invoke(gameId, _pingNtf.RttMs[i]);
            }
        }

        private RoomFrame RentFrame()
        {
            return _framePool.Count > 0 ? _framePool.Pop() : new RoomFrame { InputFrames = new Dictionary<byte, InputFrame>(2) };
        }

        private static byte[] ToArray(ArraySegment<byte> segment)
        {
            if (segment.Array == null || segment.Count == 0) return Array.Empty<byte>();
            var data = new byte[segment.Count];
            Buffer.BlockCopy(segment.Array, segment.Offset, data, 0, segment.Count);
            return data;
        }
    }
}
