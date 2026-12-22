using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using KiHan.Config;
using KiHan.Logic;
using KiHan.Logic.AI;
using KiHan.Logic.Data;
using KiHan.Network.Battle;
using UnityEngine;

/// <summary>
/// 逻辑数据包 (P2)：构建 → 序列化 → 加载还原对象图，模板与对局结果与直接构造一致；data_hash 稳定；JSON 解析一致性检查与格式校验
/// </summary>
static class Program
{
    static int _fail;

    static void Check(bool ok, string msg)
    {
        Console.WriteLine($"  [{(ok ? "OK" : "FAIL")}] {msg}");
        if (!ok) _fail++;
    }

    static bool Throws<T>(Action a) where T : Exception
    {
        try { a(); return false; }
        catch (T) { return true; }
    }

    /// <summary>模板的逻辑内容转储：配置 (动作 / 技能 / 生成物 / Buff / 暴击 / 查克拉) + 动画切片 (名称、步、判定盒、锚点)</summary>
    static string TemplateDump(CharacterTemplate t)
    {
        var sb = new StringBuilder();
        sb.Append(t.Id).Append('|').Append(t.ChakraMax).Append('|').Append(t.ChakraStart).Append('|').Append(t.CritRate.RawValue).Append('|').Append(t.CritMultiplier.RawValue).Append('\n');
        sb.Append(LogicDtoDump.Dump(t.Actions)).Append('\n').Append(LogicDtoDump.Dump(t.Skills)).Append('\n');
        foreach (var kv in t.Spawns.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(kv.Key).Append('=').Append(LogicDtoDump.Dump(kv.Value)).Append('\n');
        foreach (var kv in t.Buffs.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(kv.Key).Append('=').Append(LogicDtoDump.Dump(kv.Value)).Append('\n');
        foreach (AnimationFrameData clip in t.Anims)
        {
            sb.Append(clip.name).Append('/').Append(clip.AnimName).Append(':');
            foreach (var step in clip.Steps)
            {
                sb.Append(step.FrameIndex).Append('x').Append(step.Duration).Append(' ');
                SpriteFrameData f = clip.Library != null ? clip.Library.GetFrame(step.FrameIndex) : null;
                if (f == null) { sb.Append("null;"); continue; }
                sb.Append(f.Name).Append(LogicDtoDump.Dump(f.HurtBoxes)).Append(LogicDtoDump.Dump(f.HitBoxes)).Append(LogicDtoDump.Dump(f.EffectAnchors)).Append(';');
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    static Dictionary<int, string> DumpAll()
    {
        CharacterFactory.ClearTemplates();
        return DevRoster.Ids.ToDictionary(id => id, id => TemplateDump(CharacterFactory.GetTemplate(id)));
    }

    /// <summary>3v3 人机对打到结束，返回逐帧哈希</summary>
    static List<ulong> PlayMatch()
    {
        CharacterFactory.ClearTemplates();
        PlayerLoadout[] a = DevRoster.Lineup(DevRoster.Melee, DevRoster.Ranged, DevRoster.Heavy);
        PlayerLoadout[] b = DevRoster.Lineup(DevRoster.Heavy, DevRoster.Melee, DevRoster.Ranged);
        BattleSession session = BattleSession.CreateMatch(new MapLogic(), a, b, HpMode.Normal);
        IBotBrain b1 = MeleeBotBrain.Create(), b2 = MeleeBotBrain.Create();
        var frame = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };
        var hashes = new List<ulong>();
        for (uint f = 1; f <= 18000 && !session.Finished; f++)
        {
            frame.FrameId = f;
            foreach (InputFrame input in frame.InputFrames.Values) { input.FrameId = f; input.JoyStickDir = JoystickDir.None; input.Buttons = ButtonMask.None; }
            b1.Think(session.P1, session.P2, f, frame.InputFrames[1]);
            b2.Think(session.P2, session.P1, f, frame.InputFrames[2]);
            session.Tick(frame);
            hashes.Add(session.ComputeStateHash());
        }
        return hashes;
    }

    /// <summary>录一局 3v3 人机对打 (每帧哈希)，同时返回现场逐帧哈希与结果</summary>
    static BattleReplay RecordMatch(out List<ulong> live, out int winner, out uint endFrame, out int hp1, out int hp2)
    {
        CharacterFactory.ClearTemplates();
        var replay = new BattleReplay { LogicVersion = GameConfig.LOGIC_VERSION, DataHash = BattleIdentity.DataHash, RoomId = 4242, Source = ReplaySource.HeadlessClient, Note = "单元测试" };
        var p1 = new ReplayPlayer { Uid = 10001, Nickname = "甲" };
        p1.Lineup.AddRange(DevRoster.Lineup(DevRoster.Melee, DevRoster.Ranged, DevRoster.Heavy));
        var p2 = new ReplayPlayer { Uid = 20002, Nickname = "乙" };
        p2.Lineup.AddRange(DevRoster.Lineup(DevRoster.Heavy, DevRoster.Melee, DevRoster.Ranged));
        replay.Players.Add(p1);
        replay.Players.Add(p2);

        BattleSession session = BattleSession.CreateMatch(new MapLogic(), replay.LineupOf(1), replay.LineupOf(2), HpMode.Normal);
        IBotBrain b1 = MeleeBotBrain.Create(), b2 = MeleeBotBrain.Create();
        var frame = new RoomFrame { PlayerCount = 2, InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };
        live = new List<ulong>();
        winner = -1;
        endFrame = 0;
        hp1 = hp2 = 0;
        for (uint f = 1; f <= 18000; f++)
        {
            frame.FrameId = f;
            foreach (InputFrame input in frame.InputFrames.Values) { input.FrameId = f; input.JoyStickDir = JoystickDir.None; input.Buttons = ButtonMask.None; }
            b1.Think(session.P1, session.P2, f, frame.InputFrames[1]);
            b2.Think(session.P2, session.P1, f, frame.InputFrames[2]);
            replay.AppendFrame(frame);
            if ((session.Tick(frame) & BattleTickEvents.MatchFinished) != 0)
            {
                winner = session.WinnerSlot;
                endFrame = f;
                hp1 = session.HpOf(BattleSession.P1Slot);
                hp2 = session.HpOf(BattleSession.P2Slot);
            }
            ulong hash = session.ComputeStateHash();
            live.Add(hash);
            replay.Hashes.Add(new ReplayHash(f, hash));
            // 结束后再跑 30 帧 (联机时结束到双方停帧之间还会有帧)
            if (endFrame != 0 && f >= endFrame + 30) break;
        }
        replay.WinnerGameId = winner;
        replay.EndFrame = endFrame;
        replay.P1Hp = hp1;
        replay.P2Hp = hp2;
        return replay;
    }

    static int Main()
    {
        Console.WriteLine("== 1. 开发角色包导出：字节稳定、结构正确 ==");
        LogicDataPack pack = LogicDataPackBuilder.Build(DevRoster.BuildRegistry(), DevRoster.BuildScrolls(), LogicDataSource.DevRoster);
        byte[] bytes = LogicDataPackBuilder.ToBytes(pack);
        byte[] again = LogicDataPackBuilder.ToBytes(LogicDataPackBuilder.Build(DevRoster.BuildRegistry(), DevRoster.BuildScrolls(), LogicDataSource.DevRoster));
        Check(bytes.SequenceEqual(again), $"同样的数据两次导出字节相同 ({bytes.Length} 字节)");
        Check(pack.characters.Count == 3 && pack.registry.Count == 3 && pack.characters[2].basePackage == 0 && pack.scrolls.Count == 1 && pack.clips.Count == 17 * 2 + 1 && pack.libraries.Count == pack.clips.Count,
            $"角色 {pack.characters.Count} 注册表 {pack.registry.Count} 动画 {pack.clips.Count} 帧库 {pack.libraries.Count} 秘卷 {pack.scrolls.Count}，重型的基础包下标 {pack.characters[2].basePackage}");
        Check(!pack.characters[2].hasSkills && pack.characters[2].hasActions && pack.characters[0].hasSkills && pack.characters[0].skillsDump.Length == 16,
            "重型没有 skills.json (沿用基础包)，各配置带 DTO 转储哈希");

        Console.WriteLine("== 2. 加载还原：模板逐项一致、对局逐帧一致、data_hash ==");
        DevRoster.Install();
        Dictionary<int, string> direct = DumpAll();
        List<ulong> directMatch = PlayMatch();

        LogicDataSet set = LogicDataSet.Load(bytes);
        Check(set.Problems.Count == 0, $"加载无问题 ({string.Join("; ", set.Problems)})");
        Check(set.DataHash == BattleIdentity.FormatHash(Fnv1a64.Hash(bytes, 0, bytes.Length)) && set.DataHash.Length == 16, $"data_hash = 数据包字节的 FNV-1a 64: {set.DataHash}");
        Check(string.Join(",", set.CharacterIds) == "99001,99002,99003", $"已启用角色 {string.Join(",", set.CharacterIds)}");
        set.Install();
        Check(BattleIdentity.DataHash == set.DataHash, "Install 设置本端 data_hash");
        Check(set.PreloadTemplates() == 3, "预加载 3 个模板");
        Dictionary<int, string> loaded = DumpAll();
        foreach (int id in DevRoster.Ids)
        {
            Check(direct[id] == loaded[id], $"角色 {id} 模板一致 ({direct[id].Length} 字符转储)");
        }
        List<ulong> loadedMatch = PlayMatch();
        int firstDiff = Enumerable.Range(0, Math.Min(directMatch.Count, loadedMatch.Count)).FirstOrDefault(i => directMatch[i] != loadedMatch[i], -1);
        Check(directMatch.Count == loadedMatch.Count && firstDiff < 0 && directMatch.Count > 100,
            $"3v3 人机对打 {loadedMatch.Count} 帧逐帧哈希一致 (首个不同 {firstDiff})，最终哈希 {loadedMatch[loadedMatch.Count - 1]:x16}");

        Console.WriteLine("== 3. 解析一致性检查：DTO 转储哈希不符时报告 (模拟替身与 Unity 解析不一致) ==");
        {
            LogicDataPack tampered = JsonUtility.FromJson<LogicDataPack>(Encoding.UTF8.GetString(bytes));
            tampered.characters[1].actionsDump = "0000000000000000";
            tampered.scrolls[0].buffDump = "0000000000000001";
            LogicDataSet bad = LogicDataSet.Load(LogicDataPackBuilder.ToBytes(tampered));
            Check(bad.Problems.Count == 2 && bad.Problems[0].Contains("99002") && bad.Problems[0].Contains("actions") && bad.Problems[1].Contains("dev_scroll"),
                $"报告 2 项: {string.Join(" | ", bad.Problems)}");
            LogicDataPack spaced = JsonUtility.FromJson<LogicDataPack>(Encoding.UTF8.GetString(bytes));
            spaced.characters[0].skills = spaced.characters[0].skills.Replace("\n", "\n  ");
            LogicDataSet same = LogicDataSet.Load(LogicDataPackBuilder.ToBytes(spaced));
            Check(same.Problems.Count == 0 && same.DataHash != set.DataHash, "JSON 只改空白：解析结果相同 (无问题)，但 data_hash 改变");
            LogicDataPack changed = JsonUtility.FromJson<LogicDataPack>(Encoding.UTF8.GetString(bytes));
            changed.logicVersion = "0";
            Check(LogicDataSet.Load(LogicDataPackBuilder.ToBytes(changed)).Problems.Any(p => p.Contains("逻辑版本")), "导出时的逻辑版本与本端不一致时报告");
        }

        Console.WriteLine("== 4. 格式校验 ==");
        {
            Check(Throws<InvalidDataException>(() => LogicDataSet.Load(new byte[] { 0xEF, 0xBB, 0xBF }.Concat(bytes).ToArray())), "带 BOM 拒绝 (data_hash 按原始字节)");
            Check(Throws<InvalidDataException>(() => LogicDataSet.Load(Array.Empty<byte>())), "空数据拒绝");
            LogicDataPack wrong = JsonUtility.FromJson<LogicDataPack>(Encoding.UTF8.GetString(bytes));
            wrong.format = 99;
            Check(Throws<InvalidDataException>(() => LogicDataSet.Load(LogicDataPackBuilder.ToBytes(wrong))), "未知格式版本拒绝");
            wrong.format = LogicDataPack.CurrentFormat;
            wrong.characters[0].animations[0] = 999;
            Check(Throws<InvalidDataException>(() => LogicDataSet.Load(LogicDataPackBuilder.ToBytes(wrong))), "动画下标越界拒绝");
        }

        Console.WriteLine("== 5. 回放：录制 → 序列化 → 离线重放，逐帧哈希与结果一致 ==");
        {
            set.Install();
            BattleReplay replay = RecordMatch(out List<ulong> live, out int liveWinner, out uint liveEnd, out int hp1, out int hp2);
            byte[] data = replay.ToBytes();
            BattleReplay loaded2 = BattleReplay.FromBytes(data);
            Check(loaded2.ToBytes().SequenceEqual(data), $"序列化往返字节相同 ({data.Length} 字节，{replay.FrameCount} 帧，{replay.Hashes.Count} 个哈希)");
            Check(loaded2.LogicVersion == GameConfig.LOGIC_VERSION && loaded2.DataHash == set.DataHash && loaded2.RoomId == 4242 && loaded2.Players[1].Uid == 20002
                && loaded2.Players[0].Lineup.Count == 3 && loaded2.Players[0].Lineup[0].secret == "dev_scroll" && loaded2.Players[1].Lineup[2].characterId == DevRoster.Ranged && loaded2.Note == "单元测试",
                "头部 (逻辑版本、data_hash、房间、uid、阵容、秘卷、备注) 往返一致");
            var perFrame = new List<ulong>();
            ReplayVerifier.Result r = ReplayVerifier.Run(loaded2, (f, h) => perFrame.Add(h));
            Check(r.Ok && r.HashesChecked == live.Count && perFrame.SequenceEqual(live), $"重放 {r.FramesRun} 帧，逐帧哈希 {r.HashesChecked} 个全部一致");
            Check(r.Finished && r.WinnerGameId == liveWinner && r.FinishedFrame == liveEnd && r.P1Hp == hp1 && r.P2Hp == hp2 && r.FinalHash == live[live.Count - 1],
                $"重放结果一致: 第 {r.FinishedFrame} 帧结束，胜者 {r.WinnerGameId}，血量 {r.P1Hp}/{r.P2Hp}");

            var sparse = BattleReplay.FromBytes(data);
            sparse.Hashes.RemoveAll(h => h.Frame % BattleNetConfig.HashReportInterval != 0);
            ReplayVerifier.Result rs = ReplayVerifier.Run(sparse);
            Check(rs.Ok && rs.HashesChecked == sparse.Hashes.Count && rs.FinalHash == r.FinalHash, $"每 {BattleNetConfig.HashReportInterval} 帧一个哈希 (服务器回放) 也能校验: {rs.HashesChecked} 个");

            var log = new ConfirmedFrameLog(2);
            for (uint f = 1; f <= replay.FrameCount; f++) log.Append(replay.Frames, (int)(f - 1) * 4);
            var fromLog = BattleReplay.FromBytes(data);
            fromLog.SetFrames(log);
            Check(fromLog.ToBytes().SequenceEqual(data), "服务器确认帧日志 (ConfirmedFrameLog) 写入回放与录制的完全相同");

            var tampered = BattleReplay.FromBytes(data);
            for (int f = 500; f < 560; f++) tampered.Frames[(f - 1) * 4] = (byte)(tampered.Frames[(f - 1) * 4] == 4 ? 0 : 4);
            ReplayVerifier.Result rt = ReplayVerifier.Run(tampered);
            Check(!rt.Ok && rt.FirstMismatchFrame >= 500 && rt.FirstMismatchFrame < 560, $"篡改第 500~559 帧 1P 摇杆：重放在第 {rt.FirstMismatchFrame} 帧发现不一致");
            var fakeHash = BattleReplay.FromBytes(data);
            fakeHash.Hashes[99] = new ReplayHash(fakeHash.Hashes[99].Frame, fakeHash.Hashes[99].Hash ^ 1);
            ReplayVerifier.Result rf = ReplayVerifier.Run(fakeHash);
            Check(!rf.Ok && rf.FirstMismatchFrame == 100 && rf.ActualHash == live[99], "回放里的哈希被改：在该帧报告 (期望 / 实际)");
        }

        Console.WriteLine("== 6. 回放格式校验 ==");
        {
            BattleReplay replay = RecordMatch(out _, out _, out _, out _, out _);
            byte[] data = replay.ToBytes();
            byte[] flipped = (byte[])data.Clone();
            flipped[data.Length / 2] ^= 0x40;
            Check(Throws<InvalidDataException>(() => BattleReplay.FromBytes(flipped)), "中间改 1 位：校验和不符拒绝");
            Check(Throws<InvalidDataException>(() => BattleReplay.FromBytes(data.Take(data.Length - 20).ToArray())), "截断拒绝");
            byte[] magic = (byte[])data.Clone();
            magic[0] = (byte)'X';
            Check(Throws<InvalidDataException>(() => BattleReplay.FromBytes(magic)), "文件头不符拒绝");
            byte[] version = (byte[])data.Clone();
            version[5] = 9;
            Check(Throws<InvalidDataException>(() => BattleReplay.FromBytes(version)), "未知格式版本拒绝");
            Check(Throws<InvalidOperationException>(() => replay.AppendFrame(new RoomFrame { FrameId = replay.FrameCount + 2, InputFrames = new Dictionary<byte, InputFrame>() })), "录制帧号不连续拒绝");
        }

        Console.WriteLine("== 7. 回放录制 (P7)：按 BattleManager 的做法录制、落盘、离线重放 ==");
        {
            CharacterFactory.ClearTemplates();
            PlayerLoadout[] a = DevRoster.Lineup(DevRoster.Ranged, DevRoster.Heavy, DevRoster.Melee);
            PlayerLoadout[] b = DevRoster.Lineup(DevRoster.Melee, DevRoster.Melee, DevRoster.Heavy);
            BattleReplayRecorder recorder = BattleReplayRecorder.Begin(ReplaySource.UnityClient, 31, BattleIdentity.DataHash, a, b, 0, 0, "unity 测试");
            BattleSession session = BattleSession.CreateMatch(new MapLogic(), a, b, HpMode.Normal);
            IBotBrain b1 = MeleeBotBrain.Create(), b2 = MeleeBotBrain.Create();
            var frame = new RoomFrame { PlayerCount = 2, InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };
            uint end = 0;
            int winner = -1, hp1 = 0, hp2 = 0;
            uint f = 0;
            while (recorder.Recording && f < 18000)
            {
                f++;
                frame.FrameId = f;
                foreach (InputFrame input in frame.InputFrames.Values) { input.FrameId = f; input.JoyStickDir = JoystickDir.None; input.Buttons = ButtonMask.None; }
                b1.Think(session.P1, session.P2, f, frame.InputFrames[1]);
                b2.Think(session.P2, session.P1, f, frame.InputFrames[2]);
                BattleTickEvents events = session.Tick(frame);
                recorder.Record(frame, session.ComputeStateHash());
                if ((events & BattleTickEvents.MatchFinished) != 0)
                {
                    end = f;
                    winner = session.WinnerSlot;
                    hp1 = session.HpOf(BattleSession.P1Slot);
                    hp2 = session.HpOf(BattleSession.P2Slot);
                    recorder.Finish(winner, hp1, hp2, f);
                }
            }
            Check(end > 0 && recorder.Replay.FrameCount == end + BattleReplayRecorder.TailFrames && !recorder.Recording && recorder.IsValid,
                $"第 {end} 帧结束后再录 {BattleReplayRecorder.TailFrames} 帧停止：共 {recorder.Replay.FrameCount} 帧，每帧一个哈希 ({recorder.Replay.Hashes.Count})");
            string dir = Path.Combine(Path.GetTempPath(), "kihan-replay-test-" + Environment.ProcessId);
            string path = recorder.Save(dir, new DateTime(2026, 12, 9, 8, 30, 0));
            BattleReplay loadedReplay = BattleReplay.Load(path);
            ReplayVerifier.Result r = ReplayVerifier.Run(loadedReplay);
            Check(Path.GetFileName(path) == "replay_UnityClient_31_20261209_083000.khrp" && r.Ok && r.HashesChecked == (int)loadedReplay.FrameCount && r.FinishedFrame == end && r.WinnerGameId == winner
                && loadedReplay.WinnerGameId == winner && loadedReplay.P1Hp == hp1 && loadedReplay.P2Hp == hp2 && loadedReplay.EndFrame == end && loadedReplay.Source == ReplaySource.UnityClient
                && loadedReplay.Players[0].Lineup[1].characterId == DevRoster.Heavy && loadedReplay.Players[0].Lineup[0].secret == "dev_scroll",
                $"落盘 {Path.GetFileName(path)}，离线重放 {r.HashesChecked} 个哈希全部一致，结果 (胜者 {r.WinnerGameId}、第 {r.FinishedFrame} 帧、血量 {hp1}/{hp2}) 与录制一致");
            Directory.Delete(dir, true);

            BattleReplayRecorder gap = BattleReplayRecorder.Begin(ReplaySource.UnityClient, 1, "", a, b);
            var g = new RoomFrame { PlayerCount = 2, InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };
            foreach (uint id in new uint[] { 1, 2, 4, 5 }) { g.FrameId = id; gap.Record(g, id); }
            Check(!gap.IsValid && !gap.Recording && gap.Replay.FrameCount == 2 && gap.InvalidReason.Contains("第 4 帧") && gap.Save(dir, DateTime.Now) == null && !Directory.Exists(dir),
                $"中途漏交一帧：录制失效并停止，不保存 ({gap.InvalidReason})");
            Check(Throws<ArgumentException>(() => BattleReplayRecorder.Begin(ReplaySource.UnityClient, 1, "", Array.Empty<PlayerLoadout>(), b)), "空阵容拒绝");
        }

        Console.WriteLine(_fail == 0 ? "全部通过" : $"失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }
}
