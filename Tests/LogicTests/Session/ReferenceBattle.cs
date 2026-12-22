using System;
using System.Collections.Generic;
using KiHan.Config;
using KiHan.Logic;
using KiHan.Logic.AI;
using KiHan.Math;
using TrueSync;
using UnityEngine;

/// <summary>
/// 对照基准：基线 server-base-v1 中 BattleManager 的逻辑部分逐行转写 (LoadBattle / Prewarm / SpawnPlayer / OnBattleTick / TickMatch /
/// SwapFighters / ReplaceFighter)，只去掉表现层调用 (地图加载、视图、镜头、特效、HUD、网络上报改为记录)。
/// 用于证明 BattleSession 抽取前后同一阵容与同一组输入的逐帧状态完全一致。不要随 BattleSession 修改：它代表抽取前的行为
/// </summary>
sealed class ReferenceBattle
{
    private const int DefaultCharacterId = 90001;
    private const int P1Slot = 1;
    private const int P2Slot = 2;
    private static readonly FPVector3 P1Spawn = new FPVector3(FP.Parse("-2"), FP.Zero, FP.Zero);
    private static readonly FPVector3 P2Spawn = new FPVector3(FP.Parse("2"), FP.Zero, FP.Zero);

    public BattleWorld World { get; private set; }
    public BattleMatch Match { get; private set; }
    public PlayerLoadout[] P1Lineup { get; private set; } = Array.Empty<PlayerLoadout>();
    public PlayerLoadout[] P2Lineup { get; private set; } = Array.Empty<PlayerLoadout>();
    public CharacterObj P1 => _p1;
    public CharacterObj P2 => _p2;
    public TrainingSession Training { get; private set; }

    /// <summary>对局结束时上报的结果 (原为联机 ReportGameOver)；未结束为 -1</summary>
    public int ReportedWinner = -1;
    public int ReportedHp1;
    public int ReportedHp2;

    private readonly bool _training;
    private readonly List<CharacterObj> _characters = new List<CharacterObj>();
    private SpawnPool _spawnPool;
    private PlayerLoadout _p1Loadout = new PlayerLoadout { characterId = DefaultCharacterId };
    private PlayerLoadout _p2Loadout = new PlayerLoadout { characterId = DefaultCharacterId };
    private CharacterObj _p1;
    private CharacterObj _p2;
    private HpMode _hpMode;
    private bool _finishReported;

    /// <summary>3v3 (人机对战 / 联机)</summary>
    public ReferenceBattle(PlayerLoadout[] p1Lineup, PlayerLoadout[] p2Lineup, HpMode hpMode)
    {
        P1Lineup = p1Lineup;
        P2Lineup = p2Lineup;
        _hpMode = hpMode;
        LoadBattle();
    }

    /// <summary>单机训练场</summary>
    public ReferenceBattle(PlayerLoadout p1, PlayerLoadout p2, HpMode hpMode)
    {
        _training = true;
        _p1Loadout = p1;
        _p2Loadout = p2;
        _hpMode = hpMode;
        LoadBattle();
    }

    private void LoadBattle()
    {
        World = new BattleWorld(new MapLogic());
        _spawnPool = new SpawnPool();
        World.Spawner = _spawnPool;
        var scrollBuffs = new List<BuffInfo>();
        SecretScrollRegistry.CollectBuffs(scrollBuffs);
        foreach (BuffInfo buff in scrollBuffs) World.BuffTable[buff.id] = buff;

        Match = null;
        Training = null;
        _finishReported = false;
        if (!_training)
        {
            foreach (PlayerLoadout loadout in P1Lineup) Prewarm(loadout.characterId);
            foreach (PlayerLoadout loadout in P2Lineup) Prewarm(loadout.characterId);
            Match = new BattleMatch(Mathf.Min(P1Lineup.Length, P2Lineup.Length));
            _p1Loadout = P1Lineup[0];
            _p2Loadout = P2Lineup[0];
        }

        _p1 = SpawnPlayer(_p1Loadout, P1Slot, P1Spawn, facingLeft: false);
        _p2 = SpawnPlayer(_p2Loadout, P2Slot, P2Spawn, facingLeft: true);
        if (_training && _p1 != null && _p2 != null) Training = new TrainingSession(_p1, _p2, _hpMode, MeleeBotBrain.Create());
    }

    private void Prewarm(int characterId)
    {
        if (!CharacterFactory.IsKnown(characterId)) characterId = DefaultCharacterId;
        if (!_spawnPool.Prewarm(characterId)) return;
        CharacterTemplate template = CharacterFactory.GetTemplate(characterId);
        foreach (BuffInfo buff in template.Buffs.Values) World.BuffTable[buff.id] = buff;
    }

    private CharacterObj SpawnPlayer(PlayerLoadout loadout, int slot, FPVector3 position, bool facingLeft)
    {
        int characterId = loadout.characterId;
        if (!CharacterFactory.IsKnown(characterId)) characterId = DefaultCharacterId;

        CharacterObj character = CharacterFactory.Create(characterId, slot, slot, slot, position, facingLeft, loadout.secret);
        if (character == null) return null;
        character.hpMode = _hpMode;

        World.AddCharacter(character);
        _characters.Add(character);
        Prewarm(character.CharacterId);
        return character;
    }

    /// <summary>原 OnBattleTick (去掉 GameFlow.IsGameRunning 判断与视图同步)；返回训练场是否瞬移</summary>
    public bool OnBattleTick(RoomFrame frame)
    {
        if (Match != null) World.InputLocked = Match.InputLocked;
        bool teleported = Training != null && Training.BeforeTick();
        World.Tick(frame);
        Training?.AfterTick(World);
        if (Match != null) TickMatch();
        return teleported;
    }

    private void TickMatch()
    {
        Match.Tick(_p1, _p2);
        if (Match.TakeSwap(out bool swapP1, out bool swapP2)) SwapFighters(swapP1, swapP2);
        if (Match.Phase == MatchPhase.Finished && !_finishReported)
        {
            _finishReported = true;
            int winner = Match.Result == MatchResult.P1Win ? P1Slot : Match.Result == MatchResult.P2Win ? P2Slot : 0;
            ReportedWinner = winner;
            ReportedHp1 = HpOf(_p1);
            ReportedHp2 = HpOf(_p2);
        }
    }

    private static int HpOf(CharacterObj character) => character != null ? (int)character.Hp : 0;

    private void SwapFighters(bool swapP1, bool swapP2)
    {
        World.ClearSpawns();
        if (swapP1) _p1 = ReplaceFighter(_p1, P1Lineup[Match.P1Index], P1Slot, P1Spawn, false);
        else _p1?.ResetForRound(P1Spawn, false);
        if (swapP2) _p2 = ReplaceFighter(_p2, P2Lineup[Match.P2Index], P2Slot, P2Spawn, true);
        else _p2?.ResetForRound(P2Spawn, true);

        _p1Loadout = P1Lineup[Match.P1Index];
        _p2Loadout = P2Lineup[Match.P2Index];
    }

    private CharacterObj ReplaceFighter(CharacterObj old, PlayerLoadout next, int slot, FPVector3 position, bool facingLeft)
    {
        int chakra = -1;
        if (old != null)
        {
            if (old.Skills != null) chakra = old.Skills.Chakra;
            World.RemoveCharacter(old);
            _characters.Remove(old);
        }
        CharacterObj fighter = SpawnPlayer(next, slot, position, facingLeft);
        if (fighter != null && fighter.Skills != null && chakra >= 0) fighter.Skills.SetChakra(chakra);
        return fighter;
    }
}
