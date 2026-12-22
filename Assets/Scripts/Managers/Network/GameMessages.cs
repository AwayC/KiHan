using System;
using System.Collections.Generic;
using KiHan.Logic;

namespace KiHan.Network
{
    public class RoomSnapshot
    {
        public int room_id;
        public string player_list_json;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (room_id != 0) writer.WriteVarint(1, room_id);
            writer.WriteString(2, player_list_json);
            return writer.ToArray();
        }

        public static RoomSnapshot Deserialize(byte[] data)
        {
            RoomSnapshot obj = new RoomSnapshot();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.room_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.player_list_json = reader.ReadString();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    /// <summary>
    /// 2001 进房：message EnterRoomReq { int32 room_id = 1; uint32 conn_id = 2; uint32 conn_key = 3; string logic_version = 4; string data_hash = 5; }
    /// conn_id / conn_key 为网关鉴权签发的连接凭证 (战斗通道直连 game_server 时用于身份校验)；
    /// logic_version / data_hash 为本端运行的逻辑版本与数据包哈希 (BattleIdentity)，与服务器不一致时返回 -3005 并断开
    /// </summary>
    public class EnterRoomReq
    {
        public int room_id;
        public uint conn_id;
        public uint conn_key;
        public string logic_version;
        public string data_hash;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (room_id != 0) writer.WriteVarint(1, room_id);
            if (conn_id != 0) writer.WriteUInt32(2, conn_id);
            if (conn_key != 0) writer.WriteUInt32(3, conn_key);
            writer.WriteString(4, logic_version);
            writer.WriteString(5, data_hash);
            return writer.ToArray();
        }

        public static EnterRoomReq Deserialize(byte[] data)
        {
            var obj = new EnterRoomReq();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.room_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.conn_id = reader.ReadUInt32();
                else if (fieldNumber == 3) obj.conn_key = reader.ReadUInt32();
                else if (fieldNumber == 4) obj.logic_version = reader.ReadString();
                else if (fieldNumber == 5) obj.data_hash = reader.ReadString();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class EnterRoomRsp
    {
        public int err_code;
        public RoomSnapshot snapshot;
        public int my_game_id;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            if (snapshot != null) writer.WriteMessage(2, snapshot.Serialize());
            if (my_game_id != 0) writer.WriteVarint(3, my_game_id);
            return writer.ToArray();
        }

        public static EnterRoomRsp Deserialize(byte[] data)
        {
            EnterRoomRsp obj = new EnterRoomRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else if (fieldNumber == 2) obj.snapshot = RoomSnapshot.Deserialize(reader.ReadMessage());
                else if (fieldNumber == 3) obj.my_game_id = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class PlayerReadyReq
    {
        public int room_id;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (room_id != 0) writer.WriteVarint(1, room_id);
            return writer.ToArray();
        }

        public static PlayerReadyReq Deserialize(byte[] data)
        {
            var obj = new PlayerReadyReq();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.room_id = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class PlayerReadyRsp
    {
        public int err_code;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            return writer.ToArray();
        }

        public static PlayerReadyRsp Deserialize(byte[] data)
        {
            PlayerReadyRsp obj = new PlayerReadyRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class GameStartNtf
    {
        public int room_id;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (room_id != 0) writer.WriteVarint(1, room_id);
            return writer.ToArray();
        }

        public static GameStartNtf Deserialize(byte[] data)
        {
            GameStartNtf obj = new GameStartNtf();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.room_id = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    // 2004
    public class PlayerFrameInput
    {
        public byte[] raw_input;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (raw_input != null && raw_input.Length > 0)
            {
                writer.WriteMessage(1, raw_input);
            }
            return writer.ToArray();
        }
    }

    // RoomFrameUpdate (2005)
    public class RoomFrameUpdate
    {
        public RoomFrame frame;

        public static RoomFrameUpdate Deserialize(byte[] data)
        {
            RoomFrameUpdate obj = new RoomFrameUpdate();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1)
                {
                    obj.frame = DeserializeRoomFrame(reader.ReadMessage());
                }
                else reader.SkipField(wireType);
            }
            return obj;
        }

        private static RoomFrame DeserializeRoomFrame(byte[] data)
        {
            RoomFrame frame = new RoomFrame();
            frame.InputFrames = new Dictionary<byte, InputFrame>();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) frame.FrameId = (uint)reader.ReadInt32();
                else if (fieldNumber == 2) { /* player_count */ reader.ReadInt32(); }
                else if (fieldNumber == 3) 
                {
                    // Map deserialization
                    byte[] entryData = reader.ReadMessage();
                    ProtoReader mapReader = new ProtoReader(entryData);
                    int key = 0;
                    byte[] val = null;
                    while (mapReader.ReadTag(out int mapField, out int mapWire))
                    {
                        if (mapField == 1) key = mapReader.ReadInt32();
                        else if (mapField == 2) val = mapReader.ReadMessage();
                        else mapReader.SkipField(mapWire);
                    }

                    if (val != null && val.Length >= 2)
                    {
                        InputFrame input = new InputFrame();
                        // 2 bytes raw_input format: [Joystick(1)][Buttons(1)]
                        input.FrameId = frame.FrameId;
                        input.JoyStickDir = val[0];
                        input.Buttons = (ButtonMask)val[1];
                        frame.InputFrames[(byte)key] = input;
                    }
                }
                else reader.SkipField(wireType);
            }
            return frame;
        }
    }

    public class GameOverReq
    {
        public int room_id;
        public uint winner_uid;
        public int p1_hp;
        public int p2_hp;

        /// <summary>获胜方 game_id (1 / 2)，0 为平局；客户端按 game_id 判定胜负，不需要知道对方 uid</summary>
        public int winner_game_id;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (room_id != 0) writer.WriteVarint(1, room_id);
            if (winner_uid != 0) writer.WriteVarint(2, (int)winner_uid);
            if (p1_hp != 0) writer.WriteVarint(3, p1_hp);
            if (p2_hp != 0) writer.WriteVarint(4, p2_hp);
            if (winner_game_id != 0) writer.WriteVarint(5, winner_game_id);
            return writer.ToArray();
        }

        public static GameOverReq Deserialize(byte[] data)
        {
            var obj = new GameOverReq();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.room_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.winner_uid = reader.ReadUInt32();
                else if (fieldNumber == 3) obj.p1_hp = reader.ReadInt32();
                else if (fieldNumber == 4) obj.p2_hp = reader.ReadInt32();
                else if (fieldNumber == 5) obj.winner_game_id = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class GameOverRsp
    {
        public int err_code;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            return writer.ToArray();
        }

        public static GameOverRsp Deserialize(byte[] data)
        {
            GameOverRsp obj = new GameOverRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    /// <summary>
    /// 2007 服务器裁定结束：message GameOverNtf { int32 room_id = 1; uint32 winner_uid = 2; int32 winner_game_id = 3; int32 reason = 4; }
    /// 结果以服务器校验器为准 (2006 只做比对)；winner_game_id 1 / 2，0 平局；reason 见 GameOverReason (0 正常 / 1 对方掉线 / 2 超时强制结束)
    /// </summary>
    public class GameOverNtf
    {
        public int room_id;
        public uint winner_uid;
        public int winner_game_id;
        public int reason;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (room_id != 0) writer.WriteVarint(1, room_id);
            if (winner_uid != 0) writer.WriteUInt32(2, winner_uid);
            if (winner_game_id != 0) writer.WriteVarint(3, winner_game_id);
            if (reason != 0) writer.WriteVarint(4, reason);
            return writer.ToArray();
        }

        public static GameOverNtf Deserialize(byte[] data)
        {
            GameOverNtf obj = new GameOverNtf();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.room_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.winner_uid = (uint)reader.ReadInt32();
                else if (fieldNumber == 3) obj.winner_game_id = reader.ReadInt32();
                else if (fieldNumber == 4) obj.reason = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    // 2008：发送表情
    public class EmojiReq
    {
        public int room_id;
        public int emoji_id;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (room_id != 0) writer.WriteVarint(1, room_id);
            writer.WriteVarint(2, emoji_id);
            return writer.ToArray();
        }

        public static EmojiReq Deserialize(byte[] data)
        {
            var obj = new EmojiReq();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.room_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.emoji_id = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    // 2009：表情广播 (发送者自己也会收到)
    public class EmojiNtf
    {
        public int game_id;
        public int emoji_id;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (game_id != 0) writer.WriteVarint(1, game_id);
            writer.WriteVarint(2, emoji_id);
            return writer.ToArray();
        }

        public static EmojiNtf Deserialize(byte[] data)
        {
            EmojiNtf obj = new EmojiNtf();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.game_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.emoji_id = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    /// <summary>
    /// 阵容中的一个角色：message LineupMember { int32 character_id = 1; string secret = 2; }
    /// </summary>
    public class LineupMember
    {
        public int character_id;
        public string secret;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            writer.WriteVarint(1, character_id);
            writer.WriteString(2, secret);
            return writer.ToArray();
        }

        public static LineupMember Deserialize(byte[] data)
        {
            var obj = new LineupMember();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.character_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.secret = reader.ReadString();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    // 2010：提交出战阵容 (按出战顺序)
    public class LineupReq
    {
        public int room_id;
        public List<LineupMember> members = new List<LineupMember>();

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (room_id != 0) writer.WriteVarint(1, room_id);
            foreach (LineupMember member in members) writer.WriteMessage(2, member.Serialize());
            return writer.ToArray();
        }

        public static LineupReq Deserialize(byte[] data)
        {
            var obj = new LineupReq();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.room_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.members.Add(LineupMember.Deserialize(reader.ReadMessage()));
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    /// <summary>
    /// 一名玩家的阵容：message PlayerLineup { int32 game_id = 1; repeated LineupMember members = 2; }
    /// </summary>
    public class PlayerLineup
    {
        public int game_id;
        public List<LineupMember> members = new List<LineupMember>();

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (game_id != 0) writer.WriteVarint(1, game_id);
            foreach (LineupMember member in members) writer.WriteMessageAlways(2, member.Serialize());
            return writer.ToArray();
        }

        public static PlayerLineup Deserialize(byte[] data)
        {
            var obj = new PlayerLineup();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.game_id = reader.ReadInt32();
                else if (fieldNumber == 2) obj.members.Add(LineupMember.Deserialize(reader.ReadMessage()));
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    // 2011：双方阵容 (双方都提交后广播，须早于 2003 GameStartNtf)
    public class LineupNtf
    {
        public List<PlayerLineup> lineups = new List<PlayerLineup>();

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            foreach (PlayerLineup lineup in lineups) writer.WriteMessageAlways(1, lineup.Serialize());
            return writer.ToArray();
        }

        public static LineupNtf Deserialize(byte[] data)
        {
            var obj = new LineupNtf();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.lineups.Add(PlayerLineup.Deserialize(reader.ReadMessage()));
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    /// <summary>
    /// 2014 状态哈希上报 (Reliable，C→S)：message StateHashReport { uint32 frame_id = 1; uint64 hash = 2; }
    /// 客户端每 HashReportInterval (LOGIC_FPS) 帧上报一次执行完该帧后的 BattleSession.ComputeStateHash()，服务器与校验器同帧比对
    /// </summary>
    public class StateHashReport
    {
        public uint frame_id;
        public ulong hash;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (frame_id != 0) writer.WriteUInt32(1, frame_id);
            if (hash != 0) writer.WriteUInt64(2, hash);
            return writer.ToArray();
        }

        public static StateHashReport Deserialize(byte[] data)
        {
            var obj = new StateHashReport();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.frame_id = reader.ReadUInt32();
                else if (fieldNumber == 2) obj.hash = reader.ReadUInt64();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }
}
