using System;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

/// <summary>
/// P2P 打洞可行性探针。
///
/// 它的目的**不是**真的实现游戏数据的 P2P（那需要自定义传输层），
/// 而是用一对独立的小 socket 先验证一件事：
///     「这两台机器的网络环境，到底能不能建立直连？」
///
/// 流程：
///   1. 各自开一个 UDP socket，往服务器的探针端口登记自己的公网地址
///   2. 从服务器问到对方的公网地址
///   3. 双方同时往对方地址发包（这就是打洞），谁能收到对方的包就说明通了
///
/// 三种结果都有意义：
///   - 通了       -> 值得投入做自定义传输层，延迟能从 ~65ms 降到 ~30ms
///   - 不通       -> 可能是对称 NAT / CGNAT，打洞这条路可以直接放弃，省下大量工作
///   - 一方没到   -> 只是对方还没进房间，重试即可
/// </summary>
public class RelayHolePunchProbe : MonoBehaviour
{
    /// <summary>握手包：我向你打洞</summary>
    private static readonly byte[] HelloPayload = Encoding.ASCII.GetBytes("KCHELLO1");

    /// <summary>握手应答：收到你的打洞包了，说明双向通</summary>
    private static readonly byte[] HelloAckPayload = Encoding.ASCII.GetBytes("KCHELLO2");

    private const float RegisterDuration = 4f;
    private const float WaitPeerDuration = 8f;
    private const float PunchDuration = 7f;
    private const float PunchInterval = 0.4f;

    public enum ProbeResult
    {
        Idle,
        Registering,
        WaitingPeer,
        Punching,
        DirectReachable,
        NotReachable,
        Error,
    }

    public static RelayHolePunchProbe Instance { get; private set; }

    public ProbeResult Result { get; private set; }
    public string StatusText { get; private set; }
    public string MyProbeEndpoint { get; private set; }
    public string PeerProbeEndpoint { get; private set; }

    /// <summary>收到对方打洞包后的来源地址（拿到它就证明直连可用）。</summary>
    public string ConfirmedPeerEndpoint { get; private set; }

    private UdpClient socket;
    private Thread receiveThread;
    private volatile bool running;
    private volatile bool receivedHello;
    private volatile string receivedFrom;
    private bool peerQueryInFlight;
    private RelayPeerEndpoints latestProbeInfo;
    private bool hasProbeInfo;

    private string roomCode;
    private bool isHost;

    // ------------------------------------------------------------------
    // 对外接口
    // ------------------------------------------------------------------

    public static RelayHolePunchProbe Begin(string roomCode, bool isHost)
    {
        if (Instance != null)
        {
            Instance.StopProbe();
            Destroy(Instance.gameObject);
            Instance = null;
        }

        GameObject go = new GameObject("RelayHolePunchProbe");
        DontDestroyOnLoad(go);

        Instance = go.AddComponent<RelayHolePunchProbe>();
        Instance.Initialize(roomCode, isHost);

        return Instance;
    }

    public static void StopAll()
    {
        if (Instance == null)
        {
            return;
        }

        Instance.StopProbe();
        Destroy(Instance.gameObject);
        Instance = null;
    }

    // ------------------------------------------------------------------
    // 生命周期
    // ------------------------------------------------------------------

    private void Initialize(string code, bool host)
    {
        roomCode = code;
        isHost = host;
        Result = ProbeResult.Idle;
        StatusText = "未开始";

        try
        {
            socket = new UdpClient(0);
            socket.Client.ReceiveBufferSize = 128 * 1024;
        }
        catch (Exception e)
        {
            Result = ProbeResult.Error;
            StatusText = "打洞 socket 创建失败：" + e.Message;
            return;
        }

        running = true;

        receiveThread = new Thread(ReceiveLoop);
        receiveThread.IsBackground = true;
        receiveThread.Start();

        StartCoroutine(ProbeRoutine());
    }

    private void StopProbe()
    {
        running = false;
        StopAllCoroutines();

        if (socket != null)
        {
            try
            {
                socket.Close();
            }
            catch (Exception)
            {
                // 忽略
            }

            socket = null;
        }
    }

    private void OnDestroy()
    {
        StopProbe();
        if (Instance == this)
        {
            Instance = null;
        }
    }

    // ------------------------------------------------------------------
    // 打洞流程
    // ------------------------------------------------------------------

    private IEnumerator ProbeRoutine()
    {
        if (socket == null)
        {
            yield break;
        }

        // 阶段 1：登记自己的探针公网地址
        Result = ProbeResult.Registering;
        StatusText = "正在向服务器登记探针地址…";

        byte[] registerPayload = Encoding.ASCII.GetBytes(
            "KCREG:" + roomCode + ":" + (isHost ? "H" : "C"));

        IPEndPoint serverEndpoint = GetServerProbeEndpoint();
        if (serverEndpoint == null)
        {
            Result = ProbeResult.Error;
            StatusText = "服务器地址不合法，无法打洞";
            yield break;
        }

        float timer = 0f;
        while (timer < RegisterDuration)
        {
            try
            {
                socket.Send(registerPayload, registerPayload.Length, serverEndpoint);
            }
            catch (Exception)
            {
                // 下一轮重试
            }

            timer += 0.5f;
            yield return new WaitForSecondsRealtime(0.5f);
        }

        // 阶段 2：等对方也登记好，然后问到对方的探针地址
        Result = ProbeResult.WaitingPeer;
        StatusText = "等待对方加入…";

        timer = 0f;
        while (timer < WaitPeerDuration && !hasProbeInfo)
        {
            if (!peerQueryInFlight)
            {
                peerQueryInFlight = true;
                RoomRelayService.QueryProbe(roomCode, OnProbeInfoResult);
            }

            timer += 0.6f;
            yield return new WaitForSecondsRealtime(0.6f);
        }

        if (!hasProbeInfo || latestProbeInfo.HostPort == 0 || latestProbeInfo.ClientPort == 0)
        {
            Result = ProbeResult.NotReachable;
            StatusText = "对方还没登记探针地址（需要对方也在房间里）";
            yield break;
        }

        // 阶段 3：定出对方的地址，双方同时互打
        string peerIp = isHost ? latestProbeInfo.ClientIp : latestProbeInfo.HostIp;
        int peerPort = isHost ? latestProbeInfo.ClientPort : latestProbeInfo.HostPort;

        MyProbeEndpoint = isHost
            ? latestProbeInfo.HostIp + ":" + latestProbeInfo.HostPort
            : latestProbeInfo.ClientIp + ":" + latestProbeInfo.ClientPort;
        PeerProbeEndpoint = peerIp + ":" + peerPort;

        IPAddress peerAddress;
        if (!IPAddress.TryParse(peerIp, out peerAddress) || peerPort <= 0)
        {
            Result = ProbeResult.Error;
            StatusText = "对方地址不合法：" + PeerProbeEndpoint;
            yield break;
        }

        IPEndPoint peerEndpoint = new IPEndPoint(peerAddress, peerPort);

        Result = ProbeResult.Punching;
        StatusText = "正在尝试直连（双方互打洞）…";

        timer = 0f;
        while (timer < PunchDuration)
        {
            try
            {
                socket.Send(HelloPayload, HelloPayload.Length, peerEndpoint);
            }
            catch (Exception)
            {
                // 下一轮重试
            }

            if (receivedHello)
            {
                Result = ProbeResult.DirectReachable;
                ConfirmedPeerEndpoint = receivedFrom;
                StatusText = "直连可行！已收到对方的直连包";
                yield break;
            }

            timer += PunchInterval;
            yield return new WaitForSecondsRealtime(PunchInterval);
        }

        if (receivedHello)
        {
            Result = ProbeResult.DirectReachable;
            ConfirmedPeerEndpoint = receivedFrom;
            StatusText = "直连可行！已收到对方的直连包";
        }
        else
        {
            Result = ProbeResult.NotReachable;
            StatusText = "直连不可行（对方网络可能是对称 NAT 或 CGNAT）";
        }
    }

    private void OnProbeInfoResult(bool success, string error, RelayPeerEndpoints endpoints)
    {
        peerQueryInFlight = false;

        if (this == null || !success)
        {
            return;
        }

        latestProbeInfo = endpoints;
        hasProbeInfo = endpoints.HostPort > 0 && endpoints.ClientPort > 0;
    }

    private static IPEndPoint GetServerProbeEndpoint()
    {
        IPAddress serverAddress;
        if (!IPAddress.TryParse(MultiplayerServerConfig.ServerAddress, out serverAddress))
        {
            return null;
        }

        return new IPEndPoint(serverAddress, MultiplayerServerConfig.ProbePort);
    }

    // ------------------------------------------------------------------
    // 收包线程
    // ------------------------------------------------------------------

    private void ReceiveLoop()
    {
        IPEndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (running)
        {
            try
            {
                IPEndPoint from = any;
                byte[] data = socket.Receive(ref from);

                if (data == null || data.Length < HelloPayload.Length)
                {
                    continue;
                }

                string text = Encoding.ASCII.GetString(data);

                if (text.StartsWith("KCHELLO1", StringComparison.Ordinal))
                {
                    // 对方打洞包到了：回一个应答，证明这条路双向通
                    try
                    {
                        socket.Send(HelloAckPayload, HelloAckPayload.Length, from);
                    }
                    catch (Exception)
                    {
                        // 忽略
                    }

                    receivedHello = true;
                    receivedFrom = from.ToString();
                }
                else if (text.StartsWith("KCHELLO2", StringComparison.Ordinal))
                {
                    receivedHello = true;
                    receivedFrom = from.ToString();
                }
            }
            catch (SocketException)
            {
                if (!running)
                {
                    return;
                }

                Thread.Sleep(5);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception)
            {
                if (!running)
                {
                    return;
                }

                Thread.Sleep(20);
            }
        }
    }
}
