using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Services.Authentication;
using UnityEngine;
using UnityEngine.SceneManagement;

public class KitchenGameMultiplayer : NetworkBehaviour {


    public const int MAX_PLAYER_AMOUNT = 4;

    /// <summary>
    /// 联机时的网络 tick 频率。
    ///
    /// NGO 默认 30Hz = 每 33ms 才发一次状态，远端玩家位置 + 插值缓冲
    /// 加起来会有约 66~100ms 的视觉延迟。提到 60Hz 后这个数字减半。
    ///
    /// 备注：之前一度以为是 60Hz 导致了【创建房间后黑屏】，后来查明真凶是
    /// KitchenGameLobby 的黑屏遮罩挂到了 NetworkStatsUI 那个常驻 Canvas 上，
    /// 与 TickRate 无关。所以这里恢复正常使用 60Hz。
    /// 如果联机出问题，把它改回 30 即可单独排除这一项。
    /// </summary>
    public const uint TargetTickRate = 60;
    private const string PLAYER_PREFS_PLAYER_NAME_MULTIPLAYER = "PlayerNameMultiplayer";


    public static KitchenGameMultiplayer Instance { get; private set; }


    public static bool playMultiplayer;


    /// <summary>
    /// 联机启动方式。
    /// UGS = 走 Unity 云服务（Lobby + Relay）；中国大陆自 2026-06-30 起已被停服。
    /// Direct = 局域网 / 直连 IP，不依赖任何云服务。
    /// </summary>
    public enum ConnectionMode {
        Singleplayer,
        DirectHost,
        DirectClient,
        RelayHost,
        RelayClient,
        UGS,
    }

    /// <summary>当前连接方式，由主菜单在加载 LobbyScene 之前设置。</summary>
    public static ConnectionMode connectionMode = ConnectionMode.Singleplayer;

    /// <summary>直连模式下房主的 IP（只有客户端需要）。</summary>
    public static string directConnectAddress = string.Empty;

    /// <summary>直连模式使用的 UDP 端口。</summary>
    public static ushort directConnectPort = NetworkAddressUtility.DefaultPort;

    /// <summary>中继模式下的房间信息（房主从服务器申请到的通道）。</summary>
    public static RelayRoomEndpoints relayRoom;

    /// <summary>中继模式下，朋友要连的中继访客端口。</summary>
    public static ushort relayClientPort;

    /// <summary>要连的房间码（房主与朋友都记着，方便 UI 显示）。</summary>
    public static string currentRoomCode = string.Empty;

    /// <summary>房主：UPnP 打通后的公网地址（ip:port）。非空时朋友优先直连；中继隧道仍会建，作为备用线路。</summary>
    public static string publishedDirectEndpoint = string.Empty;

    /// <summary>房主：UPnP 映射使用的本地端口（主机必须绑定这个端口才和映射对得上）。</summary>
    public static ushort directMappedPort;

    /// <summary>朋友：本次是否走直连（true 时忽略中继端口）。</summary>
    public static bool useDirectRoute;

    /// <summary>朋友：直连房主的地址。</summary>
    public static string directRouteIp = string.Empty;

    /// <summary>朋友：直连房主的端口。</summary>
    public static int directRoutePort;

    /// <summary>朋友：我方到中继服务器的往返延迟（毫秒）。-1 表示还没测到/测不到。</summary>
    public static int relayRttEstimate = -1;

    /// <summary>朋友：房主登记在服务器上的「房主到服务器」往返延迟（毫秒）。0 表示房主没测。</summary>
    public static int hostRelayRtt;

    /// <summary>朋友：连上之后实测到的线路往返延迟（毫秒）。-1 表示还没测到。</summary>
    public static int measuredRouteRtt = -1;

    /// <summary>朋友：本次会话已经切换过几次线路（防止两条路都不好时来回反复）。</summary>
    private static int routeSwitchCount;

    /// <summary>朋友：正在后台测我方到服务器的延迟。</summary>
    private static bool relayRttMeasuring;

    /// <summary>朋友：正在跑「先连上看延迟，太差就换路」的校验。</summary>
    private bool pendingRouteVerification;

    /// <summary>朋友：本次尝试直连的开始时间，用来区分「连不上」和「玩完正常断开」。</summary>
    private float directAttemptStartedAt = -1f;

    /// <summary>朋友：这次直连有没有真的连上过一次。</summary>
    private bool directEverConnected;

    /// <summary>最近一次联机启动失败的原因，直接显示在连接界面上，方便排查。</summary>
    public static string LastStartupError = string.Empty;

    /// <summary>启动过程当前进行到哪一步，显示在连接界面上，用来定位卡在哪。</summary>
    public static string StartupStep = string.Empty;

    /// <summary>是否处于直连（局域网）模式。</summary>
    public static bool IsDirectConnect {
        get {
            return connectionMode == ConnectionMode.DirectHost || connectionMode == ConnectionMode.DirectClient;
        }
    }

    /// <summary>是否处于中继（服务器转发）模式。</summary>
    public static bool IsRelayConnect {
        get {
            return connectionMode == ConnectionMode.RelayHost || connectionMode == ConnectionMode.RelayClient;
        }
    }

    /// <summary>本机是不是【自己当房主】的那一端。</summary>
    public static bool IsLocalHosting {
        get {
            return connectionMode == ConnectionMode.DirectHost || connectionMode == ConnectionMode.RelayHost;
        }
    }


    public event EventHandler OnTryingToJoinGame;
    public event EventHandler OnFailedToJoinGame;
    public event EventHandler OnPlayerDataNetworkListChanged;


    [SerializeField] private KitchenObjectListSO kitchenObjectListSO;
    [SerializeField] private List<Color> playerColorList;


    private NetworkList<PlayerData> playerDataNetworkList;
    private string playerName;



    private void Awake() {
        Instance = this;

        DontDestroyOnLoad(gameObject);

        playerName = PlayerPrefs.GetString(PLAYER_PREFS_PLAYER_NAME_MULTIPLAYER, "PlayerName" + UnityEngine.Random.Range(100, 1000));

        playerDataNetworkList = new NetworkList<PlayerData>();
        playerDataNetworkList.OnListChanged += PlayerDataNetworkList_OnListChanged;
    }

    private void Start() {
        switch (connectionMode) {
            case ConnectionMode.Singleplayer:
                StartSingleplayer();
                break;
            case ConnectionMode.DirectHost:
                StartDirectHost();
                break;
            case ConnectionMode.DirectClient:
                StartDirectClient();
                break;
            case ConnectionMode.RelayHost:
                // 房主这条路径要走自检（确认服务器真的记下了我们的通道），
                // 所以是协程而不是普通方法。
                StartCoroutine(StartRelayHost());
                break;
            case ConnectionMode.RelayClient:
                StartRelayClient();
                break;
            default:
                // UGS 模式：主机 / 客户端由 KitchenGameLobby 在创建或加入大厅之后启动
                break;
        }
    }

    private void StartSingleplayer() {
        // 单人模式只需要一个本地主机。
        // 端口被占用时 TryStartHost 会自动换端口重试，
        // 所以上次播放模式残留的套接字不会再导致【主机启动失败】。
        ushort port = NetworkAddressUtility.FindFreeUdpPort(directConnectPort, System.Net.IPAddress.Loopback);
        if (port == 0) {
            port = directConnectPort;
        }

        if (!TryStartHost("127.0.0.1", false, ref port)) {
            LastStartupError = "单人模式主机启动失败：从端口 " + directConnectPort + " 开始的 12 个端口都无法绑定";
            Debug.LogError("[单人模式] " + LastStartupError);
            return;
        }

        Loader.LoadNetwork(Loader.Scene.GameScene);
    }

    // ------------------------------------------------------------------
    // 直连（局域网 / 直连 IP）
    // ------------------------------------------------------------------

    private void StartDirectHost() {
        ushort port = NetworkAddressUtility.FindFreeUdpPort(directConnectPort, System.Net.IPAddress.Any);
        if (port == 0) {
            port = directConnectPort;
        }

        // 关键：对外监听必须用 0.0.0.0（所有网卡）。
        // 场景里原本配的是 127.0.0.1，那样只有本机能连，局域网里的朋友根本连不进来。
        if (!TryStartHost("127.0.0.1", true, ref port)) {
            LastStartupError = "直连开房失败：从端口 " + directConnectPort + " 开始的 12 个端口都无法绑定";
            Debug.LogError("[直连] " + LastStartupError);
            return;
        }

        directConnectPort = port;
        string localIp = NetworkAddressUtility.GetPrimaryLocalIPv4();
        Debug.Log("[直连] 房间已创建，监听 0.0.0.0:" + port + "，把本机 IP 发给朋友：" + localIp);

        Loader.LoadNetwork(Loader.Scene.CharacterSelectScene);
    }

    private void StartDirectClient() {
        string address;
        string error;
        if (!NetworkAddressUtility.SanitizeAddress(directConnectAddress, out address, out error)) {
            Debug.LogError("[直连] 地址不合法：" + error);
            return;
        }

        directConnectAddress = address;

        // 客户端只管连房主，本地监听交给系统分配（0.0.0.0）
        UnityTransport transport = NetworkManager.Singleton.GetComponent<UnityTransport>();
        if (transport != null) {
            transport.SetConnectionData(address, directConnectPort, "0.0.0.0");
        }

        Debug.Log("[直连] 正在连接 " + address + ":" + directConnectPort);
        StartClient();
    }

    // ------------------------------------------------------------------
    // 中继（服务器转发）：房主在家也能被外网朋友连上
    // ------------------------------------------------------------------

    private IEnumerator StartRelayHost() {
        // 中继模式下房主只在本机回环上监听，外部流量一律由 RelayHostTunnel 经服务器转发进来，
        // 这样 UnityTransport 看到的是【3 个来自本机不同端口的客户端】，NGO 无需改动。
        // UPnP 打通后额外监听 0.0.0.0 让朋友直连，但隧道照建，两条路同时可用。
        StartupStep = "1. 正在启动本地主机…";

        bool directMode = !string.IsNullOrEmpty(publishedDirectEndpoint);

        ushort localPort;
        if (directMode) {
            // UPnP 已经把某个端口映射到公网了，主机必须严格绑定这个端口，否则映射作废
            localPort = directMappedPort;
        }
        else {
            localPort = NetworkAddressUtility.FindFreeUdpPort(directConnectPort, System.Net.IPAddress.Loopback);
            if (localPort == 0) {
                localPort = directConnectPort;
            }
        }

        // 直连模式监听 0.0.0.0（朋友从公网连进来）；中继模式只监听 127.0.0.1（流量由隧道转进来）
        if (!TryStartHost("127.0.0.1", directMode, ref localPort)) {
            LastStartupError = "主机启动失败：从端口 " + directConnectPort + " 开始的 12 个端口都无法绑定";
            Debug.LogError("[中继] " + LastStartupError);
            yield break;
        }

        if (directMode && localPort != directMappedPort) {
            LastStartupError = "直连端口 " + directMappedPort + " 被占用，UPnP 映射失效";
            Debug.LogError("[直连] " + LastStartupError);
            NetworkManager.Singleton.Shutdown();
            yield break;
        }

        // 关键：不管直连通不通，都把中继隧道建起来。
        // 这样房间里同时存在「直连」和「中继」两条路：
        //   1. 朋友连上后实测延迟，能自己挑低的那条；
        //   2. 直连万一被运营商或路由器拦住，还能自动退回中继，不会卡死。
        StartupStep = directMode
            ? "2. 直连主机已启动，正在建立备用中继通道…"
            : "2. 主机已启动（端口 " + localPort + "），正在建立中继隧道…";

        // 必须先确定主机真实使用的端口，再建隧道；
        // 否则隧道可能往一个主机没在监听的端口转发，朋友就永远连不上。
        // 直连模式下主机监听 0.0.0.0:端口，隧道往 127.0.0.1:端口 转发同样能送达。
        bool tunnelReady = RelayHostTunnel.Create(relayRoom, localPort);

        if (!tunnelReady && !directMode) {
            LastStartupError = "房主隧道建立失败（服务器地址不合法或通道信息缺失）";
            Debug.LogError("[中继] " + LastStartupError);
            NetworkManager.Singleton.Shutdown();
            yield break;
        }

        if (!tunnelReady) {
            // 直连已可用，没有备用线路也能玩，不阻断开局
            Debug.LogWarning("[中继] 备用隧道建立失败，本房间只能走直连（朋友直连不通时无法退回）。");
        }

        // 关键自检。
        // RelayHostTunnel.Create 只是把本机 socket 建起来，并不代表服务器真的
        // 收到了我们的心跳、记下了房主地址。万一这台机器的 UDP 出不去
        // （防火墙 / 安全软件 / 运营商拦截），本地看起来一切正常，
        // 朋友却会一直「加入失败」——这是最难排查的一种故障。
        // 所以开局前先跟服务器核对一次：房主端点登记上了，这条路才算真的通。
        if (tunnelReady) {
            StartupStep = directMode
                ? "3. 正在确认与服务器的通道…（含直连备用线路）"
                : "3. 正在确认与服务器的通道…";

            yield return StartCoroutine(VerifyHostTunnelReachable(relayRoom.RoomCode));

            if (!string.IsNullOrEmpty(LastStartupError)) {
                // 通道没通就把主机关掉：与其让朋友对着一个死房间反复重试，
                // 不如当场告诉房主问题出在他这边。
                if (NetworkManager.Singleton != null) {
                    NetworkManager.Singleton.Shutdown();
                }

                yield break;
            }
        }

        if (directMode) {
            // 测一下「我自己到服务器」的往返延迟，登记到房间上。
            // 朋友加入时用「朋友到服务器 + 我到服务器」估出中继线路的总延迟，
            // 再和实测的直连延迟比较，就能选低的那条。
            int hostRtt = RelayPingUtility.MeasureRelayRtt(3, 500);
            if (hostRtt < 0) {
                hostRtt = 0;
            }

            // 告诉服务器「这个房间可以直连」，朋友加入时就会拿到这个地址
            string[] published = publishedDirectEndpoint.Split(':');
            if (published.Length == 2) {
                int publishedPort;
                if (int.TryParse(published[1], out publishedPort)) {
                    RoomRelayService.PublishDirect(currentRoomCode, published[0], publishedPort, hostRtt);
                }
            }

            StartupStep = "4. 已登记直连地址，正在切换到角色选择…";
            Debug.Log("[直连] 房间 " + currentRoomCode + " 公网地址 " + publishedDirectEndpoint
                + "，房主到服务器 " + hostRtt + "ms，备用中继已就绪");
        }
        else {
            StartupStep = "4. 通道已确认，正在切换到角色选择…";
            Debug.Log("[中继] 房间已创建：房间码 " + currentRoomCode + "，本机端口 " + localPort
                + "，服务器已记下房主通道");
        }

        Loader.LoadNetwork(Loader.Scene.CharacterSelectScene);
    }

    /// <summary>
    /// 问服务器「你收到我的通道心跳了吗」。
    ///
    /// 隧道建好后会立刻发一次心跳，所以这里等一小会儿再查，
    /// 服务器还认不到房主端点就重试几次。全部失败才判定通道不通。
    /// </summary>
    private IEnumerator VerifyHostTunnelReachable(string roomCode) {
        const int maxAttempts = 3;
        const float queryTimeoutSeconds = 6f;

        // 记录最后一次失败的具体原因，用来在最后给出针对性的说明
        string lastProblem = string.Empty;

        for (int attempt = 0; attempt < maxAttempts; attempt++) {
            yield return new WaitForSecondsRealtime(attempt == 0 ? 1.2f : 1.5f);

            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsListening) {
                yield break;
            }

            bool finished = false;
            bool hostKnown = false;
            string message = string.Empty;

            RoomRelayService.QueryPeer(roomCode, delegate (bool success, string error, RelayPeerEndpoints endpoints) {
                finished = true;
                hostKnown = success && endpoints.HostKnown;
                message = error;
            });

            // QueryPeer 走的是后台 TCP + 回主线程投递，这里轮询等它完成
            float waited = 0f;
            while (!finished && waited < queryTimeoutSeconds) {
                waited += Time.unscaledDeltaTime;
                yield return null;
            }

            if (hostKnown) {
                Debug.Log("[中继] 通道自检通过：服务器已记下房主地址（房间 " + roomCode + "）");
                yield break;
            }

            lastProblem = finished
                ? (string.IsNullOrEmpty(message) ? "房主端点还没登记" : message)
                : "查询超时";

            Debug.Log("[中继] 通道自检第 " + (attempt + 1) + " / " + maxAttempts + " 次未通过（" + lastProblem + "）");
        }

        // 区分两种失败，给出的建议完全不同：
        //   房间不存在 → 服务器那边的锅，重开一次就好，别去折腾防火墙
        //   房间在、但没登记房主 → 房主这台机器的 UDP 出不去
        if (!string.IsNullOrEmpty(lastProblem) && lastProblem.Contains("房间不存在")) {
            LastStartupError = "服务器上找不到这个房间了（房间 " + roomCode + "）。\n\n"
                + "房间刚建好就被服务器回收掉了，所以朋友那边永远连不进来。\n"
                + "回主菜单重新创建一次房间就行，不用改任何设置。\n\n"
                + "如果每次都这样，说明中继服务器的房间回收逻辑有问题，"
                + "把 Player.log 里 [中继] 开头的行发我。";
        }
        else {
            LastStartupError = "你的游戏通道没能连上服务器，朋友会连不进来。\n\n"
                + "服务器是通的（房间 " + roomCode + " 已经在服务器上建好了），"
                + "但服务器一直没收到你发过去的通道心跳。\n\n"
                + "多半是这台机器的 UDP 出站被挡住了：\n"
                + "· Windows 防火墙 / 360 之类的安全软件\n"
                + "· 公司、学校网络或部分运营商\n\n"
                + "可以先换手机热点再创建一次房间，能通就说明是原来的网络挡了。";
        }

        Debug.LogError("[中继] " + LastStartupError);
    }

    private void StartRelayClient() {
        string serverAddress = MultiplayerServerConfig.ServerAddress;
        if (string.IsNullOrEmpty(serverAddress)) {
            Debug.LogError("[中继] 没有配置服务器地址，无法加入房间。");
            return;
        }

        UnityTransport transport = NetworkManager.Singleton.GetComponent<UnityTransport>();

        // 先在后台量一下「我到服务器」多快，用来估算中继线路的延迟。
        // 不阻塞主线程：房间加入流程照常往下走，测到了自然会写进 relayRttEstimate。
        BeginMeasureRelayRtt();

        if (useDirectRoute && !string.IsNullOrEmpty(directRouteIp) && directRoutePort > 0) {
            // 房主 UPnP 打通了：先按直连连上去，连上后再看真实延迟决定要不要换回中继
            if (transport != null) {
                transport.SetConnectionData(directRouteIp, (ushort)directRoutePort, "0.0.0.0");
            }

            // 只有「还有余量换路」时才做校验，避免反复切换
            pendingRouteVerification = routeSwitchCount < 1;

            directAttemptStartedAt = Time.realtimeSinceStartup;
            directEverConnected = false;

            Debug.Log("[直连] 正在直连房主 " + directRouteIp + ":" + directRoutePort + "（房间 " + currentRoomCode + "）");
            StartClient();
            return;
        }

        if (transport != null) {
            transport.SetConnectionData(serverAddress, relayClientPort, "0.0.0.0");
        }

        pendingRouteVerification = false;

        Debug.Log("[中继] 正在加入房间 " + currentRoomCode + " > " + serverAddress + ":" + relayClientPort);
        StartClient();
    }

    /// <summary>后台测「我方 → 中继服务器」的往返延迟，写进 relayRttEstimate。</summary>
    private static void BeginMeasureRelayRtt() {
        if (relayRttMeasuring) {
            return;
        }

        relayRttMeasuring = true;

        System.Threading.ThreadPool.QueueUserWorkItem(delegate {
            int rtt = RelayPingUtility.MeasureRelayRtt(3, 600);
            relayRttEstimate = rtt;
            relayRttMeasuring = false;

            if (rtt > 0) {
                Debug.Log("[测速] 我方到中继服务器往返 " + rtt + "ms");
            }
            else {
                Debug.Log("[测速] 探针端口没回应，无法估算中继线路延迟");
            }
        });
    }

    /// <summary>新的一次加入房间：把线路比对的记录清空。</summary>
    public static void ResetRouteMeasurement() {
        relayRttEstimate = -1;
        hostRelayRtt = 0;
        measuredRouteRtt = -1;
        routeSwitchCount = 0;
    }

    /// <summary>
    /// 估算中继线路的往返延迟：我方到服务器 + 房主到服务器。
    /// 房主的数字没登记时，按「我方到服务器」对称估。
    /// 返回 -1 表示估不出来。
    /// </summary>
    public static int EstimateRelayPathRtt() {
        if (relayRttEstimate <= 0) {
            return -1;
        }

        if (hostRelayRtt > 0) {
            return relayRttEstimate + hostRelayRtt;
        }

        return relayRttEstimate * 2;
    }

    /// <summary>读当前线路的往返延迟（毫秒），读不到返回 -1。</summary>
    private static int ReadCurrentRtt() {
        NetworkManager manager = NetworkManager.Singleton;
        if (manager == null || manager.NetworkConfig == null || manager.NetworkConfig.NetworkTransport == null) {
            return -1;
        }

        try {
            ulong rtt = manager.NetworkConfig.NetworkTransport.GetCurrentRtt(NetworkManager.ServerClientId);
            return rtt > int.MaxValue ? -1 : (int)rtt;
        }
        catch (Exception) {
            return -1;
        }
    }

    /// <summary>
    /// 直连连上后校验一下真实延迟，明显不如中继就自动换回中继。
    /// 只在开局前跑一次，切换次数上限 1 次，避免来回跳。
    /// </summary>
    private System.Collections.IEnumerator VerifyRouteCoroutine() {
        // 直连刚建立时 NGO 的 RTT 采样还没上来，先等它测准
        float waited = 0f;
        while (waited < 2.5f) {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsConnectedClient) {
                pendingRouteVerification = false;
                yield break;
            }

            waited += Time.unscaledDeltaTime;
            yield return null;
        }

        pendingRouteVerification = false;

        int directRtt = ReadCurrentRtt();
        measuredRouteRtt = directRtt;

        if (directRtt <= 0) {
            Debug.Log("[测速] 直连延迟读数无效，保持直连");
            yield break;
        }

        // 我方到服务器的数字还没测完就再多等一会儿
        float waitRtt = 0f;
        while (relayRttMeasuring && waitRtt < 3f) {
            waitRtt += Time.unscaledDeltaTime;
            yield return null;
        }

        int relayRtt = EstimateRelayPathRtt();

        if (relayRtt <= 0) {
            Debug.Log("[测速] 直连 " + directRtt + "ms（中继无法估算，保持直连）");
            yield break;
        }

        // 留一点余量：中继只快个几毫秒不值得折腾，避免抖动导致频繁切换
        if (directRtt <= relayRtt + 8) {
            Debug.Log("[测速] 直连 " + directRtt + "ms ≤ 中继约 " + relayRtt + "ms，保持直连");
            yield break;
        }

        // 直连明显更慢（常见于两端共用同一个公网出口、NAT 回环），换回中继
        Debug.Log("[测速] 直连 " + directRtt + "ms 比中继约 " + relayRtt + "ms 更差，自动切换到中继线路");

        pendingRouteVerification = false;
        useDirectRoute = false;
        directAttemptStartedAt = -1f;

        yield return StartCoroutine(RestartAsRelay());
    }

    /// <summary>
    /// 断掉当前连接，改走中继重新加入同一个房间。
    /// 用于两种情形：直连实测更慢、直连根本连不上。
    /// </summary>
    private IEnumerator RestartAsRelay() {
        routeSwitchCount++;
        pendingRouteVerification = false;
        useDirectRoute = false;

        if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening) {
            NetworkManager.Singleton.Shutdown();
        }

        yield return new WaitForSecondsRealtime(0.3f);

        if (NetworkManager.Singleton != null && !NetworkManager.Singleton.IsListening) {
            StartRelayClient();
        }
    }

    // ------------------------------------------------------------------
    // 一局结束后「返回房间」
    // ------------------------------------------------------------------

    /// <summary>
    /// 一局结束后返回房间（角色选择场景）。房间码不变，重新准备就能开下一局。
    ///
    /// 房间是所有人共享的，场景切换只能由主机发起，
    /// 所以客户端点这个按钮时通过 ServerRpc 请求房主执行——
    /// 否则各端会各走各的场景，直接互相断线。
    /// </summary>
    public void ReturnToRoom() {
        if (NetworkManager.Singleton == null) {
            return;
        }

        if (NetworkManager.Singleton.IsServer) {
            ReturnToRoomNow();
        }
        else {
            RequestReturnToRoomServerRpc();
        }
    }

    [ServerRpc(RequireOwnership = false)]
    private void RequestReturnToRoomServerRpc(ServerRpcParams serverRpcParams = default) {
        ReturnToRoomNow();
    }

    private void ReturnToRoomNow() {
        NetworkManager manager = NetworkManager.Singleton;

        if (manager == null || !manager.IsListening || manager.SceneManager == null) {
            Debug.LogWarning("[联机] 网络已断开或 SceneManager 不可用，无法返回房间");
            return;
        }

        // 只有结算之后才允许回房间，避免把一局游戏从中间切掉
        if (KitchenGameManager.Instance != null && !KitchenGameManager.Instance.IsGameOver()) {
            Debug.Log("[联机] 本局还没结束，忽略返回房间请求");
            return;
        }

        // 暂停状态下 Time.timeScale 停在 0，不复位的话回到房间后整个界面是冻住的
        Time.timeScale = 1f;

        // 下一局开始时 KitchenGameManager 会按当前连接列表重新生成玩家，
        // 所以这里必须先把这一局动态生成的对象（玩家、食材、盘子…）全部撤掉。
        // 不撤的话 NGO 换场景时会把【无父级、DestroyWithScene=false】的动态对象
        // 搬进 DontDestroyOnLoad 保住（见 NetworkSceneManager.MoveObjectsToDontDestroyOnLoad），
        // 下一局就会冒出一批上一局残留的玩家和食材。
        DespawnRoundObjects();

        Debug.Log("[联机] 本局结束，返回房间（房间码 " + currentRoomCode + "）");

        Loader.LoadNetwork(Loader.Scene.CharacterSelectScene);
    }

    /// <summary>
    /// 撤掉这一局动态生成的所有网络对象。只能在主机上调用——
    /// NGO 的 Despawn 是服务器权威的操作。
    /// </summary>
    private static void DespawnRoundObjects() {
        NetworkManager manager = NetworkManager.Singleton;

        if (manager == null || manager.SpawnManager == null) {
            return;
        }

        // 先拷贝一份：Despawn 会就地修改 SpawnedObjectsList
        List<NetworkObject> spawnedObjects = new List<NetworkObject>(manager.SpawnManager.SpawnedObjectsList);

        // 从「层级最深」的开始撤。
        // 食材常常挂在玩家或盘子底下，父物体先销毁的话子物体会被 Unity 直接带走，
        // NGO 那边就少了 despawn 这一步，轻则刷警告，重则留下幽灵对象。
        spawnedObjects.Sort(delegate (NetworkObject left, NetworkObject right) {
            return GetHierarchyDepth(right).CompareTo(GetHierarchyDepth(left));
        });

        for (int i = 0; i < spawnedObjects.Count; i++) {
            NetworkObject networkObject = spawnedObjects[i];

            if (networkObject == null || !networkObject.IsSpawned) {
                continue;
            }

            // 场景里摆着的 NetworkObject（厨房台面、GameManager、NetworkManager 自己…）
            // 由 NGO 换场景时自行回收，这里不要重复处理，否则会打架。
            if (networkObject.IsSceneObject == true) {
                continue;
            }

            networkObject.Despawn(true);
        }
    }

    /// <summary>取物体在层级里的深度，用来决定 despawn 的先后顺序。</summary>
    private static int GetHierarchyDepth(NetworkObject networkObject) {
        if (networkObject == null) {
            return 0;
        }

        int depth = 0;
        Transform current = networkObject.transform.parent;

        while (current != null) {
            depth++;
            current = current.parent;
        }

        return depth;
    }

    public string GetPlayerName() {
        return playerName;
    }

    public void SetPlayerName(string playerName) {
        this.playerName = playerName;

        PlayerPrefs.SetString(PLAYER_PREFS_PLAYER_NAME_MULTIPLAYER, playerName);
    }

    /// <summary>
    /// 取得用于 PlayerData 的唯一玩家 ID。
    /// 只有走 Lobby 流程时才会做 UGS 匿名登录；单人模式直接开主机的路径下
    /// AuthenticationService.Instance.PlayerId 为 null，若直接传给
    /// FixedString64Bytes 会抛 NullReferenceException，因此这里必须兜底。
    /// </summary>
    private string GetPlayerId() {
        try {
            if (AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn) {
                return AuthenticationService.Instance.PlayerId;
            }
        } catch (Exception) {
            // UGS 未初始化时不处理，走下面的本机兜底值
        }

        string fallbackId = SystemInfo.deviceUniqueIdentifier;
        return string.IsNullOrEmpty(fallbackId) ? "local-player" : fallbackId;
    }

    private void PlayerDataNetworkList_OnListChanged(NetworkListEvent<PlayerData> changeEvent) {
        OnPlayerDataNetworkListChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 在启动前把 tick 频率调到目标值。必须在 StartHost / StartClient 之前调用。
    /// 服务端的值会通过连接协商同步给客户端。
    /// </summary>
    private void ApplyTickRate() {
        if (NetworkManager.Singleton == null) {
            return;
        }

        if (NetworkManager.Singleton.NetworkConfig == null) {
            return;
        }

        if (NetworkManager.Singleton.NetworkConfig.TickRate == TargetTickRate) {
            return;
        }

        NetworkManager.Singleton.NetworkConfig.TickRate = TargetTickRate;
        Debug.Log("[联机] TickRate 已设为 " + TargetTickRate + " Hz（默认 30，提高可降低远端动作延迟）");
    }

    private bool hostCallbacksRegistered;

    /// <summary>
    /// 注册主机侧回调。重试 StartHost 时不能重复注册，否则同一事件会被处理多次。
    /// </summary>
    private void EnsureHostCallbacksRegistered() {
        if (hostCallbacksRegistered) {
            return;
        }

        hostCallbacksRegistered = true;

        NetworkManager.Singleton.ConnectionApprovalCallback += NetworkManager_ConnectionApprovalCallback;
        NetworkManager.Singleton.OnClientConnectedCallback += NetworkManager_OnClientConnectedCallback;
        NetworkManager.Singleton.OnClientDisconnectCallback += NetworkManager_Server_OnClientDisconnectCallback;
    }

    public void StartHost() {
        ApplyTickRate();
        EnsureHostCallbacksRegistered();
        NetworkManager.Singleton.StartHost();
    }

    /// <summary>
    /// 启动主机，并对【端口被占用】自动换端口重试。
    ///
    /// 为什么不能只靠预先探测：探测（绑定后立刻释放）与 UnityTransport 真正绑定之间
    /// 存在时间空窗，端口随时可能被别人抢走；而且 Windows 上 0.0.0.0:p 与 127.0.0.1:p
    /// 可被不同 socket 同时占用，探测极易误判。
    /// 所以这里以【实际绑定是否成功】为准，失败就换下一个端口。
    /// </summary>
    private bool TryStartHost(string connectAddress, bool listenOnAllInterfaces, ref ushort port) {
        UnityTransport transport = NetworkManager.Singleton.GetComponent<UnityTransport>();
        ushort firstPort = port;
        const int maxAttempts = 12;

        for (int attempt = 0; attempt < maxAttempts; attempt++) {
            int candidateInt = firstPort + attempt;
            if (candidateInt > 65535) {
                break;
            }

            ushort candidate = (ushort)candidateInt;
            string listenAddress = listenOnAllInterfaces ? "0.0.0.0" : connectAddress;

            if (transport != null) {
                transport.SetConnectionData(connectAddress, candidate, listenAddress);
            }

            ApplyTickRate();
            EnsureHostCallbacksRegistered();
            NetworkManager.Singleton.StartHost();

            if (NetworkManager.Singleton.IsListening) {
                port = candidate;

                if (attempt > 0) {
                    Debug.Log("[联机] 端口 " + firstPort + " 起被占用，最终使用 " + candidate);
                }

                return true;
            }

            Debug.LogWarning("[联机] 端口 " + candidate + " 绑定失败，尝试下一个端口");

            try {
                NetworkManager.Singleton.Shutdown();
            }
            catch (Exception) {
                // 忽略
            }

            System.Threading.Thread.Sleep(120);
        }

        return false;
    }

    private void NetworkManager_Server_OnClientDisconnectCallback(ulong clientId) {
        for (int i = 0; i < playerDataNetworkList.Count; i++) {
            PlayerData playerData = playerDataNetworkList[i];
            if (playerData.clientId == clientId) {
                // Disconnected!
                playerDataNetworkList.RemoveAt(i);
            }
        }
    }

    private void NetworkManager_OnClientConnectedCallback(ulong clientId) {
        playerDataNetworkList.Add(new PlayerData {
            clientId = clientId,
            colorId = GetFirstUnusedColorId(),
        });
        SetPlayerNameServerRpc(GetPlayerName());
        SetPlayerIdServerRpc(GetPlayerId());
    }

    private void NetworkManager_ConnectionApprovalCallback(NetworkManager.ConnectionApprovalRequest connectionApprovalRequest, NetworkManager.ConnectionApprovalResponse connectionApprovalResponse) {
        // 主机自己连入时永远放行。
        // 单人模式是从主菜单直接 StartHost（当前场景不是 CharacterSelectScene），
        // 若不先放行会走到下面的拒绝分支，Netcode 会打日志
        // 打日志 "You cannot decline the host connection"。
        if (connectionApprovalRequest.ClientNetworkId == NetworkManager.Singleton.LocalClientId) {
            connectionApprovalResponse.Approved = true;
            return;
        }

        string activeSceneName = SceneManager.GetActiveScene().name;
        bool inJoinableScene = activeSceneName == Loader.Scene.CharacterSelectScene.ToString();

        if (!inJoinableScene && IsLocalHosting && activeSceneName == Loader.Scene.LobbyScene.ToString()) {
            // 房主刚 StartHost 完、还没切到角色选择场景的那几帧里，
            // 朋友很可能正好连进来。这里一并放行，否则会被误判成【游戏已经开始】。
            inJoinableScene = true;
        }

        if (!inJoinableScene) {
            connectionApprovalResponse.Approved = false;
            connectionApprovalResponse.Reason = "游戏已经开始";
            return;
        }

        if (NetworkManager.Singleton.ConnectedClientsIds.Count >= MAX_PLAYER_AMOUNT) {
            connectionApprovalResponse.Approved = false;
            connectionApprovalResponse.Reason = "游戏人数已满";
            return;
        }

        connectionApprovalResponse.Approved = true;
    }

    public void StartClient() {
        ApplyTickRate();

        OnTryingToJoinGame?.Invoke(this, EventArgs.Empty);

        // 直连模式下连不上会自动重试，会重复调用本方法，
        // 所以先退订再订阅，避免回调被挂多次。
        NetworkManager.Singleton.OnClientDisconnectCallback -= NetworkManager_Client_OnClientDisconnectCallback;
        NetworkManager.Singleton.OnClientConnectedCallback -= NetworkManager_Client_OnClientConnectedCallback;

        NetworkManager.Singleton.OnClientDisconnectCallback += NetworkManager_Client_OnClientDisconnectCallback;
        NetworkManager.Singleton.OnClientConnectedCallback += NetworkManager_Client_OnClientConnectedCallback;
        NetworkManager.Singleton.StartClient();
    }

    private void NetworkManager_Client_OnClientConnectedCallback(ulong clientId) {
        directEverConnected = true;

        SetPlayerNameServerRpc(GetPlayerName());
        SetPlayerIdServerRpc(GetPlayerId());

        // 走直连时，连上后校验一次真实延迟，明显不如中继就自动换路
        if (pendingRouteVerification) {
            StartCoroutine(VerifyRouteCoroutine());
        }
    }

    [ServerRpc(RequireOwnership = false)]
    private void SetPlayerNameServerRpc(string playerName, ServerRpcParams serverRpcParams = default) {
        int playerDataIndex = GetPlayerDataIndexFromClientId(serverRpcParams.Receive.SenderClientId);

        PlayerData playerData = playerDataNetworkList[playerDataIndex];

        playerData.playerName = playerName;

        playerDataNetworkList[playerDataIndex] = playerData;
    }

    [ServerRpc(RequireOwnership = false)]
    private void SetPlayerIdServerRpc(string playerId, ServerRpcParams serverRpcParams = default) {
        int playerDataIndex = GetPlayerDataIndexFromClientId(serverRpcParams.Receive.SenderClientId);

        PlayerData playerData = playerDataNetworkList[playerDataIndex];

        playerData.playerId = playerId;

        playerDataNetworkList[playerDataIndex] = playerData;
    }

    private void NetworkManager_Client_OnClientDisconnectCallback(ulong clientId) {
        OnFailedToJoinGame?.Invoke(this, EventArgs.Empty);

        // 直连压根没连上（房主的 UPnP 映射被路由器回收、或被运营商/防火墙拦住）
        // → 自动退回中继，别让朋友卡在「加入房间」这一步。
        // 判断依据：本次确实在试直连、且一次都没连上过、且还在刚加入的时间窗内。
        if (connectionMode == ConnectionMode.RelayClient
            && useDirectRoute
            && !directEverConnected
            && directAttemptStartedAt > 0f
            && Time.realtimeSinceStartup - directAttemptStartedAt < 20f
            && routeSwitchCount < 1) {

            directAttemptStartedAt = -1f;

            Debug.LogWarning("[直连] 连不上房主 " + directRouteIp + ":" + directRoutePort + "，自动退回中继线路");

            StartCoroutine(RestartAsRelay());
        }
    }

    public void SpawnKitchenObject(KitchenObjectSO kitchenObjectSO, IKitchenObjectParent kitchenObjectParent) {
        SpawnKitchenObjectServerRpc(GetKitchenObjectSOIndex(kitchenObjectSO), kitchenObjectParent.GetNetworkObject());
    }

    [ServerRpc(RequireOwnership = false)]
    private void SpawnKitchenObjectServerRpc(int kitchenObjectSOIndex, NetworkObjectReference kitchenObjectParentNetworkObjectReference) {
        KitchenObjectSO kitchenObjectSO = GetKitchenObjectSOFromIndex(kitchenObjectSOIndex);

        kitchenObjectParentNetworkObjectReference.TryGet(out NetworkObject kitchenObjectParentNetworkObject);
        IKitchenObjectParent kitchenObjectParent = kitchenObjectParentNetworkObject.GetComponent<IKitchenObjectParent>();

        if (kitchenObjectParent.HasKitchenObject()) {
            // Parent already spawned an object
            return;
        }

        Transform kitchenObjectTransform = Instantiate(kitchenObjectSO.prefab);

        NetworkObject kitchenObjectNetworkObject = kitchenObjectTransform.GetComponent<NetworkObject>();
        kitchenObjectNetworkObject.Spawn(true);

        KitchenObject kitchenObject = kitchenObjectTransform.GetComponent<KitchenObject>();


        kitchenObject.SetKitchenObjectParent(kitchenObjectParent);
    }

    public int GetKitchenObjectSOIndex(KitchenObjectSO kitchenObjectSO) {
        return kitchenObjectListSO.kitchenObjectSOList.IndexOf(kitchenObjectSO);
    }

    public KitchenObjectSO GetKitchenObjectSOFromIndex(int kitchenObjectSOIndex) {
        return kitchenObjectListSO.kitchenObjectSOList[kitchenObjectSOIndex];
    }



    public void DestroyKitchenObject(KitchenObject kitchenObject) {
        DestroyKitchenObjectServerRpc(kitchenObject.NetworkObject);
    }

    [ServerRpc(RequireOwnership = false)]
    private void DestroyKitchenObjectServerRpc(NetworkObjectReference kitchenObjectNetworkObjectReference) {
        kitchenObjectNetworkObjectReference.TryGet(out NetworkObject kitchenObjectNetworkObject);

        if (kitchenObjectNetworkObject == null) {
            // This object is already destroyed
            return;
        }

        KitchenObject kitchenObject = kitchenObjectNetworkObject.GetComponent<KitchenObject>();

        ClearKitchenObjectOnParentClientRpc(kitchenObjectNetworkObjectReference);

        kitchenObject.DestroySelf();
    }

    [ClientRpc]
    private void ClearKitchenObjectOnParentClientRpc(NetworkObjectReference kitchenObjectNetworkObjectReference) {
        kitchenObjectNetworkObjectReference.TryGet(out NetworkObject kitchenObjectNetworkObject);
        KitchenObject kitchenObject = kitchenObjectNetworkObject.GetComponent<KitchenObject>();

        kitchenObject.ClearKitchenObjectOnParent();
    }



    public bool IsPlayerIndexConnected(int playerIndex) {
        return playerIndex < playerDataNetworkList.Count;
    }

    public int GetPlayerDataIndexFromClientId(ulong clientId) {
        for (int i=0; i< playerDataNetworkList.Count; i++) {
            if (playerDataNetworkList[i].clientId == clientId) {
                return i;
            }
        }
        return -1;
    }

    public PlayerData GetPlayerDataFromClientId(ulong clientId) {
        foreach (PlayerData playerData in playerDataNetworkList) {
            if (playerData.clientId == clientId) {
                return playerData;
            }
        }
        return default;
    }

    public PlayerData GetPlayerData() {
        return GetPlayerDataFromClientId(NetworkManager.Singleton.LocalClientId);
    }

    public PlayerData GetPlayerDataFromPlayerIndex(int playerIndex) {
        return playerDataNetworkList[playerIndex];
    }

    public Color GetPlayerColor(int colorId) {
        return playerColorList[colorId];
    }

    public void ChangePlayerColor(int colorId) {
        ChangePlayerColorServerRpc(colorId);
    }

    [ServerRpc(RequireOwnership = false)]
    private void ChangePlayerColorServerRpc(int colorId, ServerRpcParams serverRpcParams = default) {
        if (!IsColorAvailable(colorId)) {
            // Color not available
            return;
        }

        int playerDataIndex = GetPlayerDataIndexFromClientId(serverRpcParams.Receive.SenderClientId);

        PlayerData playerData = playerDataNetworkList[playerDataIndex];

        playerData.colorId = colorId;

        playerDataNetworkList[playerDataIndex] = playerData;
    }

    private bool IsColorAvailable(int colorId) {
        foreach (PlayerData playerData in playerDataNetworkList) {
            if (playerData.colorId == colorId) {
                // Already in use
                return false;
            }
        }
        return true;
    }

    private int GetFirstUnusedColorId() {
        for (int i = 0; i<playerColorList.Count; i++) {
            if (IsColorAvailable(i)) {
                return i;
            }
        }
        return -1;
    }

    public void KickPlayer(ulong clientId) {
        NetworkManager.Singleton.DisconnectClient(clientId);
        NetworkManager_Server_OnClientDisconnectCallback(clientId);
    }

}