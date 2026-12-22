using System;
using kcp2k;
using KiHan.Network;
using KiHan.Network.Battle;
using UnityEngine;

/// <summary>
/// 联机战斗通道 (kcp2k)：直连战斗服的 kcp2k 监听端口 (1007 game_udp_addr，为空时回退为网关 IP + udp_port)。
/// 收发与封包由共享的 KcpBattleChannel 完成 (无头客户端用同一份代码)；这里只负责在主线程驱动：
/// Update 处理收包 (执行顺序靠前，保证 LockstepManager 本帧能用上新到的确认帧)，LateUpdate 刷新发送 (带上本帧产生的输入)。
/// 进房凭证 (conn_id / conn_key) 与逻辑身份在 2001 EnterRoomReq 中携带，不再有网关 UDP 头
/// </summary>
[DefaultExecutionOrder(-1000)]
public class KcpNetworkManager : UnitySingleton<KcpNetworkManager>, INetworkChannel
{
    private static bool _logBridged;

    private KcpBattleChannel _channel;

    public bool IsConnected => _channel != null && _channel.IsConnected;

    /// <summary>当前连接的战斗服地址 (host:port)</summary>
    public string RemoteAddress { get; private set; } = string.Empty;

    public KcpBattleChannel Channel => _channel;

    public event Action<ushort, ArraySegment<byte>> OnMessageReceived;

    /// <summary>与战斗服的连接断开 (超时 / 对端断开)：参数为原因；本端主动 Disconnect 不触发</summary>
    public event Action<string> OnDisconnected;

    public void Connect(string host, ushort port)
    {
        Disconnect();
        BridgeLogs();
        RemoteAddress = $"{host}:{port}";
        Debug.Log($"[KcpNetworkManager] 连接战斗服 {RemoteAddress} (kcp2k)");
        var channel = new KcpBattleChannel();
        channel.MessageReceived += HandleMessage;
        channel.Connected += () => Debug.Log($"[KcpNetworkManager] 已连接 {RemoteAddress}");
        channel.Disconnected += HandleDisconnected;
        _channel = channel;
        channel.Connect(host, port);
    }

    public void Send(ushort cmdId, ArraySegment<byte> payload)
    {
        _channel?.Send(cmdId, payload);
    }

    public void SendMsg(ushort cmdId, byte[] payload)
    {
        _channel?.Send(cmdId, new ArraySegment<byte>(payload ?? Array.Empty<byte>()));
    }

    private void Update()
    {
        _channel?.TickIncoming();
    }

    private void LateUpdate()
    {
        _channel?.TickOutgoing();
    }

    public void Disconnect()
    {
        KcpBattleChannel channel = _channel;
        if (channel == null) return;
        _channel = null;
        channel.MessageReceived -= HandleMessage;
        channel.Disconnected -= HandleDisconnected;
        channel.Disconnect();
    }

    private void HandleMessage(ushort cmdId, ArraySegment<byte> payload)
    {
        OnMessageReceived?.Invoke(cmdId, payload);
    }

    private void HandleDisconnected(string reason)
    {
        Debug.LogWarning($"[KcpNetworkManager] 与战斗服 {RemoteAddress} 断开: {reason}");
        _channel = null;
        OnDisconnected?.Invoke(reason);
    }

    private static void BridgeLogs()
    {
        if (_logBridged) return;
        _logBridged = true;
        Log.Info = _ => { };
        Log.Warning = Debug.LogWarning;
        Log.Error = Debug.LogError;
    }

    protected override void OnDestroy()
    {
        Disconnect();
        base.OnDestroy();
    }
}
