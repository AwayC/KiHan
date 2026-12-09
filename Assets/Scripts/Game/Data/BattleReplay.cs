using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using KiHan.Config;
using KiHan.Network.Battle;

namespace KiHan.Logic.Data
{
    /// <summary>回放来源</summary>
    public enum ReplaySource : byte
    {
        Server = 0,
        UnityClient = 1,
        HeadlessClient = 2,
    }

    /// <summary>回放中的一名玩家 (下标 + 1 即 game_id)</summary>
    public sealed class ReplayPlayer
    {
        public uint Uid;
        public string Nickname = string.Empty;
        public readonly List<PlayerLoadout> Lineup = new List<PlayerLoadout>();
    }

    /// <summary>某帧执行完后的状态哈希 (BattleSession.ComputeStateHash)</summary>
    public struct ReplayHash
    {
        public uint Frame;
        public ulong Hash;

        public ReplayHash(uint frame, ulong hash)
        {
            Frame = frame;
            Hash = hash;
        }
    }

    /// <summary>
    /// 对局回放：逻辑身份 + 房间 + 双方 uid 与阵容 + 全部确认帧 + 若干帧的状态哈希 + 结果。
    /// 服务器每局落盘 (每 30 帧一个哈希)，Unity 客户端录制黄金回放 (每帧哈希)，无头客户端 --verify-replay 离线重放比对。
    ///
    /// 二进制格式 (大端；字符串为 [u16 字节数][UTF-8])：
    /// <code>
    /// "KHRP" | u16 格式版本 | str logic_version | str data_hash | i32 room_id | u8 来源 | u8 玩家数
    /// 玩家数 × ( u32 uid | str 昵称 | u8 阵容人数 | 人数 × ( i32 character_id | str secret ) )
    /// u32 帧数 | 帧数 × 玩家数 × [Joystick u8][Buttons u8]          (帧 1 起，按 game_id 排列)
    /// u32 哈希数 | 哈希数 × ( u32 帧号 | u64 哈希 )                   (帧号递增)
    /// i32 胜者 game_id (-1 未结束 / 0 平局) | i32 结束原因 | i32 1P 血量 | i32 2P 血量 | u32 结束帧
    /// str 备注 | u64 以上全部字节的 FNV-1a 64
    /// </code>
    /// </summary>
    public sealed class BattleReplay
    {
        public const int FormatVersion = 1;
        private static readonly byte[] Magic = { (byte)'K', (byte)'H', (byte)'R', (byte)'P' };

        public string LogicVersion = string.Empty;
        public string DataHash = string.Empty;
        public int RoomId;
        public ReplaySource Source;
        public readonly List<ReplayPlayer> Players = new List<ReplayPlayer>();

        /// <summary>确认帧 (帧 1 起连续)，每帧 PlayerCount × 2 字节</summary>
        public byte[] Frames = Array.Empty<byte>();
        public uint FrameCount;

        public readonly List<ReplayHash> Hashes = new List<ReplayHash>();

        public int WinnerGameId = -1;
        public int Reason;
        public int P1Hp;
        public int P2Hp;
        public uint EndFrame;
        public string Note = string.Empty;

        public int PlayerCount => Players.Count;

        public PlayerLoadout[] LineupOf(int gameId)
        {
            return Players[gameId - 1].Lineup.ToArray();
        }

        /// <summary>从服务器的确认帧日志取全部帧</summary>
        public void SetFrames(ConfirmedFrameLog log)
        {
            ArraySegment<byte> raw = log.Raw;
            Frames = new byte[raw.Count];
            Buffer.BlockCopy(raw.Array, raw.Offset, Frames, 0, raw.Count);
            FrameCount = log.LastFrame;
        }

        /// <summary>追加一帧 (录制用)：inputs 为 game_id 1..PlayerCount 的 [摇杆, 按键]</summary>
        public void AppendFrame(RoomFrame frame)
        {
            int size = PlayerCount * 2;
            if (frame.FrameId != FrameCount + 1) throw new InvalidOperationException($"[BattleReplay] 帧号不连续: {FrameCount} -> {frame.FrameId}");
            if (Frames.Length < (int)(FrameCount + 1) * size) Array.Resize(ref Frames, System.Math.Max(Frames.Length * 2, (int)(FrameCount + 1) * size));
            int at = (int)FrameCount * size;
            for (int p = 0; p < PlayerCount; p++)
            {
                frame.InputFrames.TryGetValue((byte)(p + 1), out InputFrame input);
                Frames[at + p * 2] = input != null ? input.JoyStickDir : JoystickDir.None;
                Frames[at + p * 2 + 1] = input != null ? (byte)input.Buttons : (byte)0;
            }
            FrameCount++;
        }

        /// <summary>把第 frameId 帧写入 RoomFrame (复用实例；InputFrames 需已包含 game_id 1..PlayerCount)</summary>
        public void CopyFrame(uint frameId, RoomFrame frame)
        {
            int size = PlayerCount * 2;
            int at = (int)(frameId - 1) * size;
            frame.FrameId = frameId;
            frame.PlayerCount = PlayerCount;
            for (int p = 0; p < PlayerCount; p++)
            {
                InputFrame input = frame.InputFrames[(byte)(p + 1)];
                input.FrameId = frameId;
                input.JoyStickDir = Frames[at + p * 2];
                input.Buttons = (ButtonMask)Frames[at + p * 2 + 1];
            }
        }

        public byte[] ToBytes()
        {
            using (var ms = new MemoryStream())
            {
                var w = new Writer(ms);
                ms.Write(Magic, 0, Magic.Length);
                w.U16(FormatVersion);
                w.Str(LogicVersion);
                w.Str(DataHash);
                w.I32(RoomId);
                w.U8((byte)Source);
                w.U8((byte)PlayerCount);
                foreach (ReplayPlayer player in Players)
                {
                    w.U32(player.Uid);
                    w.Str(player.Nickname);
                    w.U8((byte)player.Lineup.Count);
                    foreach (PlayerLoadout member in player.Lineup)
                    {
                        w.I32(member.characterId);
                        w.Str(member.secret);
                    }
                }
                w.U32(FrameCount);
                ms.Write(Frames, 0, (int)FrameCount * PlayerCount * 2);
                w.U32((uint)Hashes.Count);
                foreach (ReplayHash h in Hashes)
                {
                    w.U32(h.Frame);
                    w.U64(h.Hash);
                }
                w.I32(WinnerGameId);
                w.I32(Reason);
                w.I32(P1Hp);
                w.I32(P2Hp);
                w.U32(EndFrame);
                w.Str(Note);
                byte[] body = ms.ToArray();
                w.U64(Fnv1a64.Hash(body, 0, body.Length));
                return ms.ToArray();
            }
        }

        public static BattleReplay FromBytes(byte[] data)
        {
            if (data == null || data.Length < Magic.Length + 2 + 8) throw new InvalidDataException("[BattleReplay] 数据过短");
            for (int i = 0; i < Magic.Length; i++)
            {
                if (data[i] != Magic[i]) throw new InvalidDataException("[BattleReplay] 不是回放文件");
            }
            ulong expected = Fnv1a64.Hash(data, 0, data.Length - 8);
            var r = new Reader(data, Magic.Length);
            int version = r.U16();
            if (version != FormatVersion) throw new InvalidDataException($"[BattleReplay] 不支持的格式版本 {version}");
            var replay = new BattleReplay
            {
                LogicVersion = r.Str(),
                DataHash = r.Str(),
                RoomId = r.I32(),
                Source = (ReplaySource)r.U8()
            };
            int players = r.U8();
            if (players < 1 || players > BattleNetConfig.MaxPlayers) throw new InvalidDataException($"[BattleReplay] 玩家数非法 {players}");
            for (int p = 0; p < players; p++)
            {
                var player = new ReplayPlayer { Uid = r.U32(), Nickname = r.Str() };
                int members = r.U8();
                for (int m = 0; m < members; m++) player.Lineup.Add(new PlayerLoadout { characterId = r.I32(), secret = r.Str() });
                replay.Players.Add(player);
            }
            replay.FrameCount = r.U32();
            long frameBytes = (long)replay.FrameCount * players * 2;
            replay.Frames = r.Bytes(frameBytes);
            uint hashes = r.U32();
            if (hashes > (data.Length - r.Position) / 12) throw new InvalidDataException("[BattleReplay] 哈希数超出数据范围");
            for (uint i = 0; i < hashes; i++) replay.Hashes.Add(new ReplayHash(r.U32(), r.U64()));
            replay.WinnerGameId = r.I32();
            replay.Reason = r.I32();
            replay.P1Hp = r.I32();
            replay.P2Hp = r.I32();
            replay.EndFrame = r.U32();
            replay.Note = r.Str();
            if (r.Position != data.Length - 8) throw new InvalidDataException("[BattleReplay] 长度不符");
            if (r.U64() != expected) throw new InvalidDataException("[BattleReplay] 校验和不符 (文件损坏)");
            return replay;
        }

        public void Save(string path)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, ToBytes());
        }

        public static BattleReplay Load(string path)
        {
            return FromBytes(File.ReadAllBytes(path));
        }

        private sealed class Writer
        {
            private readonly Stream _s;
            private readonly byte[] _b = new byte[8];

            public Writer(Stream s)
            {
                _s = s;
            }

            public void U8(byte v) => _s.WriteByte(v);

            public void U16(int v)
            {
                _b[0] = (byte)(v >> 8);
                _b[1] = (byte)v;
                _s.Write(_b, 0, 2);
            }

            public void U32(uint v)
            {
                BigEndian.WriteU32(_b, 0, v);
                _s.Write(_b, 0, 4);
            }

            public void I32(int v) => U32(unchecked((uint)v));

            public void U64(ulong v)
            {
                U32((uint)(v >> 32));
                U32((uint)v);
            }

            public void Str(string s)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(s ?? string.Empty);
                if (bytes.Length > ushort.MaxValue) throw new InvalidDataException("[BattleReplay] 字符串过长");
                U16(bytes.Length);
                _s.Write(bytes, 0, bytes.Length);
            }
        }

        private sealed class Reader
        {
            private readonly byte[] _d;

            public int Position { get; private set; }

            public Reader(byte[] data, int position)
            {
                _d = data;
                Position = position;
            }

            private void Need(long n)
            {
                if (n < 0 || Position + n > _d.Length) throw new InvalidDataException("[BattleReplay] 数据截断");
            }

            public byte U8()
            {
                Need(1);
                return _d[Position++];
            }

            public int U16()
            {
                Need(2);
                int v = BigEndian.ReadU16(_d, Position);
                Position += 2;
                return v;
            }

            public uint U32()
            {
                Need(4);
                uint v = BigEndian.ReadU32(_d, Position);
                Position += 4;
                return v;
            }

            public int I32() => unchecked((int)U32());

            public ulong U64()
            {
                ulong hi = U32();
                return (hi << 32) | U32();
            }

            public string Str()
            {
                int n = U16();
                Need(n);
                string s = Encoding.UTF8.GetString(_d, Position, n);
                Position += n;
                return s;
            }

            public byte[] Bytes(long n)
            {
                Need(n);
                var bytes = new byte[n];
                Buffer.BlockCopy(_d, Position, bytes, 0, (int)n);
                Position += (int)n;
                return bytes;
            }
        }
    }

    /// <summary>
    /// 回放离线重放：按回放的阵容构建 BattleSession (与联机完全相同的槽位、出生点、HpMode.Normal)，逐帧执行确认帧并比对回放中的哈希。
    /// 调用前需已安装同一份逻辑数据 (LogicDataSet.Install，data_hash 与回放一致)
    /// </summary>
    public static class ReplayVerifier
    {
        public sealed class Result
        {
            public uint FramesRun;
            public int HashesChecked;

            /// <summary>第一个哈希不一致的帧 (0 为全部一致)</summary>
            public uint FirstMismatchFrame;
            public ulong ExpectedHash;
            public ulong ActualHash;

            /// <summary>重放得到的结果 (对局是否在回放帧内结束、胜者 game_id、结束那一帧双方血量)</summary>
            public bool Finished;
            public uint FinishedFrame;
            public int WinnerGameId = -1;
            public int P1Hp;
            public int P2Hp;

            /// <summary>最后一帧执行完的状态哈希</summary>
            public ulong FinalHash;

            public bool Ok => FirstMismatchFrame == 0;
        }

        /// <summary>
        /// 重放全部帧；onFrame (可选) 在每帧执行后回调 (帧号, 状态哈希)
        /// </summary>
        public static Result Run(BattleReplay replay, Action<uint, ulong> onFrame = null)
        {
            if (replay.PlayerCount != 2) throw new InvalidDataException($"[ReplayVerifier] 只支持 2 人对局 (回放为 {replay.PlayerCount} 人)");
            BattleSession session = BattleSession.CreateMatch(new MapLogic(), replay.LineupOf(1), replay.LineupOf(2), HpMode.Normal);
            var frame = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame>() };
            for (int p = 1; p <= replay.PlayerCount; p++) frame.InputFrames[(byte)p] = new InputFrame();

            var result = new Result();
            int nextHash = 0;
            for (uint f = 1; f <= replay.FrameCount; f++)
            {
                replay.CopyFrame(f, frame);
                BattleTickEvents events = session.Tick(frame);
                if ((events & BattleTickEvents.MatchFinished) != 0)
                {
                    result.Finished = true;
                    result.FinishedFrame = f;
                    result.WinnerGameId = session.WinnerSlot;
                    result.P1Hp = session.HpOf(BattleSession.P1Slot);
                    result.P2Hp = session.HpOf(BattleSession.P2Slot);
                }
                bool needHash = onFrame != null || (nextHash < replay.Hashes.Count && replay.Hashes[nextHash].Frame == f) || f == replay.FrameCount;
                if (!needHash) continue;
                ulong hash = session.ComputeStateHash();
                onFrame?.Invoke(f, hash);
                while (nextHash < replay.Hashes.Count && replay.Hashes[nextHash].Frame < f) nextHash++;
                if (nextHash < replay.Hashes.Count && replay.Hashes[nextHash].Frame == f)
                {
                    result.HashesChecked++;
                    if (result.FirstMismatchFrame == 0 && replay.Hashes[nextHash].Hash != hash)
                    {
                        result.FirstMismatchFrame = f;
                        result.ExpectedHash = replay.Hashes[nextHash].Hash;
                        result.ActualHash = hash;
                    }
                    nextHash++;
                }
                if (f == replay.FrameCount) result.FinalHash = hash;
            }
            result.FramesRun = replay.FrameCount;
            return result;
        }
    }
}
