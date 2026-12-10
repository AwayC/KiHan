using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KiHan.Logic;
using KiHan.Network;
using KiHan.Network.Battle;

/// <summary>
/// 网络协议编解码：Protobuf 工具 (编码与基线逐字节一致、未知字段跳过、截断报错、uint32 / uint64)；
/// 战斗协议 (2001~2014 消息、帧包编解码与校验、冗余窗口与 ack、延迟测量)；帧同步时钟 LockstepCore 与原 LockstepManager 一致；损伤网络端到端
/// </summary>
static class Program
{
    static int _fail;

    static void Check(bool ok, string msg)
    {
        Console.WriteLine($"  [{(ok ? "OK" : "FAIL")}] {msg}");
        if (!ok) _fail++;
    }

    static string Hex(byte[] b) => string.Join(" ", b.Select(x => x.ToString("x2")));

    static bool Throws<T>(Action a) where T : Exception
    {
        try { a(); return false; }
        catch (T) { return true; }
    }

    /// <summary>定种随机 (PCG 风格 LCG)，测试内复现用</summary>
    sealed class Rng
    {
        private ulong _state;
        public Rng(int seed) { _state = (ulong)seed * 6364136223846793005UL + 1442695040888963407UL; Next(); }
        public uint Next() { _state = _state * 6364136223846793005UL + 1442695040888963407UL; return (uint)(_state >> 33); }
        public double NextDouble() => Next() / (double)(1u << 31);
        public int Range(int min, int max) => min + (int)(Next() % (uint)(max - min));
    }

    static void CompareLockstep(int seed, int inputDelay)
    {
        var rng = new Rng(seed);
        var core = new LockstepCore { InputDelayFrames = inputDelay };
        var reference = new ReferenceLockstep();
        reference.Init(inputDelay);
        var a = new List<string>();
        var b = new List<string>();
        int update = 0;
        uint stopAt = (uint)(600 + seed * 37);
        core.CaptureInput = f => a.Add($"u{update}:in{f}");
        core.ExecuteFrame = f => { a.Add($"u{update}:ex{f.FrameId}"); if (f.FrameId == stopAt) core.Stop(); };
        reference.SendInput = f => b.Add($"u{update}:in{f}");
        reference.OnExecuteFrame = f => { b.Add($"u{update}:ex{f.FrameId}"); if (f.FrameId == stopAt) reference.StopGame(); };
        int steps = 0;
        core.StepInputsCaptured = () => steps++;
        int alphaMismatch = 0, statMismatch = 0;
        uint delivered = 0;
        for (int round = 0; round < 2; round++)
        {
            core.Start();
            reference.StartGame();
            delivered = 0;
            for (update = 0; update < 3000; update++)
            {
                // 渲染帧间隔：多数 1/60~1/30 秒带抖动，偶发卡顿 (0.2 / 1.5 秒) 触发追帧与丢弃时间
                uint r = rng.Next() % 1000;
                double dt = r < 5 ? 1.5 : r < 25 ? 0.2 : (8 + rng.Range(0, 30)) / 1000.0;
                // 确认帧到达：成批、乱序、重复，最多领先输入帧一点
                int burst = rng.Range(0, 4);
                for (int k = 0; k < burst; k++)
                {
                    uint f = delivered + 1 + (uint)rng.Range(0, 3);
                    if (f > core.LastInputFrame + 1) continue;
                    var frame = new RoomFrame { FrameId = f };
                    core.AddServerFrame(frame);
                    reference.AddServerFrame(frame);
                    if (f == delivered + 1) delivered = f;
                }
                core.Update(dt);
                reference.Update(dt);
                if ((float)core.TickProgress != reference.TickAlpha) alphaMismatch++;
                if (core.CurrentFrameId != reference.CurrentFrameId || core.BufferedFrames != reference.BufferedFrames || core.StalledSteps != reference.StalledSteps) statMismatch++;
                if (!core.IsRunning) break;
            }
        }
        int firstDiff = Enumerable.Range(0, Math.Min(a.Count, b.Count)).FirstOrDefault(i => a[i] != b[i], -1);
        Check(a.Count == b.Count && firstDiff < 0 && alphaMismatch == 0 && statMismatch == 0,
            $"seed {seed} (输入延迟 {inputDelay})：事件 {a.Count}/{b.Count} 条，首个不同 {firstDiff}，插值进度不同 {alphaMismatch} 次，状态不同 {statMismatch} 次；" +
            $"停等 {core.StalledSteps} 步，追帧 {core.CatchUpSteps} 次 (+{core.CatchUpFrames} 帧)，丢弃时间 {core.DroppedTimeCount} 次，发包步 {steps}");
    }

    /// <summary>单向损伤链路：丢包、固定延迟 + 抖动、乱序 (额外延迟)、重复</summary>
    sealed class LossyLink
    {
        private readonly Rng _rng;
        private readonly double _loss, _reorder, _dup;
        private readonly int _delay, _jitter;
        private readonly List<(long at, long seq, byte[] data)> _queue = new List<(long, long, byte[])>();
        private long _seq;
        public int Sent, Dropped;

        public LossyLink(Rng rng, double loss, int delay, int jitter, double reorder, double dup)
        {
            _rng = rng; _loss = loss; _delay = delay; _jitter = jitter; _reorder = reorder; _dup = dup;
        }

        public void Send(long now, byte[] data)
        {
            Sent++;
            int copies = _rng.NextDouble() < _dup ? 2 : 1;
            for (int c = 0; c < copies; c++)
            {
                if (_rng.NextDouble() < _loss) { Dropped++; continue; }
                long at = now + _delay + (_jitter > 0 ? _rng.Range(-_jitter, _jitter + 1) : 0);
                if (_rng.NextDouble() < _reorder) at += _rng.Range(20, 120);
                _queue.Add((Math.Max(at, now), _seq++, (byte[])data.Clone()));
            }
        }

        public void Deliver(long now, Action<byte[]> receive)
        {
            _queue.Sort((x, y) => x.at != y.at ? x.at.CompareTo(y.at) : x.seq.CompareTo(y.seq));
            int n = 0;
            while (n < _queue.Count && _queue[n].at <= now) n++;
            var ready = _queue.GetRange(0, n);
            _queue.RemoveRange(0, n);
            foreach (var item in ready) receive(item.data);
        }
    }

    /// <summary>测试用客户端：LockstepCore + InputSendWindow + ConfirmedFrameReceiver，输入为定种随机</summary>
    sealed class SimClient
    {
        public readonly int GameId;
        public readonly LockstepCore Core = new LockstepCore { InputDelayFrames = LockstepCore.OnlineInputDelayFrames };
        public readonly InputSendWindow Window = new InputSendWindow();
        public readonly ConfirmedFrameReceiver Receiver = new ConfirmedFrameReceiver();
        public readonly List<(byte joy, byte btn)> Captured = new List<(byte, byte)> { (0, 0) };
        public readonly List<RoomFrame> Executed = new List<RoomFrame>();
        private readonly InputPacket _packet = new InputPacket();
        private readonly FramePacket _frames = new FramePacket();
        private readonly byte[] _buffer = new byte[512];
        private readonly Rng _rng;
        public LossyLink Up;
        public long Now;

        public SimClient(int gameId, int seed)
        {
            GameId = gameId;
            _rng = new Rng(seed);
            Core.CaptureInput = f =>
            {
                byte joy = _rng.Next() % 3 == 0 ? JoystickDir.None : (byte)(_rng.Next() % 8);
                byte btn = (byte)(_rng.Next() % 5 == 0 ? 1 << (int)(_rng.Next() % 7) : 0);
                Captured.Add((joy, btn));
                Window.Push(f, joy, (ButtonMask)btn);
            };
            Core.StepInputsCaptured = () =>
            {
                if (!Window.Fill(_packet, Receiver.ContiguousFrame)) return;
                BigEndian.WriteU16(_buffer, 0, BattleCmd.Input);
                int len = _packet.Write(_buffer, 2);
                Up.Send(Now, _buffer.Take(2 + len).ToArray());
            };
            Core.ExecuteFrame = f => Executed.Add(f);
        }

        public void Receive(byte[] message)
        {
            if (!BattleEnvelope.TryUnpack(new ArraySegment<byte>(message), out ushort cmd, out ArraySegment<byte> payload) || cmd != BattleCmd.Frames) return;
            if (!_frames.TryRead(payload.Array, payload.Offset, payload.Count)) return;
            Receiver.Accept(_frames, Core.AddServerFrame);
            Window.OnServerAck(Receiver.InputAck);
        }
    }

    /// <summary>最小中继：收齐全部玩家同一帧输入即确认 (不做超时填充，那是服务器的职责)；有新帧立即下发，客户端 ack 落后且距上次发送 ≥ 33ms 时重发</summary>
    sealed class SimRelay
    {
        private readonly int _players;
        private readonly Dictionary<uint, byte[]>[] _inputs;
        private readonly uint[] _inputAck;
        private readonly uint[] _clientAck;
        private readonly long[] _lastSend;
        public readonly ConfirmedFrameLog Log;
        public LossyLink[] Down;
        private readonly InputPacket _packet = new InputPacket();
        private readonly FramePacket _frames = new FramePacket();
        private readonly byte[] _buffer = new byte[2048];
        public int Illegal, Late, Resends;

        public SimRelay(int players)
        {
            _players = players;
            _inputs = Enumerable.Range(0, players).Select(_ => new Dictionary<uint, byte[]>()).ToArray();
            _inputAck = new uint[players];
            _clientAck = new uint[players];
            _lastSend = new long[players];
            Log = new ConfirmedFrameLog(players);
        }

        public void Receive(int player, byte[] message, long now)
        {
            if (!BattleEnvelope.TryUnpack(new ArraySegment<byte>(message), out ushort cmd, out ArraySegment<byte> payload) || cmd != BattleCmd.Input
                || !_packet.TryRead(payload.Array, payload.Offset, payload.Count)) { Illegal++; return; }
            if (_packet.AckFrame > _clientAck[player]) _clientAck[player] = Math.Min(_packet.AckFrame, Log.LastFrame);
            for (int i = 0; i < _packet.Count; i++)
            {
                uint f = _packet.FirstFrame + (uint)i;
                if (f <= Log.LastFrame) { Late++; continue; }
                if (f > Log.LastFrame + BattleNetConfig.DefaultMaxInputLead || !InputPacket.IsValidJoystick(_packet.Joysticks[i])) { Illegal++; continue; }
                if (!_inputs[player].ContainsKey(f)) _inputs[player][f] = new[] { _packet.Joysticks[i], (byte)_packet.Buttons[i] };
            }
            while (_inputs[player].ContainsKey(_inputAck[player] + 1)) _inputAck[player]++;
            bool confirmed = false;
            var frame = new byte[_players * 2];
            while (true)
            {
                uint next = Log.LastFrame + 1;
                if (!Enumerable.Range(0, _players).All(p => _inputs[p].ContainsKey(next))) break;
                for (int p = 0; p < _players; p++) { Buffer.BlockCopy(_inputs[p][next], 0, frame, p * 2, 2); _inputs[p].Remove(next); }
                Log.Append(frame, 0);
                confirmed = true;
            }
            if (confirmed) for (int p = 0; p < _players; p++) SendFrames(p, now);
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
                int n = Log.FillPacket(_frames, _inputAck[p], first); // 不做填充时，确认一帧必须先收到其输入，inputAck 不会落后于已确认帧
                BigEndian.WriteU16(_buffer, 0, BattleCmd.Frames);
                int len = _frames.Write(_buffer, 2);
                Down[p].Send(now, _buffer.Take(2 + len).ToArray());
                first += (uint)n;
            }
        }
    }

    static void RunLossy(int seed, double loss, int delayMs, int jitterMs, double reorder, double dup, int frames)
    {
        var rng = new Rng(seed);
        var clients = new[] { new SimClient(1, seed * 10 + 1), new SimClient(2, seed * 10 + 2) };
        var relay = new SimRelay(2);
        relay.Down = new LossyLink[2];
        for (int p = 0; p < 2; p++)
        {
            clients[p].Up = new LossyLink(rng, loss, delayMs, jitterMs, reorder, dup);
            relay.Down[p] = new LossyLink(rng, loss, delayMs, jitterMs, reorder, dup);
            clients[p].Core.Start();
        }
        long now = 0;
        const long limitMs = 600_000;
        while (now < limitMs && clients.Any(c => c.Executed.Count < frames))
        {
            now += 1;
            for (int p = 0; p < 2; p++)
            {
                clients[p].Up.Deliver(now, m => relay.Receive(p, m, now));
                relay.Down[p].Deliver(now, clients[p].Receive);
            }
            relay.Tick(now);
            // 客户端约 60 FPS 渲染 (各自相位不同)，带抖动
            for (int p = 0; p < 2; p++)
            {
                SimClient c = clients[p];
                if ((now + p * 7) % 16 != 0) continue;
                c.Now = now;
                c.Core.Update(0.016 + (rng.Next() % 3) / 1000.0);
            }
        }
        bool done = clients.All(c => c.Executed.Count >= frames);
        bool ordered = clients.All(c => c.Executed.Take(frames).Select((f, i) => f.FrameId == (uint)(i + 1)).All(x => x));
        bool sameAsLog = clients.All(c => c.Executed.Take(frames).All(f =>
            f.InputFrames != null && Enumerable.Range(0, 2).All(p => f.InputFrames[(byte)(p + 1)].JoyStickDir == relay.Log.JoystickOf(f.FrameId, p) && f.InputFrames[(byte)(p + 1)].Buttons == relay.Log.ButtonsOf(f.FrameId, p))));
        bool inputsKept = Enumerable.Range(0, 2).All(p => Enumerable.Range(1, frames).All(f =>
            relay.Log.JoystickOf((uint)f, p) == clients[p].Captured[f].joy && (byte)relay.Log.ButtonsOf((uint)f, p) == clients[p].Captured[f].btn));
        string stats = string.Join("；", clients.Select(c => $"{c.GameId}P 停等 {c.Core.StalledSteps} 步 追帧 {c.Core.CatchUpSteps} 次 重复帧 {c.Receiver.DuplicateFrames} 上行 {c.Up.Sent} 包 (丢 {c.Up.Dropped})"));
        Check(done && ordered && sameAsLog && inputsKept && relay.Illegal == 0,
            $"seed {seed} loss {loss} delay {delayMs}±{jitterMs} reorder {reorder} dup {dup}: 模拟 {now / 1000.0:F1}s 执行 {frames} 帧 完成={done} 按序={ordered} 与服务器一致={sameAsLog} 输入无丢失={inputsKept} 非法包 {relay.Illegal}；" +
            $"服务器重发 {relay.Resends} 次 迟到输入 {relay.Late}；{stats}");
    }

    static int Main()
    {
        Console.WriteLine("== 1. ProtoWriter：现有消息的编码与基线逐字节一致 ==");
        {
            // 期望字节按 proto3 规则手算 (与基线 ProtoUtil 输出相同)
            byte[] enter = new EnterRoomReq { room_id = 300 }.Serialize();
            Check(Hex(enter) == "08 ac 02", $"EnterRoomReq{{room_id=300}} = {Hex(enter)}");
            byte[] over = new GameOverReq { room_id = 1, winner_uid = 0, p1_hp = -1, p2_hp = 150, winner_game_id = 2 }.Serialize();
            Check(Hex(over) == "08 01 18 ff ff ff ff ff ff ff ff ff 01 20 96 01 28 02",
                $"GameOverReq (负数 int32 符号扩展为 10 字节) = {Hex(over)}");
            byte[] emoji = new EmojiReq { room_id = 0, emoji_id = 0 }.Serialize();
            Check(Hex(emoji) == "10 00", $"EmojiReq (emoji_id 0 仍写出) = {Hex(emoji)}");
        }

        Console.WriteLine("== 2. ProtoReader：未知字段 (各 wire type) 跳过，已知字段不受影响 ==");
        {
            var w = new ProtoWriter();
            w.WriteVarint(9, 12345);                       // 未知 varint
            w.WriteVarint(1, -3005);                       // err_code
            w.WriteString(7, "future-field");              // 未知长度前缀
            w.WriteMessage(2, new byte[] { 0x08, 0x05, 0x12, 0x02, 0x7b, 0x7d, 0x18, 0x01 }); // snapshot (内含未知字段 3)
            byte[] raw = w.ToArray().Concat(new byte[] { (4 << 3) | 5, 1, 2, 3, 4, (6 << 3) | 1, 1, 2, 3, 4, 5, 6, 7, 8 }).ToArray(); // 未知 32 / 64 位
            raw = raw.Concat(new byte[] { 0x18, 0x02 }).ToArray(); // my_game_id = 2
            EnterRoomRsp rsp = EnterRoomRsp.Deserialize(raw);
            Check(rsp.err_code == -3005 && rsp.my_game_id == 2 && rsp.snapshot != null && rsp.snapshot.room_id == 5 && rsp.snapshot.player_list_json == "{}",
                $"EnterRoomRsp: err={rsp.err_code} game_id={rsp.my_game_id} room={rsp.snapshot?.room_id} json={rsp.snapshot?.player_list_json}");

            var n = new ProtoWriter();
            n.WriteVarint(1, 7);
            n.WriteVarint(2, 1001);
            n.WriteVarint(3, 2);     // 新增字段 (旧代码不认识)
            n.WriteVarint(4, 1);
            GameOverNtf ntf = GameOverNtf.Deserialize(n.ToArray());
            Check(ntf.room_id == 7 && ntf.winner_uid == 1001, $"GameOverNtf 带新增字段 3 / 4 时旧字段仍正确: room={ntf.room_id} winner_uid={ntf.winner_uid}");
        }

        Console.WriteLine("== 3. ProtoReader：截断 / 越界 / 非法数据抛 InvalidDataException ==");
        {
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x08 })), "varint 截断");
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x12, 0x05, 0x08 })), "长度前缀超出数据");
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x08, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x01 })), "varint 超过 10 字节");
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x4b })), "不支持的 wire type (group)");
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x00, 0x00 })), "字段号 0");
            Check(EnterRoomRsp.Deserialize(Array.Empty<byte>()).err_code == 0 && GameStartNtf.Deserialize(null).room_id == 0, "空 payload 解析为默认值");
        }

        Console.WriteLine("== 4. uint32 / uint64 / bool 读写 ==");
        {
            var w = new ProtoWriter();
            w.WriteUInt32(1, 0xFFFFFFFFu);
            w.WriteUInt64(2, 0xFEDCBA9876543210UL);
            w.WriteBool(3, true);
            w.WriteVarint(4, -1);
            var r = new ProtoReader(w.ToArray());
            uint u32 = 0; ulong u64 = 0; bool b = false; uint asU32 = 0;
            while (r.ReadTag(out int f, out int wt))
            {
                if (f == 1) u32 = r.ReadUInt32();
                else if (f == 2) u64 = r.ReadUInt64();
                else if (f == 3) b = r.ReadBool();
                else if (f == 4) asU32 = r.ReadUInt32();
                else r.SkipField(wt);
            }
            Check(u32 == 0xFFFFFFFFu && u64 == 0xFEDCBA9876543210UL && b && asU32 == 0xFFFFFFFFu, $"u32={u32:x} u64={u64:x} bool={b} int32(-1) 按 uint32 读={asU32:x}");
            Check(Hex(w.ToArray()).StartsWith("08 ff ff ff ff 0f"), "uint32 不做符号扩展 (5 字节)");
        }

        Console.WriteLine("== 5. 战斗消息 2001~2014：双向编解码、新增字段、旧编码不变 ==");
        {
            Check(Hex(new EnterRoomReq { room_id = 300 }.Serialize()) == "08 ac 02", "EnterRoomReq 新字段为空时编码与基线相同");
            var enter = new EnterRoomReq { room_id = 9, conn_id = 0xFFFFFFF0u, conn_key = 123456789, logic_version = "1", data_hash = "00ff00ff00ff00ff" };
            EnterRoomReq e2 = EnterRoomReq.Deserialize(enter.Serialize());
            Check(e2.room_id == 9 && e2.conn_id == 0xFFFFFFF0u && e2.conn_key == 123456789 && e2.logic_version == "1" && e2.data_hash == "00ff00ff00ff00ff", "EnterRoomReq 新增 conn_id / conn_key / logic_version / data_hash 往返");
            var rsp = new EnterRoomRsp { err_code = BattleErrorCode.VersionMismatch, my_game_id = 2, snapshot = new RoomSnapshot { room_id = 9, player_list_json = "[{\"uid\":1}]" } };
            EnterRoomRsp r2 = EnterRoomRsp.Deserialize(rsp.Serialize());
            Check(r2.err_code == -3005 && r2.my_game_id == 2 && r2.snapshot.room_id == 9 && r2.snapshot.player_list_json == "[{\"uid\":1}]", "EnterRoomRsp 往返 (-3005)");
            var ntf = new GameOverNtf { room_id = 9, winner_uid = 3000000000u, winner_game_id = 2, reason = (int)GameOverReason.OpponentDisconnected };
            GameOverNtf n2 = GameOverNtf.Deserialize(ntf.Serialize());
            Check(n2.room_id == 9 && n2.winner_uid == 3000000000u && n2.winner_game_id == 2 && n2.reason == 1, "GameOverNtf 新增 winner_game_id / reason 往返 (uid > 2^31)");
            var over = new GameOverReq { room_id = 9, winner_game_id = 1, p1_hp = 345, p2_hp = 0 };
            GameOverReq o2 = GameOverReq.Deserialize(over.Serialize());
            Check(o2.room_id == 9 && o2.winner_game_id == 1 && o2.p1_hp == 345 && o2.p2_hp == 0, "GameOverReq 往返");
            var hash = new StateHashReport { frame_id = 4500, hash = 0xFFFFFFFFFFFFFFFFUL };
            StateHashReport h2 = StateHashReport.Deserialize(hash.Serialize());
            Check(h2.frame_id == 4500 && h2.hash == ulong.MaxValue, "StateHashReport (uint64 最大值) 往返");
            var lineups = new LineupNtf();
            lineups.lineups.Add(new PlayerLineup { game_id = 1, members = { new LineupMember { character_id = 99001, secret = "dev_scroll" }, new LineupMember { character_id = 99002 } } });
            lineups.lineups.Add(new PlayerLineup { game_id = 2, members = { new LineupMember { character_id = 0 } } });
            LineupNtf l2 = LineupNtf.Deserialize(lineups.Serialize());
            Check(l2.lineups.Count == 2 && l2.lineups[0].members.Count == 2 && l2.lineups[0].members[0].secret == "dev_scroll" && l2.lineups[1].members.Count == 1 && l2.lineups[1].members[0].character_id == 0,
                "LineupNtf 往返 (含 character_id 0 的成员不丢)");
            LineupReq q2 = LineupReq.Deserialize(new LineupReq { room_id = 9, members = { new LineupMember { character_id = 99003, secret = "" } } }.Serialize());
            Check(q2.room_id == 9 && q2.members.Count == 1 && q2.members[0].character_id == 99003, "LineupReq 往返");
            EmojiNtf m2 = EmojiNtf.Deserialize(new EmojiNtf { game_id = 2, emoji_id = 0 }.Serialize());
            EmojiReq m3 = EmojiReq.Deserialize(new EmojiReq { room_id = 9, emoji_id = 7 }.Serialize());
            Check(m2.game_id == 2 && m2.emoji_id == 0 && m3.room_id == 9 && m3.emoji_id == 7, "EmojiReq / EmojiNtf 往返");
            Check(PlayerReadyReq.Deserialize(new PlayerReadyReq { room_id = 9 }.Serialize()).room_id == 9 && PlayerReadyRsp.Deserialize(new PlayerReadyRsp { err_code = -3004 }.Serialize()).err_code == -3004
                && GameStartNtf.Deserialize(new GameStartNtf { room_id = 9 }.Serialize()).room_id == 9 && GameOverRsp.Deserialize(new GameOverRsp { err_code = 0 }.Serialize()).err_code == 0,
                "PlayerReady / GameStart / GameOverRsp 往返");
        }

        Console.WriteLine("== 6. 战斗帧包：外层 [CmdID]、2004 / 2005 / 2012 / 2013 编解码与格式校验 ==");
        {
            byte[] msg = BattleEnvelope.Pack(BattleCmd.Frames, new byte[] { 1, 2, 3 });
            Check(BattleEnvelope.TryUnpack(new ArraySegment<byte>(msg), out ushort cmd, out ArraySegment<byte> payload) && cmd == 2005 && payload.Count == 3 && payload.Array[payload.Offset] == 1 && Hex(msg) == "07 d5 01 02 03",
                $"外层 [CmdID u16 大端][Payload] = {Hex(msg)}");
            Check(!BattleEnvelope.TryUnpack(new ArraySegment<byte>(new byte[] { 7 }), out _, out _), "不足 2 字节的消息拒绝");
            Check(BattleCmd.IsUnreliable(2004) && BattleCmd.IsUnreliable(2005) && BattleCmd.IsUnreliable(2012) && BattleCmd.IsUnreliable(2013) && !BattleCmd.IsUnreliable(2001) && !BattleCmd.IsUnreliable(2014),
                "通道划分：2004 / 2005 / 2012 / 2013 不可靠，其余可靠");

            var input = new InputPacket { AckFrame = 0x01020304, FirstFrame = 0x0A0B0C0D, Count = 3 };
            for (int i = 0; i < 3; i++) { input.Joysticks[i] = (byte)(i == 2 ? 255 : i); input.Buttons[i] = (ButtonMask)(1 << i); }
            var buf = new byte[1024];
            int len = input.Write(buf, 1);
            Check(len == 15 && Hex(buf.Skip(1).Take(len).ToArray()) == "01 02 03 04 0a 0b 0c 0d 03 00 01 01 02 ff 04", $"2004 布局 = {Hex(buf.Skip(1).Take(len).ToArray())}");
            var input2 = new InputPacket();
            Check(input2.TryRead(buf, 1, len) && input2.AckFrame == 0x01020304 && input2.FirstFrame == 0x0A0B0C0D && input2.Count == 3 && input2.Joysticks[2] == 255 && input2.Buttons[1] == ButtonMask.Skill1, "2004 往返");
            Check(!input2.TryRead(buf, 1, len - 1) && !input2.TryRead(buf, 1, len + 1), "2004 长度与 count 不一致拒绝");
            buf[1 + 8] = 0; Check(!input2.TryRead(buf, 1, 9), "2004 count = 0 拒绝");
            buf[1 + 8] = 33; Check(!input2.TryRead(buf, 1, InputPacket.SizeOf(33)), "2004 count = 33 拒绝");
            var zero = new InputPacket { FirstFrame = 1, Count = 1 }; int zl = zero.Write(buf, 0); BigEndian.WriteU32(buf, 4, 0);
            Check(!input2.TryRead(buf, 0, zl), "2004 firstFrame = 0 拒绝");
            BigEndian.WriteU32(buf, 4, uint.MaxValue); Check(!input2.TryRead(buf, 0, zl), "2004 帧号溢出拒绝");
            Check(InputPacket.IsValidJoystick(0) && InputPacket.IsValidJoystick(7) && InputPacket.IsValidJoystick(255) && !InputPacket.IsValidJoystick(8) && !InputPacket.IsValidJoystick(254), "摇杆合法取值 {0..7, 255}");

            var log = new ConfirmedFrameLog(2, 4);
            for (int f = 1; f <= 100; f++) log.Append(new byte[] { (byte)(f % 8), (byte)f, 255, (byte)(f * 3) }, 0);
            var frames = new FramePacket();
            int n = log.FillPacket(frames, 77, 30);
            len = frames.Write(buf, 0);
            Check(n == 64 && len == 10 + 64 * 4 && Hex(buf.Take(14).ToArray()) == "00 00 00 4d 00 00 00 1e 40 02 06 1e ff 5a", $"2005 布局 (inputAck 77, 帧 30 起 64 帧, 2 人) 头部 = {Hex(buf.Take(14).ToArray())}");
            var frames2 = new FramePacket();
            Check(frames2.TryRead(buf, 0, len) && frames2.InputAck == 77 && frames2.FirstFrame == 30 && frames2.Count == 64 && frames2.PlayerCount == 2, "2005 往返");
            RoomFrame rf = frames2.ToRoomFrame(63);
            Check(rf.FrameId == 93 && rf.InputFrames[1].JoyStickDir == 93 % 8 && (byte)rf.InputFrames[1].Buttons == 93 && rf.InputFrames[2].JoyStickDir == 255 && (byte)rf.InputFrames[2].Buttons == unchecked((byte)(93 * 3)) && rf.InputFrames[2].FrameId == 93,
                "2005 转确认帧 (game_id 1..2)");
            Check(log.FillPacket(frames, 0, 101) == 0 && log.FillPacket(frames, 0, 90) == 11 && log.Raw.Count == 400, "帧日志：越界不组包、末尾不足 64 帧按实际帧数、原始字节 = 帧数 × 人数 × 2");
            Check(!frames2.TryRead(buf, 0, len - 2), "2005 长度不一致拒绝");
            buf[9] = 0; Check(!frames2.TryRead(buf, 0, 10), "2005 playerCount = 0 拒绝");

            var ping = new PingReqPacket { Seq = 5, ClientTimeMs = 0xFFFFFFF0, MyRttMs = 85 };
            len = ping.Write(buf, 0);
            var ping2 = new PingReqPacket();
            Check(len == 10 && ping2.TryRead(buf, 0, len) && ping2.Seq == 5 && ping2.ClientTimeMs == 0xFFFFFFF0 && ping2.MyRttMs == 85 && !ping2.TryRead(buf, 0, 9), "2012 往返与长度校验");
            var pn = new PingNtfPacket { Seq = 5, ClientTimeMs = 0xFFFFFFF0, PlayerCount = 2 };
            pn.GameIds[0] = 1; pn.RttMs[0] = 85; pn.GameIds[1] = 2; pn.RttMs[1] = 140;
            len = pn.Write(buf, 0);
            var pn2 = new PingNtfPacket();
            Check(len == 15 && pn2.TryRead(buf, 0, len) && pn2.PlayerCount == 2 && pn2.GameIds[1] == 2 && pn2.RttMs[1] == 140 && !pn2.TryRead(buf, 0, 14), "2013 往返与长度校验");
        }

        Console.WriteLine("== 7. 冗余窗口与 ack：发送窗口、确认帧接收 (乱序 / 重复 / 越界)、延迟测量 ==");
        {
            var window = new InputSendWindow();
            var pkt = new InputPacket();
            Check(!window.Fill(pkt, 0), "尚无输入不发包");
            for (uint f = 1; f <= 40; f++) window.Push(f, (byte)(f % 8), (ButtonMask)f);
            window.Fill(pkt, 5);
            Check(pkt.AckFrame == 5 && pkt.FirstFrame == 1 && pkt.Count == 32 && pkt.Joysticks[31] == 32 % 8, "未确认 40 帧：从最早一帧起发 32 帧 (服务器要按帧序确认)");
            window.OnServerAck(30);
            window.Fill(pkt, 6);
            Check(pkt.FirstFrame == 31 && pkt.Count == 10 && window.PendingCount == 10, "服务器 ack 30 后只发 31~40");
            window.OnServerAck(20);
            Check(window.ServerAck == 30, "ack 只增不减");
            window.OnServerAck(45);
            window.Fill(pkt, 7);
            Check(pkt.FirstFrame == 40 && pkt.Count == 1 && window.PendingCount == 0, "ack 越过最新输入 (服务器超时填充)：只带最新一帧以携带 ackFrame");
            bool threw = Throws<InvalidOperationException>(() => window.Push(42, 0, 0));
            Check(threw, "输入帧号不连续抛异常");

            var recv = new ConfirmedFrameReceiver();
            var log = new ConfirmedFrameLog(2);
            for (int f = 1; f <= 300; f++) log.Append(new byte[] { 1, 2, 3, 4 }, 0);
            var delivered = new List<uint>();
            var fp = new FramePacket();
            log.FillPacket(fp, 3, 5); fp.Count = 3; // 帧 5~7 先到
            int fresh = recv.Accept(fp, rf => delivered.Add(rf.FrameId));
            Check(fresh == 3 && recv.ContiguousFrame == 0 && recv.InputAck == 3, "乱序：帧 5~7 先到，连续帧仍为 0");
            log.FillPacket(fp, 2, 1); fp.Count = 6; // 帧 1~6
            fresh = recv.Accept(fp, rf => delivered.Add(rf.FrameId));
            Check(fresh == 4 && recv.ContiguousFrame == 7 && recv.InputAck == 3 && recv.DuplicateFrames == 2, $"补齐 1~4 后连续帧 7，重复帧 5、6 丢弃 (新帧 {fresh}，重复 {recv.DuplicateFrames})");
            Check(string.Join(",", delivered) == "5,6,7,1,2,3,4", $"每帧只交付一次: {string.Join(",", delivered)}");
            log.FillPacket(fp, 0, 7 + 257); fp.Count = 1;
            Check(recv.Accept(fp, rf => delivered.Add(rf.FrameId)) == 0, "超出接收窗口 (连续帧 + 256) 的帧丢弃，等待重发");
            log.FillPacket(fp, 0, 8);
            recv.Accept(fp, rf => delivered.Add(rf.FrameId));
            Check(recv.ContiguousFrame == 71, $"窗口环形复用：再收 64 帧后连续帧 {recv.ContiguousFrame} (预期 71)");

            var tracker = new PingTracker();
            var req = new PingReqPacket();
            var ntfp = new PingNtfPacket();
            Check(tracker.TryFillRequest(req, 1000) && req.Seq == 1 && req.MyRttMs == 0 && !tracker.TryFillRequest(req, 1499) && tracker.TryFillRequest(req, 1500) && req.Seq == 2, "每 500ms 发一次，未测得时 myRtt 为 0");
            ntfp.ClientTimeMs = 1500;
            Check(tracker.OnResponse(ntfp, 1580) == 80 && tracker.SmoothedRttMs == 80, "往返 80ms");
            ntfp.ClientTimeMs = 1500;
            Check(tracker.OnResponse(ntfp, 1660) == 160 && tracker.SmoothedRttMs == 90, "平滑 (80×7+160)/8 = 90");
            ntfp.ClientTimeMs = 0xFFFFFFF0;
            Check(tracker.OnResponse(ntfp, 0x100000020L) == 48, "u32 时间回绕");
            ntfp.ClientTimeMs = 5000;
            Check(tracker.OnResponse(ntfp, 4000) == -1, "时间倒退的回包无效");
            tracker.TryFillRequest(req, 99999);
            Check(req.MyRttMs == tracker.SmoothedRttMs, $"下一个请求带上平滑延迟 {req.MyRttMs}");
        }

        Console.WriteLine("== 8. LockstepCore 与原 LockstepManager (ReferenceLockstep) 逐事件一致 ==");
        {
            foreach (int seed in new[] { 1, 2, 3, 2026 })
            {
                CompareLockstep(seed, inputDelay: seed == 3 ? 0 : LockstepCore.OnlineInputDelayFrames);
            }
        }

        Console.WriteLine("== 9. 损伤网络端到端 (丢包 20%、延迟 80±30ms、乱序 5%、重复 2%)：两个客户端 + 最小中继 ==");
        {
            RunLossy(seed: 11, loss: 0.2, delayMs: 80, jitterMs: 30, reorder: 0.05, dup: 0.02, frames: 1800);
            RunLossy(seed: 12, loss: 0.0, delayMs: 20, jitterMs: 5, reorder: 0.0, dup: 0.0, frames: 900);
            RunLossy(seed: 13, loss: 0.5, delayMs: 150, jitterMs: 80, reorder: 0.2, dup: 0.1, frames: 600);
        }

        Console.WriteLine("== 10. 大厅消息 1001~1009：双向编解码、1007 新增 game_udp_addr ==");
        {
            var ntf = new MatchGameNtf { err_code = 0, room_id = "42", position = 2, room_snapshot_json = "{\"1p\":1}", game_udp_addr = "10.0.0.5:7777" };
            MatchGameNtf n2 = MatchGameNtf.Deserialize(ntf.Serialize());
            Check(n2.room_id == "42" && n2.position == 2 && n2.room_snapshot_json == "{\"1p\":1}" && n2.game_udp_addr == "10.0.0.5:7777", "MatchGameNtf 往返 (含 game_udp_addr)");
            var old = new MatchGameNtf { room_id = "42", position = 1 };
            Check(MatchGameNtf.Deserialize(old.Serialize()).game_udp_addr == null, "game_udp_addr 为空时不写出 (客户端回退为网关 IP + udp_port)");
            var info = new PlayerInfo { uid = 3000000001u, nickname = "测试", data_json = "{\"win\":3}" };
            LoginRsp l2 = LoginRsp.Deserialize(new LoginRsp { err_code = 0, player = info }.Serialize());
            Check(l2.player.uid == 3000000001u && l2.player.nickname == "测试" && l2.player.data_json == "{\"win\":3}", "LoginRsp 往返 (uid > 2^31、UTF-8 昵称)");
            Check(LoginRsp.Deserialize(new LoginRsp { err_code = -2202 }.Serialize()).err_code == -2202, "LoginRsp -2202 (玩家不存在)");
            Check(CreateRoleReq.Deserialize(new CreateRoleReq { nickname = "bot_001" }.Serialize()).nickname == "bot_001" && CreateRoleRsp.Deserialize(new CreateRoleRsp { err_code = -2201 }.Serialize()).err_code == -2201,
                "CreateRole 往返");
            Check(MatchGameReq.Deserialize(new MatchGameReq { character_id = 99001 }.Serialize()).character_id == 99001 && MatchGameRsp.Deserialize(new MatchGameRsp().Serialize()).err_code == 0,
                "MatchGame 往返");
            MatchStopRsp st = MatchStopRsp.Deserialize(new MatchStopRsp { success = true }.Serialize());
            Check(st.success && GetOnlineCountRsp.Deserialize(new GetOnlineCountRsp { online_count = 200 }.Serialize()).online_count == 200
                && GetPlayerDataRsp.Deserialize(new GetPlayerDataRsp { player = info }.Serialize()).player.uid == info.uid && LogoutRsp.Deserialize(new LogoutRsp { err_code = -2000 }.Serialize()).err_code == -2000,
                "MatchStop / GetOnlineCount / GetPlayerData / Logout 往返");
            Check(LobbyCmd.Login == 1001 && LobbyCmd.MatchGameNtf == 1007 && LobbyCmd.GetOnlineCount == 1009, "命令号与 lobby-api.md 一致");
        }

        ClientScenes.Run(Check);

        Console.WriteLine(_fail == 0 ? "全部通过" : $"失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }
}
