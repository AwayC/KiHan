using System;
using System.Collections.Generic;
using System.IO;
using KiHan.Config;

namespace KiHan.Logic.Data
{
    /// <summary>
    /// 对局回放录制 (P7 黄金回放)：开局记下阵容，之后每执行一个确认帧记录该帧输入与执行后的状态哈希 (每帧一个)，
    /// 对局结束再多录 TailFrames 帧 (联机时结束到双方停帧之间还会有帧) 后停止。
    /// 只能录逐帧连续推进的会话：中途有帧没有交给会话 (如 GameFlow 暂停时跳过) 时，录下的回放无法复现本端状态，标记为无效并停止录制。
    /// 存成 BattleReplay，无头客户端 --verify-replay 逐帧比对
    /// </summary>
    public sealed class BattleReplayRecorder
    {
        /// <summary>对局结束后继续录制的帧数</summary>
        public const int TailFrames = 30;

        /// <summary>回放文件扩展名</summary>
        public const string Extension = ".khrp";

        public BattleReplay Replay { get; }

        /// <summary>是否仍在录制</summary>
        public bool Recording { get; private set; } = true;

        /// <summary>录制失效的原因 (为 null 表示有效)</summary>
        public string InvalidReason { get; private set; }

        public bool IsValid => InvalidReason == null;

        private uint _stopAfter;

        private BattleReplayRecorder(BattleReplay replay)
        {
            Replay = replay;
        }

        /// <summary>
        /// 开始录制一局 2 人 3v3 (HpMode.Normal，与联机和校验器一致)；uid 未知时填 0
        /// </summary>
        public static BattleReplayRecorder Begin(ReplaySource source, int roomId, string dataHash, PlayerLoadout[] p1Lineup, PlayerLoadout[] p2Lineup,
            uint p1Uid = 0, uint p2Uid = 0, string note = null)
        {
            if (p1Lineup == null || p1Lineup.Length == 0 || p2Lineup == null || p2Lineup.Length == 0)
            {
                throw new ArgumentException("[BattleReplayRecorder] 阵容不能为空");
            }
            var replay = new BattleReplay
            {
                LogicVersion = GameConfig.LOGIC_VERSION,
                DataHash = dataHash ?? string.Empty,
                RoomId = roomId,
                Source = source,
                Note = note ?? string.Empty
            };
            replay.Players.Add(MakePlayer(p1Uid, p1Lineup));
            replay.Players.Add(MakePlayer(p2Uid, p2Lineup));
            return new BattleReplayRecorder(replay);
        }

        private static ReplayPlayer MakePlayer(uint uid, PlayerLoadout[] lineup)
        {
            var player = new ReplayPlayer { Uid = uid };
            foreach (PlayerLoadout member in lineup)
            {
                player.Lineup.Add(new PlayerLoadout { characterId = member != null ? member.characterId : 0, secret = member != null ? member.secret ?? string.Empty : string.Empty });
            }
            return player;
        }

        /// <summary>
        /// 记录一个刚执行完的确认帧与执行后的状态哈希
        /// </summary>
        public void Record(RoomFrame frame, ulong stateHash)
        {
            if (!Recording || frame == null) return;
            if (frame.FrameId != Replay.FrameCount + 1)
            {
                Invalidate($"帧号不连续: 已录到第 {Replay.FrameCount} 帧，收到第 {frame.FrameId} 帧 (中间有帧没有交给会话)");
                return;
            }
            Replay.AppendFrame(frame);
            Replay.Hashes.Add(new ReplayHash(frame.FrameId, stateHash));
            if (_stopAfter != 0 && frame.FrameId >= _stopAfter) Recording = false;
        }

        /// <summary>
        /// 对局结束 (会话给出 MatchFinished 的那一帧)：记录结果，再录 TailFrames 帧后停止
        /// </summary>
        public void Finish(int winnerGameId, int p1Hp, int p2Hp, uint endFrame)
        {
            Replay.WinnerGameId = winnerGameId;
            Replay.P1Hp = p1Hp;
            Replay.P2Hp = p2Hp;
            Replay.EndFrame = endFrame;
            Replay.Reason = 0;
            _stopAfter = endFrame + TailFrames;
            if (Replay.FrameCount >= _stopAfter) Recording = false;
        }

        /// <summary>
        /// 停止录制并写入目录 (文件名含来源、房间与时间，时间只出现在文件名中)；无效或没有帧时不写，返回 null
        /// </summary>
        public string Save(string directory, DateTime now)
        {
            Recording = false;
            if (!IsValid || Replay.FrameCount == 0) return null;
            string name = $"replay_{Replay.Source}_{Replay.RoomId}_{now:yyyyMMdd_HHmmss}{Extension}";
            string path = Path.Combine(directory, name);
            Replay.Save(path);
            return path;
        }

        private void Invalidate(string reason)
        {
            InvalidReason = reason;
            Recording = false;
            Replay.Note = string.IsNullOrEmpty(Replay.Note) ? $"无效: {reason}" : $"{Replay.Note}; 无效: {reason}";
        }
    }
}
