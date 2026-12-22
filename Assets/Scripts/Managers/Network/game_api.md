# 战斗服 (Game Server) 接口与协议文档

`game_server` 负责战斗房间、帧同步的确认帧合成与服务器权威校验。它与 `lobby_server` 通过内网 RPC 通信，与客户端通过 **kcp2k (UDP)** 直连通信：控制消息走可靠通道，帧输入 / 确认帧 / 延迟测量走不可靠通道 + 冗余重发，避免 KCP 可靠流的队头阻塞。

代码对应：命令号与常量 `Battle/BattleProtocol.cs`，二进制包 `Battle/BattlePackets.cs`，冗余窗口 `Battle/FrameRedundancy.cs`，客户端驱动 `Battle/LockstepClient.cs` / `LockstepCore.cs`，protobuf 消息 `GameMessages.cs`。

## 错误码定义
范围: -3000 ~ -3999

| 错误码 | 常量名 | 描述 |
| :--- | :--- | :--- |
| 0 | GAME_ERR_OK | 成功 |
| -3001 | GAME_ERR_ROOM_NOT_EXIST | 房间不存在 |
| -3002 | GAME_ERR_ROOM_FULL | 房间已满 |
| -3003 | GAME_ERR_PLAYER_NOT_IN_ROOM | 玩家不在房间内 (含 conn_id / conn_key 校验失败) |
| -3004 | GAME_ERR_INVALID_STATE | 状态不正确 (如游戏已开始仍发送准备) |
| -3005 | GAME_ERR_VERSION_MISMATCH | 客户端逻辑版本 / 逻辑数据与服务器不一致 (返回后断开) |

---

## 1. 跨服 RPC 接口 (Lobby <-> Game)
这些接口是服务端之间的内部调用，客户端无需关注。

### 1.1 `CreateRoom` (Lobby -> Game)
*   **描述**: 大厅服匹配成功后，请求战斗服创建一个独立的房间。
*   **请求 Payload (`CreateRoomReq`)**: 包含 `player_list_json` (JSON 格式的玩家列表字符串)。
*   **响应 Payload (`CreateRoomRsp`)**: 包含 `err_code`、分配的 `room_id`，以及战斗服 kcp2k 地址 (大厅填入 1007 `game_udp_addr`)。

### 1.2 `ReportGameResult` (Game -> Lobby)
*   **描述**: 战斗结束时，战斗服将**校验器裁决的**结果汇报给大厅服结算战绩。
*   **请求 Payload (`GameResultNtf`)**: 包含 `room_id`, `p1_uid` (uint32), `p2_uid` (uint32), 以及 `winner_uid` (uint32，0 代表平局)。

---

## 2. 连接与封包

### 2.1 连接拓扑
*   game_server 直接起 kcp2k `KcpServer` 监听战斗 UDP 端口。匹配成功 (1007 `MatchGameNtf`) 的字段 5 `game_udp_addr` 给出地址 (`ip:port` / `host:port` / `[ipv6]:port`)；为空时客户端回退为网关 IP + 鉴权返回的 `udp_port`。
*   没有网关 UDP 头 (原 9 字节 `[conn_id][key][type]`)：连接凭证在 2001 中携带。
*   如需经网关中转，网关只能**原样转发 UDP 数据报**，不能塞进 gRPC 双向流 (TCP 会把队头阻塞带回来)。

### 2.2 kcp2k 配置 (两端一致，`BattleNetConfig`)

| 参数 | 值 |
| :--- | :--- |
| Mtu | 1200 |
| NoDelay | true |
| Interval | 10 ms |
| FastResend | 2 |
| CongestionWindow | false |
| Timeout | 10000 ms (掉线判定) |

### 2.3 通道与封包
kcp2k 两个通道都保留消息边界，**不需要长度前缀**，每条消息统一为 `[CmdID u16 大端][Payload]`：

| 通道 | CmdID | Payload |
| :--- | :--- | :--- |
| Reliable | 2001~2003、2006~2011、2014 | protobuf (下方定义) |
| Unreliable | 2004、2005、2012、2013 | 定长二进制，全部大端 |

kcp2k 握手 (cookie) 完成前发送的可靠消息由客户端排队，连上后按序发出；不可靠消息丢弃 (帧协议自带冗余与重发)。

---

## 3. 消息

### 通用数据结构
```protobuf
message RoomSnapshot {
    int32 room_id = 1;
    // 例如: [{"uid":12345, "nickname":"Player1", "character_id":1}, ...]
    string player_list_json = 2;
}
```

### 进房流程
`2001 EnterRoomReq` → (选人确认) `2010 LineupReq` + `2002 PlayerReadyReq` → 全员提交阵容后 `2011 LineupNtf` → 全员准备后 `2003 GameStartNtf` → 帧同步 (`2004` / `2005`) → 结束 `2006` / `2007`。**2011 必须早于 2003。**

### CmdID: 2001 - 进入房间 (Reliable)
*   **请求: EnterRoomReq**
    ```protobuf
    message EnterRoomReq {
        int32 room_id = 1;
        uint32 conn_id = 2;        // 网关鉴权返回的 conn_id
        uint32 conn_key = 3;       // 网关鉴权返回的 key
        string logic_version = 4;  // GameConfig.LOGIC_VERSION
        string data_hash = 5;      // 逻辑数据包的 FNV-1a 64 (16 位小写十六进制)
    }
    ```
    服务器校验 conn_id / conn_key 为网关签发且属于该房间 (否则 -3003)；`logic_version` / `data_hash` 与服务器加载的逻辑不一致时返回 **-3005** 并断开 (否则校验器必然判不同步)。
*   **响应: EnterRoomRsp**: `message EnterRoomRsp { int32 err_code = 1; RoomSnapshot snapshot = 2; int32 my_game_id = 3; }` (`my_game_id` = 输入槽位 = 角色阵营：1P / 2P)

### CmdID: 2002 - 玩家准备 (Reliable)
*   **请求: PlayerReadyReq**: `message PlayerReadyReq { int32 room_id = 1; }` (选人确认后紧跟 2010 发送)
*   **响应: PlayerReadyRsp**: `message PlayerReadyRsp { int32 err_code = 1; }`

### CmdID: 2003 - 游戏开始通知 (Reliable，Server 推送)
*   **通知: GameStartNtf**: `message GameStartNtf { int32 room_id = 1; }`
*   全员准备且 2011 已广播后下发。**服务器不按 33ms 主动推帧**：帧节奏由客户端定时器驱动 (见 4.1)。

### CmdID: 2004 - 输入上报 (Unreliable，C→S)
```
[ackFrame u32]    客户端已连续收到的最大确认帧号 (服务器据此裁剪 2005 冗余)
[firstFrame u32]  本包第一个输入的帧号
[count u8]        1..32
count × [Joystick u8][Buttons u8]
```
*   客户端每个逻辑步发一次，内容为「服务器已确认收到的输入帧 + 1」到「最新输入帧」，最多 32 帧 (约 1 秒断流可补回)；全部已确认时只带最新一帧 (用于带上 ackFrame)。
*   Joystick：0~7 为 8 方向，255 为无移动。Buttons 为 `ButtonMask` (bit0 Attack, bit1 Skill1, bit2 Skill2, bit3 Ultimate, bit4 Substitution, bit5 Secret, bit6 Summon, bit7 预留)。
*   服务器校验：帧号落在 `[已确认帧 + 1, 已确认帧 + MaxInputLead]` (默认 `LOGIC_FPS` 帧)；Joystick ∈ {0..7, 255}；已确认帧的迟到输入丢弃；同一帧重复输入以第一次为准。非法包计数，超阈值断开。

### CmdID: 2005 - 确认帧 (Unreliable，S→C)
```
[inputAck u32]    服务器已连续收到该玩家输入的最大帧号 (含超时填充推进的帧)
[firstFrame u32]
[count u8]        1..64
[playerCount u8]
count × playerCount × [Joystick u8][Buttons u8]   按 game_id 1..playerCount 顺序
```
*   发给每个客户端的是「该客户端 ackFrame + 1」到「最新确认帧」，单包最多 64 帧，超出分多包。
*   产生新确认帧时立即发；客户端 ack 落后且距上次发送 ≥ 33ms 时重发 (覆盖没有新帧时的丢包)。
*   客户端按帧号去重后逐帧交给帧同步 (`LockstepCore.AddServerFrame`，幂等)；开局 (2003) 前到达的 2005 丢弃且不确认，等服务器重发。

### CmdID: 2006 - 客户端上报游戏结束 (Reliable)
*   **请求: GameOverReq**: `message GameOverReq { int32 room_id = 1; uint32 winner_uid = 2; int32 p1_hp = 3; int32 p2_hp = 4; int32 winner_game_id = 5; }`
    *   3v3 整场结束时上报本端算出的结果：`winner_game_id` 为获胜方 (1 / 2，0 平局)，`winner_uid` 不填 (服务器按 game_id 映射)，`p1_hp` / `p2_hp` 为最后一回合剩余血量。
    *   **服务器只做比对与日志**，结果以服务器校验器为准 (见 5)。
*   **响应: GameOverRsp**: `message GameOverRsp { int32 err_code = 1; }`

### CmdID: 2007 - 服务器裁定游戏结束 (Reliable，Server 推送)
*   **通知: GameOverNtf**: `message GameOverNtf { int32 room_id = 1; uint32 winner_uid = 2; int32 winner_game_id = 3; int32 reason = 4; }`
    *   `reason`：0 正常结束 / 1 对方掉线 / 2 超时强制结束。`winner_game_id` 0 为平局，`winner_uid` 由服务器按 game_id 映射。
    *   客户端已显示整场结算时忽略；对局未结束 (如对方掉线) 时提示并回到大厅。

### CmdID: 2008 - 发送表情 (Reliable)
*   **请求: EmojiReq**: `message EmojiReq { int32 room_id = 1; int32 emoji_id = 2; }` (`emoji_id` 为表情面板中的序号，从 0 开始)
*   服务器不做逻辑处理，以 2009 广播给房间内所有玩家 (含发送者)。

### CmdID: 2009 - 表情广播 (Reliable，Server 推送)
*   **通知: EmojiNtf**: `message EmojiNtf { int32 game_id = 1; int32 emoji_id = 2; }` (`game_id` 为发送者)。表情不进入帧同步，不影响逻辑。

### CmdID: 2010 - 提交出战阵容 (Reliable)
*   **请求: LineupReq**
    ```protobuf
    message LineupMember { int32 character_id = 1; string secret = 2; } // secret 为空表示不佩戴
    message LineupReq { int32 room_id = 1; repeated LineupMember members = 2; } // 按出战顺序，最多 3 人
    ```

### CmdID: 2011 - 双方阵容广播 (Reliable，Server 推送)
*   **通知: LineupNtf**
    ```protobuf
    message PlayerLineup { int32 game_id = 1; repeated LineupMember members = 2; }
    message LineupNtf { repeated PlayerLineup lineups = 1; }
    ```
*   房间内所有玩家都提交阵容后广播，**必须早于 2003**；客户端与服务器校验器都按它构建对局 (槽位、出生点、`HpMode.Normal` 双端一致)。

### CmdID: 2012 - 延迟测量 (Unreliable，C→S)
```
[seq u32][clientTimeMs u32][myRttMs u16]
```
每秒 2 次；`myRttMs` 为客户端自己测得的平滑往返延迟 (尚未测得为 0)。

### CmdID: 2013 - 延迟表 (Unreliable，S→C)
```
[seq u32][clientTimeMs u32 原样回传][playerCount u8] × [gameId u8][rttMs u16]
```
客户端用回传时间算自己的 RTT，用表中其他玩家的值调 `LockstepManager.ReportPing` 显示对方延迟。

### CmdID: 2014 - 状态哈希上报 (Reliable，C→S)
*   `message StateHashReport { uint32 frame_id = 1; uint64 hash = 2; }`
*   客户端每 `LOGIC_FPS` 帧 (第 30、60、… 帧执行后) 上报一次 `BattleSession.ComputeStateHash()`。服务器与自己同帧的哈希比对，不一致时记录玩家与帧号并落盘回放，不中断对局。

---

## 4. 核心机制

1.  **时钟由客户端驱动** (`.agents/rules.md` 二.4，`LockstepCore`)：客户端按 1/30 秒步进，每步先上报输入 (目标帧 = 当前帧 + 1 + 输入延迟，联机 `OnlineInputDelayFrames = 2`，开局一次登记帧 1..3)，再执行下一个确认帧；确认帧没到就停等，不预测、不回滚；积压超过 2 帧时追帧 (每步最多 3 帧)；单次 Update 最多 4 步，落后更多时丢弃积累的时间。
2.  **确认帧合成** (服务器不按固定间隔 Tick)：
    *   帧 N 在**全部在线玩家**的 N 帧输入到齐时立即确认并下发。
    *   防一人拖死全场：从帧 N 的第一份输入到达起计时，超过 `FrameWaitTimeoutMs` (默认 200) 仍缺的玩家**复制其上一帧输入**填充，计入该玩家的填充计数。
3.  **掉线**：kcp2k 超时 (10s) 或断开时判留下的玩家胜，广播 2007 (reason 1) 并上报大厅。
4.  **3v3 车轮战**：回合、换人、胜负全部由逻辑帧 (`BattleMatch`) 确定性推进；阵容最多 3 人，整场上限约 6 分钟。

---

## 5. 服务器权威校验

1.  每个房间一个 `BattleSession`，按 2011 阵容构建，按确认帧**广播出去的顺序和内容**逐帧 Tick (先广播后校验，不阻塞下发)。服务器启动时预加载全部角色模板，之后只读。
2.  客户端 2014 与服务器同帧哈希比对；第一次不一致时记录玩家、帧号并落盘回放。
3.  **结果以服务器为准**：服务器 `BattleMatch` 进入 `Finished` 时得出结果，广播 2007 并上报大厅；2006 只做比对和日志。
4.  兜底：整场确认帧超过上限 (默认 10 分钟 × 30 帧) 强制结束 (reason 2，按校验器当前状态判定)；双方都不上报 2006 也按校验器结果结算。
5.  每局落盘回放 (`BattleReplay`：逻辑版本、data_hash、房间、双方 uid 与阵容、全部确认帧、每 30 帧服务器哈希、结果)，无头客户端 `--verify-replay` 可离线复现裁决。
6.  服务器部署的镜像版本与线上客户端包不一致时，不开启「服务器结果覆盖客户端」，只记录不同步日志。
