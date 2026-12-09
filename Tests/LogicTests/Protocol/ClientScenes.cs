using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using kcp2k;
using KiHan.Logic;
using KiHan.Network;
using KiHan.Network.Battle;

/// <summary>
/// P6：共享的联机客户端 (LockstepClient) 与 kcp2k 通道 (KcpBattleChannel)
/// </summary>
static class ClientScenes
{
    private static Action<bool, string> _check;

    private static void Check(bool ok, string msg) => _check(ok, msg);

    sealed class Rng
    {
        private ulong _state;
        public Rng(int seed) { _state = (ulong)seed * 6364136223846793005UL + 1442695040888963407UL; Next(); }
        public uint Next() { _state = _state * 6364136223846793005UL + 1442695040888963407UL; return (uint)(_state >> 33); }
        public double NextDouble() => Next() / (double)(1u << 31);
        public int Range(int min, int max) => min + (int)(Next() % (uint)(max - min));
    }

    static byte[] Envelope(ushort cmd, byte[] payload) => BattleEnvelope.Pack(cmd, payload);

    static ArraySegment<byte> Seg(byte[] data) => new ArraySegment<byte>(data);

    /// <summary>本机第 f 帧的输入 (与帧号绑定的确定值)</summary>
    static (byte joy, byte btn) LocalInput(uint f)
    {
        uint h = f * 2654435761u;
        byte joy = (h >> 7) % 3 == 0 ? JoystickDir.None : (byte)((h >> 11) % 8);
        byte btn = (byte)((h >> 17) % 5 == 0 ? 1 << (int)((h >> 21) % 7) : 0);
        return (joy, btn);
    }

    /// <summary>人机第 f 帧的输入：依赖已执行帧的状态 (state)，计算时机不同就会得到不同输入</summary>
    static (byte joy, byte btn) BotInput(uint f, ulong state)
    {
        ulong h = (state ^ f) * 0x9E3779B97F4A7C15UL;
        byte joy = (h >> 40) % 9 == 8 ? JoystickDir.None : (byte)((h >> 40) % 9);
        return (joy, (byte)((h >> 24) & 0x7F));
    }

    static ulong Mix(ulong state, RoomFrame f)
    {
        ulong h = state ^ f.FrameId;
        foreach (var kv in f.InputFrames.OrderBy(k => k.Key))
        {
            h = (h ^ kv.Value.JoyStickDir) * 1099511628211UL;
            h = (h ^ (byte)kv.Value.Buttons) * 1099511628211UL;
        }
        return h;
    }

    // ============== 11. 单机回环：LockstepClient + 本地服务器 (VirtualNetworkManager 的做法) vs 原 LockstepManager + 原虚拟网络 ==============

    /// <summary>与新 VirtualNetworkManager 相同：收到 2004 为紧接已确认帧的新输入合成确认帧 (玩家 2 为人机)，以 2005 同步回送</summary>
    sealed class Loopback : IBattleChannel
    {
        public LockstepClient Client;
        public Func<uint, (byte, byte)> Bot;
        public int Ignored;
        private uint _last;
        private readonly InputPacket _in = new InputPacket();
        private readonly FramePacket _out = new FramePacket();
        private readonly byte[] _buffer = new byte[1024];

        public bool IsConnected => true;

        public void Reset() => _last = 0;

        public void Send(ushort cmd, ArraySegment<byte> payload)
        {
            if (cmd != BattleCmd.Input) { Ignored++; return; }
            if (!_in.TryRead(payload.Array, payload.Offset, payload.Count)) return;
            if (_in.FirstFrame > _last + 1 || _in.LastFrame <= _last) return;
            uint first = _last + 1;
            int count = (int)(_in.LastFrame - _last);
            _out.InputAck = _in.LastFrame;
            _out.FirstFrame = first;
            _out.Count = count;
            _out.PlayerCount = 2;
            for (int i = 0; i < count; i++)
            {
                uint f = first + (uint)i;
                int src = (int)(f - _in.FirstFrame);
                _out.Inputs[i * 4] = _in.Joysticks[src];
                _out.Inputs[i * 4 + 1] = (byte)_in.Buttons[src];
                (byte joy, byte btn) = Bot(f);
                _out.Inputs[i * 4 + 2] = joy;
                _out.Inputs[i * 4 + 3] = btn;
            }
            _last = _in.LastFrame;
            int size = _out.Write(_buffer, 0);
            Client.HandleMessage(BattleCmd.Frames, new ArraySegment<byte>(_buffer, 0, size));
        }
    }

    static void CompareOffline(int seed)
    {
        var rng = new Rng(seed);
        // 原路径：原 LockstepManager (输入延迟 0) + 原虚拟网络 (收到某帧输入立即递交该帧的确认帧)
        var reference = new ReferenceLockstep();
        reference.Init(0);
        ulong refState = 0;
        var a = new List<string>();
        int update = 0;
        reference.SendInput = f =>
        {
            (byte joy, byte btn) = LocalInput(f);
            (byte bj, byte bb) = BotInput(f, refState);
            reference.AddServerFrame(new RoomFrame
            {
                FrameId = f,
                InputFrames = new Dictionary<byte, InputFrame>
                {
                    [1] = new InputFrame { FrameId = f, JoyStickDir = joy, Buttons = (ButtonMask)btn },
                    [2] = new InputFrame { FrameId = f, JoyStickDir = bj, Buttons = (ButtonMask)bb }
                }
            });
        };
        reference.OnExecuteFrame = f =>
        {
            refState = Mix(refState, f);
            a.Add($"u{update}:ex{f.FrameId}:{f.InputFrames[1].JoyStickDir},{(byte)f.InputFrames[1].Buttons},{f.InputFrames[2].JoyStickDir},{(byte)f.InputFrames[2].Buttons}");
        };

        // 新路径
        var client = new LockstepClient();
        ulong newState = 0;
        var b = new List<string>();
        var loop = new Loopback { Client = client, Bot = f => BotInput(f, newState) };
        client.Channel = loop;
        client.Core.InputDelayFrames = 0;
        client.CaptureLocalInput = (f, input) => { (byte joy, byte btn) = LocalInput(f); input.JoyStickDir = joy; input.Buttons = (ButtonMask)btn; };
        client.ExecuteFrame = f =>
        {
            newState = Mix(newState, f);
            b.Add($"u{update}:ex{f.FrameId}:{f.InputFrames[1].JoyStickDir},{(byte)f.InputFrames[1].Buttons},{f.InputFrames[2].JoyStickDir},{(byte)f.InputFrames[2].Buttons}");
        };
        client.HandleMessage(BattleCmd.EnterRoom, Seg(new EnterRoomRsp { err_code = 0, my_game_id = 1, snapshot = new RoomSnapshot { room_id = 999, player_list_json = "{}" } }.Serialize()));
        client.HandleMessage(BattleCmd.GameStart, Seg(Array.Empty<byte>()));
        reference.StartGame();

        int mismatch = 0;
        for (update = 0; update < 4000; update++)
        {
            uint r = rng.Next() % 1000;
            double dt = r < 5 ? 1.5 : r < 25 ? 0.2 : (8 + rng.Range(0, 30)) / 1000.0;
            reference.Update(dt);
            client.Update(dt);
            if (client.Core.CurrentFrameId != reference.CurrentFrameId || client.Core.StalledSteps != reference.StalledSteps
                || (float)client.Core.TickProgress != reference.TickAlpha || client.Core.BufferedFrames != reference.BufferedFrames) mismatch++;
        }
        int firstDiff = Enumerable.Range(0, Math.Min(a.Count, b.Count)).FirstOrDefault(i => a[i] != b[i], -1);
        Check(a.Count == b.Count && firstDiff < 0 && mismatch == 0 && refState == newState && a.Count > 1000,
            $"seed {seed}：执行 {b.Count} 帧，逐帧 (所在 Update、帧号、双方输入) 一致 (首个不同 {firstDiff})，状态不同 {mismatch} 次，停等 {client.Core.StalledSteps}，忽略的非输入消息 {loop.Ignored} 条 (2012)");
    }

    static void OfflineAllocations()
    {
        var client = new LockstepClient();
        ulong state = 0;
        var loop = new Loopback { Client = client, Bot = f => BotInput(f, state) };
        client.Channel = loop;
        client.Core.InputDelayFrames = 0;
        client.CaptureLocalInput = (f, input) => { (byte joy, byte btn) = LocalInput(f); input.JoyStickDir = joy; input.Buttons = (ButtonMask)btn; };
        client.ExecuteFrame = f => state = state * 31 + f.FrameId + f.InputFrames[1].JoyStickDir;
        client.HandleMessage(BattleCmd.EnterRoom, Seg(new EnterRoomRsp { err_code = 0, my_game_id = 1 }.Serialize()));
        client.HandleMessage(BattleCmd.GameStart, Seg(Array.Empty<byte>()));
        for (int i = 0; i < 300; i++) client.Update(1.0 / 30);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 3000; i++) client.Update(1.0 / 30);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(bytes == 0 && client.Core.CurrentFrameId >= 3300, $"单机回环稳定运行 3000 步 (执行到第 {client.Core.CurrentFrameId} 帧) 分配 {bytes} 字节 (确认帧复用、收发缓冲复用)");
    }

    // ============== 12. 联机端到端：两个 LockstepClient + 最小战斗服 (含控制消息) ==============

    /// <summary>可靠通道：按序、固定延迟 + 抖动 (不丢包，模拟 KCP 重传后的结果)；不可靠通道：LossyLink</summary>
    sealed class Link
    {
        private readonly Rng _rng;
        private readonly double _loss, _reorder, _dup;
        private readonly int _delay, _jitter;
        private readonly List<(long at, long seq, byte[] data)> _unreliable = new List<(long, long, byte[])>();
        private readonly Queue<(long at, byte[] data)> _reliable = new Queue<(long, byte[])>();
        private long _seq, _lastReliableAt;
        public int UnreliableSent, Dropped, ReliableSent;

        public Link(Rng rng, double loss, int delay, int jitter, double reorder, double dup)
        {
            _rng = rng; _loss = loss; _delay = delay; _jitter = jitter; _reorder = reorder; _dup = dup;
        }

        public void Send(long now, ushort cmd, ArraySegment<byte> payload)
        {
            byte[] data = BattleEnvelope.Pack(cmd, payload.Array, payload.Offset, payload.Count);
            long at = now + _delay + (_jitter > 0 ? _rng.Range(-_jitter, _jitter + 1) : 0);
            if (!BattleCmd.IsUnreliable(cmd))
            {
                ReliableSent++;
                // 丢包时 KCP 重传：多等一个往返
                if (_rng.NextDouble() < _loss) at += 2 * _delay;
                _lastReliableAt = Math.Max(_lastReliableAt, Math.Max(at, now));
                _reliable.Enqueue((_lastReliableAt, data));
                return;
            }
            UnreliableSent++;
            int copies = _rng.NextDouble() < _dup ? 2 : 1;
            for (int c = 0; c < copies; c++)
            {
                if (_rng.NextDouble() < _loss) { Dropped++; continue; }
                long t = at;
                if (_rng.NextDouble() < _reorder) t += _rng.Range(20, 120);
                _unreliable.Add((Math.Max(t, now), _seq++, data));
            }
        }

        public void Deliver(long now, Action<ushort, ArraySegment<byte>> receive)
        {
            while (_reliable.Count > 0 && _reliable.Peek().at <= now)
            {
                byte[] data = _reliable.Dequeue().data;
                BattleEnvelope.TryUnpack(Seg(data), out ushort cmd, out ArraySegment<byte> payload);
                receive(cmd, payload);
            }
            _unreliable.Sort((x, y) => x.at != y.at ? x.at.CompareTo(y.at) : x.seq.CompareTo(y.seq));
            int n = 0;
            while (n < _unreliable.Count && _unreliable[n].at <= now) n++;
            var ready = _unreliable.GetRange(0, n);
            _unreliable.RemoveRange(0, n);
            foreach (var item in ready)
            {
                BattleEnvelope.TryUnpack(Seg(item.data), out ushort cmd, out ArraySegment<byte> payload);
                receive(cmd, payload);
            }
        }
    }

    sealed class LinkChannel : IBattleChannel
    {
        public Link Up;
        public Func<long> Now;
        public bool IsConnected => true;
        public void Send(ushort cmd, ArraySegment<byte> payload) => Up.Send(Now(), cmd, payload);
    }

    /// <summary>最小战斗服：进房校验逻辑身份、交换阵容 (2011 早于 2003)、全员准备后开局、收齐输入即确认 (无超时填充)、ack 落后重发、延迟表、哈希与结果记录</summary>
    sealed class MiniServer
    {
        public const int RoomId = 7;
        private readonly int _players;
        public Link[] Down;
        public readonly ConfirmedFrameLog Log;
        private readonly Dictionary<uint, byte[]>[] _inputs;
        private readonly uint[] _inputAck, _clientAck;
        private readonly long[] _lastSend;
        private readonly int[] _rtt;
        private readonly LineupReq[] _lineups;
        private readonly bool[] _ready;
        private bool _lineupSent, _started;
        private readonly InputPacket _packet = new InputPacket();
        private readonly FramePacket _frames = new FramePacket();
        private readonly PingReqPacket _ping = new PingReqPacket();
        private readonly PingNtfPacket _pingNtf = new PingNtfPacket();
        private readonly byte[] _buffer = new byte[2048];
        public string ExpectedDataHash = "";
        public int Illegal, Late, Resends, Rejected;
        public readonly Dictionary<uint, ulong>[] Hashes;
        public readonly GameOverReq[] Results;

        public MiniServer(int players)
        {
            _players = players;
            Log = new ConfirmedFrameLog(players);
            _inputs = Enumerable.Range(0, players).Select(_ => new Dictionary<uint, byte[]>()).ToArray();
            _inputAck = new uint[players];
            _clientAck = new uint[players];
            _lastSend = new long[players];
            _rtt = new int[players];
            _lineups = new LineupReq[players];
            _ready = new bool[players];
            Hashes = Enumerable.Range(0, players).Select(_ => new Dictionary<uint, ulong>()).ToArray();
            Results = new GameOverReq[players];
        }

        private void Reply(int p, long now, ushort cmd, byte[] payload) => Down[p].Send(now, cmd, Seg(payload));

        public void Receive(int p, ushort cmd, ArraySegment<byte> payload, long now)
        {
            byte[] data = payload.ToArray();
            switch (cmd)
            {
                case BattleCmd.EnterRoom:
                    EnterRoomReq req = EnterRoomReq.Deserialize(data);
                    if (req.logic_version != BattleIdentity.LogicVersion || req.data_hash != ExpectedDataHash)
                    {
                        Rejected++;
                        Reply(p, now, cmd, new EnterRoomRsp { err_code = BattleErrorCode.VersionMismatch }.Serialize());
                        return;
                    }
                    Reply(p, now, cmd, new EnterRoomRsp { err_code = 0, my_game_id = p + 1, snapshot = new RoomSnapshot { room_id = RoomId, player_list_json = "[]" } }.Serialize());
                    return;
                case BattleCmd.Lineup:
                    _lineups[p] = LineupReq.Deserialize(data);
                    if (!_lineupSent && _lineups.All(l => l != null))
                    {
                        _lineupSent = true;
                        var ntf = new LineupNtf();
                        for (int i = 0; i < _players; i++) ntf.lineups.Add(new PlayerLineup { game_id = i + 1, members = _lineups[i].members });
                        for (int i = 0; i < _players; i++) Reply(i, now, BattleCmd.LineupNtf, ntf.Serialize());
                    }
                    TryStart(now);
                    return;
                case BattleCmd.PlayerReady:
                    _ready[p] = true;
                    Reply(p, now, cmd, new PlayerReadyRsp { err_code = 0 }.Serialize());
                    TryStart(now);
                    return;
                case BattleCmd.Input:
                    OnInput(p, payload, now);
                    return;
                case BattleCmd.Ping:
                    if (!_ping.TryRead(payload.Array, payload.Offset, payload.Count)) { Illegal++; return; }
                    _rtt[p] = _ping.MyRttMs;
                    _pingNtf.Seq = _ping.Seq;
                    _pingNtf.ClientTimeMs = _ping.ClientTimeMs;
                    _pingNtf.PlayerCount = _players;
                    for (int i = 0; i < _players; i++) { _pingNtf.GameIds[i] = (byte)(i + 1); _pingNtf.RttMs[i] = (ushort)_rtt[i]; }
                    int len = _pingNtf.Write(_buffer, 0);
                    Down[p].Send(now, BattleCmd.PingNtf, new ArraySegment<byte>(_buffer, 0, len));
                    return;
                case BattleCmd.StateHash:
                    StateHashReport report = StateHashReport.Deserialize(data);
                    Hashes[p][report.frame_id] = report.hash;
                    return;
                case BattleCmd.GameOver:
                    Results[p] = GameOverReq.Deserialize(data);
                    Reply(p, now, cmd, new GameOverRsp { err_code = 0 }.Serialize());
                    return;
                default:
                    Illegal++;
                    return;
            }
        }

        private void TryStart(long now)
        {
            if (_started || !_lineupSent || !_ready.All(r => r)) return;
            _started = true;
            for (int i = 0; i < _players; i++) Reply(i, now, BattleCmd.GameStart, new GameStartNtf { room_id = RoomId }.Serialize());
        }

        private void OnInput(int p, ArraySegment<byte> payload, long now)
        {
            if (!_packet.TryRead(payload.Array, payload.Offset, payload.Count)) { Illegal++; return; }
            if (_packet.AckFrame > _clientAck[p]) _clientAck[p] = Math.Min(_packet.AckFrame, Log.LastFrame);
            for (int i = 0; i < _packet.Count; i++)
            {
                uint f = _packet.FirstFrame + (uint)i;
                if (f <= Log.LastFrame) { Late++; continue; }
                if (f > Log.LastFrame + BattleNetConfig.DefaultMaxInputLead || !InputPacket.IsValidJoystick(_packet.Joysticks[i])) { Illegal++; continue; }
                if (!_inputs[p].ContainsKey(f)) _inputs[p][f] = new[] { _packet.Joysticks[i], (byte)_packet.Buttons[i] };
            }
            while (_inputs[p].ContainsKey(_inputAck[p] + 1)) _inputAck[p]++;
            bool confirmed = false;
            var frame = new byte[_players * 2];
            while (true)
            {
                uint next = Log.LastFrame + 1;
                if (!Enumerable.Range(0, _players).All(i => _inputs[i].ContainsKey(next))) break;
                for (int i = 0; i < _players; i++) { Buffer.BlockCopy(_inputs[i][next], 0, frame, i * 2, 2); _inputs[i].Remove(next); }
                Log.Append(frame, 0);
                confirmed = true;
            }
            if (confirmed) for (int i = 0; i < _players; i++) SendFrames(i, now);
        }

        public void Tick(long now)
        {
            for (int p = 0; p < _players; p++)
            {
                if (_clientAck[p] < Log.LastFrame && now - _lastSend[p] >= BattleNetConfig.FrameResendIntervalMs) { Resends++; SendFrames(p, now); }
            }
        }

        private void SendFrames(int p, long now)
        {
            _lastSend[p] = now;
            uint first = _clientAck[p] + 1;
            while (first <= Log.LastFrame)
            {
                int n = Log.FillPacket(_frames, Math.Max(_inputAck[p], 0), first);
                int len = _frames.Write(_buffer, 0);
                Down[p].Send(now, BattleCmd.Frames, new ArraySegment<byte>(_buffer, 0, len));
                first += (uint)n;
            }
        }
    }

    sealed class OnlineClient
    {
        public readonly LockstepClient Client = new LockstepClient();
        public readonly List<RoomFrame> Executed = new List<RoomFrame>();
        public readonly List<(byte joy, byte btn)> Captured = new List<(byte, byte)> { (0, 0) };
        public readonly Dictionary<int, int> Pings = new Dictionary<int, int>();
        public ulong State;
        public readonly Dictionary<uint, ulong> StateAt = new Dictionary<uint, ulong>();
        public int EnterErr = int.MinValue;
        public bool LineupsReceived, Started;
        public GameOverRsp OverAck;

        public OnlineClient(int seed, LinkChannel channel, List<LineupMember> lineup)
        {
            var rng = new Rng(seed);
            Client.Channel = channel;
            Client.NowMs = channel.Now;
            Client.Core.InputDelayFrames = LockstepCore.OnlineInputDelayFrames;
            Client.CaptureLocalInput = (f, input) =>
            {
                byte joy = rng.Next() % 3 == 0 ? JoystickDir.None : (byte)(rng.Next() % 8);
                byte btn = (byte)(rng.Next() % 5 == 0 ? 1 << (int)(rng.Next() % 7) : 0);
                Captured.Add((joy, btn));
                input.JoyStickDir = joy;
                input.Buttons = (ButtonMask)btn;
            };
            Client.ExecuteFrame = f =>
            {
                // 复制一份 (回调返回后 RoomFrame 会被复用)
                Executed.Add(new RoomFrame
                {
                    FrameId = f.FrameId,
                    InputFrames = f.InputFrames.ToDictionary(kv => kv.Key, kv => new InputFrame { FrameId = f.FrameId, JoyStickDir = kv.Value.JoyStickDir, Buttons = kv.Value.Buttons })
                });
                State = Mix(State, f);
                StateAt[f.FrameId] = State;
            };
            Client.StateHash = (uint frame, out ulong hash) => { hash = State; return true; };
            Client.RoomEntered = rsp => { EnterErr = rsp.err_code; if (rsp.err_code == 0) Client.SubmitLineup(lineup); };
            Client.LineupReceived = _ => LineupsReceived = true;
            Client.GameStarted = _ => Started = true;
            Client.GameOverAcked = rsp => OverAck = rsp;
            Client.PingUpdated = (id, ms) => Pings[id] = ms;
        }
    }

    static void RunOnline(int seed, double loss, int delayMs, int jitterMs, double reorder, double dup, int frames)
    {
        var rng = new Rng(seed);
        long now = 0;
        var server = new MiniServer(2) { ExpectedDataHash = "00000000deadbeef" };
        BattleIdentity.DataHash = "00000000deadbeef";
        server.Down = new Link[2];
        var lineups = new[]
        {
            new List<LineupMember> { new LineupMember { character_id = 99001, secret = "dev_scroll" }, new LineupMember { character_id = 99002 } },
            new List<LineupMember> { new LineupMember { character_id = 99003 } },
        };
        var clients = new OnlineClient[2];
        var ups = new Link[2];
        for (int p = 0; p < 2; p++)
        {
            ups[p] = new Link(rng, loss, delayMs, jitterMs, reorder, dup);
            server.Down[p] = new Link(rng, loss, delayMs, jitterMs, reorder, dup);
            clients[p] = new OnlineClient(seed * 10 + p, new LinkChannel { Up = ups[p], Now = () => now }, lineups[p]);
            clients[p].Client.EnterRoom(MiniServer.RoomId, (uint)(100 + p), 0xC0FFEEu);
        }
        const long limitMs = 600_000;
        bool reported = false;
        while (now < limitMs && (clients.Any(c => c.Executed.Count < frames) || clients.Any(c => c.OverAck == null)))
        {
            now += 1;
            for (int p = 0; p < 2; p++)
            {
                int pp = p;
                ups[p].Deliver(now, (cmd, payload) => server.Receive(pp, cmd, payload, now));
                server.Down[p].Deliver(now, clients[p].Client.HandleMessage);
            }
            server.Tick(now);
            for (int p = 0; p < 2; p++)
            {
                if ((now + p * 7) % 16 != 0) continue;
                clients[p].Client.Update(0.016 + (rng.Next() % 3) / 1000.0);
            }
            if (!reported && clients.All(c => c.Executed.Count >= frames))
            {
                reported = true;
                foreach (OnlineClient c in clients) c.Client.ReportGameOver(1, 100, 0);
            }
        }
        bool done = clients.All(c => c.Executed.Count >= frames);
        bool sameAsLog = clients.All(c => c.Executed.Take(frames).Select((f, i) => f.FrameId == (uint)(i + 1)
            && Enumerable.Range(0, 2).All(p => f.InputFrames[(byte)(p + 1)].JoyStickDir == server.Log.JoystickOf(f.FrameId, p) && f.InputFrames[(byte)(p + 1)].Buttons == server.Log.ButtonsOf(f.FrameId, p))).All(x => x));
        bool inputsKept = Enumerable.Range(0, 2).All(p => Enumerable.Range(1, frames).All(f =>
            server.Log.JoystickOf((uint)f, p) == clients[p].Captured[f].joy && (byte)server.Log.ButtonsOf((uint)f, p) == clients[p].Captured[f].btn));
        uint lastReport = (uint)(frames / BattleNetConfig.HashReportInterval * BattleNetConfig.HashReportInterval);
        bool hashes = Enumerable.Range(0, 2).All(p =>
            Enumerable.Range(1, frames / BattleNetConfig.HashReportInterval).All(k => server.Hashes[p].TryGetValue((uint)(k * BattleNetConfig.HashReportInterval), out ulong h) && h == clients[p].StateAt[(uint)(k * BattleNetConfig.HashReportInterval)])
            && server.Hashes[p].Keys.All(k => k % BattleNetConfig.HashReportInterval == 0));
        bool hashesAgree = server.Hashes[0].Keys.Intersect(server.Hashes[1].Keys).All(k => server.Hashes[0][k] == server.Hashes[1][k]) && server.Hashes[0].ContainsKey(lastReport);
        bool control = clients.All(c => c.EnterErr == 0 && c.LineupsReceived && c.Started && c.OverAck != null && c.Client.RoomId == MiniServer.RoomId
            && c.Client.Lineups.Count == 2 && c.Client.Lineups[1].Count == 2 && c.Client.Lineups[1][0].secret == "dev_scroll" && c.Client.Lineups[2][0].character_id == 99003)
            && clients[0].Client.MyGameId == 1 && clients[1].Client.MyGameId == 2 && server.Results.All(r => r != null && r.winner_game_id == 1 && r.room_id == MiniServer.RoomId);
        bool pings = clients.All(c => c.Pings.ContainsKey(1) && c.Pings.ContainsKey(2) && c.Client.SmoothedRttMs > 0);
        string stats = string.Join("；", clients.Select((c, i) =>
            $"{i + 1}P 停等 {c.Client.Core.StalledSteps} 步 追帧 {c.Client.Core.CatchUpSteps} 次 (+{c.Client.Core.CatchUpFrames}) 重复帧 {c.Client.DuplicateFrames} 2004 {c.Client.InputPacketsSent} 包 (丢 {ups[i].Dropped}) 未确认输入峰值 {c.Client.MaxPendingInputs} RTT {c.Client.SmoothedRttMs}ms 对方 {c.Pings.GetValueOrDefault(2 - i)}ms 哈希上报 {c.Client.HashReportsSent}"));
        Check(done && sameAsLog && inputsKept && hashes && hashesAgree && control && pings && server.Illegal == 0,
            $"seed {seed} loss {loss} delay {delayMs}±{jitterMs} reorder {reorder} dup {dup}: 模拟 {now / 1000.0:F1}s 执行 {frames} 帧 完成={done} 与服务器一致={sameAsLog} 输入无丢失={inputsKept} 哈希每 {BattleNetConfig.HashReportInterval} 帧上报且一致={hashes && hashesAgree} " +
            $"控制消息 (进房 / 阵容 / 开局 / 结果)={control} 延迟={pings} 非法包 {server.Illegal}；服务器重发 {server.Resends} 次 迟到输入 {server.Late}；{stats}");
    }

    // ============== 13. 客户端细节 ==============

    sealed class Recorder : IBattleChannel
    {
        public bool Connected = true;
        public readonly List<(ushort cmd, byte[] data)> Sent = new List<(ushort, byte[])>();
        public bool IsConnected => Connected;
        public void Send(ushort cmd, ArraySegment<byte> payload) => Sent.Add((cmd, payload.ToArray()));
    }

    static byte[] Frames(uint inputAck, uint first, int count, int players, byte seed = 0)
    {
        var p = new FramePacket { InputAck = inputAck, FirstFrame = first, Count = count, PlayerCount = players };
        for (int i = 0; i < count * players * 2; i += 2) { p.Inputs[i] = (byte)((seed + i) % 8); p.Inputs[i + 1] = (byte)i; }
        var buffer = new byte[FramePacket.SizeOf(count, players)];
        p.Write(buffer, 0);
        return buffer;
    }

    static void ClientDetails()
    {
        long now = 1000;
        var rec = new Recorder();
        var client = new LockstepClient { Channel = rec, NowMs = () => now };
        var executed = new List<uint>();
        client.ExecuteFrame = f => executed.Add(f.FrameId);
        EnterRoomRsp entered = null;
        client.RoomEntered = rsp => entered = rsp;

        // 进房被拒 (-3005)：不算进房，不发延迟测量
        client.EnterRoom(5, 11, 22);
        var req = EnterRoomReq.Deserialize(rec.Sent[0].data);
        Check(rec.Sent[0].cmd == BattleCmd.EnterRoom && req.room_id == 5 && req.conn_id == 11 && req.conn_key == 22 && req.logic_version == GameConfig.LOGIC_VERSION && req.data_hash == BattleIdentity.DataHash,
            $"2001 携带房间、conn_id / conn_key、logic_version {req.logic_version}、data_hash {req.data_hash}");
        client.HandleMessage(BattleCmd.EnterRoom, Seg(new EnterRoomRsp { err_code = BattleErrorCode.VersionMismatch }.Serialize()));
        rec.Sent.Clear();
        client.Update(1.0);
        Check(entered != null && entered.err_code == -3005 && client.MyGameId == 0 && rec.Sent.Count == 0, "进房返回 -3005：回调给出错误码，不记为进房、不测延迟");

        // 进房成功：测延迟
        client.HandleMessage(BattleCmd.EnterRoom, Seg(new EnterRoomRsp { err_code = 0, my_game_id = 2, snapshot = new RoomSnapshot { room_id = 6 } }.Serialize()));
        var pings = new Dictionary<int, int>();
        client.PingUpdated = (id, ms) => pings[id] = ms;
        client.Update(0.01);
        var pingReq = new PingReqPacket();
        bool sentPing = rec.Sent.Count == 1 && rec.Sent[0].cmd == BattleCmd.Ping && pingReq.TryRead(rec.Sent[0].data, 0, rec.Sent[0].data.Length) && pingReq.ClientTimeMs == 1000;
        now = 1080;
        var ntf = new PingNtfPacket { Seq = pingReq.Seq, ClientTimeMs = pingReq.ClientTimeMs, PlayerCount = 2 };
        ntf.GameIds[0] = 1; ntf.RttMs[0] = 55; ntf.GameIds[1] = 2; ntf.RttMs[1] = 999;
        var ntfBytes = new byte[PingNtfPacket.SizeOf(2)];
        ntf.Write(ntfBytes, 0);
        client.HandleMessage(BattleCmd.PingNtf, Seg(ntfBytes));
        Check(sentPing && client.MyGameId == 2 && client.RoomId == 6 && pings.Count == 2 && pings[2] == 80 && pings[1] == 55,
            $"进房后发 2012；2013 回来：本机延迟 {pings.GetValueOrDefault(2)}ms (按回传时间算，不用表中自己的值)，对方 {pings.GetValueOrDefault(1)}ms (表中的值)");

        // 开局前到达的 2005 不确认，开局后重发的同一包正常接收
        client.HandleMessage(BattleCmd.Frames, Seg(Frames(0, 1, 3, 2)));
        Check(client.EarlyFramePackets == 1 && client.ContiguousFrame == 0, "开局 (2003) 前到达的 2005：丢弃且不确认 (服务器会按 ack 落后重发)");
        client.HandleMessage(BattleCmd.GameStart, Seg(new GameStartNtf { room_id = 6 }.Serialize()));
        client.HandleMessage(BattleCmd.Frames, Seg(Frames(0, 1, 3, 2)));
        client.Update(1.0 / 30);
        Check(client.ContiguousFrame == 3 && executed.SequenceEqual(new uint[] { 1 }) && client.PlayerCount == 2, $"开局后收到重发：已连续 {client.ContiguousFrame} 帧，执行 [{string.Join(",", executed)}]");

        // 2004：捎带已连续收到的确认帧号；非法方向归一化为无方向；服务器 ack 后裁剪冗余
        rec.Sent.Clear();
        client.CaptureLocalInput = (f, input) => { input.JoyStickDir = 42; input.Buttons = ButtonMask.Attack; };
        client.Update(1.0 / 30);
        var pkt = new InputPacket();
        var last = rec.Sent.Last(s => s.cmd == BattleCmd.Input);
        pkt.TryRead(last.data, 0, last.data.Length);
        Check(pkt.AckFrame == 3 && pkt.FirstFrame == 1 && pkt.Count == (int)client.Core.LastInputFrame && pkt.Joysticks[pkt.Count - 1] == JoystickDir.None && pkt.Buttons[pkt.Count - 1] == ButtonMask.Attack,
            $"2004：ackFrame {pkt.AckFrame}，帧 {pkt.FirstFrame}..{pkt.LastFrame} (全部未确认)，非法方向 42 归一化为 255");
        client.HandleMessage(BattleCmd.Frames, Seg(Frames(2, 4, 1, 2)));
        rec.Sent.Clear();
        client.Update(1.0 / 30);
        last = rec.Sent.Last(s => s.cmd == BattleCmd.Input);
        pkt.TryRead(last.data, 0, last.data.Length);
        Check(client.InputAck == 2 && pkt.FirstFrame == 3 && pkt.Count == 1 && pkt.AckFrame == 4,
            $"收到 inputAck 2 后 2004 只带未确认的帧 {pkt.FirstFrame}..{pkt.LastFrame}，ackFrame {pkt.AckFrame}");
        // 服务器超时填充：inputAck 可能超过本机已上报的最新输入，此时只带最新一帧 (服务器按迟到输入丢弃)，用于把 ackFrame 带过去
        client.HandleMessage(BattleCmd.Frames, Seg(Frames(6, 5, 2, 2)));
        rec.Sent.Clear();
        client.Update(1.0 / 30);
        last = rec.Sent.Last(s => s.cmd == BattleCmd.Input);
        pkt.TryRead(last.data, 0, last.data.Length);
        Check(client.InputAck == 6 && client.Core.LastInputFrame == 4 && pkt.FirstFrame == 4 && pkt.Count == 1 && pkt.AckFrame == 6,
            $"inputAck 6 超过本机最新输入 {client.Core.LastInputFrame}：2004 只带最新一帧 {pkt.FirstFrame}，ackFrame {pkt.AckFrame}");

        // 2014：只在 LOGIC_FPS 的整数倍帧上报，本帧哈希不可用时不报
        var reports = new List<uint>();
        var rec2 = new Recorder();
        var c2 = new LockstepClient { Channel = rec2 };
        c2.StateHash = (uint frame, out ulong hash) => { hash = frame * 7UL; return frame != 60; };
        c2.HandleMessage(BattleCmd.GameStart, Seg(Array.Empty<byte>()));
        c2.HandleMessage(BattleCmd.Frames, Seg(Frames(0, 1, 64, 2)));
        c2.HandleMessage(BattleCmd.Frames, Seg(Frames(0, 65, 64, 2)));
        for (int i = 0; i < 200; i++) c2.Update(1.0 / 30);
        foreach (var s in rec2.Sent.Where(s => s.cmd == BattleCmd.StateHash))
        {
            var r = StateHashReport.Deserialize(s.data);
            if (r.hash == r.frame_id * 7UL) reports.Add(r.frame_id);
        }
        Check(c2.Core.CurrentFrameId == 128 && reports.SequenceEqual(new uint[] { 30, 90, 120 }), $"执行到 {c2.Core.CurrentFrameId} 帧，2014 上报帧 [{string.Join(",", reports)}] (第 60 帧哈希不可用跳过)");

        // InjectFrame 拷贝内容
        var c3 = new LockstepClient();
        RoomFrame got = null;
        byte joyAtExec = 0;
        c3.ExecuteFrame = f => { got = f; joyAtExec = f.InputFrames[1].JoyStickDir; };
        c3.StartGame();
        var src = new RoomFrame { FrameId = 1, PlayerCount = 1, InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame { FrameId = 1, JoyStickDir = 3 } } };
        c3.InjectFrame(src);
        src.InputFrames[1].JoyStickDir = 5;
        c3.Update(1.0 / 30);
        Check(got != null && got != src && joyAtExec == 3, "InjectFrame 拷贝内容 (调用方随后改动不影响)");

        // 控制消息解析失败计数，不抛出
        int before = client.InvalidPackets;
        client.HandleMessage(BattleCmd.LineupNtf, Seg(new byte[] { 0x0A, 0x05, 0x01 }));
        client.HandleMessage(BattleCmd.Frames, Seg(new byte[] { 1, 2, 3 }));
        Check(client.InvalidPackets == before + 2, "截断的 2011 与 2005 计为非法包，不抛出");
    }

    // ============== 14. 战斗服地址 ==============

    static void Endpoints()
    {
        (string text, bool ok, string host, ushort port)[] cases =
        {
            ("1.2.3.4:7777", true, "1.2.3.4", 7777),
            (" 10.0.0.1:8000 ", true, "10.0.0.1", 8000),
            ("[::1]:9000", true, "::1", 9000),
            ("battle.example:65535", true, "battle.example", 65535),
            ("1.2.3.4", false, null, 0),
            ("1.2.3.4:0", false, null, 0),
            ("1.2.3.4:70000", false, null, 0),
            ("1.2.3.4:+80", false, null, 0),
            ("::1:9000", false, null, 0),
            (":9000", false, null, 0),
            ("[::1]9000", false, null, 0),
        };
        int bad = 0;
        foreach (var c in cases)
        {
            bool ok = BattleEndpoint.TryParse(c.text, out string host, out ushort port);
            if (ok != c.ok || (ok && (host != c.host || port != c.port))) { bad++; Console.WriteLine($"    不符: '{c.text}' -> {ok} {host}:{port}"); }
        }
        Check(bad == 0, $"解析 {cases.Length} 种写法 (IPv4、域名、[IPv6]、空白、缺端口、端口越界、符号、未加括号的 IPv6)");
        bool used = BattleEndpoint.Resolve("", "9.9.9.9", 5001, out string h1, out ushort p1, out string e1);
        bool used2 = BattleEndpoint.Resolve("bad", "9.9.9.9", 5001, out string h2, out ushort p2, out string e2);
        bool used3 = BattleEndpoint.Resolve("8.8.8.8:6000", "9.9.9.9", 5001, out string h3, out ushort p3, out string e3);
        Check(!used && h1 == "9.9.9.9" && p1 == 5001 && e1 == null && !used2 && h2 == "9.9.9.9" && e2 != null && used3 && h3 == "8.8.8.8" && p3 == 6000 && e3 == null,
            "game_udp_addr 为空回退网关地址 (无告警)，格式错误回退并给出告警，有效时使用它");
    }

    // ============== 15. kcp2k 真实回环：KcpBattleChannel ↔ KcpServer ==============

    static void KcpLoopback()
    {
        Log.Info = _ => { };
        Log.Warning = _ => { };
        var serverGot = new List<(int conn, ushort cmd, byte[] data, KcpChannel channel)>();
        var serverConnected = new List<int>();
        KcpServer server = null;
        server = new KcpServer(
            id => serverConnected.Add(id),
            (id, message, channel) =>
            {
                BattleEnvelope.TryUnpack(message, out ushort cmd, out ArraySegment<byte> payload);
                serverGot.Add((id, cmd, payload.ToArray(), channel));
            },
            id => { },
            (id, error, reason) => { },
            BattleNetConfig.CreateKcpConfig());
        server.Start(0);
        ushort port = (ushort)((IPEndPoint)server.LocalEndPoint).Port;

        var channel = new KcpBattleChannel();
        var clientGot = new List<(ushort cmd, byte[] data)>();
        int connectedEvents = 0;
        var disconnects = new List<string>();
        channel.Connected += () => connectedEvents++;
        channel.MessageReceived += (cmd, payload) => clientGot.Add((cmd, payload.ToArray()));
        channel.Disconnected += reason => disconnects.Add(reason);
        channel.Connect("127.0.0.1", port);

        // 握手前：可靠消息排队，不可靠消息丢弃
        channel.Send(BattleCmd.EnterRoom, Seg(new EnterRoomReq { room_id = 3, logic_version = "1" }.Serialize()));
        channel.Send(BattleCmd.Input, Seg(new byte[] { 1, 2, 3 }));
        channel.Send(BattleCmd.PlayerReady, Seg(new PlayerReadyReq { room_id = 3 }.Serialize()));

        bool Pump(Func<bool> until, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                channel.Tick();
                server.Tick();
                if (until()) return true;
                Thread.Sleep(1);
            }
            return false;
        }

        bool connected = Pump(() => channel.IsConnected && serverGot.Count >= 2, 3000);
        Check(connected && connectedEvents == 1 && serverGot.Count == 2 && serverGot[0].cmd == BattleCmd.EnterRoom && serverGot[1].cmd == BattleCmd.PlayerReady
            && serverGot.All(g => g.channel == KcpChannel.Reliable) && channel.UnreliableDropped == 1 && EnterRoomReq.Deserialize(serverGot[0].data).room_id == 3,
            $"握手完成后按序发出排队的可靠消息 (2001、2002)，握手前的 2004 丢弃 {channel.UnreliableDropped} 条");

        int conn = serverConnected.Single();
        serverGot.Clear();
        var big = new LineupReq { room_id = 3 };
        for (int i = 0; i < 400; i++) big.members.Add(new LineupMember { character_id = 90000 + i, secret = "scroll_" + i });
        byte[] bigBytes = big.Serialize();
        var input = new InputPacket { AckFrame = 9, FirstFrame = 10, Count = 3 };
        var inputBytes = new byte[InputPacket.SizeOf(3)];
        input.Write(inputBytes, 0);
        channel.Send(BattleCmd.Input, Seg(inputBytes));
        channel.Send(BattleCmd.Lineup, Seg(bigBytes));
        channel.Send(BattleCmd.Ping, Seg(new byte[PingReqPacket.Size]));
        bool got = Pump(() => serverGot.Count >= 3, 3000);
        var lineupMsg = serverGot.FirstOrDefault(g => g.cmd == BattleCmd.Lineup);
        Check(got && serverGot.Where(g => g.cmd == BattleCmd.Input || g.cmd == BattleCmd.Ping).All(g => g.channel == KcpChannel.Unreliable)
            && lineupMsg.channel == KcpChannel.Reliable && lineupMsg.data.SequenceEqual(bigBytes) && serverGot.First(g => g.cmd == BattleCmd.Input).data.SequenceEqual(inputBytes),
            $"2004 / 2012 走不可靠通道，2010 走可靠通道 ({bigBytes.Length} 字节，分片后完整送达)；消息边界保持，无长度前缀");

        byte[] frames = Frames(12, 1, 64, 2);
        server.Send(conn, Seg(Envelope(BattleCmd.Frames, frames)), KcpChannel.Unreliable);
        server.Send(conn, Seg(Envelope(BattleCmd.GameStart, new GameStartNtf { room_id = 3 }.Serialize())), KcpChannel.Reliable);
        bool down = Pump(() => clientGot.Count >= 2, 3000);
        Check(down && clientGot.Any(g => g.cmd == BattleCmd.Frames && g.data.SequenceEqual(frames)) && clientGot.Any(g => g.cmd == BattleCmd.GameStart),
            $"服务器下发 2005 ({frames.Length} 字节，64 帧) 与 2003 到达客户端");

        server.Disconnect(conn);
        bool dropped = Pump(() => disconnects.Count > 0, 3000);
        Check(dropped && !channel.IsConnected && !channel.IsActive, $"服务器断开连接：客户端收到 Disconnected ({disconnects.FirstOrDefault()})");

        // 本端主动断开不触发 Disconnected
        var channel2 = new KcpBattleChannel();
        int events2 = 0;
        channel2.Disconnected += _ => events2++;
        channel2.Connect("127.0.0.1", port);
        var sw2 = Stopwatch.StartNew();
        while (!channel2.IsConnected && sw2.ElapsedMilliseconds < 3000) { channel2.Tick(); server.Tick(); Thread.Sleep(1); }
        bool c2 = channel2.IsConnected;
        channel2.Disconnect();
        for (int i = 0; i < 20; i++) { server.Tick(); Thread.Sleep(1); }
        Check(c2 && events2 == 0 && !channel2.IsActive, "本端主动 Disconnect：不触发 Disconnected");
        server.Stop();

        Check(BattleNetConfig.CreateKcpConfig().Mtu == 1200 && BattleNetConfig.CreateKcpConfig().Timeout == 10000 && BattleNetConfig.CreateKcpConfig().Interval == 10
            && BattleNetConfig.CreateKcpConfig().FastResend == 2 && BattleNetConfig.CreateKcpConfig().NoDelay && !BattleNetConfig.CreateKcpConfig().CongestionWindow,
            "kcp2k 配置：Mtu 1200、NoDelay、Interval 10、FastResend 2、无拥塞窗口、Timeout 10000");
    }

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        Console.WriteLine("== 11. 单机回环：LockstepClient + 本地服务器 与原 LockstepManager + 原虚拟网络逐帧一致 ==");
        foreach (int seed in new[] { 1, 2, 3 }) CompareOffline(seed);
        OfflineAllocations();

        Console.WriteLine("== 12. 联机端到端：两个 LockstepClient + 最小战斗服 (含进房、阵容、开局、延迟、哈希、结果) ==");
        RunOnline(1, 0, 30, 5, 0, 0, 1200);
        RunOnline(2, 0.2, 80, 30, 0.05, 0.02, 1200);
        RunOnline(3, 0.4, 120, 50, 0.1, 0.05, 900);

        Console.WriteLine("== 13. 客户端细节：进房、延迟、开局前的帧、2004 冗余与 ack、2014、InjectFrame ==");
        ClientDetails();

        Console.WriteLine("== 14. 战斗服地址 (1007 game_udp_addr) ==");
        Endpoints();

        Console.WriteLine("== 15. kcp2k 真实回环：KcpBattleChannel ↔ KcpServer ==");
        KcpLoopback();
    }
}
