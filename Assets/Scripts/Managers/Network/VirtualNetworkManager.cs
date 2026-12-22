using UnityEngine;
using System;
using System.Collections;
using KiHan.Logic;
using KiHan.Network;
using KiHan.Network.Battle;

/// <summary>
/// 虚拟网络层 (单机 / 训练场的本地服务器)，说与联机相同的战斗协议：
/// - 进房 (2001) 后延时下发开局 (2003)
/// - 收到本机输入包 (2004) 立即为其中的新帧合成确认帧，以 2005 回送 (同步回调，与联机走同一条接收路径，inputAck 同时确认输入)：
///   玩家 1 = 本机输入，玩家 2 = 训练场敌人 (面板按住的按键 + 人机) 或人机对战的人机
/// 节奏由客户端 LockstepManager 的定时器决定，本地服务器不计时；收发缓冲复用，局内不分配内存。
/// 其他消息 (2008 表情、2012 延迟测量、2014 状态哈希等) 忽略
/// </summary>
public class VirtualNetworkManager : UnitySingleton<VirtualNetworkManager>, INetworkChannel
{
    private const byte LocalSlot = 1;
    private const byte DummySlot = 2;
    private const int PlayerCount = 2;

    private bool _isRunning;
    private uint _lastFrame;
    private readonly InputPacket _input = new InputPacket();
    private readonly FramePacket _frames = new FramePacket();
    private readonly InputFrame _dummy = new InputFrame();
    private readonly byte[] _buffer = new byte[FramePacket.SizeOf(InputPacket.MaxCount, PlayerCount)];

    public event Action<ushort, ArraySegment<byte>> OnMessageReceived;

    public bool IsConnected => _isRunning;

    public void Connect()
    {
        Debug.Log("[Net] Virtual Mode: Simulating Connection...");
        _isRunning = true;
        _lastFrame = 0;

        // 模拟 EnterRoomRsp (2001)
        EnterRoomRsp rsp = new EnterRoomRsp
        {
            err_code = 0,
            my_game_id = LocalSlot,
            snapshot = new RoomSnapshot { room_id = 999, player_list_json = "{}" }
        };
        Deliver(BattleCmd.EnterRoom, rsp.Serialize());

        StartCoroutine(StartGameLater());
    }

    public void SendMsg(ushort cmdId, byte[] data)
    {
        Send(cmdId, new ArraySegment<byte>(data ?? Array.Empty<byte>()));
    }

    public void Send(ushort cmdId, ArraySegment<byte> payload)
    {
        if (!_isRunning || cmdId != BattleCmd.Input) return;
        if (!_input.TryRead(payload.Array, payload.Offset, payload.Count)) return;
        // 只确认紧接在已确认帧之后的新输入 (本地回环不丢包，正常情况每包恰好 1 个新帧)
        if (_input.FirstFrame > _lastFrame + 1 || _input.LastFrame <= _lastFrame) return;

        uint first = _lastFrame + 1;
        int count = (int)(_input.LastFrame - _lastFrame);
        _frames.InputAck = _input.LastFrame;
        _frames.FirstFrame = first;
        _frames.Count = count;
        _frames.PlayerCount = PlayerCount;
        for (int i = 0; i < count; i++)
        {
            uint frameId = first + (uint)i;
            int src = (int)(frameId - _input.FirstFrame);
            int at = i * PlayerCount * 2;
            _frames.Inputs[at] = _input.Joysticks[src];
            _frames.Inputs[at + 1] = (byte)_input.Buttons[src];

            // 玩家 2：训练场敌人 (面板按住的按键 + 人机) 或人机对战的人机
            InputFrame dummy = _dummy;
            dummy.FrameId = frameId;
            dummy.JoyStickDir = JoystickDir.None;
            dummy.Buttons = ButtonMask.None;
            BattleManager.Instance.FillBotInput(frameId, dummy);
            _frames.Inputs[at + 2] = dummy.JoyStickDir;
            _frames.Inputs[at + 3] = (byte)dummy.Buttons;
        }
        _lastFrame = _input.LastFrame;

        int size = _frames.Write(_buffer, 0);
        OnMessageReceived?.Invoke(BattleCmd.Frames, new ArraySegment<byte>(_buffer, 0, size));
    }

    public void Stop()
    {
        _isRunning = false;
        StopAllCoroutines();
    }

    private IEnumerator StartGameLater()
    {
        yield return new WaitForSeconds(0.5f);

        // 模拟 GameStartNtf (2003)：LockstepManager 不解析其内容，只触发 StartGame
        _lastFrame = 0;
        Deliver(BattleCmd.GameStart, Array.Empty<byte>());
    }

    private void Deliver(ushort cmdId, byte[] payload)
    {
        OnMessageReceived?.Invoke(cmdId, new ArraySegment<byte>(payload));
    }
}
