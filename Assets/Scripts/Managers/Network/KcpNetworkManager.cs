using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using kcp2k;
using KiHan.Network;
using KiHan.Network.Battle;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Log = kcp2k.Log;

/// <summary>
/// 联机战斗通道 (kcp2k)：直连战斗服的 kcp2k 监听端口 (1007 game_udp_addr，为空时回退为网关 IP + udp_port)。
/// 收发在独立后台网络线程 ("kcp-net") 中驱动：
/// - 底层用 Socket.Poll(1000us) 事件驱动收包，UDP 回包到达瞬间微秒级唤醒；
/// - 2012 Ping 发出瞬间与 2013 PingNtf 收到瞬间均以 Stopwatch.GetTimestamp() 高精度计时，消除主线程帧间隔与 Sleep 抖动；
/// - 主线程 Update (ExecutionOrder = -1000) 统一派发收到的消息与断开事件，保证上层逻辑与 Unity API 单线程安全。
/// </summary>
[DefaultExecutionOrder(-1000)]
public class KcpNetworkManager : UnitySingleton<KcpNetworkManager>, INetworkChannel
{
    private static bool _logBridged;

    private Session _session;

    public bool IsConnected => _session != null && _session.IsConnected;

    /// <summary>当前连接的战斗服地址 (host:port)</summary>
    public string RemoteAddress { get; private set; } = string.Empty;

    public KcpBattleChannel Channel => _session?.Channel;

    /// <summary>当前正在派发的消息在网络线程收包时的单调毫秒时间戳 (无消息派发时为 -1)</summary>
    public long LastPacketReceivedMs { get; private set; } = -1;

    public event Action<ushort, ArraySegment<byte>> OnMessageReceived;

    /// <summary>与战斗服的连接断开 (超时 / 对端断开)：参数为原因；本端主动 Disconnect 不触发</summary>
    public event Action<string> OnDisconnected;

    public void Connect(string host, ushort port)
    {
        Disconnect();
        BridgeLogs();
        RemoteAddress = $"{host}:{port}";
        Debug.Log($"[KcpNetworkManager] 连接战斗服 {RemoteAddress} (kcp2k)");
        var session = new Session(host, port, RemoteAddress);
        _session = session;
        session.Start();
    }

    public void Send(ushort cmdId, ArraySegment<byte> payload)
    {
        _session?.EnqueueSend(cmdId, payload);
    }

    public void SendMsg(ushort cmdId, byte[] payload)
    {
        _session?.EnqueueSend(cmdId, new ArraySegment<byte>(payload ?? Array.Empty<byte>()));
    }

    private void Update()
    {
        Session session = _session;
        if (session == null) return;

        while (session.Incoming.TryDequeue(out IncomingEvent ev))
        {
            if (_session != session) return;
            switch (ev.Kind)
            {
                case EventKind.Connected:
                    Debug.Log($"[KcpNetworkManager] 已连接 {session.Address}");
                    break;
                case EventKind.Message:
                    LastPacketReceivedMs = ev.ReceivedMs;
                    try
                    {
                        OnMessageReceived?.Invoke(ev.CmdId, new ArraySegment<byte>(ev.Data));
                    }
                    finally
                    {
                        LastPacketReceivedMs = -1;
                    }
                    break;
                case EventKind.Disconnected:
                    Debug.LogWarning($"[KcpNetworkManager] 与战斗服 {session.Address} 断开: {ev.Reason}");
                    if (_session == session)
                    {
                        _session = null;
                        session.Stop();
                    }
                    OnDisconnected?.Invoke(ev.Reason);
                    return;
            }
        }
    }

    public void Disconnect()
    {
        Session session = _session;
        if (session == null) return;
        _session = null;
        session.Stop();
    }

    protected override void OnApplicationQuit()
    {
        Disconnect();
        base.OnApplicationQuit();
    }

    protected override void OnDestroy()
    {
        Disconnect();
        base.OnDestroy();
    }

    private static void BridgeLogs()
    {
        if (_logBridged) return;
        _logBridged = true;
        Log.Info = _ => { };
        Log.Warning = Debug.LogWarning;
        Log.Error = Debug.LogError;
    }

    private enum EventKind : byte { Connected, Message, Disconnected }

    private struct OutgoingPacket
    {
        public ushort CmdId;
        public byte[] Data;
    }

    private struct IncomingEvent
    {
        public EventKind Kind;
        public ushort CmdId;
        public byte[] Data;
        public long ReceivedMs;
        public string Reason;
    }

    private sealed class PollableKcpClient : KcpClient
    {
        public PollableKcpClient(Action onConnected, Action<ArraySegment<byte>, KcpChannel> onData,
            Action onDisconnected, Action<ErrorCode, string> onError, KcpConfig config)
            : base(onConnected, onData, onDisconnected, onError, config)
        {
        }

        public bool HasSocket => socket != null;

        public void PollRead(int microSeconds)
        {
            Socket s = socket;
            if (s == null) return;
            try
            {
                s.Poll(microSeconds, SelectMode.SelectRead);
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }
    }

    private sealed class Session
    {
        private readonly string _host;
        private readonly ushort _port;
        private readonly ConcurrentQueue<OutgoingPacket> _outgoing = new ConcurrentQueue<OutgoingPacket>();
        private Thread _thread;
        private volatile bool _stop;
        private volatile bool _connected;

        // 2012 -> 2013 高精度收发计时 (仅在 kcp-net 线程读写)
        private uint _lastPingSeq;
        private uint _lastPingClientTimeMs;
        private long _lastPingSendTicks;

        public string Address { get; }
        public KcpBattleChannel Channel { get; private set; }
        public bool IsConnected => _connected && !_stop;
        public ConcurrentQueue<IncomingEvent> Incoming { get; } = new ConcurrentQueue<IncomingEvent>();

        public Session(string host, ushort port, string address)
        {
            _host = host;
            _port = port;
            Address = address;
        }

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "kcp-net" };
            _thread.Start();
        }

        public void EnqueueSend(ushort cmdId, ArraySegment<byte> payload)
        {
            if (_stop) return;
            byte[] copy;
            if (payload.Array != null && payload.Count > 0)
            {
                copy = new byte[payload.Count];
                Buffer.BlockCopy(payload.Array, payload.Offset, copy, 0, payload.Count);
            }
            else
            {
                copy = Array.Empty<byte>();
            }
            _outgoing.Enqueue(new OutgoingPacket { CmdId = cmdId, Data = copy });
        }

        public void Stop()
        {
            if (_stop) return;
            _stop = true;
            _connected = false;
            Thread thread = _thread;
            if (thread != null && thread != Thread.CurrentThread && thread.IsAlive)
            {
                thread.Join(500);
            }
        }

        private void Run()
        {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            bool highResTimer = timeBeginPeriod(1) == 0;
#endif
            PollableKcpClient pollClient = null;
            var channel = new KcpBattleChannel(factory: (c, d, x, e, cfg) =>
            {
                pollClient = new PollableKcpClient(c, d, x, e, cfg);
                return pollClient;
            });
            Channel = channel;
            channel.Connected += () =>
            {
                _connected = true;
                Incoming.Enqueue(new IncomingEvent { Kind = EventKind.Connected });
            };
            channel.MessageReceived += (cmdId, payload) =>
            {
                long recvTicks = Stopwatch.GetTimestamp();
                long recvMs = LockstepClient.ClockMs;
                if (cmdId == BattleCmd.PingNtf && payload.Array != null && payload.Count >= PingNtfPacket.HeaderSize)
                {
                    uint seq = BigEndian.ReadU32(payload.Array, payload.Offset);
                    uint clientTimeMs = BigEndian.ReadU32(payload.Array, payload.Offset + 4);
                    if (seq == _lastPingSeq && _lastPingSendTicks != 0 && clientTimeMs == _lastPingClientTimeMs)
                    {
                        double exactMs = (recvTicks - _lastPingSendTicks) * 1000.0 / Stopwatch.Frequency;
                        int roundedMs = Math.Max(0, (int)Math.Round(exactMs));
                        recvMs = unchecked((uint)(clientTimeMs + (uint)roundedMs));
                    }
                }
                byte[] copy;
                if (payload.Array != null && payload.Count > 0)
                {
                    copy = new byte[payload.Count];
                    Buffer.BlockCopy(payload.Array, payload.Offset, copy, 0, payload.Count);
                }
                else
                {
                    copy = Array.Empty<byte>();
                }
                Incoming.Enqueue(new IncomingEvent { Kind = EventKind.Message, CmdId = cmdId, Data = copy, ReceivedMs = recvMs });
            };
            channel.Disconnected += reason =>
            {
                _connected = false;
                if (!_stop) Incoming.Enqueue(new IncomingEvent { Kind = EventKind.Disconnected, Reason = reason ?? string.Empty });
            };

            try
            {
                channel.Connect(_host, _port);
                while (!_stop)
                {
                    channel.TickIncoming();
                    while (!_stop && _outgoing.TryDequeue(out OutgoingPacket pkt))
                    {
                        if (pkt.CmdId == BattleCmd.Ping && pkt.Data.Length == PingReqPacket.Size)
                        {
                            _lastPingSeq = BigEndian.ReadU32(pkt.Data, 0);
                            _lastPingClientTimeMs = BigEndian.ReadU32(pkt.Data, 4);
                            _lastPingSendTicks = Stopwatch.GetTimestamp();
                        }
                        channel.Send(pkt.CmdId, new ArraySegment<byte>(pkt.Data));
                    }
                    channel.TickOutgoing();
                    if (!_stop && _outgoing.IsEmpty)
                    {
                        if (pollClient != null && pollClient.HasSocket) pollClient.PollRead(1000);
                        else Thread.Sleep(1);
                    }
                }
            }
            catch (Exception e)
            {
                if (!_stop)
                {
                    _connected = false;
                    Incoming.Enqueue(new IncomingEvent { Kind = EventKind.Disconnected, Reason = e.Message });
                }
            }
            finally
            {
                _connected = false;
                channel.Disconnect();
                Channel = null;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                if (highResTimer) timeEndPeriod(1);
#endif
            }
        }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);
#endif
    }
}
