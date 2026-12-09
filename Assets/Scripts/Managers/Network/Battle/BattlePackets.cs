using System;
using System.Collections.Generic;
using KiHan.Logic;

namespace KiHan.Network.Battle
{
    /// <summary>
    /// 2004 帧输入 (Unreliable，C→S)，全部大端：
    /// [ackFrame u32][firstFrame u32][count u8 1..32] count × [Joystick u8][Buttons u8]
    /// - ackFrame：客户端已连续收到的最大确认帧号 (服务器据此裁剪 2005 冗余)
    /// - 输入为 firstFrame 起连续 count 帧：客户端每个逻辑步发一次「服务器已确认收到的输入帧 + 1」到「最新输入帧」
    /// 实例可复用 (Read 覆盖全部字段)
    /// </summary>
    public sealed class InputPacket
    {
        public const int HeaderSize = 9;
        public const int MaxCount = BattleNetConfig.MaxInputsPerPacket;

        public uint AckFrame;
        public uint FirstFrame;
        public int Count;
        public readonly byte[] Joysticks = new byte[MaxCount];
        public readonly ButtonMask[] Buttons = new ButtonMask[MaxCount];

        public uint LastFrame => FirstFrame + (uint)Count - 1;

        public static int SizeOf(int count)
        {
            return HeaderSize + count * 2;
        }

        public int Size => SizeOf(Count);

        public int Write(byte[] buffer, int offset)
        {
            if (Count < 1 || Count > MaxCount) throw new InvalidOperationException($"[InputPacket] count 越界: {Count}");
            if (FirstFrame == 0) throw new InvalidOperationException("[InputPacket] 帧号从 1 开始");
            BigEndian.WriteU32(buffer, offset, AckFrame);
            BigEndian.WriteU32(buffer, offset + 4, FirstFrame);
            buffer[offset + 8] = (byte)Count;
            int p = offset + HeaderSize;
            for (int i = 0; i < Count; i++)
            {
                buffer[p++] = Joysticks[i];
                buffer[p++] = (byte)Buttons[i];
            }
            return SizeOf(Count);
        }

        /// <summary>
        /// 解码并校验格式：长度与 count 一致、count 1..32、帧号从 1 起且不溢出。摇杆取值与帧号窗口由服务器按帧校验
        /// </summary>
        public bool TryRead(byte[] data, int offset, int length)
        {
            if (data == null || length < HeaderSize) return false;
            int count = data[offset + 8];
            if (count < 1 || count > MaxCount || length != SizeOf(count)) return false;
            uint first = BigEndian.ReadU32(data, offset + 4);
            if (first == 0 || first > uint.MaxValue - (uint)count) return false;
            AckFrame = BigEndian.ReadU32(data, offset);
            FirstFrame = first;
            Count = count;
            int p = offset + HeaderSize;
            for (int i = 0; i < count; i++)
            {
                Joysticks[i] = data[p++];
                Buttons[i] = (ButtonMask)data[p++];
            }
            return true;
        }

        /// <summary>摇杆取值是否合法：0~7 为 8 方向，255 为无移动</summary>
        public static bool IsValidJoystick(byte joystick)
        {
            return joystick <= 7 || joystick == JoystickDir.None;
        }
    }

    /// <summary>
    /// 2005 确认帧 (Unreliable，S→C)，全部大端：
    /// [inputAck u32][firstFrame u32][count u8 1..64][playerCount u8] count × playerCount × [Joystick u8][Buttons u8]
    /// - inputAck：服务器已连续收到 (或已越过) 该玩家输入的最大帧号，客户端据此丢弃已送达的冗余输入
    /// - 每帧按 game_id 1..playerCount 的顺序排列
    /// 实例可复用 (Read 覆盖全部字段)
    /// </summary>
    public sealed class FramePacket
    {
        public const int HeaderSize = 10;
        public const int MaxCount = BattleNetConfig.MaxFramesPerPacket;
        public const int MaxPlayers = BattleNetConfig.MaxPlayers;

        public uint InputAck;
        public uint FirstFrame;
        public int Count;
        public int PlayerCount;

        /// <summary>[帧序号][玩家序号][摇杆, 按键] 平铺</summary>
        public readonly byte[] Inputs = new byte[MaxCount * MaxPlayers * 2];

        public uint LastFrame => FirstFrame + (uint)Count - 1;

        public static int SizeOf(int count, int playerCount)
        {
            return HeaderSize + count * playerCount * 2;
        }

        public byte JoystickOf(int frameIndex, int playerIndex)
        {
            return Inputs[(frameIndex * PlayerCount + playerIndex) * 2];
        }

        public ButtonMask ButtonsOf(int frameIndex, int playerIndex)
        {
            return (ButtonMask)Inputs[(frameIndex * PlayerCount + playerIndex) * 2 + 1];
        }

        public int Write(byte[] buffer, int offset)
        {
            if (Count < 1 || Count > MaxCount) throw new InvalidOperationException($"[FramePacket] count 越界: {Count}");
            if (PlayerCount < 1 || PlayerCount > MaxPlayers) throw new InvalidOperationException($"[FramePacket] playerCount 越界: {PlayerCount}");
            if (FirstFrame == 0) throw new InvalidOperationException("[FramePacket] 帧号从 1 开始");
            BigEndian.WriteU32(buffer, offset, InputAck);
            BigEndian.WriteU32(buffer, offset + 4, FirstFrame);
            buffer[offset + 8] = (byte)Count;
            buffer[offset + 9] = (byte)PlayerCount;
            int bytes = Count * PlayerCount * 2;
            Buffer.BlockCopy(Inputs, 0, buffer, offset + HeaderSize, bytes);
            return HeaderSize + bytes;
        }

        /// <summary>
        /// 解码并校验格式：长度与 count × playerCount 一致、count 1..64、playerCount 1..MaxPlayers、帧号从 1 起且不溢出
        /// </summary>
        public bool TryRead(byte[] data, int offset, int length)
        {
            if (data == null || length < HeaderSize) return false;
            int count = data[offset + 8];
            int players = data[offset + 9];
            if (count < 1 || count > MaxCount || players < 1 || players > MaxPlayers || length != SizeOf(count, players)) return false;
            uint first = BigEndian.ReadU32(data, offset + 4);
            if (first == 0 || first > uint.MaxValue - (uint)count) return false;
            InputAck = BigEndian.ReadU32(data, offset);
            FirstFrame = first;
            Count = count;
            PlayerCount = players;
            Buffer.BlockCopy(data, offset + HeaderSize, Inputs, 0, count * players * 2);
            return true;
        }

        /// <summary>
        /// 第 frameIndex 帧转为逻辑层的确认帧 (game_id 1..playerCount)
        /// </summary>
        public RoomFrame ToRoomFrame(int frameIndex)
        {
            uint frameId = FirstFrame + (uint)frameIndex;
            var frame = new RoomFrame { FrameId = frameId, PlayerCount = PlayerCount, InputFrames = new Dictionary<byte, InputFrame>(PlayerCount) };
            for (int p = 0; p < PlayerCount; p++)
            {
                frame.InputFrames[(byte)(p + 1)] = new InputFrame { FrameId = frameId, JoyStickDir = JoystickOf(frameIndex, p), Buttons = ButtonsOf(frameIndex, p) };
            }
            return frame;
        }

        /// <summary>
        /// 第 frameIndex 帧写入已有的确认帧 (复用实例，局内不分配)：InputFrames 按 game_id 1..playerCount 补齐，多余的槽位移除
        /// </summary>
        public void CopyTo(int frameIndex, RoomFrame frame)
        {
            uint frameId = FirstFrame + (uint)frameIndex;
            frame.FrameId = frameId;
            frame.PlayerCount = PlayerCount;
            if (frame.InputFrames == null) frame.InputFrames = new Dictionary<byte, InputFrame>(PlayerCount);
            for (int p = 0; p < PlayerCount; p++)
            {
                if (!frame.InputFrames.TryGetValue((byte)(p + 1), out InputFrame input) || input == null)
                {
                    input = new InputFrame();
                    frame.InputFrames[(byte)(p + 1)] = input;
                }
                input.FrameId = frameId;
                input.JoyStickDir = JoystickOf(frameIndex, p);
                input.Buttons = ButtonsOf(frameIndex, p);
            }
            if (frame.InputFrames.Count > PlayerCount)
            {
                for (int id = PlayerCount + 1; id <= MaxPlayers; id++) frame.InputFrames.Remove((byte)id);
            }
        }
    }

    /// <summary>
    /// 2012 延迟测量请求 (Unreliable，C→S)：[seq u32][clientTimeMs u32][myRttMs u16]
    /// myRttMs 为客户端自己测得的往返延迟 (尚未测得为 0)，服务器汇总后在 2013 中发给所有人
    /// </summary>
    public sealed class PingReqPacket
    {
        public const int Size = 10;

        public uint Seq;
        public uint ClientTimeMs;
        public ushort MyRttMs;

        public int Write(byte[] buffer, int offset)
        {
            BigEndian.WriteU32(buffer, offset, Seq);
            BigEndian.WriteU32(buffer, offset + 4, ClientTimeMs);
            BigEndian.WriteU16(buffer, offset + 8, MyRttMs);
            return Size;
        }

        public bool TryRead(byte[] data, int offset, int length)
        {
            if (data == null || length != Size) return false;
            Seq = BigEndian.ReadU32(data, offset);
            ClientTimeMs = BigEndian.ReadU32(data, offset + 4);
            MyRttMs = BigEndian.ReadU16(data, offset + 8);
            return true;
        }
    }

    /// <summary>
    /// 2013 延迟通知 (Unreliable，S→C)：[seq u32][clientTimeMs u32 原样回传][playerCount u8] playerCount × [gameId u8][rttMs u16]
    /// 客户端用回传的时间算自己的往返延迟，用表中各 game_id 的值显示双方延迟
    /// </summary>
    public sealed class PingNtfPacket
    {
        public const int HeaderSize = 9;
        public const int MaxPlayers = BattleNetConfig.MaxPlayers;

        public uint Seq;
        public uint ClientTimeMs;
        public int PlayerCount;
        public readonly byte[] GameIds = new byte[MaxPlayers];
        public readonly ushort[] RttMs = new ushort[MaxPlayers];

        public static int SizeOf(int playerCount)
        {
            return HeaderSize + playerCount * 3;
        }

        public int Write(byte[] buffer, int offset)
        {
            if (PlayerCount < 0 || PlayerCount > MaxPlayers) throw new InvalidOperationException($"[PingNtfPacket] playerCount 越界: {PlayerCount}");
            BigEndian.WriteU32(buffer, offset, Seq);
            BigEndian.WriteU32(buffer, offset + 4, ClientTimeMs);
            buffer[offset + 8] = (byte)PlayerCount;
            int p = offset + HeaderSize;
            for (int i = 0; i < PlayerCount; i++)
            {
                buffer[p] = GameIds[i];
                BigEndian.WriteU16(buffer, p + 1, RttMs[i]);
                p += 3;
            }
            return SizeOf(PlayerCount);
        }

        public bool TryRead(byte[] data, int offset, int length)
        {
            if (data == null || length < HeaderSize) return false;
            int players = data[offset + 8];
            if (players > MaxPlayers || length != SizeOf(players)) return false;
            Seq = BigEndian.ReadU32(data, offset);
            ClientTimeMs = BigEndian.ReadU32(data, offset + 4);
            PlayerCount = players;
            int p = offset + HeaderSize;
            for (int i = 0; i < players; i++)
            {
                GameIds[i] = data[p];
                RttMs[i] = BigEndian.ReadU16(data, p + 1);
                p += 3;
            }
            return true;
        }
    }
}
