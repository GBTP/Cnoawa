namespace CnoawaProtocol
{
    public enum MessageType : byte
    {
        // 认证
        Auth = 0x00,
        AuthResult = 0x01,

        // 房间管理
        CreateRoom = 0x02,
        CreateRoomResult = 0x03,
        JoinRoom = 0x04,
        JoinRoomResult = 0x05,
        PlayerJoined = 0x06,
        PlayerLeft = 0x07,
        LeaveRoom = 0x08,
        Kick = 0x09,
        RoomSnapshot = 0x0A,

        // 房间配置与状态
        RoomConfig = 0x10,
        Ready = 0x11,
        ReadyStatus = 0x12,
        StateChange = 0x13,

        // 选曲与下载
        EnterChartSelect = 0x20,
        ChartVote = 0x21,
        VoteStatus = 0x22,
        VoteChange = 0x23,
        AllVoted = 0x24,
        ChartResult = 0x25,
        DownloadProgress = 0x26,
        DownloadComplete = 0x27,
        DownloadStatus = 0x28,
        AllReady = 0x29,

        // 游玩同步
        Countdown = 0x30,
        GameStart = 0x31,
        ComboUpdate = 0x32,
        PlayerSync = 0x33,
        SkillCast = 0x34,
        SkillEffect = 0x35,
        PlayerFinished = 0x36,
        // 同步起播。旧版忽略提议，房间按原流程进场。
        SyncOffer = 0x37,
        ClockProbe = 0x38,
        ClockReply = 0x39,
        SceneReady = 0x3A,
        StartStatus = 0x3B,

        // 结算
        Results = 0x40,
        PlayAgain = 0x41,
        BackToLobby = 0x42,

        // v2 扩展。旧消息的字段和编号保持原样。比赛房只接受明确选择参赛或观战的新版客户端。
        RoomNotice = 0x43,
        DownloadFailed = 0x44,
        CreateMatch = 0x50,     // CreateRoomMessage
        JoinMatch = 0x51,       // JoinRoomMessage
        WatchRoom = 0x52,       // JoinRoomMessage
        WatchState = 0x53,
        TouchFrame = 0x54,      // 当前帧的完整触点快照，非增量
        WatchResults = 0x55,    // ResultsMessage
        GameplayLoaded = 0x56,
        WatchAuth = 0x57,       // AuthMessage，以观众身份连接，不替换同一账号的参赛连接

        WatchPresence = 0x58,   // 1 byte，比赛房当前观众数，仅发送给参赛者

        // 完整谱面观战。0x5B、0x5C 是本机 AW01 事件，不能作为网络消息。
        LiveSelect = 0x60,      // 观众的主视角和一个待切换视角
        LiveStatus = 0x61,      // 房间时钟和直播版本
        LiveDemand = 0x62,      // 节点通知选手开始/停止上传
        LiveStart = 0x63,       // 读谱配置、帧起点和历史条数
        LiveHistory = 0x64,     // 加入前的判定和按放变化
        LiveFrames = 0x65,      // 同一选手的连续帧
        LiveEnd = 0x66,         // 末帧确认或视角中断
        LiveScore = 0x67,       // 按公共音乐时间采样的全员成绩
        MatchArchive = 0x68,    // 1 byte，比赛房主请求每位选手在自己设备上保留录像

        WatchRoster = 0x69,     // 比赛房内双方共享的观战席
        SwitchRole = 0x6A,      // 1 byte MatchRole，指定目标身份
        RoleResult = 0x6B,      // 1 byte MatchRole，成功后先确认再发送新身份的消息

        // 心跳
        Ping = 0xF0,
        Pong = 0xF1,
        Error = 0xFF
    }

    public enum MatchRole : byte
    {
        Player, Spectator, TransferAndWatch,
        Unavailable, Full, LastPlayer, AlreadyPlaying
    }

    public enum RoomState : byte
    {
        Lobby,
        ChartSelect,
        Downloading,
        Playing,
        Results
    }

    public enum RoomType : byte
    {
        Competitive,
        Casual
    }

    public enum SkillId : byte
    {
        None = 0,

        /// <summary>增强自己：命中即 Pure + arc 不锁手。纯客户端本地生效，不发网络消息。</summary>
        SelfBoost = 1,

        /// <summary>干扰别人：其他所有玩家弹搞笑动画。走节点广播。</summary>
        DistractOthers = 2
    }
}
