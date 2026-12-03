using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

/// <summary>房间里双方在服务器看来各自的公网 UDP 端点（P2P 打洞的基础数据）。</summary>
public struct RelayPeerEndpoints
{
    public bool Valid;
    public int Slot;
    public string HostIp;
    public int HostPort;
    public string ClientIp;
    public int ClientPort;

    public bool HostKnown { get { return HostPort > 0 && !string.IsNullOrEmpty(HostIp) && HostIp != "-"; } }
    public bool ClientKnown { get { return ClientPort > 0 && !string.IsNullOrEmpty(ClientIp) && ClientIp != "-"; } }
}

/// <summary>服务器分配给我们的一条房间通道信息。</summary>
public struct RelayRoomEndpoints
{
    public string RoomCode;
    public ushort[] HostPorts;    // 房主 3 条通道，往这些端口发心跳/数据
    public ushort[] ClientPorts;  // 朋友 3 个入口，谁先进谁占 0 号
}

/// <summary>
/// 房间中继的控制面：跟服务器用 TCP 申请房间 / 加入房间。
///
/// 网络请求必须在后台线程做（不能卡主线程），结果通过
/// mainThreadQueue 回到 Unity 主线程再回调。
/// </summary>
public class RoomRelayService : MonoBehaviour
{
    private static RoomRelayService instance;
    private static readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Bootstrap()
    {
        EnsureInstance();
    }

    public static void EnsureInstance()
    {
        if (instance != null)
        {
            return;
        }

        GameObject go = new GameObject("RoomRelayService");
        DontDestroyOnLoad(go);
        instance = go.AddComponent<RoomRelayService>();
    }

    private void Update()
    {
        Action action;
        while (mainThreadQueue.TryDequeue(out action))
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }
    }

    private static void Post(Action action)
    {
        mainThreadQueue.Enqueue(action);
    }

    // ------------------------------------------------------------------
    // 申请房间（房主）
    // ------------------------------------------------------------------

    public static void CreateRoom(Action<bool, string, RelayRoomEndpoints> callback)
    {
        EnsureInstance();

        if (!MultiplayerServerConfig.IsConfigured)
        {
            Post(() => callback(false, "没有可用的 server.txt\n" + (MultiplayerServerConfig.LastReason ?? string.Empty), default(RelayRoomEndpoints)));
            return;
        }

        ThreadPool.QueueUserWorkItem(delegate
        {
            string error;
            string reply = Request("HOST", out error);

            if (reply == null)
            {
                Post(() => callback(false, error, default(RelayRoomEndpoints)));
                return;
            }

            string[] parts = reply.Split(' ');
            if (parts.Length < 8 || parts[0] != "OK")
            {
                Post(() => callback(false, "服务器返回异常：" + reply, default(RelayRoomEndpoints)));
                return;
            }

            RelayRoomEndpoints endpoints = new RelayRoomEndpoints();
            endpoints.RoomCode = parts[1];
            endpoints.HostPorts = new ushort[3];
            endpoints.ClientPorts = new ushort[3];

            try
            {
                for (int i = 0; i < 3; i++)
                {
                    endpoints.HostPorts[i] = ushort.Parse(parts[2 + i]);
                    endpoints.ClientPorts[i] = ushort.Parse(parts[5 + i]);
                }
            }
            catch (Exception)
            {
                Post(() => callback(false, "服务器返回的端口解析失败：" + reply, default(RelayRoomEndpoints)));
                return;
            }

            Post(() => callback(true, string.Empty, endpoints));
        });
    }

    // ------------------------------------------------------------------
    // 加入房间（朋友）
    // ------------------------------------------------------------------

    public static void JoinRoom(string roomCode, Action<bool, string, ushort> callback)
    {
        EnsureInstance();

        if (!MultiplayerServerConfig.IsConfigured)
        {
            Post(() => callback(false, "没有可用的 server.txt\n" + (MultiplayerServerConfig.LastReason ?? string.Empty), 0));
            return;
        }

        roomCode = (roomCode ?? string.Empty).Trim();
        if (roomCode.Length == 0)
        {
            Post(() => callback(false, "房间码是空的", 0));
            return;
        }

        ThreadPool.QueueUserWorkItem(delegate
        {
            string error;
            string reply = Request("JOIN " + roomCode, out error);

            if (reply == null)
            {
                Post(() => callback(false, error, 0));
                return;
            }

            string[] parts = reply.Split(' ');
            if (parts.Length < 3 || parts[0] != "OK")
            {
                string reason = reply.StartsWith("ERR ") ? reply.Substring(4) : reply;
                Post(() => callback(false, reason, 0));
                return;
            }

            ushort clientPort;
            if (!ushort.TryParse(parts[1], out clientPort))
            {
                Post(() => callback(false, "服务器返回的端口无法解析：" + reply, 0));
                return;
            }

            Post(() => callback(true, string.Empty, clientPort));
        });
    }

    // ------------------------------------------------------------------
    // 查询双方公网地址（P2P 打洞的地基）
    // ------------------------------------------------------------------

    /// <summary>
    /// 查询本房间里【房主】和【访客】在服务器看来各自的公网 UDP 地址。
    ///
    /// 服务器在收心跳 / 收数据时就已经记下了双方真实的 NAT 映射，
    /// 这里只是把它读出来。打洞就靠这两个地址：
    /// 双方同时往对方的公网地址发包，各自路由器就会开一条临时通道。
    /// </summary>
    public static void QueryPeer(string roomCode, Action<bool, string, RelayPeerEndpoints> callback)
    {
        EnsureInstance();

        if (!MultiplayerServerConfig.IsConfigured)
        {
            Post(() => callback(false, "没配置中继服务器", default(RelayPeerEndpoints)));
            return;
        }

        roomCode = (roomCode ?? string.Empty).Trim();
        if (roomCode.Length == 0)
        {
            Post(() => callback(false, "房间码是空的", default(RelayPeerEndpoints)));
            return;
        }

        ThreadPool.QueueUserWorkItem(delegate
        {
            string error;
            string reply = Request("PEER " + roomCode, out error);

            if (reply == null)
            {
                Post(() => callback(false, error, default(RelayPeerEndpoints)));
                return;
            }

            // 期望：OK <槽位> <房主IP> <房主端口> <访客IP> <访客端口>
            string[] parts = reply.Split(' ');
            if (parts.Length < 6 || parts[0] != "OK")
            {
                string reason = reply.StartsWith("ERR ") ? reply.Substring(4) : reply;
                Post(() => callback(false, reason, default(RelayPeerEndpoints)));
                return;
            }

            RelayPeerEndpoints endpoints = new RelayPeerEndpoints();
            endpoints.Valid = true;

            try
            {
                endpoints.Slot = int.Parse(parts[1]);
                endpoints.HostIp = parts[2];
                endpoints.HostPort = int.Parse(parts[3]);
                endpoints.ClientIp = parts[4];
                endpoints.ClientPort = int.Parse(parts[5]);
            }
            catch (Exception)
            {
                Post(() => callback(false, "服务器返回的地址解析失败：" + reply, default(RelayPeerEndpoints)));
                return;
            }

            Post(() => callback(true, string.Empty, endpoints));
        });
    }

    /// <summary>
    /// 查询房间双方「探针 socket」的公网地址（打洞专用，和 QueryPeer 不同：
    /// QueryPeer 查的是中继通道地址，这里查的是我们额外开的打洞 socket）。
    /// 返回：OK 房主IP 房主端口 访客IP 访客端口
    /// </summary>
    public static void QueryProbe(string roomCode, Action<bool, string, RelayPeerEndpoints> callback)
    {
        EnsureInstance();

        if (!MultiplayerServerConfig.IsConfigured)
        {
            Post(() => callback(false, "没配置中继服务器", default(RelayPeerEndpoints)));
            return;
        }

        roomCode = (roomCode ?? string.Empty).Trim();
        if (roomCode.Length == 0)
        {
            Post(() => callback(false, "房间码是空的", default(RelayPeerEndpoints)));
            return;
        }

        ThreadPool.QueueUserWorkItem(delegate
        {
            string error;
            string reply = Request("PROBE " + roomCode, out error);

            if (reply == null)
            {
                Post(() => callback(false, error, default(RelayPeerEndpoints)));
                return;
            }

            string[] parts = reply.Split(' ');
            if (parts.Length < 5 || parts[0] != "OK")
            {
                string reason = reply.StartsWith("ERR ") ? reply.Substring(4) : reply;
                Post(() => callback(false, reason, default(RelayPeerEndpoints)));
                return;
            }

            RelayPeerEndpoints endpoints = new RelayPeerEndpoints();
            endpoints.Valid = true;

            try
            {
                endpoints.HostIp = parts[1];
                endpoints.HostPort = int.Parse(parts[2]);
                endpoints.ClientIp = parts[3];
                endpoints.ClientPort = int.Parse(parts[4]);
            }
            catch (Exception)
            {
                Post(() => callback(false, "探针地址解析失败：" + reply, default(RelayPeerEndpoints)));
                return;
            }

            Post(() => callback(true, string.Empty, endpoints));
        });
    }

    // ------------------------------------------------------------------
    // 直连路由（UPnP 打通时优先走直连）
    // ------------------------------------------------------------------

    /// <summary>
    /// 房主 UPnP 打通端口后，把自己的公网地址登记到服务器上。
    /// hostRelayRtt = 房主自己测到的「房主→服务器」往返延迟（毫秒），
    /// 朋友加入时用「朋友→服务器 + 房主→服务器」估出中继线路的延迟，
    /// 再和实测直连延迟比较，取低的那条线路。未知时传 0。
    /// </summary>
    public static void PublishDirect(string roomCode, string publicIp, int port, int hostRelayRtt, Action<bool, string> callback = null)
    {
        EnsureInstance();

        if (!MultiplayerServerConfig.IsConfigured)
        {
            if (callback != null)
            {
                Post(() => callback(false, "没配置中继服务器"));
            }

            return;
        }

        if (hostRelayRtt < 0)
        {
            hostRelayRtt = 0;
        }

        string command = "DIRECT " + roomCode + " " + publicIp + " " + port + " " + hostRelayRtt;

        ThreadPool.QueueUserWorkItem(delegate
        {
            string error;
            string reply = Request(command, out error);

            bool ok = reply != null && reply.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
            string message = ok ? string.Empty : (reply ?? error ?? "未知错误");

            if (callback != null)
            {
                Post(() => callback(ok, message));
            }
        });
    }

    /// <summary>
    /// 朋友加入房间时询问该走哪条路。
    /// isDirect = true 时用 ip:port 直连房主；false 时用 JOIN 拿到的中继端口。
    /// hostRelayRttMs = 房主登记的「房主→服务器」延迟，0 表示未知。
    /// </summary>
    public static void QueryRoute(string roomCode, Action<bool, string, bool, string, int, int> callback)
    {
        EnsureInstance();

        if (!MultiplayerServerConfig.IsConfigured)
        {
            Post(() => callback(false, "没配置中继服务器", false, string.Empty, 0, 0));
            return;
        }

        roomCode = (roomCode ?? string.Empty).Trim();

        ThreadPool.QueueUserWorkItem(delegate
        {
            string error;
            string reply = Request("ROUTE " + roomCode, out error);

            if (reply == null)
            {
                Post(() => callback(false, error, false, string.Empty, 0, 0));
                return;
            }

            string[] parts = reply.Split(' ');

            if (parts.Length >= 4 && parts[0] == "OK" && parts[1] == "D")
            {
                int port = 0;
                int.TryParse(parts[3], out port);
                string ip = parts[2];

                int hostRtt = 0;
                if (parts.Length >= 5)
                {
                    int.TryParse(parts[4], out hostRtt);
                }

                Post(() => callback(true, string.Empty, true, ip, port, hostRtt));
                return;
            }

            Post(() => callback(true, string.Empty, false, string.Empty, 0, 0));
        });
    }

    // ------------------------------------------------------------------
    // TCP 请求
    // ------------------------------------------------------------------

    private static string Request(string command, out string error)
    {
        error = null;

        string host = MultiplayerServerConfig.ServerAddress;
        int port = MultiplayerServerConfig.RelayControlPort;

        try
        {
            using (TcpClient client = new TcpClient())
            {
                IAsyncResult ar = client.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(MultiplayerServerConfig.RequestTimeoutSeconds)))
                {
                    error = "连接中继服务器超时（" + host + ":" + port + "）";
                    return null;
                }

                client.EndConnect(ar);
                client.ReceiveTimeout = 8000;

                NetworkStream stream = client.GetStream();
                byte[] payload = Encoding.ASCII.GetBytes(command + "\n");
                stream.Write(payload, 0, payload.Length);
                stream.Flush();

                return ReadLine(stream);
            }
        }
        catch (Exception e)
        {
            error = "连接中继服务器失败（" + host + ":" + port + "）：" + e.Message;
            return null;
        }
    }

    private static string ReadLine(NetworkStream stream)
    {
        // 逐字节读满一行，再整体按 UTF-8 解码。
        // 不能像以前那样一个字节强转一个 char——服务器回复里的中文是多字节的，
        // 那样拆会把所有中文错误说明变成乱码。
        byte[] buffer = new byte[2048];
        int length = 0;
        int value;

        while ((value = stream.ReadByte()) >= 0)
        {
            if (value == '\n')
            {
                break;
            }

            if (value != '\r' && length < buffer.Length)
            {
                buffer[length] = (byte)value;
                length++;
            }
        }

        if (length == 0)
        {
            return null;
        }

        return Encoding.UTF8.GetString(buffer, 0, length);
    }
}
