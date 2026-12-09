using System;
using System.Collections.Generic;
using kcp2k;

namespace KiHan.Network.Battle
{
    /// <summary>
    /// 客户端战斗通道 (纯 C#：Unity 的 KcpNetworkManager 与无头客户端共用)：kcp2k KcpClient + [CmdID u16 大端][Payload] 封包。
    /// - 通道按命令号选择：2004 / 2005 / 2012 / 2013 走 Unreliable，其余走 Reliable (BattleCmd.IsUnreliable)
    /// - kcp2k 握手 (cookie) 完成前发送的可靠消息先排队，连上后按顺序发出；不可靠消息直接丢弃 (帧协议自带冗余与重发)
    /// - 非阻塞 socket，由调用方在主线程驱动：TickIncoming (处理收包与回调) / TickOutgoing (刷新发送)
    /// - 本端主动 Disconnect 不触发 Disconnected；超时 (BattleNetConfig.TimeoutMs) 或对端断开才触发
    /// </summary>
    public sealed class KcpBattleChannel : IBattleChannel
    {
        /// <summary>创建 KcpClient (无头客户端用子类注入网络损伤)；参数依次为 kcp2k 的回调与配置</summary>
        public delegate KcpClient ClientFactory(Action onConnected, Action<ArraySegment<byte>, KcpChannel> onData, Action onDisconnected,
            Action<ErrorCode, string> onError, KcpConfig config);

        private const int MaxPendingReliable = 64;

        private readonly KcpConfig _config;
        private readonly ClientFactory _factory;
        private readonly Queue<byte[]> _pending = new Queue<byte[]>();
        private byte[] _sendBuffer = new byte[1024];
        private KcpClient _client;
        private bool _closing;

        /// <summary>握手完成 (可以发送)</summary>
        public event Action Connected;

        /// <summary>连接断开 (超时、对端断开、socket 错误)：参数为最近一次错误描述，没有错误为空串</summary>
        public event Action<string> Disconnected;

        /// <summary>收到一条消息：(命令号, payload)，payload 只在回调期间有效</summary>
        public event Action<ushort, ArraySegment<byte>> MessageReceived;

        public bool IsConnected => _client != null && _client.connected;

        /// <summary>已调用 Connect 且尚未断开 (握手中或已连上)</summary>
        public bool IsActive => _client != null && !_closing;

        /// <summary>最近一次错误 (没有错误为 null)</summary>
        public ErrorCode? LastError { get; private set; }
        public string LastErrorMessage { get; private set; } = string.Empty;

        public int ReliableSent { get; private set; }
        public int UnreliableSent { get; private set; }
        public int UnreliableDropped { get; private set; }
        public int MessagesReceived { get; private set; }
        public int MalformedMessages { get; private set; }

        /// <summary>kcp 内部估算的往返延迟 (毫秒，仅观测)</summary>
        public uint KcpRttMs => _client != null ? _client.rttInMilliseconds : 0;

        public KcpBattleChannel(KcpConfig config = null, ClientFactory factory = null)
        {
            _config = config ?? BattleNetConfig.CreateKcpConfig();
            _factory = factory ?? ((c, d, x, e, cfg) => new KcpClient(c, d, x, e, cfg));
        }

        public void Connect(string host, ushort port)
        {
            Disconnect();
            _closing = false;
            _pending.Clear();
            LastError = null;
            LastErrorMessage = string.Empty;
            KcpClient client = null;
            client = _factory(
                () => OnConnected(client),
                (message, channel) => OnData(client, message),
                () => OnDisconnected(client),
                (error, reason) => OnError(client, error, reason),
                _config);
            _client = client;
            client.Connect(host, port);
        }

        public void Send(ushort cmdId, ArraySegment<byte> payload)
        {
            KcpClient client = _client;
            if (client == null || _closing) return;
            bool unreliable = BattleCmd.IsUnreliable(cmdId);
            int count = payload.Array != null ? payload.Count : 0;
            if (!client.connected)
            {
                if (unreliable)
                {
                    UnreliableDropped++;
                    return;
                }
                if (_pending.Count >= MaxPendingReliable) _pending.Dequeue();
                _pending.Enqueue(BattleEnvelope.Pack(cmdId, payload.Array, payload.Offset, count));
                return;
            }
            int size = BattleEnvelope.HeaderSize + count;
            if (_sendBuffer.Length < size) _sendBuffer = new byte[System.Math.Max(size, _sendBuffer.Length * 2)];
            BigEndian.WriteU16(_sendBuffer, 0, cmdId);
            if (count > 0) Buffer.BlockCopy(payload.Array, payload.Offset, _sendBuffer, BattleEnvelope.HeaderSize, count);
            client.Send(new ArraySegment<byte>(_sendBuffer, 0, size), unreliable ? KcpChannel.Unreliable : KcpChannel.Reliable);
            if (unreliable) UnreliableSent++;
            else ReliableSent++;
        }

        public void TickIncoming()
        {
            _client?.TickIncoming();
        }

        public void TickOutgoing()
        {
            _client?.TickOutgoing();
        }

        public void Tick()
        {
            TickIncoming();
            TickOutgoing();
        }

        /// <summary>主动断开 (通知对端，不触发 Disconnected)</summary>
        public void Disconnect()
        {
            KcpClient client = _client;
            if (client == null) return;
            _closing = true;
            _pending.Clear();
            try
            {
                client.Disconnect();
            }
            catch (Exception)
            {
                // 断开时 socket 可能已失效
            }
            if (_client == client) _client = null;
        }

        private void OnConnected(KcpClient client)
        {
            if (client != _client) return;
            while (_pending.Count > 0 && client.connected)
            {
                byte[] message = _pending.Dequeue();
                client.Send(new ArraySegment<byte>(message), KcpChannel.Reliable);
                ReliableSent++;
            }
            Connected?.Invoke();
        }

        private void OnData(KcpClient client, ArraySegment<byte> message)
        {
            if (client != _client || _closing) return;
            if (!BattleEnvelope.TryUnpack(message, out ushort cmd, out ArraySegment<byte> payload))
            {
                MalformedMessages++;
                return;
            }
            MessagesReceived++;
            MessageReceived?.Invoke(cmd, payload);
        }

        private void OnError(KcpClient client, ErrorCode error, string reason)
        {
            if (client != _client) return;
            LastError = error;
            LastErrorMessage = reason ?? string.Empty;
        }

        private void OnDisconnected(KcpClient client)
        {
            if (client != _client) return;
            bool local = _closing;
            _client = null;
            _pending.Clear();
            if (!local) Disconnected?.Invoke(LastErrorMessage);
        }
    }
}
