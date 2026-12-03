using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

/// <summary>
/// 房主侧的中继隧道（数据面）。
///
/// 为什么需要它：房主在家用路由器后面，外面连不进来。
/// 做法是房主开 3 个本地 UDP socket，各自主动往服务器的【房主端口 0/1/2】发心跳，
/// 服务器就记住了我们的地址；朋友的数据经服务器从这 3 个口送回来，
/// 我们再把它们转发给本机 UnityTransport（127.0.0.1:本地端口）。
///
/// 关键点：3 条通道用 3 个不同的本地端口，所以 UnityTransport 看到的是
/// 【3 个来自本机不同端口的客户端】，完全合法，NGO 一行都不用改。
/// </summary>
public class RelayHostTunnel : MonoBehaviour
{
    private const int SlotCount = 3;
    private const int KeepAliveIntervalMs = 5000;

    /// <summary>心跳包内容。服务器会识别并丢弃它，不会转发给朋友。</summary>
    public static readonly byte[] KeepAlivePayload = Encoding.ASCII.GetBytes("KCKEEP01");

    private static RelayHostTunnel instance;

    private UdpClient[] sockets;
    private IPEndPoint[] relayEndpoints;
    private IPEndPoint localTransportEndpoint;
    private Thread[] receiveThreads;
    private Thread keepAliveThread;
    private ushort localTransportPort;
    private volatile bool running;

    public static bool IsRunning
    {
        get { return instance != null && instance.running; }
    }

    public static string RoomCode
    {
        get { return instance != null ? instance.roomCode : string.Empty; }
    }

    private string roomCode = string.Empty;

    // ------------------------------------------------------------------
    // 启动 / 停止
    // ------------------------------------------------------------------

    public static bool Create(RelayRoomEndpoints endpoints, ushort localTransportPort)
    {
        StopTunnel();

        IPAddress relayIp;
        if (!IPAddress.TryParse(MultiplayerServerConfig.ServerAddress, out relayIp))
        {
            Debug.LogError("[中继] 服务器地址不合法：" + MultiplayerServerConfig.ServerAddress);
            return false;
        }

        if (endpoints.HostPorts == null || endpoints.HostPorts.Length < SlotCount)
        {
            Debug.LogError("[中继] 通道信息不完整，无法建立隧道");
            return false;
        }

        GameObject go = new GameObject("RelayHostTunnel");
        DontDestroyOnLoad(go);

        instance = go.AddComponent<RelayHostTunnel>();
        instance.Initialize(relayIp, endpoints, localTransportPort);

        if (!instance.running)
        {
            StopTunnel();
            return false;
        }

        return true;
    }

    public static void StopTunnel()
    {
        if (instance == null)
        {
            return;
        }

        RelayHostTunnel toDestroy = instance;
        instance = null;
        toDestroy.Shutdown();

        if (toDestroy.gameObject != null)
        {
            Destroy(toDestroy.gameObject);
        }
    }

    private void Initialize(IPAddress relayIp, RelayRoomEndpoints endpoints, ushort transportPort)
    {
        roomCode = endpoints.RoomCode;
        localTransportPort = transportPort;
        localTransportEndpoint = new IPEndPoint(IPAddress.Loopback, transportPort);

        sockets = new UdpClient[SlotCount];
        relayEndpoints = new IPEndPoint[SlotCount];
        receiveThreads = new Thread[SlotCount];

        for (int i = 0; i < SlotCount; i++)
        {
            try
            {
                sockets[i] = new UdpClient(0);
                sockets[i].Client.ReceiveBufferSize = 256 * 1024;
                sockets[i].Client.SendBufferSize = 256 * 1024;
            }
            catch (Exception e)
            {
                Debug.LogError("[中继] 创建通道 " + i + " 失败：" + e.Message);
                running = false;
                return;
            }

            relayEndpoints[i] = new IPEndPoint(relayIp, endpoints.HostPorts[i]);
        }

        running = true;

        // 先立刻发一次心跳，让服务器记住我们的地址
        SendKeepAlive();

        for (int i = 0; i < SlotCount; i++)
        {
            int slot = i;
            receiveThreads[i] = new Thread(delegate () { ReceiveLoop(slot); });
            receiveThreads[i].IsBackground = true;
            receiveThreads[i].Start();
        }

        keepAliveThread = new Thread(KeepAliveLoop);
        keepAliveThread.IsBackground = true;
        keepAliveThread.Start();

        Debug.Log("[中继] 房主隧道已启动：房间码 " + roomCode
                  + "，本地 UnityTransport 端口 " + transportPort);
    }

    private void Shutdown()
    {
        running = false;

        if (sockets != null)
        {
            for (int i = 0; i < sockets.Length; i++)
            {
                try
                {
                    if (sockets[i] != null)
                    {
                        sockets[i].Close();
                    }
                }
                catch (Exception)
                {
                    // 忽略
                }
            }
        }

        sockets = null;
    }

    private void OnDestroy()
    {
        Shutdown();
        if (instance == this)
        {
            instance = null;
        }
    }

    private void OnApplicationQuit()
    {
        Shutdown();
    }

    // ------------------------------------------------------------------
    // 收发
    // ------------------------------------------------------------------

    private void ReceiveLoop(int slot)
    {
        UdpClient socket = sockets != null ? sockets[slot] : null;
        if (socket == null)
        {
            return;
        }

        while (running)
        {
            try
            {
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                byte[] data = socket.Receive(ref from);

                if (data == null || data.Length == 0)
                {
                    continue;
                }

                if (from.Port == localTransportPort && IPAddress.IsLoopback(from.Address))
                {
                    // 本机 UnityTransport 发出去的包 > 转给中继，最终到朋友
                    LogTraffic(slot, false, data.Length, from);
                    socket.Send(data, data.Length, relayEndpoints[slot]);
                }
                else
                {
                    // 中继转发过来的朋友数据 > 交给本机 UnityTransport
                    LogTraffic(slot, true, data.Length, from);
                    socket.Send(data, data.Length, localTransportEndpoint);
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
            catch (Exception e)
            {
                if (!running)
                {
                    return;
                }

                Debug.LogWarning("[中继] 通道 " + slot + " 异常：" + e.Message);
                Thread.Sleep(20);
            }
        }
    }

    private readonly int[] relayToLocalCount = new int[SlotCount];
    private readonly int[] localToRelayCount = new int[SlotCount];

    /// <summary>
    /// 打印隧道流量日志。只在前 5 个包和之后每 200 个包打一次，
    /// 不刷屏，但足以判断【中继>UnityTransport】和【UnityTransport>中继】两个方向有没有包。
    /// </summary>
    private void LogTraffic(int slot, bool fromRelay, int bytes, IPEndPoint from)
    {
        if (slot < 0 || slot >= SlotCount)
        {
            return;
        }

        int count = fromRelay
            ? ++relayToLocalCount[slot]
            : ++localToRelayCount[slot];

        if (count > 5 && count % 200 != 0)
        {
            return;
        }

        string direction = fromRelay ? "中继>UnityTransport" : "UnityTransport>中继";
        Debug.Log("[中继] 通道" + slot + " " + direction + " " + bytes + " 字节（第 " + count + " 个）← " + from);
    }

    private void KeepAliveLoop()    {
        while (running)
        {
            Thread.Sleep(KeepAliveIntervalMs);

            if (!running)
            {
                return;
            }

            SendKeepAlive();
        }
    }

    private void SendKeepAlive()
    {
        if (!running || sockets == null)
        {
            return;
        }

        for (int i = 0; i < SlotCount; i++)
        {
            try
            {
                if (sockets[i] != null)
                {
                    sockets[i].Send(KeepAlivePayload, KeepAlivePayload.Length, relayEndpoints[i]);
                }
            }
            catch (Exception)
            {
                // 单次心跳失败无妨，下一轮会重试
            }
        }
    }
}
