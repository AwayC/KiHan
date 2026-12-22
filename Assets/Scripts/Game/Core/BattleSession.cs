using System;
using System.Collections.Generic;
using KiHan.Config;
using KiHan.Logic.AI;
using KiHan.Math;
using TrueSync;
using UnityEngine;

namespace KiHan.Logic
{
    /// <summary>
    /// 对局会话的表现层回调 (BattleManager 实现；无头客户端与服务器校验器不需要，传 null)。
    /// 回调在逻辑流程中的固定位置同步调用，只能做表现 (加载特效、创建 / 销毁视图)，不能修改逻辑状态
    /// </summary>
    public interface IBattleSessionView
    {
        /// <summary>某角色的模板首次预建 (生成物实例已预建、Buff 已登记)：预载动作 / Buff 特效</summary>
        void OnTemplatePrewarmed(CharacterTemplate template);

        /// <summary>出战角色已加入世界并完成预建：创建视图</summary>
        void OnFighterSpawned(CharacterObj fighter);

        /// <summary>出战角色被换下并已移出世界：销毁视图与对象</summary>
        void OnFighterRemoved(CharacterObj fighter);
    }

    /// <summary>
    /// 一个逻辑帧内发生的、表现层需要处理的事件
    /// </summary>
    [Flags]
    public enum BattleTickEvents
    {
        None = 0,
        /// <summary>训练场瞬移：敌人视图直接对齐新位置</summary>
        TrainingTeleported = 1,
        /// <summary>3v3 换人：负者换成阵容中的下一个，留场者回到出生点</summary>
        FightersSwapped = 2,
        /// <summary>对局刚结束 (只在结束的那一帧给出一次)，结果见 WinnerSlot</summary>
        MatchFinished = 4,
    }

    /// <summary>
    /// 对局会话：一局战斗的全部逻辑 (纯 C#，Unity 客户端、无头客户端、服务器校验器共用)。
    /// - 开局：建 BattleWorld 与生成物池，登记秘卷 Buff；3v3 预建双方阵容全部角色 (生成物实例、角色 Buff)，按槽位生成 P1 / P2
    ///   (EntityId = 阵营 = 输入槽位 = game_id)
    /// - 每帧：World.InputLocked = Match.InputLocked → (训练场 BeforeTick) → World.Tick → (训练场 AfterTick) → Match.Tick → 换人 → 结束判定
    /// - 换人：清掉全部生成物；负者 (平局双方) 换成阵容中的下一个并继承查克拉，留场者回到出生点
    /// 同一阵容与同一组确认帧在任何一端得到相同的逐帧状态 (ComputeStateHash 比对)
    /// </summary>
    public sealed class BattleSession
    {
        public const int P1Slot = 1;
        public const int P2Slot = 2;

        /// <summary>未接入的角色 ID 改用的默认角色 (鸣人)</summary>
        public const int DefaultCharacterId = 90001;

        public static readonly FPVector3 P1Spawn = new FPVector3(FP.Parse("-2"), FP.Zero, FP.Zero);
        public static readonly FPVector3 P2Spawn = new FPVector3(FP.Parse("2"), FP.Zero, FP.Zero);

        private readonly IBattleSessionView _view;
        private readonly HpMode _hpMode;
        private readonly List<CharacterObj> _fighters = new List<CharacterObj>();

        public BattleWorld World { get; }

        /// <summary>生成物实例池 (表现层据此预建视图)</summary>
        public SpawnPool SpawnPool { get; }

        /// <summary>3v3 对局阶段机 (训练场为 null)</summary>
        public BattleMatch Match { get; private set; }

        /// <summary>单机训练场 (只在训练场存在)</summary>
        public TrainingSession Training { get; private set; }

        public PlayerLoadout[] P1Lineup { get; private set; } = Array.Empty<PlayerLoadout>();
        public PlayerLoadout[] P2Lineup { get; private set; } = Array.Empty<PlayerLoadout>();

        /// <summary>当前出战者的出战配置</summary>
        public PlayerLoadout P1Loadout { get; private set; }
        public PlayerLoadout P2Loadout { get; private set; }

        public CharacterObj P1 { get; private set; }
        public CharacterObj P2 { get; private set; }

        /// <summary>本局生成过、尚未换下的出战角色 (退出战斗时由表现层销毁)</summary>
        public IReadOnlyList<CharacterObj> Fighters => _fighters;

        /// <summary>对局已结束 (3v3 阶段机进入 Finished)</summary>
        public bool Finished { get; private set; }

        /// <summary>胜者槽位：1 / 2，平局 0 (Finished 后有效)</summary>
        public int WinnerSlot { get; private set; }

        private BattleSession(MapLogic map, HpMode hpMode, IBattleSessionView view)
        {
            _hpMode = hpMode;
            _view = view;
            World = new BattleWorld(map);
            SpawnPool = new SpawnPool();
            World.Spawner = SpawnPool;
            // 秘卷的 Buff 与角色无关，开局全部登记 (角色的 Buff 在预建角色时登记)
            var scrollBuffs = new List<BuffInfo>();
            SecretScrollRegistry.CollectBuffs(scrollBuffs);
            foreach (BuffInfo buff in scrollBuffs) World.BuffTable[buff.id] = buff;
        }

        /// <summary>
        /// 3v3 车轮战 (人机对战 / 联机)：双方阵容全部角色的模板与生成物在开局预建 (换人时不再加载)，各自第一人出战。
        /// 阵容不能为空；回合数按较短的阵容计
        /// </summary>
        public static BattleSession CreateMatch(MapLogic map, PlayerLoadout[] p1Lineup, PlayerLoadout[] p2Lineup, HpMode hpMode, IBattleSessionView view = null)
        {
            if (p1Lineup == null || p1Lineup.Length == 0 || p2Lineup == null || p2Lineup.Length == 0)
            {
                throw new ArgumentException("[BattleSession] 双方阵容都不能为空");
            }
            var session = new BattleSession(map, hpMode, view);
            session.P1Lineup = p1Lineup;
            session.P2Lineup = p2Lineup;
            foreach (PlayerLoadout loadout in p1Lineup) session.Prewarm(loadout.characterId);
            foreach (PlayerLoadout loadout in p2Lineup) session.Prewarm(loadout.characterId);
            session.Match = new BattleMatch(System.Math.Min(p1Lineup.Length, p2Lineup.Length));
            session.SpawnFighters(p1Lineup[0], p2Lineup[0]);
            return session;
        }

        /// <summary>
        /// 单机训练场：1v1，不分回合；敌人由训练场面板与人机操控
        /// </summary>
        public static BattleSession CreateTraining(MapLogic map, PlayerLoadout p1, PlayerLoadout p2, HpMode hpMode, IBattleSessionView view = null)
        {
            var session = new BattleSession(map, hpMode, view);
            session.SpawnFighters(p1, p2);
            if (session.P1 != null && session.P2 != null)
            {
                session.Training = new TrainingSession(session.P1, session.P2, hpMode, MeleeBotBrain.Create());
            }
            return session;
        }

        /// <summary>
        /// 执行一个确认帧
        /// </summary>
        public BattleTickEvents Tick(RoomFrame frame)
        {
            BattleTickEvents events = BattleTickEvents.None;
            if (Match != null) World.InputLocked = Match.InputLocked;
            if (Training != null && Training.BeforeTick()) events |= BattleTickEvents.TrainingTeleported;
            World.Tick(frame);
            Training?.AfterTick(World);
            if (Match != null) events |= TickMatch();
            return events;
        }

        /// <summary>
        /// 逻辑状态哈希 (FNV-1a 64，见 BattleStateHash)：联机双端与服务器逐帧比对
        /// </summary>
        public ulong ComputeStateHash()
        {
            return BattleStateHash.Compute(World, Match);
        }

        /// <summary>该槽位当前出战的角色</summary>
        public CharacterObj FighterOf(int slot)
        {
            return slot == P2Slot ? P2 : P1;
        }

        /// <summary>该槽位当前出战者的剩余血量 (取整；没有角色为 0)</summary>
        public int HpOf(int slot)
        {
            CharacterObj fighter = FighterOf(slot);
            return fighter != null ? (int)fighter.Hp : 0;
        }

        /// <summary>
        /// 退出战斗：销毁全部生成物实例 (出战角色由表现层按 Fighters 销毁)
        /// </summary>
        public void Dispose()
        {
            SpawnPool.Dispose();
        }

        private BattleTickEvents TickMatch()
        {
            BattleTickEvents events = BattleTickEvents.None;
            Match.Tick(P1, P2);
            if (Match.TakeSwap(out bool swapP1, out bool swapP2))
            {
                SwapFighters(swapP1, swapP2);
                events |= BattleTickEvents.FightersSwapped;
            }
            if (Match.Phase == MatchPhase.Finished && !Finished)
            {
                Finished = true;
                WinnerSlot = Match.Result == MatchResult.P1Win ? P1Slot : Match.Result == MatchResult.P2Win ? P2Slot : 0;
                events |= BattleTickEvents.MatchFinished;
            }
            return events;
        }

        private void SpawnFighters(PlayerLoadout p1, PlayerLoadout p2)
        {
            P1Loadout = p1;
            P2Loadout = p2;
            P1 = SpawnFighter(p1, P1Slot, P1Spawn, facingLeft: false);
            P2 = SpawnFighter(p2, P2Slot, P2Spawn, facingLeft: true);
        }

        /// <summary>
        /// 同一角色的生成物实例与 Buff 配置只预建一次
        /// </summary>
        private void Prewarm(int characterId)
        {
            if (!CharacterFactory.IsKnown(characterId)) characterId = DefaultCharacterId;
            if (!SpawnPool.Prewarm(characterId)) return;
            CharacterTemplate template = CharacterFactory.GetTemplate(characterId);
            foreach (BuffInfo buff in template.Buffs.Values) World.BuffTable[buff.id] = buff;
            _view?.OnTemplatePrewarmed(template);
        }

        /// <summary>
        /// 玩家的 EntityId / 阵营 / 输入槽位均取槽位号，保证双端一致
        /// </summary>
        private CharacterObj SpawnFighter(PlayerLoadout loadout, int slot, FPVector3 position, bool facingLeft)
        {
            int characterId = loadout.characterId;
            if (!CharacterFactory.IsKnown(characterId))
            {
                Debug.LogWarning($"[BattleSession] 角色 {characterId} 尚未接入新框架，改用默认角色 {DefaultCharacterId}");
                characterId = DefaultCharacterId;
            }

            CharacterObj character = CharacterFactory.Create(characterId, slot, slot, slot, position, facingLeft, loadout.secret);
            if (character == null) return null;
            character.hpMode = _hpMode;

            World.AddCharacter(character);
            _fighters.Add(character);
            Prewarm(character.CharacterId);
            _view?.OnFighterSpawned(character);
            return character;
        }

        /// <summary>
        /// 回合换人 (对局换人帧，Tick 之后执行)：清掉全部生成物；负者 (平局双方) 换成阵容中的下一个 (继承其剩余查克拉)，胜者回到出生点并保留状态
        /// </summary>
        private void SwapFighters(bool swapP1, bool swapP2)
        {
            World.ClearSpawns();
            if (swapP1) P1 = ReplaceFighter(P1, P1Lineup[Match.P1Index], P1Slot, P1Spawn, false);
            else P1?.ResetForRound(P1Spawn, false);
            if (swapP2) P2 = ReplaceFighter(P2, P2Lineup[Match.P2Index], P2Slot, P2Spawn, true);
            else P2?.ResetForRound(P2Spawn, true);

            P1Loadout = P1Lineup[Match.P1Index];
            P2Loadout = P2Lineup[Match.P2Index];
        }

        private CharacterObj ReplaceFighter(CharacterObj old, PlayerLoadout next, int slot, FPVector3 position, bool facingLeft)
        {
            int chakra = -1;
            if (old != null)
            {
                if (old.Skills != null) chakra = old.Skills.Chakra;
                World.RemoveCharacter(old);
                _fighters.Remove(old);
                _view?.OnFighterRemoved(old);
            }
            CharacterObj fighter = SpawnFighter(next, slot, position, facingLeft);
            // 查克拉随阵容继承 (新角色查克拉上限不同时按其上限截断)
            if (fighter != null && fighter.Skills != null && chakra >= 0) fighter.Skills.SetChakra(chakra);
            return fighter;
        }
    }
}
