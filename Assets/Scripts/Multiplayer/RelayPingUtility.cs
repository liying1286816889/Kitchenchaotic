using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// 测「我到中继服务器」的 UDP 往返延迟。
///
/// 用途：判断该走直连还是中继。
///   中继线路的延迟 ≈ 我→服务器的 RTT + 房主→服务器的 RTT
///   直连线路的延迟 = 我→房主的 RTT（实测）
/// 两者比较，谁低用谁。
///
/// 这个方法是阻塞的，必须在后台线程里调用。
/// </summary>
public static class RelayPingUtility
{
    private static readonly byte[] PingPayload = Encoding.ASCII.GetBytes("KCPING01");
    private static readonly byte[] PongPayload = Encoding.ASCII.GetBytes("KCPONG01");

    /// <summary>
    /// 测量到中继服务器探针端口的 UDP 往返延迟（毫秒）。
    /// 取多次采样里最小的一次——最小值最能反映真实传播延迟，受排队影响小。
    /// 失败返回 -1。
    /// </summary>
    public static int MeasureRelayRtt(int samples = 4, int perSampleTimeoutMs = 800)
    {
        IPAddress serverAddress;
        if (!IPAddress.TryParse(MultiplayerServerConfig.ServerAddress, out serverAddress))
        {
            return -1;
        }

        int best = -1;

        try
        {
            using (UdpClient client = new UdpClient(0))
            {
                client.Client.ReceiveTimeout = perSampleTimeoutMs;
                IPEndPoint target = new IPEndPoint(serverAddress, MultiplayerServerConfig.ProbePort);

                for (int i = 0; i < samples; i++)
                {
                    Stopwatch stopwatch = Stopwatch.StartNew();

                    try
                    {
                        client.Send(PingPayload, PingPayload.Length, target);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    try
                    {
                        IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        byte[] response = client.Receive(ref from);

                        if (response == null || response.Length < PongPayload.Length)
                        {
                            continue;
                        }

                        stopwatch.Stop();

                        int elapsed = (int)stopwatch.ElapsedMilliseconds;
                        if (best < 0 || elapsed < best)
                        {
                            best = elapsed;
                        }
                    }
                    catch (SocketException)
                    {
                        // 这一次超时，试下一次
                    }
                }
            }
        }
        catch (Exception)
        {
            return -1;
        }

        return best;
    }
}
