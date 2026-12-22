using System;
using System.Collections.Generic;
using KiHan.Config;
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

    enum InputMode { Bot, Random }

    /// <summary>每帧的双方输入：人机按 session 一侧的状态思考，随机输入为定种 LCG；同一份输入同时喂给两边</summary>
    sealed class InputDriver
    {
        private readonly InputMode _mode;
        private readonly IBotBrain _b1 = MeleeBotBrain.Create();
        private readonly IBotBrain _b2 = MeleeBotBrain.Create();
        private ulong _state;
        public readonly RoomFrame Frame = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };

        public InputDriver(InputMode mode, ulong seed)
        {
            _mode = mode;
            _state = seed * 6364136223846793005UL + 1442695040888963407UL;
        }

        private uint Next()
        {
            _state = _state * 6364136223846793005UL + 1442695040888963407UL;
            return (uint)(_state >> 33);
        }

        public void Fill(uint f, CharacterObj p1, CharacterObj p2)
        {
            Frame.FrameId = f;
            foreach (InputFrame input in Frame.InputFrames.Values) { input.FrameId = f; input.JoyStickDir = JoystickDir.None; input.Buttons = ButtonMask.None; }
            if (_mode == InputMode.Bot)
            {
                if (p1 != null && p2 != null)
                {
                    _b1.Think(p1, p2, f, Frame.InputFrames[1]);
                    _b2.Think(p2, p1, f, Frame.InputFrames[2]);
                }
                return;
            }
            foreach (InputFrame input in Frame.InputFrames.Values)
            {
                uint r = Next();
                input.JoyStickDir = (r & 15) < 8 ? (byte)(r & 7) : JoystickDir.None;
                input.Buttons = (r >> 4) % 6 == 0 ? (ButtonMask)(1 << (int)((r >> 8) % 7)) : ButtonMask.None;
            }
        }
    }

    const int MaxMatchFrames = 10 * 60 * 30;

    static void CompareMatch(string name, PlayerLoadout[] p1, PlayerLoadout[] p2, InputMode mode, ulong seed)
    {
        var reference = new ReferenceBattle(p1, p2, HpMode.Normal);
        var view = new RecordingView();
        BattleSession session = BattleSession.CreateMatch(new MapLogic(), p1, p2, HpMode.Normal, view);
        var driver = new InputDriver(mode, seed);
        int mismatch = -1, swaps = 0, finishedAt = -1, finishedEvents = 0;
        ulong last = 0;
        for (uint f = 1; f <= MaxMatchFrames && finishedAt < 0; f++)
        {
            driver.Fill(f, session.P1, session.P2);
            reference.OnBattleTick(driver.Frame);
            BattleTickEvents events = session.Tick(driver.Frame);
            if ((events & BattleTickEvents.FightersSwapped) != 0) swaps++;
            if ((events & BattleTickEvents.MatchFinished) != 0) { finishedEvents++; finishedAt = (int)f; }
            ulong hr = BattleStateHash.Compute(reference.World, reference.Match);
            last = session.ComputeStateHash();
            if (mismatch < 0 && hr != last) mismatch = (int)f;
        }
        // 结束后再跑 30 帧：不再重复给出结束事件
        for (uint f = (uint)finishedAt + 1; finishedAt > 0 && f <= (uint)finishedAt + 30; f++)
        {
            driver.Fill(f, session.P1, session.P2);
            reference.OnBattleTick(driver.Frame);
            if ((session.Tick(driver.Frame) & BattleTickEvents.MatchFinished) != 0) finishedEvents++;
            if (mismatch < 0 && BattleStateHash.Compute(reference.World, reference.Match) != session.ComputeStateHash()) mismatch = (int)f;
        }
        bool sameResult = session.Finished && reference.ReportedWinner == session.WinnerSlot
            && reference.ReportedHp1 == session.HpOf(BattleSession.P1Slot) && reference.ReportedHp2 == session.HpOf(BattleSession.P2Slot);
        Check(mismatch < 0 && sameResult && finishedEvents == 1 && swaps == session.Match.Round - 1,
            $"{name}: {finishedAt} 帧结束，回合 {session.Match.Round}，换人 {swaps} 次，胜者 {session.WinnerSlot} (基准 {reference.ReportedWinner})，" +
            $"血量 {session.HpOf(1)}/{session.HpOf(2)} (基准 {reference.ReportedHp1}/{reference.ReportedHp2})，首个不一致帧 {mismatch}，结束事件 {finishedEvents} 次，最终哈希 {last:x16}");
        // 每次换人移除 1~2 人 (平局双方都换)，每移除一人生成一人；模板按不同角色各预建一次
        Check(view.Spawned == view.Removed + 2 && view.Removed >= swaps && view.Removed <= swaps * 2 && view.Prewarmed == DistinctIds(p1, p2) && view.OrderOk,
            $"{name}: 表现回调 生成 {view.Spawned} / 移除 {view.Removed} / 模板预建 {view.Prewarmed} (不同角色 {DistinctIds(p1, p2)})，换人时先移除后生成: {view.OrderOk}");
    }

    static int DistinctIds(PlayerLoadout[] a, PlayerLoadout[] b)
    {
        var ids = new HashSet<int>();
        foreach (PlayerLoadout l in a) ids.Add(l.characterId);
        foreach (PlayerLoadout l in b) ids.Add(l.characterId);
        return ids.Count;
    }

    static void CompareTraining()
    {
        var p1 = new PlayerLoadout { characterId = DevRoster.Melee, secret = DevRoster.Scroll };
        var p2 = new PlayerLoadout { characterId = DevRoster.Ranged };
        var reference = new ReferenceBattle(p1, p2, HpMode.Refill);
        BattleSession session = BattleSession.CreateTraining(new MapLogic(), p1, p2, HpMode.Refill);
        IBotBrain brain1 = MeleeBotBrain.Create();
        var frameRef = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };
        var frameSes = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };
        reference.Training.AutoAttack = session.Training.AutoAttack = true;
        int mismatch = -1, teleports = 0, teleportMismatch = 0;
        for (uint f = 1; f <= 1200; f++)
        {
            if (f % 300 == 0) { reference.Training.RequestTeleportDummy(); session.Training.RequestTeleportDummy(); }
            frameRef.FrameId = frameSes.FrameId = f;
            foreach (var fr in new[] { frameRef, frameSes })
                foreach (InputFrame input in fr.InputFrames.Values) { input.FrameId = f; input.JoyStickDir = JoystickDir.None; input.Buttons = ButtonMask.None; }
            brain1.Think(session.P1, session.P2, f, frameSes.InputFrames[1]);
            frameRef.InputFrames[1].JoyStickDir = frameSes.InputFrames[1].JoyStickDir;
            frameRef.InputFrames[1].Buttons = frameSes.InputFrames[1].Buttons;
            reference.Training.FillDummyInput(f, frameRef.InputFrames[2]);
            session.Training.FillDummyInput(f, frameSes.InputFrames[2]);
            bool tr = reference.OnBattleTick(frameRef);
            bool ts = (session.Tick(frameSes) & BattleTickEvents.TrainingTeleported) != 0;
            if (ts) teleports++;
            if (tr != ts) teleportMismatch++;
            if (mismatch < 0 && BattleStateHash.Compute(reference.World, null) != session.ComputeStateHash()) mismatch = (int)f;
        }
        Check(mismatch < 0 && teleportMismatch == 0 && teleports == 4 && session.Match == null && !session.Finished,
            $"训练场 (无限血、自动攻击、每 300 帧瞬移) 1200 帧: 首个不一致帧 {mismatch}，瞬移 {teleports}/4 次 (与基准不一致 {teleportMismatch})");
    }

    /// <summary>记录表现回调的次数与顺序</summary>
    sealed class RecordingView : IBattleSessionView
    {
        public int Prewarmed, Spawned, Removed;
        public bool OrderOk = true;
        private bool _pendingSpawn;

        public void OnTemplatePrewarmed(CharacterTemplate template) => Prewarmed++;

        public void OnFighterSpawned(CharacterObj fighter)
        {
            Spawned++;
            _pendingSpawn = false;
        }

        public void OnFighterRemoved(CharacterObj fighter)
        {
            if (_pendingSpawn) OrderOk = false;
            Removed++;
            _pendingSpawn = true;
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

        Console.WriteLine("== 3. BattleSession 与抽取前的 BattleManager 逻辑 (ReferenceBattle) 逐帧一致 ==");
        {
            PlayerLoadout[] a = DevRoster.Lineup(DevRoster.Melee, DevRoster.Ranged, DevRoster.Heavy);
            PlayerLoadout[] b = DevRoster.Lineup(DevRoster.Heavy, DevRoster.Melee, DevRoster.Ranged);
            CompareMatch("3v3 人机对打", a, b, InputMode.Bot, 0);
            CompareMatch("3v3 定种随机输入 (seed 7)", a, b, InputMode.Random, 7);
            CompareMatch("3v3 定种随机输入 (seed 20261209)", b, a, InputMode.Random, 20261209);
            CompareMatch("2v3 人机对打 (回合数按较短阵容)", DevRoster.Lineup(DevRoster.Ranged, DevRoster.Heavy), a, InputMode.Bot, 0);
            CompareMatch("1v1 同角色镜像", DevRoster.Lineup(DevRoster.Melee), DevRoster.Lineup(DevRoster.Melee), InputMode.Bot, 0);
            CompareTraining();
        }

        Console.WriteLine(_fail == 0 ? "全部通过" : $"失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }
}
