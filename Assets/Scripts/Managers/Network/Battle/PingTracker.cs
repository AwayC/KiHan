namespace KiHan.Network.Battle
{
    /// <summary>
    /// 客户端延迟测量 (2012 / 2013)：每 PingIntervalMs 发一次请求，带上本机时间；
    /// 收到回传后用当前时间减回传时间得到往返延迟，平滑值 (EWMA 1/8) 在下一个请求中报给服务器，服务器汇总后发给所有人。
    /// 时间为毫秒整数 (u32 回绕相减)，只用于显示
    /// </summary>
    public sealed class PingTracker
    {
        /// <summary>超过这个值的往返延迟视为无效 (时间回绕或过期回包)</summary>
        public const int MaxValidRttMs = 30000;

        private long _lastSendMs;
        private bool _sentOnce;
        private uint _nextSeq = 1;

        public int IntervalMs { get; set; } = BattleNetConfig.PingIntervalMs;

        /// <summary>平滑后的往返延迟 (毫秒)，尚未测得为 -1</summary>
        public int SmoothedRttMs { get; private set; } = -1;

        /// <summary>最近一次测得的往返延迟 (毫秒)，尚未测得为 -1</summary>
        public int LastRttMs { get; private set; } = -1;

        public void Reset()
        {
            _sentOnce = false;
            _lastSendMs = 0;
            _nextSeq = 1;
            SmoothedRttMs = -1;
            LastRttMs = -1;
        }

        /// <summary>到了发送时间则填充请求并返回 true</summary>
        public bool TryFillRequest(PingReqPacket packet, long nowMs)
        {
            if (_sentOnce && nowMs - _lastSendMs < IntervalMs) return false;
            _sentOnce = true;
            _lastSendMs = nowMs;
            packet.Seq = _nextSeq++;
            packet.ClientTimeMs = unchecked((uint)nowMs);
            packet.MyRttMs = SmoothedRttMs < 0 ? (ushort)0 : (ushort)System.Math.Min(SmoothedRttMs, ushort.MaxValue);
            return true;
        }

        /// <summary>处理回包，返回本次往返延迟 (无效回包返回 -1)</summary>
        public int OnResponse(PingNtfPacket ntf, long nowMs)
        {
            int rtt = unchecked((int)(unchecked((uint)nowMs) - ntf.ClientTimeMs));
            if (rtt < 0 || rtt > MaxValidRttMs) return -1;
            LastRttMs = rtt;
            SmoothedRttMs = SmoothedRttMs < 0 ? rtt : (SmoothedRttMs * 7 + rtt + 4) / 8;
            return rtt;
        }
    }
}
