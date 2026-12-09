using System;
using System.IO;
using System.Linq;
using KiHan.Network;

/// <summary>
/// 网络协议编解码：Protobuf 工具 (编码与基线逐字节一致、未知字段跳过、截断报错、uint32 / uint64)
/// </summary>
static class Program
{
    static int _fail;

    static void Check(bool ok, string msg)
    {
        Console.WriteLine($"  [{(ok ? "OK" : "FAIL")}] {msg}");
        if (!ok) _fail++;
    }

    static string Hex(byte[] b) => string.Join(" ", b.Select(x => x.ToString("x2")));

    static bool Throws<T>(Action a) where T : Exception
    {
        try { a(); return false; }
        catch (T) { return true; }
    }

    static int Main()
    {
        Console.WriteLine("== 1. ProtoWriter：现有消息的编码与基线逐字节一致 ==");
        {
            // 期望字节按 proto3 规则手算 (与基线 ProtoUtil 输出相同)
            byte[] enter = new EnterRoomReq { room_id = 300 }.Serialize();
            Check(Hex(enter) == "08 ac 02", $"EnterRoomReq{{room_id=300}} = {Hex(enter)}");
            byte[] over = new GameOverReq { room_id = 1, winner_uid = 0, p1_hp = -1, p2_hp = 150, winner_game_id = 2 }.Serialize();
            Check(Hex(over) == "08 01 18 ff ff ff ff ff ff ff ff ff 01 20 96 01 28 02",
                $"GameOverReq (负数 int32 符号扩展为 10 字节) = {Hex(over)}");
            byte[] emoji = new EmojiReq { room_id = 0, emoji_id = 0 }.Serialize();
            Check(Hex(emoji) == "10 00", $"EmojiReq (emoji_id 0 仍写出) = {Hex(emoji)}");
        }

        Console.WriteLine("== 2. ProtoReader：未知字段 (各 wire type) 跳过，已知字段不受影响 ==");
        {
            var w = new ProtoWriter();
            w.WriteVarint(9, 12345);                       // 未知 varint
            w.WriteVarint(1, -3005);                       // err_code
            w.WriteString(7, "future-field");              // 未知长度前缀
            w.WriteMessage(2, new byte[] { 0x08, 0x05, 0x12, 0x02, 0x7b, 0x7d, 0x18, 0x01 }); // snapshot (内含未知字段 3)
            byte[] raw = w.ToArray().Concat(new byte[] { (4 << 3) | 5, 1, 2, 3, 4, (6 << 3) | 1, 1, 2, 3, 4, 5, 6, 7, 8 }).ToArray(); // 未知 32 / 64 位
            raw = raw.Concat(new byte[] { 0x18, 0x02 }).ToArray(); // my_game_id = 2
            EnterRoomRsp rsp = EnterRoomRsp.Deserialize(raw);
            Check(rsp.err_code == -3005 && rsp.my_game_id == 2 && rsp.snapshot != null && rsp.snapshot.room_id == 5 && rsp.snapshot.player_list_json == "{}",
                $"EnterRoomRsp: err={rsp.err_code} game_id={rsp.my_game_id} room={rsp.snapshot?.room_id} json={rsp.snapshot?.player_list_json}");

            var n = new ProtoWriter();
            n.WriteVarint(1, 7);
            n.WriteVarint(2, 1001);
            n.WriteVarint(3, 2);     // 新增字段 (旧代码不认识)
            n.WriteVarint(4, 1);
            GameOverNtf ntf = GameOverNtf.Deserialize(n.ToArray());
            Check(ntf.room_id == 7 && ntf.winner_uid == 1001, $"GameOverNtf 带新增字段 3 / 4 时旧字段仍正确: room={ntf.room_id} winner_uid={ntf.winner_uid}");
        }

        Console.WriteLine("== 3. ProtoReader：截断 / 越界 / 非法数据抛 InvalidDataException ==");
        {
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x08 })), "varint 截断");
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x12, 0x05, 0x08 })), "长度前缀超出数据");
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x08, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x01 })), "varint 超过 10 字节");
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x4b })), "不支持的 wire type (group)");
            Check(Throws<InvalidDataException>(() => EnterRoomRsp.Deserialize(new byte[] { 0x00, 0x00 })), "字段号 0");
            Check(EnterRoomRsp.Deserialize(Array.Empty<byte>()).err_code == 0 && GameStartNtf.Deserialize(null).room_id == 0, "空 payload 解析为默认值");
        }

        Console.WriteLine("== 4. uint32 / uint64 / bool 读写 ==");
        {
            var w = new ProtoWriter();
            w.WriteUInt32(1, 0xFFFFFFFFu);
            w.WriteUInt64(2, 0xFEDCBA9876543210UL);
            w.WriteBool(3, true);
            w.WriteVarint(4, -1);
            var r = new ProtoReader(w.ToArray());
            uint u32 = 0; ulong u64 = 0; bool b = false; uint asU32 = 0;
            while (r.ReadTag(out int f, out int wt))
            {
                if (f == 1) u32 = r.ReadUInt32();
                else if (f == 2) u64 = r.ReadUInt64();
                else if (f == 3) b = r.ReadBool();
                else if (f == 4) asU32 = r.ReadUInt32();
                else r.SkipField(wt);
            }
            Check(u32 == 0xFFFFFFFFu && u64 == 0xFEDCBA9876543210UL && b && asU32 == 0xFFFFFFFFu, $"u32={u32:x} u64={u64:x} bool={b} int32(-1) 按 uint32 读={asU32:x}");
            Check(Hex(w.ToArray()).StartsWith("08 ff ff ff ff 0f"), "uint32 不做符号扩展 (5 字节)");
        }

        Console.WriteLine(_fail == 0 ? "全部通过" : $"失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }
}
