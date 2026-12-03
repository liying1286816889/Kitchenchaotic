// ============================================================================
//  Kitchenchaotic 联机中继服务端
//
//  作用：让「自己在家开房」的玩家也能被外网的朋友连上。
//  原理：房主的游戏和朋友的游戏都主动连到本服务器，由服务器转发 UDP 数据。
//
//  ---------------------------------------------------------------------------
//  编译（无需安装 .NET SDK，Windows 自带 csc 即可）：
//    C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /out:RelayServer.exe RelayServer.cs
//
//  运行：
//    RelayServer.exe [控制端口] [房间数]
//    例：RelayServer.exe 7800 8
//
//  防火墙：需要放行 TCP 控制端口 + UDP 房间端口段。
//    netsh advfirewall firewall add rule name="KC-Relay-TCP" dir=in action=allow protocol=TCP localport=7800
//    netsh advfirewall firewall add rule name="KC-Relay-UDP" dir=in action=allow protocol=UDP localport=20000-20099
//
//  ---------------------------------------------------------------------------
//  协议（TCP 控制端口，一行请求 → 一行响应，之后断开）
//
//    HOST
//      → OK <房间码> <房主端口0> <房主端口1> <房主端口2> <访客端口0> <访客端口1> <访客端口2>
//      → ERR <原因>
//
//    JOIN <房间码>
//      → OK <访客端口> <槽位序号>
//      → ERR <原因>
//
//  数据面（UDP）
//    房主开 3 个本地 socket，各自周期性地往 <房主端口N> 发心跳，
//    服务器据此记住房主的地址（NAT 打洞）。
//    朋友直接把 UnityTransport 指向 <访客端口>，服务器据此记住朋友地址。
//    之后服务器在 房主端口N ↔ 访客端口N 之间双向转发。
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal static class RelayServer
{
    // 每个房间：3 条通道（对应最多 3 个朋友，房主自己不算）
    private const int SlotsPerRoom = 3;

    // UDP 端口基数：房间 i 占用 [Base + i*6, Base + i*6 + 5]
    private const int UdpPortBase = 20000;

    private const int HostPortOffset = 0;    // +0..+2 房主端口
    private const int ClientPortOffset = 3;  // +3..+5 访客端口

    // 超过这个时间没收到房主心跳，判定房间失效
    private static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(30);

    /// <summary>构建标记，用来确认服务器上跑的是不是最新编译的 exe。</summary>
    private const string BuildTag = "r11 (2026-12-02)";

    /// <summary>日志文件，和 exe 放在一起。崩溃后靠它查原因。</summary>
    private static readonly string LogFilePath =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "relay-log.txt");

    private static readonly Dictionary<string, Room> rooms = new Dictionary<string, Room>();
    private static readonly object roomsLock = new object();
    private static readonly Random random = new Random();

    /// <summary>房主心跳标记：只用来记地址，不能转发给朋友。</summary>
    private static readonly byte[] KeepAlivePayload = Encoding.ASCII.GetBytes("KCKEEP01");

    /// <summary>UDP 探针：收到就回一个固定回复，用来单独验证 UDP 通路是否可达。</summary>
    /// <summary>常驻 UDP 探针端口：不依赖房间是否存在，随时可用来验证 UDP 通路。</summary>
    private const int UdpProbePort = UdpPortBase + 99;

    private static readonly byte[] UdpPingPayload = Encoding.ASCII.GetBytes("KCPING01");
    private static readonly byte[] UdpPongPayload = Encoding.ASCII.GetBytes("KCPONG01");

    /// <summary>打洞登记应答。</summary>
    private static readonly byte[] ProbeAckPayload = Encoding.ASCII.GetBytes("KCACK001");

    /// <summary>打洞登记前缀：KCREG:房间码:H或C</summary>
    private const string ProbeRegisterPrefix = "KCREG:";

    /// <summary>房间码 -> 房主探针公网地址</summary>
    private static readonly Dictionary<string, IPEndPoint> probeHostEndpoints = new Dictionary<string, IPEndPoint>();

    /// <summary>房间码 -> 访客探针公网地址</summary>
    private static readonly Dictionary<string, IPEndPoint> probeClientEndpoints = new Dictionary<string, IPEndPoint>();

    private static readonly object probeLock = new object();

    /// <summary>房间码 -> 房主通过 UPnP 打通的直连地址（ip:port）。没有则走中继。</summary>
    private static readonly Dictionary<string, string> directEndpoints = new Dictionary<string, string>();

    /// <summary>房间码 -> 房主自己测到的「房主→本服务器」往返延迟（毫秒）。0 表示未知。</summary>
    private static readonly Dictionary<string, int> directRtts = new Dictionary<string, int>();

    private static readonly object directLock = new object();

    private static bool PayloadEquals(byte[] data, byte[] expected)
    {
        if (data == null || data.Length != expected.Length)
        {
            return false;
        }

        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != expected[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsKeepAlive(byte[] data)
    {
        return PayloadEquals(data, KeepAlivePayload);
    }

    private static bool IsUdpPing(byte[] data)
    {
        return PayloadEquals(data, UdpPingPayload);
    }

    /// <summary>单实例互斥锁，防止重复启动两个中继互相抢端口。</summary>
    private static Mutex singleInstanceMutex;

    private static void Main(string[] args)
    {
        // 任何后台线程的未捕获异常都会直接杀掉 .NET 进程。
        // 挂上这个处理器，至少能把崩溃原因写进 relay-log.txt。
        AppDomain.CurrentDomain.UnhandledException += delegate (object sender, UnhandledExceptionEventArgs e)
        {
            Log("[致命] 未捕获异常，进程即将退出：" + e.ExceptionObject);
        };

        bool createdNew;
        singleInstanceMutex = new Mutex(true, "KitchenchaoticRelayServerMutex", out createdNew);
        if (!createdNew)
        {
            Log("[致命] 这台机器上已经有一个中继服务在运行了，本实例退出。");
            Log("       如果你确实想再开一个，请先关掉之前的窗口，或改用不同的控制端口。");
            Thread.Sleep(3000);
            return;
        }

        int controlPort = args.Length > 0 ? int.Parse(args[0]) : 7800;
        int maxRooms = args.Length > 1 ? int.Parse(args[1]) : 8;

        Console.OutputEncoding = Encoding.UTF8;
        Log("=", 60);
        Log("Kitchenchaotic 联机中继服务端  " + BuildTag);
        Log("  控制端口 : TCP " + controlPort);
        Log("  UDP 端口 : " + UdpPortBase + " 起，每房间 6 个，最多 " + maxRooms + " 个房间");
        Log("  可用房间 : " + maxRooms);
        Log("=", 60);

        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Any, controlPort);
            listener.Start();
        }
        catch (Exception e)
        {
            Log("[致命] 无法监听 TCP " + controlPort + "：" + e.Message);
            Thread.Sleep(3000);
            return;
            return;
        }

        Thread cleanup = new Thread(CleanupLoop);
        cleanup.IsBackground = true;
        cleanup.Start();

        Log("控制端口已就绪，等待房主/访客连接...");
        StartUdpProbe();

        // 启动自检：自己 PING 一次自己，把结果打在窗口里。
        // 这样"服务端到底能不能收请求"一眼就能看出来，不用猜。
        Thread selfTest = new Thread(delegate () { RunSelfTest(controlPort); });
        selfTest.IsBackground = true;
        selfTest.Start();

        while (true)
        {
            try
            {
                TcpClient client = listener.AcceptTcpClient();
                Thread worker = new Thread(HandleControlClient);
                worker.IsBackground = true;
                worker.Start(client);
            }
            catch (Exception e)
            {
                Log("[警告] 接受连接失败：" + e.Message);
                Thread.Sleep(200);
            }
        }
    }

    // ------------------------------------------------------------------
    // 常驻 UDP 探针
    // ------------------------------------------------------------------

    /// <summary>
    /// 常驻监听一个 UDP 端口，收到任何数据报都回 KCPONG01。
    /// 房间的 UDP 端口是「创建房间时才绑定」的，所以不能用它来测通路；
    /// 这个端口 7x24 都在，专门用来验证 UDP 能不能到达服务器。
    /// </summary>
    private static void StartUdpProbe()
    {
        try
        {
            UdpClient probe = new UdpClient(UdpProbePort);
            Log("UDP 探针端口 : " + UdpProbePort + "（常驻，无需创建房间即可测试）");

            Thread thread = new Thread(delegate () { ProbeLoop(probe); });
            thread.IsBackground = true;
            thread.Start();
        }
        catch (Exception e)
        {
            Log("[警告] UDP 探针端口 " + UdpProbePort + " 绑定失败：" + e.Message);
        }
    }

    private static void ProbeLoop(UdpClient probe)
    {
        while (true)
        {
            try
            {
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                byte[] data = probe.Receive(ref from);
                string text = Encoding.ASCII.GetString(data);

                // 打洞第一步：双方各自把「探针 socket 的公网地址」登记上来。
                // 服务器从数据包源地址就能看到真实的 NAT 映射，这是打洞必需的信息。
                if (text.StartsWith(ProbeRegisterPrefix, StringComparison.Ordinal))
                {
                    HandleProbeRegister(text, from);
                    probe.Send(ProbeAckPayload, ProbeAckPayload.Length, from);
                    continue;
                }

                probe.Send(UdpPongPayload, UdpPongPayload.Length, from);
                Log("[探针] 收到 UDP 探针 ← " + from + "（" + data.Length + " 字节），已回复 KCPONG01");
            }
            catch (Exception e)
            {
                Log("[警告] UDP 探针异常：" + e.Message);
                Thread.Sleep(200);
            }
        }
    }

    // ------------------------------------------------------------------
    // 启动自检
    // ------------------------------------------------------------------

    private static void RunSelfTest(int port)
    {
        Thread.Sleep(600);

        try
        {
            using (TcpClient client = new TcpClient())
            {
                IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000))
                {
                    Log("[自检] ❌ 连本机 " + port + " 超时（监听没生效）");
                    return;
                }

                client.EndConnect(ar);
                client.ReceiveTimeout = 3000;

                NetworkStream stream = client.GetStream();
                byte[] payload = Encoding.ASCII.GetBytes("PING\n");
                stream.Write(payload, 0, payload.Length);
                stream.Flush();

                string reply = ReadLine(stream);

                if (reply != null && reply.StartsWith("OK PONG", StringComparison.Ordinal))
                {
                    Log("[自检] ✅ 本机 PING 正常（" + reply + "）");
                }
                else
                {
                    Log("[自检] ❌ 本机 PING 返回异常：" + (reply == null ? "(没有响应)" : reply));
                }
            }
        }
        catch (Exception e)
        {
            Log("[自检] ❌ 本机 PING 失败：" + e.Message);
        }
    }

    // ------------------------------------------------------------------
    // 控制协议（TCP）
    // ------------------------------------------------------------------

    private static void HandleControlClient(object state)
    {
        TcpClient client = (TcpClient)state;
        string remote = "?";
        try
        {
            remote = client.Client.RemoteEndPoint.ToString();

            // 收到连接就立刻打日志：如果客户端报连不上、而这里没有这行，
            // 说明请求根本没到服务端（防火墙 / 服务没跑 / 连错机器）。
            Log("[控制] 已接受连接 " + remote);

            client.ReceiveTimeout = 10000;

            NetworkStream stream = client.GetStream();
            string line = ReadLine(stream);

            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            line = line.Trim();
            Log("[控制] " + remote + " → " + line);

            string reply;

            if (line.Equals("HOST", StringComparison.OrdinalIgnoreCase))
            {
                reply = HandleHost();
            }
            else if (line.StartsWith("JOIN ", StringComparison.OrdinalIgnoreCase))
            {
                reply = HandleJoin(line.Substring(5).Trim());
            }
            else if (line.Equals("PING", StringComparison.OrdinalIgnoreCase))
            {
                reply = "OK PONG";
            }
            else if (line.Equals("STATS", StringComparison.OrdinalIgnoreCase))
            {
                reply = BuildStats();
            }
            else if (line.Equals("ADDR", StringComparison.OrdinalIgnoreCase))
            {
                // 回显调用方在服务器看来是什么公网地址（TCP 视角，仅用于快速自检）
                reply = "OK " + remote;
            }
            else if (line.StartsWith("PEER ", StringComparison.OrdinalIgnoreCase))
            {
                reply = HandlePeer(line.Substring(5).Trim());
            }
            else if (line.StartsWith("PROBE ", StringComparison.OrdinalIgnoreCase))
            {
                reply = HandleProbeQuery(line.Substring(6).Trim());
            }
            else if (line.StartsWith("DIRECT ", StringComparison.OrdinalIgnoreCase))
            {
                reply = HandleDirectPublish(line.Substring(7).Trim());
            }
            else if (line.StartsWith("ROUTE ", StringComparison.OrdinalIgnoreCase))
            {
                reply = HandleRouteQuery(line.Substring(6).Trim());
            }
            else
            {
                reply = "ERR 未知命令";
            }

            Log("[控制] " + remote + " ← " + reply);
            WriteLine(stream, reply);

            // 优雅关闭：先关发送方向再稍等一下。
            // 直接 Close() 在对方还有数据在途时，Windows 会发 RST，
            // 客户端就会看到「远程主机强迫关闭了一个现有的连接」。
            try
            {
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch
            {
                // 忽略
            }

            Thread.Sleep(50);
        }
        catch (Exception e)
        {
            Log("[警告] 处理 " + remote + " 失败：" + e.Message);
        }
        finally
        {
            try
            {
                client.Close();
            }
            catch
            {
                // 忽略
            }
        }
    }

    private static string HandleHost()
    {
        lock (roomsLock)
        {
            int index = FindFreeRoomIndex();
            if (index < 0)
            {
                return "ERR 服务器房间已满，请稍后再试";
            }

            string code = CreateRoomCode();
            if (code == null)
            {
                return "ERR 房间码分配失败";
            }

            Room room;
            try
            {
                room = new Room(index, code);
            }
            catch (Exception e)
            {
                return "ERR 端口分配失败：" + e.Message;
            }

            rooms[code] = room;

            room.StartForwarding();

            StringBuilder sb = new StringBuilder();
            sb.Append("OK ");
            sb.Append(code);
            for (int i = 0; i < SlotsPerRoom; i++)
            {
                sb.Append(' ');
                sb.Append(room.HostPort(i));
            }
            for (int i = 0; i < SlotsPerRoom; i++)
            {
                sb.Append(' ');
                sb.Append(room.ClientPort(i));
            }

            return sb.ToString();
        }
    }

    private static string HandleJoin(string code)
    {
        if (code.Length == 0)
        {
            return "ERR 缺少房间码";
        }

        lock (roomsLock)
        {
            Room room;
            if (!rooms.TryGetValue(code, out room))
            {
                return "ERR 房间不存在（房主可能还没创建，或房间已过期）";
            }

            int slot = room.ClaimSlot();
            if (slot < 0)
            {
                return "ERR 房间已满（最多 3 位朋友加入）";
            }

            return "OK " + room.ClientPort(slot) + " " + slot;
        }
    }

    /// <summary>
    /// 查询房间双方在服务器看来各自的公网 UDP 端点。
    /// 这是 UDP 打洞的基础数据：服务器在收心跳/收数据时已经记下了双方的真实地址。
    ///
    /// 返回格式：
    ///   OK <槽位> <房主IP> <房主端口> <访客IP> <访客端口>
    /// 未登记的一端用 - 和 0 表示。
    /// 取第一个「访客已登记」的槽位返回；没有则取有房主的槽位。
    /// </summary>
    /// <summary>
    /// 登记某一方「探针 socket」的公网地址。
    /// 服务器不需要知道这个 socket 是干什么的，只需要记住它真实的 NAT 映射，
    /// 然后告诉对方，双方就能同时往这个地址发包打洞。
    /// </summary>
    /// <summary>
    /// 房主通过 UPnP 成功开放端口后，把公网 IP 和端口登记到房间上。
    /// 之后朋友加入时就能拿到这个地址直连，绕开中继双跳。
    /// 格式：DIRECT 房间码 IP 端口 [房主到服务器的延迟毫秒]
    /// </summary>
    private static string HandleDirectPublish(string args)
    {
        string[] parts = args.Split(' ');
        if (parts.Length < 3)
        {
            return "ERR 参数不足，应为：DIRECT 房间码 IP 端口 [延迟]";
        }

        string code = parts[0].Trim();
        string ip = parts[1].Trim();
        string port = parts[2].Trim();

        if (code.Length == 0 || ip.Length == 0 || port.Length == 0)
        {
            return "ERR 参数为空";
        }

        int hostRtt = 0;
        if (parts.Length >= 4)
        {
            int.TryParse(parts[3].Trim(), out hostRtt);
        }

        if (hostRtt < 0)
        {
            hostRtt = 0;
        }

        lock (directLock)
        {
            directEndpoints[code] = ip + ":" + port;
            directRtts[code] = hostRtt;
        }

        Log("[直连] 房间 " + code + " 房主公网地址已登记 > " + ip + ":" + port + "（房主到服务器 " + hostRtt + "ms）");
        return "OK";
    }

    /// <summary>
    /// 朋友加入房间时询问该走哪条路：
    ///   有直连地址 -> OK D 房主公网IP 端口 房主到服务器的延迟
    ///   没有       -> OK R（用 JOIN 拿到的中继端口）
    /// 朋友据此估出中继线路延迟（自己到服务器 + 房主到服务器），
    /// 和实测的直连延迟比较后，选低的那条。
    /// </summary>
    private static string HandleRouteQuery(string code)
    {
        if (code.Length == 0)
        {
            return "ERR 缺少房间码";
        }

        lock (directLock)
        {
            string endpoint;
            if (directEndpoints.TryGetValue(code, out endpoint) && !string.IsNullOrEmpty(endpoint))
            {
                int colon = endpoint.LastIndexOf(':');
                if (colon > 0)
                {
                    int hostRtt;
                    if (!directRtts.TryGetValue(code, out hostRtt))
                    {
                        hostRtt = 0;
                    }

                    return "OK D " + endpoint.Substring(0, colon) + " " + endpoint.Substring(colon + 1) + " " + hostRtt;
                }
            }
        }

        return "OK R";
    }

    private static void HandleProbeRegister(string text, IPEndPoint from)
    {
        // 格式：KCREG:房间码:H 或 KCREG:房间码:C
        string[] parts = text.Split(':');
        if (parts.Length < 3)
        {
            return;
        }

        string code = parts[1].Trim();
        string role = parts[2].Trim().ToUpperInvariant();
        if (code.Length == 0)
        {
            return;
        }

        bool isHost = role == "H";

        lock (probeLock)
        {
            if (isHost)
            {
                probeHostEndpoints[code] = from;
            }
            else
            {
                probeClientEndpoints[code] = from;
            }
        }

        Log("[打洞] 房间 " + code + (isHost ? " 房主" : " 访客") + " 探针地址 > " + from);
    }

    /// <summary>
    /// 查询房间双方探针 socket 的公网地址。
    /// 返回：OK <房主IP> <房主端口> <访客IP> <访客端口>，未登记用 - 和 0。
    /// </summary>
    private static string HandleProbeQuery(string code)
    {
        if (code.Length == 0)
        {
            return "ERR 缺少房间码";
        }

        lock (probeLock)
        {
            IPEndPoint host;
            IPEndPoint client;
            probeHostEndpoints.TryGetValue(code, out host);
            probeClientEndpoints.TryGetValue(code, out client);

            StringBuilder sb = new StringBuilder("OK");
            sb.Append(' ').Append(host == null ? "-" : host.Address.ToString());
            sb.Append(' ').Append(host == null ? "0" : host.Port.ToString());
            sb.Append(' ').Append(client == null ? "-" : client.Address.ToString());
            sb.Append(' ').Append(client == null ? "0" : client.Port.ToString());

            return sb.ToString();
        }
    }

    private static string HandlePeer(string code)
    {
        if (code.Length == 0)
        {
            return "ERR 缺少房间码";
        }

        lock (roomsLock)
        {
            Room room;
            if (!rooms.TryGetValue(code, out room))
            {
                return "ERR 房间不存在";
            }

            return room.DescribePeerEndpoints();
        }
    }

    private static string BuildStats()
    {
        lock (roomsLock)
        {
            return "OK 房间数=" + rooms.Count;
        }
    }

    private static int FindFreeRoomIndex()
    {
        for (int i = 0; i < 64; i++)
        {
            bool used = false;
            foreach (Room room in rooms.Values)
            {
                if (room.Index == i)
                {
                    used = true;
                    break;
                }
            }

            if (!used)
            {
                // 端口越界保护
                if (UdpPortBase + (i + 1) * SlotsPerRoom * 2 > 65000)
                {
                    return -1;
                }

                return i;
            }
        }

        return -1;
    }

    private static string CreateRoomCode()
    {
        for (int attempt = 0; attempt < 500; attempt++)
        {
            string code = random.Next(100000, 999999).ToString();
            if (!rooms.ContainsKey(code))
            {
                return code;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------
    // 超时清理
    // ------------------------------------------------------------------

    private static void CleanupLoop()
    {
        while (true)
        {
            Thread.Sleep(5000);

            List<Room> expired = new List<Room>();

            lock (roomsLock)
            {
                foreach (KeyValuePair<string, Room> pair in rooms)
                {
                    if (pair.Value.IsExpired())
                    {
                        expired.Add(pair.Value);
                    }
                }

                for (int i = 0; i < expired.Count; i++)
                {
                    rooms.Remove(expired[i].Code);

                    lock (probeLock)
                    {
                        probeHostEndpoints.Remove(expired[i].Code);
                        probeClientEndpoints.Remove(expired[i].Code);
                    }

                    lock (directLock)
                    {
                        directEndpoints.Remove(expired[i].Code);
                        directRtts.Remove(expired[i].Code);
                    }
                }

                foreach (Room room in rooms.Values)
                {
                    room.ReclaimTimedOutSlots();
                }
            }

            for (int i = 0; i < expired.Count; i++)
            {
                Log("[房间] " + expired[i].Code + " 已过期，回收端口");
                expired[i].Stop();
            }
        }
    }

    // ------------------------------------------------------------------
    // 房间
    // ------------------------------------------------------------------

    private sealed class Room
    {
        public readonly int Index;
        public readonly string Code;

        private readonly UdpClient[] sockets = new UdpClient[SlotsPerRoom * 2];
        private readonly IPEndPoint[] hostEndpoints = new IPEndPoint[SlotsPerRoom];
        private readonly IPEndPoint[] clientEndpoints = new IPEndPoint[SlotsPerRoom];
        private readonly bool[] slotClaimed = new bool[SlotsPerRoom];
        private readonly DateTime[] hostLastSeen = new DateTime[SlotsPerRoom];
        private readonly DateTime[] clientLastSeen = new DateTime[SlotsPerRoom];

        /// <summary>房间的创建时刻，用来给「刚建好、房主还没发心跳」的房间一个宽限期。</summary>
        private readonly DateTime createdAt;

        private volatile bool stopped;

        public Room(int index, string code)
        {
            Index = index;
            Code = code;
            createdAt = DateTime.UtcNow;

            int basePort = UdpPortBase + index * SlotsPerRoom * 2;

            for (int i = 0; i < sockets.Length; i++)
            {
                sockets[i] = new UdpClient(basePort + i);

                // 默认 UDP 接收缓冲通常只有 8KB。60Hz 位置同步 + 突发流量时
                // 很容易溢出丢包，表现就是远端角色「瞬移」。这里加大到 512KB。
                try
                {
                    sockets[i].Client.ReceiveBufferSize = 512 * 1024;
                    sockets[i].Client.SendBufferSize = 512 * 1024;
                }
                catch (Exception)
                {
                    // 某些系统不允许设置，忽略
                }
            }
        }

        public int HostPort(int slot)
        {
            return UdpPortBase + Index * SlotsPerRoom * 2 + HostPortOffset + slot;
        }

        public int ClientPort(int slot)
        {
            return UdpPortBase + Index * SlotsPerRoom * 2 + ClientPortOffset + slot;
        }

        public int ClaimSlot()
        {
            for (int i = 0; i < SlotsPerRoom; i++)
            {
                if (!slotClaimed[i])
                {
                    slotClaimed[i] = true;
                    return i;
                }
            }

            return -1;
        }

        public void StartForwarding()
        {
            // 房主端口线程：socket[slot]，以及对端 socket[ClientPortOffset + slot]
            for (int slot = 0; slot < SlotsPerRoom; slot++)
            {
                int capturedSlot = slot;

                Thread hostThread = new Thread(delegate () { ReceiveLoop(capturedSlot, true); });
                hostThread.IsBackground = true;
                hostThread.Start();

                Thread clientThread = new Thread(delegate () { ReceiveLoop(capturedSlot, false); });
                clientThread.IsBackground = true;
                clientThread.Start();
            }
        }

        /// <summary>
        /// 回收已经掉线的访客槽位，让新朋友能再进来。
        /// 否则一个房间累计只允许 3 次加入，退出的朋友也会一直占着坑。
        /// </summary>
        public void ReclaimTimedOutSlots()
        {
            DateTime now = DateTime.UtcNow;

            for (int i = 0; i < SlotsPerRoom; i++)
            {
                if (!slotClaimed[i])
                {
                    continue;
                }

                // 刚 join、还没发过任何数据报的槽位不回收（客户可能还在加载）
                if (clientEndpoints[i] == null)
                {
                    continue;
                }

                if (now - clientLastSeen[i] > ClientTimeout)
                {
                    Log("[房间] " + Code + " 槽位 " + i + " 访客超时，回收");
                    slotClaimed[i] = false;
                    clientEndpoints[i] = null;
                }
            }
        }

        public void Stop()
        {
            stopped = true;

            for (int i = 0; i < sockets.Length; i++)
            {
                try
                {
                    sockets[i].Close();
                }
                catch
                {
                    // 忽略
                }
            }
        }

        public bool IsExpired()
        {
            if (stopped)
            {
                return true;
            }

            DateTime now = DateTime.UtcNow;
            bool sawHostEndpoint = false;

            for (int i = 0; i < SlotsPerRoom; i++)
            {
                if (hostEndpoints[i] == null)
                {
                    continue;
                }

                sawHostEndpoint = true;

                // 房主任何一条通道还活着，就算房间活着
                if (now - hostLastSeen[i] < HostTimeout)
                {
                    return false;
                }
            }

            if (sawHostEndpoint)
            {
                // 曾经登记过房主通道，但全都超时了 —— 房主确实掉线了
                return true;
            }

            // 一条房主通道都还没登记。
            //
            // 这里【绝对不能】直接判过期。
            // 从「服务器建好房间」到「房主第一次发心跳」之间有一个时间窗口：
            //   菜单拿到端口 → 加载大厅场景 → 启动主机 → 建立隧道 → 发第一次心跳
            // 正常也要几百毫秒，卡一点可能一两秒。这期间 hostEndpoints 全是 null。
            // 老逻辑此时返回 true，回收线程（每 5 秒扫一次）只要落在这个窗口里，
            // 就会把刚建好的、完全正常的房间当成僵尸房间删掉。
            // 表现就是：房主本地一切正常，朋友却怎么也连不进来，
            // 而且时好时坏——取决于回收线程刚好在哪个时刻扫。
            //
            // 给足一个完整的 HostTimeout 宽限期：房主再不出现，才判定这个房间作废。
            return now - createdAt > HostTimeout;
        }

        /// <summary>
        /// 描述双方在服务器看来各自的公网 UDP 端点（打洞所需的基础数据）。
        /// 优先取「房主和访客都已登记」的槽位；退而求其次取任意有登记的槽位。
        /// </summary>
        public string DescribePeerEndpoints()
        {
            int chosen = -1;

            for (int i = 0; i < SlotsPerRoom; i++)
            {
                if (hostEndpoints[i] != null && clientEndpoints[i] != null)
                {
                    chosen = i;
                    break;
                }
            }

            if (chosen < 0)
            {
                for (int i = 0; i < SlotsPerRoom; i++)
                {
                    if (hostEndpoints[i] != null || clientEndpoints[i] != null)
                    {
                        chosen = i;
                        break;
                    }
                }
            }

            if (chosen < 0)
            {
                return "OK -1 - 0 - 0";
            }

            IPEndPoint host = hostEndpoints[chosen];
            IPEndPoint client = clientEndpoints[chosen];

            StringBuilder sb = new StringBuilder("OK ");
            sb.Append(chosen);
            sb.Append(' ').Append(host == null ? "-" : host.Address.ToString());
            sb.Append(' ').Append(host == null ? "0" : host.Port.ToString());
            sb.Append(' ').Append(client == null ? "-" : client.Address.ToString());
            sb.Append(' ').Append(client == null ? "0" : client.Port.ToString());

            return sb.ToString();
        }

        private void ReceiveLoop(int slot, bool isHostSide)
        {
            int socketIndex = isHostSide ? slot : ClientPortOffset + slot;
            UdpClient socket = sockets[socketIndex];
            UdpClient outSocket = isHostSide ? sockets[ClientPortOffset + slot] : sockets[slot];

            while (!stopped)
            {
                try
                {
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = socket.Receive(ref from);

                    if (data == null || data.Length == 0)
                    {
                        continue;
                    }

                    if (isHostSide)
                    {
                        // UDP 探针：直接回复固定内容，不进入转发逻辑。
                        // 用来单独验证「UDP 能否到达服务器」，与游戏无关。
                        if (IsUdpPing(data))
                        {
                            socket.Send(UdpPongPayload, UdpPongPayload.Length, from);
                            Log("[探针] 房主端口 " + HostPort(slot) + " 收到 UDP 探针 ← " + from + "，已回复");
                            continue;
                        }

                        if (hostEndpoints[slot] == null)
                        {
                            Log("[房间] " + Code + " 房主通道 " + slot + " 已登记 ← " + from);
                        }

                        hostEndpoints[slot] = from;
                        hostLastSeen[slot] = DateTime.UtcNow;

                        // 心跳包只用来让服务器记住房主地址，不能转发给朋友，
                        // 否则朋友那边会收到无法识别的数据报。
                        if (IsKeepAlive(data))
                        {
                            continue;
                        }

                        IPEndPoint target = clientEndpoints[slot];
                        if (target != null)
                        {
                            outSocket.Send(data, data.Length, target);
                        }
                    }
                    else
                    {
                        if (clientEndpoints[slot] == null)
                        {
                            Log("[房间] " + Code + " 访客槽 " + slot + " 已登记 ← " + from);
                        }

                        clientEndpoints[slot] = from;
                        clientLastSeen[slot] = DateTime.UtcNow;

                        IPEndPoint target = hostEndpoints[slot];
                        if (target != null)
                        {
                            outSocket.Send(data, data.Length, target);
                        }
                    }
                }
                catch (SocketException)
                {
                    if (stopped)
                    {
                        return;
                    }

                    Thread.Sleep(10);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception e)
                {
                    if (stopped)
                    {
                        return;
                    }

                    Log("[警告] 房间 " + Code + " 通道 " + slot + " 转发异常：" + e.Message);
                    Thread.Sleep(20);
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // 工具
    // ------------------------------------------------------------------

    private static string ReadLine(NetworkStream stream)    {
        List<byte> buffer = new List<byte>();
        int value;

        while ((value = stream.ReadByte()) >= 0)
        {
            if (value == '\n')
            {
                break;
            }

            if (value != '\r')
            {
                buffer.Add((byte)value);
            }

            if (buffer.Count > 512)
            {
                break;
            }
        }

        return Encoding.ASCII.GetString(buffer.ToArray());
    }

    private static void WriteLine(NetworkStream stream, string text)
    {
        // 必须用 UTF-8，不能用 ASCII。
        // 用 ASCII 的话所有中文回复（STATS 的房间数、各种 ERR 说明）全变成问号，
        // 排查问题时既看不懂也没法复制。纯 ASCII 回复（OK D ip port 之类）用 UTF-8
        // 编出来和 ASCII 完全一致，所以老客户端照样能解析。
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\n");
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    private static void Log(string message)
    {
        string line = DateTime.Now.ToString("HH:mm:ss") + " " + message;

        // 控制台可能不可用（无窗口 / 输出被重定向 / 句柄失效），
        // 控制台异常绝不能把整个进程带走，所以单独 try 住。
        try
        {
            Console.WriteLine(line);
        }
        catch
        {
            // 忽略
        }

        // 同时写文件：崩溃、闪退、窗口被关掉之后，靠这个才能查原因。
        try
        {
            File.AppendAllText(LogFilePath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // 忽略
        }
    }

    private static void Log(string pad, int count)
    {
        try
        {
            Console.WriteLine(new string('=', count));
        }
        catch
        {
            // 忽略
        }
    }
}
