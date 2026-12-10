using System;
using KiHan.Logic;

namespace KiHan.Network.Battle
{
    /// <summary>
    /// 客户端输入冗余窗口 (2004)：保存服务器尚未确认收到的本机输入，每个逻辑步把它们整段再发一次。
    /// 帧号必须从 1 起连续 Push；服务器在 2005 中回报 inputAck 后丢弃已送达的部分。
    /// 服务器超时填充会越过客户端尚未送达的帧 (inputAck 可能大于最新输入帧)，这些输入不再需要
    /// </summary>
    public sealed class InputSendWindow
    {
        /// <summary>环形缓冲容量 (2 的幂)：远大于 2004 单包上限，最旧的输入超出容量时放弃</summary>
        public const int Capacity = 256;

        private readonly byte[] _joysticks = new byte[Capacity];
        private readonly ButtonMask[] _buttons = new ButtonMask[Capacity];

        /// <summary>最新一帧输入的帧号 (0 为尚无输入)</summary>
        public uint LatestFrame { get; private set; }

        /// <summary>服务器回报的 inputAck (只增不减)</summary>
        public uint ServerAck { get; private set; }

        /// <summary>尚未被服务器确认的输入帧数</summary>
        public int PendingCount => LatestFrame > ServerAck ? (int)(LatestFrame - ServerAck) : 0;

        public void Reset()
        {
            LatestFrame = 0;
            ServerAck = 0;
        }

        public void Push(uint frameId, byte joystick, ButtonMask buttons)
        {
            if (frameId != LatestFrame + 1) throw new InvalidOperationException($"[InputSendWindow] 输入帧号不连续: {LatestFrame} -> {frameId}");
            int slot = (int)(frameId & (Capacity - 1));
            _joysticks[slot] = joystick;
            _buttons[slot] = buttons;
            LatestFrame = frameId;
        }

        public void OnServerAck(uint inputAck)
        {
            if (inputAck > ServerAck) ServerAck = inputAck;
        }

        /// <summary>
        /// 填充本步要发的 2004：从服务器尚未确认的最早一帧起，最多 32 帧 (最旧的优先，服务器要按帧序确认)；
        /// 全部已确认时只带最新一帧 (服务器按迟到输入丢弃)，用于把 ackFrame 带给服务器。尚无输入返回 false
        /// </summary>
        public bool Fill(InputPacket packet, uint ackFrame)
        {
            if (LatestFrame == 0) return false;
            uint first = ServerAck + 1;
            if (first > LatestFrame) first = LatestFrame;
            if (LatestFrame - first + 1 > Capacity) first = LatestFrame - Capacity + 1;
            int count = (int)System.Math.Min(LatestFrame - first + 1, (uint)InputPacket.MaxCount);
            packet.AckFrame = ackFrame;
            packet.FirstFrame = first;
            packet.Count = count;
            for (int i = 0; i < count; i++)
            {
                int slot = (int)((first + (uint)i) & (Capacity - 1));
                packet.Joysticks[i] = _joysticks[slot];
                packet.Buttons[i] = _buttons[slot];
            }
            return true;
        }
    }

    /// <summary>
    /// 客户端确认帧接收 (2005)：按帧号去重，记录已连续收到的最大帧号 (下一个 2004 的 ackFrame)。
    /// 新帧原样交给帧同步驱动 (LockstepCore.AddServerFrame，其本身也对重复帧、已执行帧幂等)
    /// </summary>
    public sealed class ConfirmedFrameReceiver
    {
        /// <summary>乱序接收窗口：超过「已连续帧 + Window」的帧先丢弃，等服务器重发</summary>
        public const int Window = 256;

        private readonly bool[] _received = new bool[Window];

        /// <summary>已连续收到的最大确认帧号</summary>
        public uint ContiguousFrame { get; private set; }

        /// <summary>服务器回报的本机输入 ack (只增不减)</summary>
        public uint InputAck { get; private set; }

        /// <summary>收到的重复帧数 (冗余与重发造成，统计用)</summary>
        public int DuplicateFrames { get; private set; }

        public void Reset()
        {
            Array.Clear(_received, 0, Window);
            ContiguousFrame = 0;
            InputAck = 0;
            DuplicateFrames = 0;
        }

        /// <summary>
        /// 处理一个 2005：每个首次收到的帧按帧号顺序 (包内顺序) 交给 deliver；返回新帧数
        /// </summary>
        public int Accept(FramePacket packet, Action<RoomFrame> deliver)
        {
            return Accept(packet, (p, i) => deliver(p.ToRoomFrame(i)));
        }

        /// <summary>
        /// 同上，新帧以 (包, 包内下标) 交给 deliver (调用方自行复用 RoomFrame，局内不分配)
        /// </summary>
        public int Accept(FramePacket packet, Action<FramePacket, int> deliver)
        {
            if (packet.InputAck > InputAck) InputAck = packet.InputAck;
            int fresh = 0;
            for (int i = 0; i < packet.Count; i++)
            {
                uint frameId = packet.FirstFrame + (uint)i;
                if (frameId <= ContiguousFrame)
                {
                    DuplicateFrames++;
                    continue;
                }
                if (frameId - ContiguousFrame > Window) break;
                int slot = (int)(frameId % Window);
                if (_received[slot])
                {
                    DuplicateFrames++;
                    continue;
                }
                _received[slot] = true;
                fresh++;
                deliver(packet, i);
            }
            while (true)
            {
                int next = (int)((ContiguousFrame + 1) % Window);
                if (!_received[next]) break;
                _received[next] = false;
                ContiguousFrame++;
            }
            return fresh;
        }
    }

    /// <summary>
    /// 确认帧日志：服务器按帧号顺序追加已广播的确认帧 (game_id 1..PlayerCount 的 [摇杆, 按键])，
    /// 用于给各客户端组 2005 (冗余 / 重发)、喂给校验器、落盘回放
    /// </summary>
    public sealed class ConfirmedFrameLog
    {
        private byte[] _data;

        public int PlayerCount { get; }

        /// <summary>已确认的最后一帧 (0 为尚无)</summary>
        public uint LastFrame { get; private set; }

        /// <summary>单帧字节数 (PlayerCount × 2)</summary>
        public int FrameSize => PlayerCount * 2;

        public ConfirmedFrameLog(int playerCount, int initialFrames = 4096)
        {
            if (playerCount < 1 || playerCount > BattleNetConfig.MaxPlayers) throw new ArgumentOutOfRangeException(nameof(playerCount));
            PlayerCount = playerCount;
            _data = new byte[System.Math.Max(1, initialFrames) * FrameSize];
        }

        /// <summary>
        /// 追加下一帧 (帧号 = LastFrame + 1)：inputs 为 game_id 1..PlayerCount 的 [摇杆, 按键]，从 offset 起 FrameSize 字节
        /// </summary>
        public uint Append(byte[] inputs, int offset)
        {
            int at = (int)LastFrame * FrameSize;
            if (at + FrameSize > _data.Length) Array.Resize(ref _data, System.Math.Max(_data.Length * 2, at + FrameSize));
            Buffer.BlockCopy(inputs, offset, _data, at, FrameSize);
            LastFrame++;
            return LastFrame;
        }

        public byte JoystickOf(uint frameId, int playerIndex)
        {
            return _data[Index(frameId, playerIndex)];
        }

        public ButtonMask ButtonsOf(uint frameId, int playerIndex)
        {
            return (ButtonMask)_data[Index(frameId, playerIndex) + 1];
        }

        public RoomFrame ToRoomFrame(uint frameId)
        {
            var frame = new RoomFrame { FrameId = frameId, PlayerCount = PlayerCount, InputFrames = new System.Collections.Generic.Dictionary<byte, InputFrame>(PlayerCount) };
            for (int p = 0; p < PlayerCount; p++)
            {
                frame.InputFrames[(byte)(p + 1)] = new InputFrame { FrameId = frameId, JoyStickDir = JoystickOf(frameId, p), Buttons = ButtonsOf(frameId, p) };
            }
            return frame;
        }

        /// <summary>
        /// 写入第 frameId 帧到 RoomFrame (复用实例，InputFrames 需已包含 game_id 1..PlayerCount)
        /// </summary>
        public void CopyTo(uint frameId, RoomFrame frame)
        {
            frame.FrameId = frameId;
            frame.PlayerCount = PlayerCount;
            for (int p = 0; p < PlayerCount; p++)
            {
                InputFrame input = frame.InputFrames[(byte)(p + 1)];
                input.FrameId = frameId;
                input.JoyStickDir = JoystickOf(frameId, p);
                input.Buttons = ButtonsOf(frameId, p);
            }
        }

        /// <summary>
        /// 组一个 2005：firstFrame 起最多 MaxFramesPerPacket 帧 (不超过 LastFrame)；返回实际帧数，没有可发的帧返回 0
        /// </summary>
        public int FillPacket(FramePacket packet, uint inputAck, uint firstFrame)
        {
            if (firstFrame == 0 || firstFrame > LastFrame) return 0;
            int count = (int)System.Math.Min(LastFrame - firstFrame + 1, (uint)FramePacket.MaxCount);
            packet.InputAck = inputAck;
            packet.FirstFrame = firstFrame;
            packet.Count = count;
            packet.PlayerCount = PlayerCount;
            Buffer.BlockCopy(_data, (int)(firstFrame - 1) * FrameSize, packet.Inputs, 0, count * FrameSize);
            return count;
        }

        /// <summary>全部确认帧的原始字节 (回放落盘用)</summary>
        public ArraySegment<byte> Raw => new ArraySegment<byte>(_data, 0, (int)LastFrame * FrameSize);

        private int Index(uint frameId, int playerIndex)
        {
            if (frameId == 0 || frameId > LastFrame) throw new ArgumentOutOfRangeException(nameof(frameId), $"帧 {frameId} 尚未确认 (最后 {LastFrame})");
            if (playerIndex < 0 || playerIndex >= PlayerCount) throw new ArgumentOutOfRangeException(nameof(playerIndex));
            return ((int)(frameId - 1) * PlayerCount + playerIndex) * 2;
        }
    }
}
