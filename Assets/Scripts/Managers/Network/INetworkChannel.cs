using System;
using KiHan.Network.Battle;

namespace KiHan.Network
{
    /// <summary>
    /// 网络通道抽象接口，用于解耦具体网络实现（单机虚拟网 / 联机战斗服）。
    /// 发送：Send (IBattleChannel，通道按命令号选择，实现会拷贝 payload) 或 SendMsg (整段 byte[])
    /// </summary>
    public interface INetworkChannel : IBattleChannel
    {
        /// <summary>
        /// 发送协议数据包
        /// </summary>
        void SendMsg(ushort cmdId, byte[] payload);

        /// <summary>
        /// 接收协议数据包事件 (payload 只在回调期间有效，需要保留时自行拷贝)
        /// </summary>
        event Action<ushort, ArraySegment<byte>> OnMessageReceived;
    }
}
