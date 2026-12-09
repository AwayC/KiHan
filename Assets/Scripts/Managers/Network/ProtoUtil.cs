using System;
using System.IO;
using System.Text;

namespace KiHan.Network
{
    /// <summary>
    /// 轻量级 Protobuf 写入工具 (proto3 编码：默认值字段由调用方决定是否省略)
    /// </summary>
    public class ProtoWriter
    {
        private MemoryStream _stream;

        public ProtoWriter()
        {
            _stream = new MemoryStream();
        }

        /// <summary>int32 / enum：负数按 proto3 规则符号扩展为 10 字节 varint</summary>
        public void WriteVarint(int fieldNumber, int value)
        {
            WriteTag(fieldNumber, 0); // WireType = 0 (Varint)
            WriteRawVarint((ulong)value);
        }

        /// <summary>uint32：按无符号写入 (不做符号扩展)</summary>
        public void WriteUInt32(int fieldNumber, uint value)
        {
            WriteTag(fieldNumber, 0);
            WriteRawVarint(value);
        }

        /// <summary>uint64</summary>
        public void WriteUInt64(int fieldNumber, ulong value)
        {
            WriteTag(fieldNumber, 0);
            WriteRawVarint(value);
        }

        public void WriteBool(int fieldNumber, bool value)
        {
            WriteTag(fieldNumber, 0);
            WriteRawVarint(value ? 1UL : 0UL);
        }

        public void WriteString(int fieldNumber, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            WriteTag(fieldNumber, 2); // WireType = 2 (Length-delimited)
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            WriteRawVarint((ulong)bytes.Length);
            _stream.Write(bytes, 0, bytes.Length);
        }

        public void WriteMessage(int fieldNumber, byte[] messageData)
        {
            if (messageData == null || messageData.Length == 0) return;
            WriteTag(fieldNumber, 2); // WireType = 2 (Length-delimited)
            WriteRawVarint((ulong)messageData.Length);
            _stream.Write(messageData, 0, messageData.Length);
        }

        /// <summary>
        /// 写入长度前缀的子消息，内容为空也写出 (repeated 子消息中的空元素不能省略，否则元素个数会变)
        /// </summary>
        public void WriteMessageAlways(int fieldNumber, byte[] messageData)
        {
            WriteTag(fieldNumber, 2);
            int length = messageData != null ? messageData.Length : 0;
            WriteRawVarint((ulong)length);
            if (length > 0) _stream.Write(messageData, 0, length);
        }

        private void WriteTag(int fieldNumber, int wireType)
        {
            int tag = (fieldNumber << 3) | wireType;
            WriteRawVarint((ulong)tag);
        }

        private void WriteRawVarint(ulong value)
        {
            while (value > 127)
            {
                _stream.WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }
            _stream.WriteByte((byte)value);
        }

        public byte[] ToArray()
        {
            return _stream.ToArray();
        }
    }

    /// <summary>
    /// 轻量级 Protobuf 读取工具。
    /// 数据截断或格式错误时抛出 InvalidDataException (服务器收到的是不可信数据，由调用方捕获并按非法包处理)；
    /// 不认识的字段用 SkipField 跳过 (协议新增字段时旧代码仍能解析)
    /// </summary>
    public class ProtoReader
    {
        private MemoryStream _stream;

        public ProtoReader(byte[] data)
        {
            _stream = new MemoryStream(data ?? Array.Empty<byte>(), false);
        }

        public bool ReadTag(out int fieldNumber, out int wireType)
        {
            if (_stream.Position >= _stream.Length)
            {
                fieldNumber = 0;
                wireType = 0;
                return false;
            }

            ulong tag = ReadRawVarint();
            fieldNumber = (int)(tag >> 3);
            wireType = (int)(tag & 0x07);
            if (fieldNumber <= 0) throw new InvalidDataException($"[ProtoReader] 非法字段号 {fieldNumber}");
            return true;
        }

        public int ReadInt32()
        {
            return (int)ReadRawVarint();
        }

        public uint ReadUInt32()
        {
            return (uint)ReadRawVarint();
        }

        public ulong ReadUInt64()
        {
            return ReadRawVarint();
        }

        public bool ReadBool()
        {
            return ReadRawVarint() != 0;
        }

        public string ReadString()
        {
            return Encoding.UTF8.GetString(ReadMessage());
        }

        public byte[] ReadMessage()
        {
            int length = ReadLength();
            byte[] bytes = new byte[length];
            if (length > 0 && _stream.Read(bytes, 0, length) != length) throw new InvalidDataException("[ProtoReader] 数据截断");
            return bytes;
        }

        /// <summary>
        /// 跳过当前字段的值 (ReadTag 之后调用)：varint / 64 位 / 长度前缀 / 32 位；不支持已废弃的 group
        /// </summary>
        public void SkipField(int wireType)
        {
            switch (wireType)
            {
                case 0:
                    ReadRawVarint();
                    break;
                case 1:
                    Skip(8);
                    break;
                case 2:
                    Skip(ReadLength());
                    break;
                case 5:
                    Skip(4);
                    break;
                default:
                    throw new InvalidDataException($"[ProtoReader] 不支持的 wire type {wireType}");
            }
        }

        private int ReadLength()
        {
            ulong length = ReadRawVarint();
            if (length > (ulong)(_stream.Length - _stream.Position)) throw new InvalidDataException("[ProtoReader] 长度超出数据范围");
            return (int)length;
        }

        private void Skip(int count)
        {
            if (count > _stream.Length - _stream.Position) throw new InvalidDataException("[ProtoReader] 数据截断");
            _stream.Position += count;
        }

        private ulong ReadRawVarint()
        {
            ulong value = 0;
            int shift = 0;
            while (true)
            {
                int b = _stream.ReadByte();
                if (b == -1) throw new InvalidDataException("[ProtoReader] varint 截断");
                if (shift >= 64) throw new InvalidDataException("[ProtoReader] varint 过长");
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return value;
        }
    }
}
