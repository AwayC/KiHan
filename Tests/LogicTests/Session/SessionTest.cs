using System;
using System.Collections.Generic;
using KiHan.Logic;
using KiHan.Logic.AI;
using KiHan.Math;
using TrueSync;

/// <summary>
/// 逻辑状态哈希 (BattleStateHash)：同输入逐帧一致、输入不同则分叉、计算不修改状态、预热后零分配
/// </summary>
static class Program
{
    static int _fail;

    static void Check(bool ok, string msg)
    {
        Console.WriteLine($"  [{(ok ? "OK" : "FAIL")}] {msg}");
        if (!ok) _fail++;
    }

    /// <summary>两名开发角色在同一世界中由人机对打；从 perturbFrame 帧起 60 帧把 P1 的输入换成向左走 (0 不扰动)</summary>
    sealed class Duel
    {
        public readonly BattleWorld World = new BattleWorld(new MapLogic());
        public readonly CharacterObj P1;
        public readonly CharacterObj P2;
        private readonly IBotBrain _b1 = MeleeBotBrain.Create();
        private readonly IBotBrain _b2 = MeleeBotBrain.Create();
        private readonly RoomFrame _frame = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };
        private readonly uint _perturbFrame;

        public Duel(uint perturbFrame = 0)
        {
            _perturbFrame = perturbFrame;
            var pool = new SpawnPool();
            World.Spawner = pool;
            pool.Prewarm(DevRoster.Melee);
            pool.Prewarm(DevRoster.Ranged);
            P1 = CharacterFactory.Create(DevRoster.Melee, 1, 1, 1, new FPVector3(FP.Parse("-2"), FP.Zero, FP.Zero), false, DevRoster.Scroll);
            P2 = CharacterFactory.Create(DevRoster.Ranged, 2, 2, 2, new FPVector3(FP.Parse("2"), FP.Zero, FP.Zero), true);
            World.AddCharacter(P1);
            World.AddCharacter(P2);
        }

        public void Step(uint f)
        {
            _frame.FrameId = f;
            foreach (InputFrame input in _frame.InputFrames.Values) { input.FrameId = f; input.JoyStickDir = JoystickDir.None; input.Buttons = ButtonMask.None; }
            _b1.Think(P1, P2, f, _frame.InputFrames[1]);
            _b2.Think(P2, P1, f, _frame.InputFrames[2]);
            if (_perturbFrame > 0 && f >= _perturbFrame && f < _perturbFrame + 60)
            {
                _frame.InputFrames[1].JoyStickDir = 4; // 8 方向编码 4 = 左
                _frame.InputFrames[1].Buttons = ButtonMask.None;
            }
            World.Tick(_frame);
        }
    }

    static int Main()
    {
        DevRoster.Install();

        Console.WriteLine("== 1. BattleStateHash：同输入逐帧一致，输入不同从该帧起分叉 ==");
        {
            var a = new Duel();
            var b = new Duel();
            var c = new Duel(perturbFrame: 200);
            int firstDiff = -1, mismatchAB = 0;
            var seen = new HashSet<ulong>();
            for (uint f = 1; f <= 1200; f++)
            {
                a.Step(f); b.Step(f); c.Step(f);
                ulong ha = BattleStateHash.Compute(a.World, null);
                ulong hb = BattleStateHash.Compute(b.World, null);
                ulong hc = BattleStateHash.Compute(c.World, null);
                if (ha != hb) mismatchAB++;
                if (firstDiff < 0 && ha != hc) firstDiff = (int)f;
                seen.Add(ha);
            }
            Check(mismatchAB == 0, $"两个相同世界 1200 帧逐帧哈希一致 (不一致 {mismatchAB} 帧)");
            Check(firstDiff >= 200 && firstDiff < 260, $"第 200 帧起改变 P1 输入，哈希在第 {firstDiff} 帧分叉 (预期 [200, 260)：之前一致，输入生效后分叉)");
            Check(seen.Count > 1100, $"哈希随状态变化 (1200 帧中 {seen.Count} 个不同值)");
        }

        Console.WriteLine("== 2. BattleStateHash：只读、对局状态参与、预热后零分配 ==");
        {
            var d = new Duel();
            for (uint f = 1; f <= 300; f++) d.Step(f);
            ulong h1 = BattleStateHash.Compute(d.World, null);
            ulong h2 = BattleStateHash.Compute(d.World, null);
            Check(h1 == h2, "重复计算结果相同 (不修改状态)");
            var match = new BattleMatch(3);
            ulong hm = BattleStateHash.Compute(d.World, match);
            match.Tick(d.P1, d.P2);
            Check(hm != h1 && BattleStateHash.Compute(d.World, match) != hm, "对局阶段帧参与哈希");
            d.P2.TakeDamage(FP.Parse("0.0000001"));
            Check(BattleStateHash.Compute(d.World, null) != h1, "血量最小精度的变化改变哈希 (定点数原始值)");
            long before = GC.GetAllocatedBytesForCurrentThread();
            ulong sink = 0;
            for (int i = 0; i < 1000; i++) sink ^= BattleStateHash.Compute(d.World, match);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(allocated == 0, $"1000 次计算托管分配 {allocated} bytes (预期 0)，sink={sink & 1}");
        }

        Console.WriteLine(_fail == 0 ? "全部通过" : $"失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }
}
