# KiHan 网关客户端接入文档

本文档描述了客户端如何与 KiHan Gateway（网关）建立连接、完成认证，以及收发业务数据的协议格式。

大厅等业务走网关 **WebSocket**；战斗走战斗服的 **kcp2k (UDP)** 直连通道 (见第 3 节与 `game_api.md`)。**所有业务通讯必须先建立 WebSocket 连接完成认证。**

## 1. WebSocket 建立与认证

客户端首选通过 WebSocket 连接网关，并通过 URL 参数传递 Token 完成鉴权。

*   **连接地址**: `ws://<Gateway_IP>:<Gateway_Port>/ws?token=<Your_Token>`
*   **协议类型**: 必须使用二进制格式（`binaryType = "arraybuffer"`）

### 1.1 认证响应 (Auth Response)
连接成功建立的瞬间，网关会下发一条 **JSON 格式的文本消息** 作为鉴权结果。

**成功响应示例:**
```json
{
    "code": 0,
    "msg": "Success",
    "conn_id": 12345,   // 你的连接标识 ID (进战斗服 2001 EnterRoomReq 时携带)
    "key": 67890,       // 你的安全密钥 Key (进战斗服 2001 EnterRoomReq 时携带)
    "udp_port": 8888    // 战斗 UDP 端口 (1007 未给出 game_udp_addr 时，用网关 IP + 该端口连接战斗服)
}
```
*   **注意**：客户端需要将 `conn_id` 和 `key` 在内存中保存下来。如果收到 `code != 0`，说明 Token 无效，连接会被网关断开。

---

## 2. WebSocket 业务通讯格式 (核心)

收到鉴权成功的 JSON 后，后续所有的收发消息都必须是 **二进制 (Binary / ArrayBuffer)**。

得益于 WebSocket 自带的消息边界，客户端**不需要处理粘包，也不需要拼接长度前缀**。

### 2.1 数据帧格式

| 偏移 (Offset) | 长度 (Length) | 数据类型 | 说明 |
| :--- | :--- | :--- | :--- |
| 0 | 2 字节 | uint16 (大端序 BigEndian) | **CmdID**: 业务命令字。`< 2000` 会路由给 Lobby，`>= 2000` 路由给 Game。 |
| 2 | 变长 | bytes | **Payload**: 具体的 Protobuf 序列化二进制数据。如果没有数据则为空。 |

### 2.2 JavaScript / TypeScript 示例代码

```javascript
const token = "my_test_token";
const ws = new WebSocket(`ws://127.0.0.1:8080/ws?token=${token}`);
ws.binaryType = "arraybuffer"; // 必须设置为二进制

let isAuthed = false;
let connId = 0;
let connKey = 0;
let udpPort = 0;

ws.onmessage = (event) => {
    // 1. 处理首次鉴权响应 (JSON文本)
    if (!isAuthed && typeof event.data === "string") {
        const res = JSON.parse(event.data);
        if (res.code === 0) {
            isAuthed = true;
            connId = res.conn_id;
            connKey = res.key;
            udpPort = res.udp_port;
            console.log("鉴权成功！可以开始发送业务数据了。");
        } else {
            console.error("鉴权失败:", res.msg);
        }
        return;
    }

    // 2. 处理业务消息 (二进制)
    if (isAuthed && event.data instanceof ArrayBuffer) {
        const view = new DataView(event.data);
        // 读取前 2 个字节作为 CmdID (大端序)
        const cmdId = view.getUint16(0, false); 
        // 截取剩余部分作为 Protobuf 数据
        const payload = new Uint8Array(event.data, 2); 
        
        console.log(`收到业务包 CmdID: ${cmdId}, Payload长度: ${payload.length}`);
        // TODO: 将 payload 交给 protobuf 解析
    }
};

// 发送业务数据封装函数
function sendPacket(cmdId, protobufBytes) {
    if (!isAuthed) return;
    
    // 总长度 = 2字节 CmdID + protobuf数据长度
    const buffer = new ArrayBuffer(2 + protobufBytes.length);
    const view = new DataView(buffer);
    
    // 1. 写入 CmdID (大端序)
    view.setUint16(0, cmdId, false); 
    
    // 2. 写入 Protobuf 数据
    const payloadView = new Uint8Array(buffer, 2);
    payloadView.set(protobufBytes);
    
    // 3. 发送
    ws.send(buffer);
}
```

---

## 3. 战斗通道 (kcp2k / UDP)

战斗不经过网关的 WebSocket，也不再使用原来的「9 字节网关头 + KCP 字节流 + 2 字节长度前缀」格式。

*   **地址**：匹配成功 (1007 `MatchGameNtf`) 的 `game_udp_addr` (`ip:port`)；为空时用网关 IP + 鉴权响应的 `udp_port`。
*   **传输**：kcp2k V1.41 (客户端源码 `Assets/Scripts/3rd/kcp2k`)，参数 Mtu 1200、NoDelay、Interval 10ms、FastResend 2、无拥塞窗口、Timeout 10000ms，两端一致 (`BattleNetConfig`)。
*   **鉴权**：kcp2k 自带握手 (cookie)；连上后第一条可靠消息为 2001 `EnterRoomReq`，携带 WS 鉴权得到的 `conn_id` / `key` 以及本端逻辑版本与数据哈希。
*   **封包**：kcp2k 的可靠 / 不可靠通道都保留消息边界，每条消息为 `[CmdID u16 大端][Payload]`，**不需要长度前缀**。控制消息 (2001~2003、2006~2011、2014，protobuf) 走可靠通道；帧输入 / 确认帧 / 延迟测量 (2004、2005、2012、2013，定长二进制) 走不可靠通道并自带冗余与重发。
*   **实现**：`Battle/KcpBattleChannel.cs` (收发与封包，Unity 与无头客户端共用)、`KcpNetworkManager.cs` (Unity 主线程驱动)。

各消息的字段与二进制布局见 `game_api.md`。
