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

        Console.WriteLine(_fail == 0 ? "全部通过" : $"失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }
}
