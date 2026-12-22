using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using TrueSync;
using KiHan.Asset;
using KiHan.Config;
using KiHan.DebugTools;
using KiHan.Logic;
using KiHan.Logic.AI;
using KiHan.Math;
using KiHan.Logic.Data;
using KiHan.Network;
using KiHan.Network.Battle;
using KiHan.View.Render;
using Managers;

public interface IBattleFactory
{
    void CreateBattle(uint roomId);
}

public class OfflineBattleFactory : IBattleFactory
{
    public void CreateBattle(uint roomId)
    {
        Debug.Log("[OfflineBattleFactory] 创建单机战斗...");
        // 本地服务器收到输入立即回送确认帧：不需要输入延迟
        LockstepManager.Instance.Init(VirtualNetworkManager.Instance, inputDelayFrames: 0);
        VirtualNetworkManager.Instance.Connect();
    }
}

public class OnlineBattleFactory : IBattleFactory
{
    public void CreateBattle(uint roomId)
    {
        Debug.Log("[OnlineBattleFactory] 创建联机战斗...");
        var gateway = GatewayManager.Instance;
        if (gateway != null && gateway.IsAuthed)
        {
            // 战斗服地址：匹配成功 (1007) 给出的 game_udp_addr，为空时回退为网关 IP + udp_port
            MatchGameNtf match = LobbyManager.Instance != null ? LobbyManager.Instance.LastMatch : null;
            BattleEndpoint.Resolve(match != null ? match.game_udp_addr : null, gateway.ServerIp, gateway.UdpPort, out string host, out ushort port, out string error);
            if (error != null) Debug.LogWarning($"[OnlineBattleFactory] {error}");

            // 进房上报的逻辑身份 (服务器加载的逻辑与数据不同则拒绝进房 -3005)
            BattleIdentity.DataHash = LogicDataHash.Resolve();

            KcpNetworkManager kcp = KcpNetworkManager.Instance;
            kcp.OnDisconnected -= LockstepManager.Instance.NotifyDisconnected;
            kcp.OnDisconnected += LockstepManager.Instance.NotifyDisconnected;
            kcp.Connect(host, port);
            LockstepManager.Instance.Init(kcp, LockstepManager.OnlineInputDelayFrames);
            // 握手完成前的可靠消息由通道排队，连上后发出
            LockstepManager.Instance.EnterRoom((int)roomId, gateway.ConnId, gateway.ConnKey);
        }
        else
        {
            Debug.LogError("[OnlineBattleFactory] 联机模式启动失败：尚未登录网关");
        }
    }
}

/// <summary>
/// 战斗模式
/// </summary>
public enum BattleMode
{
    /// <summary>单机训练场 (1v1，不分回合，训练面板)</summary>
    Training,
    /// <summary>单机人机对战 (3v3 车轮战，P2 由人机控制)</summary>
    VsAI,
    /// <summary>联机对战 (3v3 车轮战，阵容由服务器交换)</summary>
    Online,
}

/// <summary>
/// 战斗生命周期与网络帧驱动中心 (表现层)：
/// 开局 (GameStartNtf) 同步加载地图、构建对局会话 (BattleSession，全部逻辑) 与视图，保证第一个逻辑帧到达前世界已就绪；
/// 每个逻辑帧交给 BattleSession.Tick，再按其给出的事件处理表现 (换人后视图对齐、训练场瞬移、联机上报结果)，随后由 SceneManager 推进表现层。
/// 3v3 (人机 / 联机)：会话在加载时预建双方阵容全部角色，换人由会话在 Tick 之后执行 (双端一致)；这里通过 IBattleSessionView 预载特效、创建 / 销毁视图
/// </summary>
public class BattleManager : UnitySingleton<BattleManager>, IBattleSessionView
{
    private const int DefaultCharacterId = BattleSession.DefaultCharacterId; // 鸣人

    // 槽位 (即 RoomFrame.InputFrames 的 gameId)；出生点见 BattleSession
    private const int P1Slot = BattleSession.P1Slot;
    private const int P2Slot = BattleSession.P2Slot;

    public uint roomId = 1;

    public BattleMode Mode { get; private set; }

    public bool IsOnline => Mode == BattleMode.Online;

    /// <summary>
    /// 当前对局会话 (全部战斗逻辑；未开局 / 已退出为 null)
    /// </summary>
    public BattleSession Session { get; private set; }

    public BattleWorld World => Session?.World;

    /// <summary>
    /// 3v3 对局 (训练场为 null)
    /// </summary>
    public BattleMatch Match => Session?.Match;

    /// <summary>
    /// 双方阵容 (按出战顺序；训练场各一个)
    /// </summary>
    public PlayerLoadout[] P1Lineup { get; private set; } = Array.Empty<PlayerLoadout>();
    public PlayerLoadout[] P2Lineup { get; private set; } = Array.Empty<PlayerLoadout>();

    /// <summary>
    /// 双方当前出战角色
    /// </summary>
    public CharacterObj P1 => Session?.P1;
    public CharacterObj P2 => Session?.P2;

    /// <summary>
    /// 出战角色变化次数 (换人后加 1；界面据此重新绑定角色状态与按键)
    /// </summary>
    public int RosterVersion { get; private set; }

    /// <summary>
    /// 本机玩家的输入槽位 (单机为 P1)
    /// </summary>
    public int LocalSlot { get; private set; } = P1Slot;

    /// <summary>
    /// 本机玩家控制的角色 (UI 读取技能 CD 与查克拉)
    /// </summary>
    public CharacterObj LocalCharacter { get; private set; }

    /// <summary>
    /// 单机训练场 (其他模式为 null)：训练面板的开关与对敌人 (P2) 的操控
    /// </summary>
    public TrainingSession Training => Session?.Training;

    private PlayerLoadout _p1Loadout = new PlayerLoadout { characterId = DefaultCharacterId };
    private PlayerLoadout _p2Loadout = new PlayerLoadout { characterId = DefaultCharacterId };
    private HpMode _hpMode;
    private IBotBrain _bot;

    /// <summary>
    /// 回放录制 (3v3，调试配置 recordReplay 或命令行 -recordReplay 开启)；退出战斗时保存
    /// </summary>
    private BattleReplayRecorder _recorder;

    /// <summary>
    /// 回放保存目录：编辑器为工程根目录下的 Replays，打包后为 persistentDataPath/Replays
    /// </summary>
    public static string ReplayDirectory => Application.isEditor
        ? Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Replays")
        : Path.Combine(Application.persistentDataPath, "Replays");

    /// <summary>
    /// 开局地图 (训练场换人重开时沿用当前地图)；为 null 时用地图注册表的默认地图
    /// </summary>
    private MapConfig _startMap;

    /// <summary>
    /// 单机训练场：调试配置开启时使用其中的出战配置与无限血
    /// </summary>
    public void EnterTraining()
    {
        Mode = BattleMode.Training;
        roomId = 1;
        _p1Loadout = new PlayerLoadout { characterId = DefaultCharacterId };
        _p2Loadout = new PlayerLoadout { characterId = DefaultCharacterId };
        _hpMode = HpMode.Normal;
        DebugConfig dbgConfig = AssetManager.Instance.Load<DebugConfig>(DebugConfig.DefaultPath);
        if (dbgConfig != null)
        {
            // 无限血只用于单机：联机双方配置不同会导致不同步
            if (dbgConfig.infiniteHp) _hpMode = HpMode.Refill;
            if (dbgConfig.isBattleDebug)
            {
                _p1Loadout = dbgConfig.player1;
                _p2Loadout = dbgConfig.player2;
            }
        }

        _startMap = null;
        StartBattle();
    }

    /// <summary>
    /// 单机人机对战 (3v3)：P2 阵容由调用方给出 (人机随机)
    /// </summary>
    public void EnterVsAI(PlayerLoadout[] p1Lineup, PlayerLoadout[] p2Lineup)
    {
        Mode = BattleMode.VsAI;
        roomId = 1;
        P1Lineup = p1Lineup;
        P2Lineup = p2Lineup;
        _hpMode = HpMode.Normal;
        _startMap = null;
        StartBattle();
    }

    /// <summary>
    /// 联机对战：进房 (EnterRoomRsp 后由选人界面提交阵容)，双方阵容由服务器广播 (LineupNtf)，开局 (GameStartNtf) 时加载
    /// </summary>
    public void EnterOnline(uint targetRoomId)
    {
        Mode = BattleMode.Online;
        roomId = targetRoomId;
        P1Lineup = Array.Empty<PlayerLoadout>();
        P2Lineup = Array.Empty<PlayerLoadout>();
        _hpMode = HpMode.Normal;
        _startMap = null;
        StartBattle();
    }

    /// <summary>
    /// 训练场换人 / 换秘卷 (GameFlow.RestartTraining 在 Loading 中执行)：清理当前战斗后换掉该槽位的角色与秘卷重开单机战斗，
    /// 地图、另一方配置与血量模式保持；训练面板的开关回到默认
    /// </summary>
    public IEnumerator RestartTrainingRoutine(int slot, int characterId, string secret)
    {
        // 出战配置可能直接引用调试配置资源：换人时复制一份，不改资源
        PlayerLoadout p1 = slot == P1Slot ? WithCharacterAndSecret(_p1Loadout, characterId, secret) : _p1Loadout;
        PlayerLoadout p2 = slot == P2Slot ? WithCharacterAndSecret(_p2Loadout, characterId, secret) : _p2Loadout;
        MapConfig map = MapManager.Instance.CurrentMap;
        HpMode hpMode = _hpMode;

        yield return CleanupRoutine();

        Mode = BattleMode.Training;
        _p1Loadout = p1;
        _p2Loadout = p2;
        _hpMode = hpMode;
        _startMap = map;
        StartBattle();
    }

    /// <summary>
    /// 该槽位当前佩戴的秘卷 ID (没有为 null)
    /// </summary>
    public string SecretOf(int slot)
    {
        PlayerLoadout loadout = slot == P2Slot ? _p2Loadout : _p1Loadout;
        return loadout != null ? loadout.secret : null;
    }

    /// <summary>
    /// 该槽位当前出战角色的出战配置 (训练场为该槽位配置；3v3 为阵容中当前出战者)
    /// </summary>
    public PlayerLoadout CurrentLoadout(int slot)
    {
        if (Match == null) return slot == P2Slot ? _p2Loadout : _p1Loadout;
        PlayerLoadout[] lineup = slot == P2Slot ? P2Lineup : P1Lineup;
        int index = slot == P2Slot ? Match.P2Index : Match.P1Index;
        return index >= 0 && index < lineup.Length ? lineup[index] : null;
    }

    /// <summary>
    /// 镜头回到画面中间再移向本机角色 (每回合开场，由界面在转场盖住画面时调用；只影响表现)
    /// </summary>
    public void FocusCameraFromCenter()
    {
        CameraControllor.Instance.ResetView();
        ActorView local = LocalCharacter != null ? ViewManager.Instance.GetView(LocalCharacter.EntityId) : null;
        if (local != null) CameraControllor.Instance.SetTarget(local, false);
    }

    private static PlayerLoadout WithCharacterAndSecret(PlayerLoadout loadout, int characterId, string secret)
    {
        return new PlayerLoadout { characterId = characterId, secret = secret, summons = loadout != null ? loadout.summons : null };
    }

    /// <summary>
    /// 绑定帧同步回调并创建战斗 (单机虚拟网络会同步派发开局消息，开局即 LoadBattle)
    /// </summary>
    private void StartBattle()
    {
        if (InputManager.Instance != null) InputManager.Instance.ClearVirtualInput();
        // 绑定帧同步回调 (须在连接网络前，单机虚拟网络会同步派发开局消息)
        LockstepManager.Instance.OnExecuteFrame = OnBattleTick;
        LockstepManager.Instance.StateHashSource = TryGetStateHash;
        LockstepManager.Instance.OnGameStart -= OnGameStart;
        LockstepManager.Instance.OnGameStart += OnGameStart;

        IBattleFactory factory = IsOnline ? new OnlineBattleFactory() : (IBattleFactory)new OfflineBattleFactory();
        factory.CreateBattle(roomId);
    }

    public void OnGameStart()
    {
        Debug.Log("[BattleManager] 收到游戏开始信号，构建战斗...");
        LoadBattle();
    }

    private void LoadBattle()
    {
        if (IsOnline) ApplyOnlineLineups();

        MapManager.Instance.LoadMap(_startMap != null ? _startMap : MapRegistry.Default);
        LocalSlot = IsOnline ? LockstepManager.Instance.MyGameId : P1Slot;
        SceneManager.Instance.InitWorld(LocalSlot);

        _bot = null;
        // 构建会话时同步回调 IBattleSessionView：预载特效、创建出战角色视图
        if (Mode != BattleMode.Training)
        {
            Session = BattleSession.CreateMatch(MapManager.Instance.CurrentMapLogic, P1Lineup, P2Lineup, _hpMode, this);
            if (Mode == BattleMode.VsAI) _bot = MeleeBotBrain.Create();
        }
        else
        {
            Session = BattleSession.CreateTraining(MapManager.Instance.CurrentMapLogic, _p1Loadout, _p2Loadout, _hpMode, this);
        }
        _p1Loadout = Session.P1Loadout;
        _p2Loadout = Session.P2Loadout;

        LocalCharacter = Session.FighterOf(LocalSlot);
        ActorView local = LocalCharacter != null ? ViewManager.Instance.GetView(LocalCharacter.EntityId) : null;
        if (local != null) CameraControllor.Instance.SetTarget(local, true);
        RosterVersion++;

        // 生成物实例与视图、动作事件特效全部在加载阶段预建 (局内不再 Load / 新建实例)
        SceneManager.Instance.PrewarmSpawnViews(Session.SpawnPool.Instances);

        BeginReplayRecording();

        PlayerLoadout localLoadout = LocalSlot == P2Slot ? _p2Loadout : _p1Loadout;
        GameFlow.Instance.OnBattleLoaded(new KiHan.UI.BattleHudArgs { Mode = Mode, P1 = P1, P2 = P2, Local = LocalCharacter, LocalLoadout = localLoadout, Training = Training });
    }

    /// <summary>
    /// 3v3 开始录制回放 (阵容 + 全部确认帧 + 每帧状态哈希)：调试配置 recordReplay 或命令行 -recordReplay 开启
    /// </summary>
    private void BeginReplayRecording()
    {
        _recorder = null;
        if (Mode == BattleMode.Training || !ReplayRecordingEnabled()) return;
        uint p1Uid = 0, p2Uid = 0;
        if (IsOnline)
        {
            PlayerInfo me = LobbyManager.Instance != null ? LobbyManager.Instance.MyPlayerInfo : null;
            uint uid = me != null ? me.uid : 0;
            if (LocalSlot == P2Slot) p2Uid = uid;
            else p1Uid = uid;
        }
        string dataHash = IsOnline ? BattleIdentity.DataHash : LogicDataHash.Resolve();
        _recorder = BattleReplayRecorder.Begin(ReplaySource.UnityClient, (int)roomId, dataHash, P1Lineup, P2Lineup, p1Uid, p2Uid,
            $"unity {Application.version} {Mode} local_slot {LocalSlot}");
        Debug.Log($"[BattleManager] 开始录制回放 ({Mode}，data_hash {dataHash})");
    }

    private static bool ReplayRecordingEnabled()
    {
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-recordReplay") >= 0) return true;
        DebugConfig dbg = AssetManager.Instance.Load<DebugConfig>(DebugConfig.DefaultPath);
        return dbg != null && dbg.recordReplay;
    }

    private void SaveReplay()
    {
        BattleReplayRecorder recorder = _recorder;
        _recorder = null;
        if (recorder == null) return;
        if (!recorder.IsValid)
        {
            Debug.LogWarning($"[BattleManager] 回放录制无效，未保存: {recorder.InvalidReason}");
            return;
        }
        try
        {
            string path = recorder.Save(ReplayDirectory, DateTime.Now);
            if (path != null) Debug.Log($"[BattleManager] 回放已保存: {path} ({recorder.Replay.FrameCount} 帧，胜者 {recorder.Replay.WinnerGameId})");
        }
        catch (Exception e)
        {
            Debug.LogError($"[BattleManager] 保存回放失败: {e.Message}");
        }
    }

    /// <summary>
    /// 联机阵容 (LineupNtf)：game_id 1 / 2 对应 P1 / P2；缺失时用默认角色补齐并报错
    /// </summary>
    public void ApplyOnlineLineups()
    {
        P1Lineup = ToLoadouts(P1Slot);
        P2Lineup = ToLoadouts(P2Slot);
    }

    private static PlayerLoadout[] ToLoadouts(int gameId)
    {
        if (!LockstepManager.Instance.Lineups.TryGetValue(gameId, out List<LineupMember> members) || members.Count == 0)
        {
            Debug.LogError($"[BattleManager] 没有收到 {gameId}P 的阵容 (LineupNtf)，使用默认角色");
            return new[] { new PlayerLoadout { characterId = DefaultCharacterId } };
        }
        var result = new PlayerLoadout[members.Count];
        for (int i = 0; i < members.Count; i++) result[i] = new PlayerLoadout { characterId = members[i].character_id, secret = members[i].secret ?? string.Empty };
        return result;
    }

    void IBattleSessionView.OnTemplatePrewarmed(CharacterTemplate template)
    {
        SceneManager.Instance.PreloadActionEffects(template);
    }

    void IBattleSessionView.OnFighterSpawned(CharacterObj fighter)
    {
        SceneManager.Instance.SpawnView(fighter);
    }

    void IBattleSessionView.OnFighterRemoved(CharacterObj fighter)
    {
        ActorView oldView = ViewManager.Instance.Unregister(fighter.EntityId);
        if (oldView != null)
        {
            oldView.Release();
            Destroy(oldView.gameObject);
        }
        Destroy(fighter.gameObject);
    }

    /// <summary>
    /// 人机 / 训练场敌人的本帧输入 (虚拟网络打包 P2 输入帧时调用)
    /// </summary>
    public void FillBotInput(uint frameId, InputFrame frame)
    {
        if (Training != null)
        {
            Training.FillDummyInput(frameId, frame);
            return;
        }
        CharacterObj p1 = P1, p2 = P2;
        if (_bot == null || p2 == null || p1 == null) return;
        _bot.Think(p2, p1, frameId, frame);
    }

    /// <summary>
    /// 第 frameId 帧执行后的状态哈希 (联机每 30 帧上报，服务器校验用)；本帧没有推进会话 (未就绪 / 跳过) 时不上报
    /// </summary>
    private bool TryGetStateHash(uint frameId, out ulong hash)
    {
        if (Session == null || Session.World.FrameId != frameId)
        {
            hash = 0;
            return false;
        }
        hash = Session.ComputeStateHash();
        return true;
    }

    public void OnBattleTick(RoomFrame frame)
    {
        if (!GameFlow.Instance.IsGameRunning || Session == null) return;

        BattleTickEvents events = Session.Tick(frame);
        if (_recorder != null && _recorder.Recording)
        {
            _recorder.Record(frame, Session.ComputeStateHash());
            if ((events & BattleTickEvents.MatchFinished) != 0) _recorder.Finish(Session.WinnerSlot, Session.HpOf(P1Slot), Session.HpOf(P2Slot), frame.FrameId);
        }
        if ((events & BattleTickEvents.FightersSwapped) != 0) OnFightersSwapped();
        if ((events & BattleTickEvents.MatchFinished) != 0 && IsOnline)
        {
            LockstepManager.Instance.ReportGameOver(Session.WinnerSlot, Session.HpOf(P1Slot), Session.HpOf(P2Slot));
        }
        SceneManager.Instance.OnLogicTick(World);

        // 训练场瞬移：敌人视图直接对齐到新位置，不从旧位置插值滑过去
        if ((events & BattleTickEvents.TrainingTeleported) != 0) ViewManager.Instance.GetView(P2.EntityId)?.SnapToLogic();
    }

    /// <summary>
    /// 换人之后 (会话已替换出战角色并创建视图)：更新本机角色与界面，留场角色的视图直接对齐到出生点，不从旧位置滑过去
    /// </summary>
    private void OnFightersSwapped()
    {
        _p1Loadout = Session.P1Loadout;
        _p2Loadout = Session.P2Loadout;
        LocalCharacter = LocalSlot == P2Slot ? P2 : P1;
        _bot?.Reset();
        RosterVersion++;

        foreach (CharacterObj fighter in new[] { P1, P2 })
        {
            if (fighter != null) ViewManager.Instance.GetView(fighter.EntityId)?.SnapToLogic();
        }
    }

    /// <summary>
    /// 清理战斗 (GameFlow.ExitBattle 在 Loading 中执行)：停止帧同步与网络，销毁角色、场景视图、地图与特效
    /// </summary>
    public IEnumerator CleanupRoutine()
    {
        Debug.Log("[BattleManager] 正在清理战斗资源...");
        GameFlow.Instance.SetGameRunning(false);
        LockstepManager.Instance.OnExecuteFrame = null;
        LockstepManager.Instance.StateHashSource = null;
        LockstepManager.Instance.StopGame();

        if (InputManager.Instance != null) InputManager.Instance.ClearVirtualInput();
        if (VirtualNetworkManager.Instance != null) VirtualNetworkManager.Instance.Stop();
        if (KcpNetworkManager.Instance != null)
        {
            KcpNetworkManager.Instance.Disconnect();
        }

        SaveReplay();
        BattleSession session = Session;
        Session = null;
        LocalCharacter = null;
        _bot = null;
        CameraControllor.Instance.ResetView();
        SceneManager.Instance.Clear();
        if (session != null)
        {
            foreach (CharacterObj character in session.Fighters)
            {
                if (character != null) Destroy(character.gameObject);
            }
            session.Dispose();
        }
        CharacterFactory.ClearTemplates();

        MapManager.Instance.ClearMap();
        EffectManager.Instance.Clear();
        ResManager.Instance.Clear();

        yield return new WaitForSecondsRealtime(0.3f);
    }
}
