using System;

namespace KiHan.Network
{
    /// <summary>
    /// 大厅命令号 (WebSocket 网关通道，每条消息 [CmdID u16 大端][Protobuf])，见 lobby-api.md
    /// </summary>
    public static class LobbyCmd
    {
        public const ushort Login = 1001;
        public const ushort Logout = 1002;
        public const ushort CreateRole = 1003;
        public const ushort CreateRoleNtf = 1004;
        public const ushort MatchGame = 1005;
        public const ushort MatchStop = 1006;
        public const ushort MatchGameNtf = 1007;
        public const ushort GetPlayerData = 1008;
        public const ushort GetOnlineCount = 1009;
    }

    public class PlayerInfo
    {
        public uint uid;
        public string nickname;
        public string data_json;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (uid != 0) writer.WriteVarint(1, (int)uid);
            if (!string.IsNullOrEmpty(nickname)) writer.WriteString(2, nickname);
            if (!string.IsNullOrEmpty(data_json)) writer.WriteString(3, data_json);
            return writer.ToArray();
        }

        public static PlayerInfo Deserialize(byte[] data)
        {
            PlayerInfo obj = new PlayerInfo();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.uid = (uint)reader.ReadInt32();
                else if (fieldNumber == 2) obj.nickname = reader.ReadString();
                else if (fieldNumber == 3) obj.data_json = reader.ReadString();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class LoginReq
    {
        public byte[] Serialize()
        {
            return new byte[0];
        }

        public static LoginReq Deserialize(byte[] data)
        {
            return new LoginReq();
        }
    }

    // 1002：登出大厅
    public class LogoutReq
    {
        public byte[] Serialize()
        {
            return new byte[0];
        }

        public static LogoutReq Deserialize(byte[] data)
        {
            return new LogoutReq();
        }
    }

    public class LogoutRsp
    {
        public int err_code;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            return writer.ToArray();
        }

        public static LogoutRsp Deserialize(byte[] data)
        {
            var obj = new LogoutRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class LoginRsp
    {
        public int err_code;
        public PlayerInfo player;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            if (player != null) writer.WriteMessage(2, player.Serialize());
            return writer.ToArray();
        }

        public static LoginRsp Deserialize(byte[] data)
        {
            LoginRsp obj = new LoginRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else if (fieldNumber == 2) obj.player = PlayerInfo.Deserialize(reader.ReadMessage());
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class CreateRoleReq
    {
        public string nickname;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (!string.IsNullOrEmpty(nickname)) writer.WriteString(1, nickname);
            return writer.ToArray();
        }

        public static CreateRoleReq Deserialize(byte[] data)
        {
            var obj = new CreateRoleReq();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.nickname = reader.ReadString();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class CreateRoleRsp
    {
        public int err_code;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            return writer.ToArray();
        }

        public static CreateRoleRsp Deserialize(byte[] data)
        {
            CreateRoleRsp obj = new CreateRoleRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class CreateRoleNtf
    {
        public byte[] Serialize()
        {
            return new byte[0];
        }

        public static CreateRoleNtf Deserialize(byte[] data)
        {
            return new CreateRoleNtf();
        }
    }

    public class GetOnlineCountReq
    {
        public byte[] Serialize()
        {
            return new byte[0];
        }

        public static GetOnlineCountReq Deserialize(byte[] data)
        {
            return new GetOnlineCountReq();
        }
    }

    public class GetOnlineCountRsp
    {
        public int err_code;
        public int online_count;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            if (online_count != 0) writer.WriteVarint(2, online_count);
            return writer.ToArray();
        }

        public static GetOnlineCountRsp Deserialize(byte[] data)
        {
            GetOnlineCountRsp obj = new GetOnlineCountRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else if (fieldNumber == 2) obj.online_count = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class GetPlayerDataReq
    {
        public byte[] Serialize()
        {
            return new byte[0];
        }

        public static GetPlayerDataReq Deserialize(byte[] data)
        {
            return new GetPlayerDataReq();
        }
    }

    public class GetPlayerDataRsp
    {
        public int err_code;
        public PlayerInfo player;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            if (player != null) writer.WriteMessage(2, player.Serialize());
            return writer.ToArray();
        }

        public static GetPlayerDataRsp Deserialize(byte[] data)
        {
            GetPlayerDataRsp obj = new GetPlayerDataRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else if (fieldNumber == 2) obj.player = PlayerInfo.Deserialize(reader.ReadMessage());
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class MatchGameReq
    {
        public int character_id;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (character_id != 0) writer.WriteVarint(1, character_id);
            return writer.ToArray();
        }

        public static MatchGameReq Deserialize(byte[] data)
        {
            var obj = new MatchGameReq();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.character_id = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class MatchGameRsp
    {
        public int err_code;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            return writer.ToArray();
        }

        public static MatchGameRsp Deserialize(byte[] data)
        {
            MatchGameRsp obj = new MatchGameRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    public class MatchStopReq
    {
        public byte[] Serialize()
        {
            return new byte[0];
        }

        public static MatchStopReq Deserialize(byte[] data)
        {
            return new MatchStopReq();
        }
    }

    public class MatchStopRsp
    {
        public int err_code;
        public bool success;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            if (success) writer.WriteBool(2, true);
            return writer.ToArray();
        }

        public static MatchStopRsp Deserialize(byte[] data)
        {
            MatchStopRsp obj = new MatchStopRsp();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else if (fieldNumber == 2) obj.success = reader.ReadInt32() == 1;
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }

    /// <summary>
    /// 1007 匹配成功：message MatchGameNtf { int32 err_code = 1; string room_id = 2; int32 position = 3; string room_snapshot_json = 4; string game_udp_addr = 5; }
    /// game_udp_addr 为战斗服 kcp2k 监听地址 ("ip:port")；为空时回退为网关 IP + 鉴权返回的 udp_port
    /// </summary>
    public class MatchGameNtf
    {
        public int err_code;
        public string room_id;
        public int position;
        public string room_snapshot_json;
        public string game_udp_addr;

        public byte[] Serialize()
        {
            ProtoWriter writer = new ProtoWriter();
            if (err_code != 0) writer.WriteVarint(1, err_code);
            writer.WriteString(2, room_id);
            if (position != 0) writer.WriteVarint(3, position);
            writer.WriteString(4, room_snapshot_json);
            writer.WriteString(5, game_udp_addr);
            return writer.ToArray();
        }

        public static MatchGameNtf Deserialize(byte[] data)
        {
            MatchGameNtf obj = new MatchGameNtf();
            ProtoReader reader = new ProtoReader(data);
            while (reader.ReadTag(out int fieldNumber, out int wireType))
            {
                if (fieldNumber == 1) obj.err_code = reader.ReadInt32();
                else if (fieldNumber == 2) obj.room_id = reader.ReadString();
                else if (fieldNumber == 3) obj.position = reader.ReadInt32();
                else if (fieldNumber == 4) obj.room_snapshot_json = reader.ReadString();
                else if (fieldNumber == 5) obj.game_udp_addr = reader.ReadString();
                else reader.SkipField(wireType);
            }
            return obj;
        }
    }
}
