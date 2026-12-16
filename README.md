# Cnoawa · Anoawa 联机节点

Cnoawa 是 [Anoawa](https://github.com/GBTP/Anoawa) 的独立游戏节点。Bnoawa 负责账号、分配房号、列出房间和签发短期连接票据。Cnoawa 在本地验签，维护房间、投票、准备、成绩和观战。API 升级期间，已连入节点的对局仍可继续。选取随机谱面和下载资源仍依赖相应的在线服务。

## 运行

需要 .NET 10 SDK 和管理员签发的节点注册密钥。部署编译成品时需要 ASP.NET Core 10 运行时。下列示例使用占位域名，启动前通过服务的环境文件设置 `NODE_REGISTRATION_KEY`。

```sh
dotnet build src/Cnoawa/Cnoawa.csproj -c Release
dotnet test Cnoawa.slnx -c Release

# TCP 直连
dotnet run --project src/Cnoawa -c Release --no-build -- \
  7776 https://api.example.org play.example.org "比赛节点" "欢迎"

# 官方节点仅提供 WSS。外层 nginx 和 CDN 需要预先接通，下文有配置
CNOAWA_WS_PORT=7777 CNOAWA_MAX_ROOMS=5 CNOAWA_DRAIN_FILE=/run/cnoawa/drain \
  dotnet run --project src/Cnoawa -c Release --no-build -- \
  0 https://api.example.org - "官方节点" "欢迎"

# 同一进程接受两种连接。两个入口的玩家可以进入同一房间
CNOAWA_WS_PORT=7777 CNOAWA_MAX_ROOMS=5 \
  dotnet run --project src/Cnoawa -c Release --no-build -- \
  7776 https://api.example.org play.example.org "双线路节点" "欢迎"
```

命令行参数顺序为 `<tcpPort> <apiUrl> <publicAddress> [name] [message] [registrationKey]`。建议用环境变量提供密钥。`run.sh` 接受同一组参数，退出后会拉取代码、重新构建并启动。升级前请先停止分配新房，等当前房间全部结束。

| 配置 | 用途 |
| --- | --- |
| `tcpPort` | 公网直连使用 1024 至 65535。填 0 关闭 TCP 入口，同时必须启用 WebSocket |
| `publicAddress` | TCP 公网 IPv4 或域名。仅用 WSS 时传 `-`，API 对外只列出配置的 WSS 入口 |
| `CNOAWA_WS_PORT` | 缺省为 0。正值启用 `127.0.0.1:<port>/ws`，由同机代理处理 TLS |
| `CNOAWA_MAX_ROOMS` | 1 至 100，默认 50。节点建房硬上限与 API 上报一致。小型同机试运行建议从 5 开始 |
| `CNOAWA_DRAIN_FILE` | 指定文件存在时拒绝新建房，老房仍可继续和加入。删除该文件恢复。API 在下一次心跳获知变更 |

## WSS 和 CDN

每个节点实例使用独立的注册密钥。先在 Bnoawa 的持久化配置中设置以**注册密钥数字 ID** 为索引的入口。下面示例的 ID 是 42。入口由管理员配置，注册请求只声明能力。可配置 1 至 4 条 WSS 线路，所有线路都应落到同一个 Cnoawa 进程。运行时使用的路径是 `/ws`。

```json
{
  "Multiplayer": {
    "RoomDatabase": "/var/lib/bnoawa/rooms.db",
    "Nodes": {
      "42": {
        "Mode": "manual",
        "WssUrls": ["wss://play-a.example.org/ws", "wss://play-b.example.org/ws"]
      }
    }
  }
}
```

`RoomDatabase` 可以省略，默认使用主库文件路径加 `.rooms.db`。确认该目录可写且在 API 版本切换时保留。首次切换到持久化房号前先结束旧版活跃房，旧版只存在内存中的房号无法补录。

- `manual` 只允许新版客户端手选该节点，任何有建房权限的新版用户均可以选择。
- `auto` 是默认值，接受自动分配和手选。自动分配优先匹配线路偏好，再按占用比例选节点。手选失败不会改派其他节点。
- `drain` 暂停新建房，已有房的列表、按号查询、加入和观战仍然可用。

nginx 的 TLS 站点可加入以下独立路由。请把端口改为本机的 `CNOAWA_WS_PORT`。API 发布时使用的普通 HTTP 代理不处理此路径。

```nginx
location = /ws {
    proxy_pass http://127.0.0.1:7777;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_set_header Host $host;
    proxy_read_timeout 90s;
    proxy_send_timeout 90s;
    proxy_buffering off;
    proxy_cache off;
}
```

在 CDN 开启 WebSocket 升级，保留路径，确认域名、证书、回源和长连接超时。注册时 Bnoawa 会通过已配置的入口验证应用层握手。启用 TCP 时该入口也需可达。若配置多条 WSS，至少有一条必须可用，验证成功的线路排在前面。玩家连接前可切换同节点备用线路，已认证的连接断开后需要重新加入。双线路节点会公开直连地址。

## 比赛观战

- 当前 Anoawa 客户端暂时隐藏了公网和局域网的观战入口。比赛房仍可创建和参赛，节点仍支持只读观众。普通竞技房和娱乐房没有触点流。比赛房每房 2、4、8 或 16 名选手，外加最多 8 名只读观众。
- 在线选手和观众使用不同的认证消息。同一账号在另一台设备上观战时，参赛连接会保持在线。观众可以中途进入满房，不参与投票、准备、技能、房主接替和排名。
- 客户端在比赛进行、计时器运行、游戏在前台且存在观众时分享触点。约 60 Hz，按下和抬起及时发送，空闲约 10 Hz。服务器每名选手每秒最多转发 90 帧，给每帧写入实际座号和局号。积压时可以跳过触摸快照。
- 在开放观战入口的客户端上，选择比赛房旁的「观战」即可加入并录制。局域网赛事需要在同一网段加入。观战保存的 `.awatch` 只含比赛快照。需要在游戏中回放谱面时，请让选手在「设置 → 游玩 → 本地回放」开启「录制逻辑帧」并分享本机录像。面向大量观众时，建议由导播采集客户端窗口统一转播。
- 默认观战缓冲 300 ms，可选 100 或 600 ms。实际延迟还受网络、屏幕刷新和设备调度影响。每名观众都能看到触摸、各 `colorId` 的判定和释放状态、统计和结算。节点不传输音频、视频或谱面资源。

## 房间和恢复

1. 大厅进入 30 秒选曲，所有玩家投完可提前完成。全员随机失败会通知玩家返回大厅。
2. 下载上限 180 秒。进度达到 100% 仍需显式完成确认。全员下载后最多等待 30 秒供玩家点准备。全员准备可提前进入游玩场景。
3. 新版房间等所有选手完成场景加载和过场，再统一倒数 **3 秒** 起播。等待时显示已加载人数，观众不计入。选手离开时重新计算人数，已定下的起播时刻保持不变。加载失败或超过 90 秒会取消本局并返回大厅。
4. 起播后使用 30 秒成绩更新超时。只按仍在房内的选手检查完成条件。结算后自动回大厅。选手都离开时关闭观战连接。API 心跳登记丢失会触发重新注册和全量上报，旧房后续随机选曲使用新的注册信息。

API 预占建房名额 70 秒，首次房号登记的有效期为 2 分钟，活跃房每次上报续约至 15 分钟后。恢复依赖相同的作品、注册密钥和节点标识。TCP 节点需保持所填地址和端口一致。目录仅保存获准的房号、归属、房名、模式、可见性和有效期。节点进程重启仍会中断对局。

## 协议和测试

### 同步起播

进入下载阶段时，节点或局域网房主发送带局号的 `SyncOffer`。客户端通过 `ClockProbe` 和 `ClockReply` 对时，记录发送和接收的四个单调时间戳。客户端扣除房主处理和主线程排队的时间，优先采用近期往返耗时最短的样本。此过程不要求两台设备设置相同的系统时间。

全员支持时，先发 `StartStatus` 进入等待，再用现有的 `Playing` 和 `GameStart` 触发进场。每位选手完成过场后发 `SceneReady`。最后一位就绪时，节点在同一条 `StartStatus` 广播中指定 3000 毫秒后的音频零点。各端根据零点计算剩余时间，主线程延迟处理不会再从 3 秒重数。谱面偏移和个人校准继续生效。链路上下行不对称、帧率和本机音频设备仍会影响实际出声时刻。

本次扩展保留旧包布局。有旧节点或旧选手时，房间沿用本地起播，新版客户端显示未同步提示并固定准备 3 秒。旧版客户端的本地设置仍然生效。比赛前请确认所有选手和节点均已更新。局域网房主也需要更新。

### 帧格式

协议版本为 2，原消息布局保留。TCP 按字节流读取。WebSocket 使用一条二进制消息承载一条完整帧，允许底层分片。帧采用 4 字节小端长度、1 字节类型和负载，长度含类型且最多 65536 字节。多数消息使用 MemoryPack。心跳间隔 15 秒，超过 30 秒未收到数据会断开。

消息编号见 [MessageType.cs](protocol/CnoawaProtocol/MessageType.cs)。[TouchFrame.cs](protocol/CnoawaProtocol/TouchFrame.cs) 定义独立快照，采用小端字节序，每帧负载最多 65535 字节。

- 基础数据占 38 字节，含座号、局号、谱面毫秒值、屏幕尺寸、分数、连击、判定数和触点数。随后最多 16 个触点，每个占 8 字节，包含触点编号和以左下角为原点的归一化坐标。
- 有颜色状态、截断标记或本地逻辑帧时，追加 4 字节扩展头，包含版本、标记和颜色数。每个原始 `colorId` 占 16 字节，记录绑定触点、判定与释放标记、保护、错手和重叠的剩余毫秒数。观战每帧最多 64 个颜色，本地录制最多 512 个。
- [ReplayData.cs](protocol/CnoawaProtocol/ReplayData.cs) 中的 `LogicFrame` 仅用于本地回放。帧号、精确谱面时间、播放倍率和两项记录数共 16 字节。若本帧平滑后的轨道倾斜量非零，扩展头标记置位 `0x04`，在这 16 字节后写入一个小端 `float32`。未置位时本帧倾斜量为零。随后每条输入占 20 字节，每条判定占 32 字节。节点拒绝转发包含 `LogicFrame` 或倾斜标记的快照。

#### 本地录像的可选字段

本地逻辑帧可在所有判定之后追加 TLV 字段，直到本帧负载结束。存在至少一个字段时，扩展头同时包含逻辑帧标记 `0x01` 和 TLV 标记 `0x08`。无字段时省略整个区域并清除 `0x08`，帧大小不变。网络快照不能带 TLV。

| 每个字段的组成 | 格式 |
| --- | --- |
| 字段编号 | 小端 uint16，范围 1 到 65535，0 保留 |
| 值的字节数 | 小端 uint16，可以为 0，不包含字段头 |
| 值 | 指定长度的原始字节，整个帧负载仍受 65535 字节上限约束 |

用 `LogicFrame.AddExtension` 追加字段，复用帧对象前调用 `ClearExtensions`。`TryGetExtension` 读取同一编号的最后一项，返回的字节视图只在缓冲区复用前有效。索引按长度跳过未知字段，解码后重新编码保留全部字段和顺序。缺失字段头、编号为 0、长度越界或仅置位却没有字段时均拒绝该帧。

新增可选字段时分配新的编号，约定值的编码和缺省行为。支持 TLV 的播放器可忽略后续新增的编号。早于 TLV 实现的播放器无法识别 `0x08`，可能只读到首个带扩展的帧之前。

[房间回归](tests/Cnoawa.Tests/RoomTests.cs) 覆盖掉线、超时、随机失败、名单和只读席位。[集成测试](tests/Cnoawa.Tests/NodeIntegrationTests.cs) 使用本机回环、临时证书和测试身份验证 TCP 与 WSS 混合房、分片、重注册、选曲和结算。修改 `protocol` 目录时，同步更新 Anoawa 下 `Assets/Plugins/CnoawaProtocol` 和 `Assets/Plugins/CnoawaHostLogic` 的同名源文件，保持 C# 9 兼容。

## 许可证

MIT License
