using System;
using kcp2k;
using KiHan.Logic;

namespace KiHan.Network.Battle
{
    /// <summary>
    /// 战斗通道命令号。kcp2k 两个通道都保留消息边界，每条消息统一为 [CmdID u16 大端][Payload]：
    /// - Reliable：2001~2003、2006~2011、2014，Payload 为 protobuf (GameMessages)
    /// - Unreliable：2004、2005、2012、2013，Payload 为定长二进制 (BattlePackets，全部大端)
    /// </summary>
    public static class BattleCmd
    {
        public const ushort EnterRoom = 2001;
        public const ushort PlayerReady = 2002;
        public const ushort GameStart = 2003;
        public const ushort Input = 2004;
        public const ushort Frames = 2005;
        public const ushort GameOver = 2006;
        public const ushort GameOverNtf = 2007;
        public const ushort Emoji = 2008;
        public const ushort EmojiNtf = 2009;
        public const ushort Lineup = 2010;
        public const ushort LineupNtf = 2011;
        public const ushort Ping = 2012;
        public const ushort PingNtf = 2013;
        public const ushort StateHash = 2014;

        /// <summary>走不可靠通道 (帧输入 / 确认帧 / 延迟)：丢包靠冗余与重发补回，不会阻塞后续消息</summary>
        public static bool IsUnreliable(ushort cmd)
        {
            return cmd == Input || cmd == Frames || cmd == Ping || cmd == PingNtf;
        }

        public static bool IsBattleCmd(ushort cmd)
        {
            return cmd >= EnterRoom && cmd <= StateHash;
        }
    }

    /// <summary>
    /// 战斗服错误码 (-3000 ~ -3999，见 game_api.md)
    /// </summary>
    public static class BattleErrorCode
    {
        public const int Ok = 0;
        public const int RoomNotExist = -3001;
        public const int RoomFull = -3002;
        public const int PlayerNotInRoom = -3003;
        public const int InvalidState = -3004;

        /// <summary>客户端的逻辑版本或数据包哈希与服务器加载的不一致 (校验器必然判不同步)，返回后断开</summary>
        public const int VersionMismatch = -3005;
    }

    /// <summary>
    /// 对局结束原因 (2007 GameOverNtf.reason)
    /// </summary>
    public enum GameOverReason
    {
        /// <summary>对局按规则结束 (服务器校验器的 BattleMatch 进入 Finished)</summary>
        Normal = 0,
        /// <summary>对方掉线 (kcp2k 超时或断开)，留下的玩家获胜</summary>
        OpponentDisconnected = 1,
        /// <summary>整场确认帧超过上限，按服务器当前血量 / 阵容强制判定</summary>
        Timeout = 2,
    }

    /// <summary>
    /// 战斗通道参数：客户端与服务器必须一致
    /// </summary>
    public static class BattleNetConfig
    {
        // kcp2k
        public const int Mtu = 1200;
        public const bool NoDelay = true;
        public const uint Interval = 10;
        public const int FastResend = 2;
        public const bool CongestionWindow = false;

        /// <summary>kcp2k 超时 (毫秒)：超过这么久收不到对端任何数据即判定掉线</summary>
        public const int TimeoutMs = 10000;

        // 帧协议
        /// <summary>2004 单包最多携带的输入帧数 (约 1 秒断流可补回)</summary>
        public const int MaxInputsPerPacket = 32;

        /// <summary>2005 单包最多携带的确认帧数，超出分多包</summary>
        public const int MaxFramesPerPacket = 64;

        /// <summary>2005 支持的最多玩家数</summary>
        public const int MaxPlayers = 8;

        /// <summary>服务器接受的输入最多领先已确认帧多少帧 (默认 1 秒，服务器可配置)</summary>
        public const int DefaultMaxInputLead = GameConfig.LOGIC_FPS;

        /// <summary>服务器等待同一帧缺失输入的默认时长 (毫秒，服务器可配置)：超时后复制该玩家上一帧输入填充</summary>
        public const int DefaultFrameWaitTimeoutMs = 200;

        /// <summary>客户端 ack 落后时服务器重发确认帧的最小间隔 (毫秒)</summary>
        public const int FrameResendIntervalMs = 33;

        /// <summary>延迟测量间隔 (毫秒)：每秒 2 次</summary>
        public const int PingIntervalMs = 500;

        /// <summary>状态哈希上报间隔 (逻辑帧)：帧号为其整数倍时上报 2014</summary>
        public const int HashReportInterval = GameConfig.LOGIC_FPS;

        /// <summary>
        /// 两端共用的 kcp2k 配置 (只用 IPv4)
        /// </summary>
        public static KcpConfig CreateKcpConfig()
        {
            return new KcpConfig(
                DualMode: false,
                Mtu: Mtu,
                NoDelay: NoDelay,
                Interval: Interval,
                FastResend: FastResend,
                CongestionWindow: CongestionWindow,
                Timeout: TimeoutMs);
        }
    }

    /// <summary>
    /// 本端运行的逻辑身份：进房 (2001) 时上报，服务器与自己加载的逻辑比对，不一致返回 -3005。
    /// LogicVersion 为代码常量 (GameConfig.LOGIC_VERSION)；DataHash 为逻辑数据包整体哈希 (16 位小写十六进制)，
    /// 由加载数据的一方在开战前设置 (Unity 客户端取导出时生成的哈希，无头客户端 / 服务器取加载的数据包)
    /// </summary>
    public static class BattleIdentity
    {
        public static string LogicVersion => GameConfig.LOGIC_VERSION;

        public static string DataHash { get; set; } = string.Empty;

        /// <summary>FNV-1a 64 的十六进制表示 (data_hash 的统一格式)</summary>
        public static string FormatHash(ulong hash)
        {
            return hash.ToString("x16");
        }
    }

    /// <summary>
    /// 大端整数读写
    /// </summary>
    public static class BigEndian
    {
        public static void WriteU16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value >> 8);
            buffer[offset + 1] = (byte)value;
        }

        public static void WriteU32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        public static ushort ReadU16(byte[] buffer, int offset)
        {
            return (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
        }

        public static uint ReadU32(byte[] buffer, int offset)
        {
            return ((uint)buffer[offset] << 24) | ((uint)buffer[offset + 1] << 16) | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];
        }
    }

    /// <summary>
    /// 战斗通道消息外层：[CmdID u16 大端][Payload]，不需要长度前缀 (kcp2k 保留消息边界)
    /// </summary>
    public static class BattleEnvelope
    {
        public const int HeaderSize = 2;

        public static byte[] Pack(ushort cmd, byte[] payload)
        {
            return Pack(cmd, payload, 0, payload != null ? payload.Length : 0);
        }

        public static byte[] Pack(ushort cmd, byte[] payload, int offset, int count)
        {
            var message = new byte[HeaderSize + count];
            BigEndian.WriteU16(message, 0, cmd);
            if (count > 0) Buffer.BlockCopy(payload, offset, message, HeaderSize, count);
            return message;
        }

        /// <summary>
        /// 拆出命令号与 Payload (不拷贝)；不足 2 字节返回 false
        /// </summary>
        public static bool TryUnpack(ArraySegment<byte> message, out ushort cmd, out ArraySegment<byte> payload)
        {
            if (message.Array == null || message.Count < HeaderSize)
            {
                cmd = 0;
                payload = default;
                return false;
            }
            cmd = BigEndian.ReadU16(message.Array, message.Offset);
            payload = new ArraySegment<byte>(message.Array, message.Offset + HeaderSize, message.Count - HeaderSize);
            return true;
        }
    }

    /// <summary>
    /// 战斗服地址：1007 MatchGameNtf.game_udp_addr ("ip:port"、"host:port" 或 "[ipv6]:port")；为空时回退为网关 IP + 鉴权返回的 udp_port
    /// </summary>
    public static class BattleEndpoint
    {
        /// <summary>
        /// 解析 "host:port"；格式错误或端口不在 1..65535 返回 false
        /// </summary>
        public static bool TryParse(string address, out string host, out ushort port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrWhiteSpace(address)) return false;
            string text = address.Trim();
            string portText;
            if (text.StartsWith("["))
            {
                int close = text.IndexOf(']');
                if (close < 2 || close + 1 >= text.Length || text[close + 1] != ':') return false;
                host = text.Substring(1, close - 1);
                portText = text.Substring(close + 2);
            }
            else
            {
                int colon = text.LastIndexOf(':');
                if (colon <= 0 || colon != text.IndexOf(':')) return false;
                host = text.Substring(0, colon);
                portText = text.Substring(colon + 1);
            }
            if (!int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int value) || value < 1 || value > ushort.MaxValue)
            {
                host = null;
                return false;
            }
            port = (ushort)value;
            return true;
        }

        /// <summary>
        /// 选定战斗服地址：game_udp_addr 有效时用它 (返回 true)，否则用回退地址 (返回 false；game_udp_addr 非空但格式错误时 error 给出原因)
        /// </summary>
        public static bool Resolve(string gameUdpAddr, string fallbackHost, int fallbackPort, out string host, out ushort port, out string error)
        {
            error = null;
            if (TryParse(gameUdpAddr, out host, out port)) return true;
            if (!string.IsNullOrWhiteSpace(gameUdpAddr)) error = $"game_udp_addr 格式错误: {gameUdpAddr}，回退为网关地址";
            host = fallbackHost;
            port = fallbackPort > 0 && fallbackPort <= ushort.MaxValue ? (ushort)fallbackPort : (ushort)0;
            return false;
        }
    }
}
