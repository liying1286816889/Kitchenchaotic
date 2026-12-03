using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;

/// <summary>
/// UPnP 自动端口映射。
///
/// 原理：绝大多数家用路由器都支持 UPnP IGD 协议，允许局域网内的程序
/// 请求它「把某个外部端口转发到我这里」。如果成功，房主就变成公网可达，
/// 朋友可以直接连房主，延迟从 ~65ms（经中继双跳）降到 ~30ms。
///
/// 流程：
///   1. SSDP 组播搜索网关（M-SEARCH）
///   2. 读取网关描述 XML，找到 WANIPConnection 服务的控制地址
///   3. SOAP 调用 GetExternalIPAddress 拿公网 IP
///   4. SOAP 调用 AddPortMapping 建立 UDP 端口映射
///
/// 失败是常态（路由器关了 UPnP / 在 CGNAT 后面），调用方必须准备回落。
/// </summary>
public static class UpnpPortMapper
{
    private const string SsdpAddress = "239.255.255.250";
    private const int SsdpPort = 1900;
    private const int HttpTimeoutMs = 4000;

    public class Result
    {
        public bool Success;
        public string Error;

        /// <summary>路由器报告的公网 IP</summary>
        public string ExternalIp;

        /// <summary>本机在内网的 IP</summary>
        public string LocalIp;

        /// <summary>映射的外部端口</summary>
        public int ExternalPort;

        public string ControlUrl;
        public string ServiceType;
        public string GatewayFriendly;
    }

    /// <summary>
    /// 协程版本：在后台线程做阻塞的 SSDP/HTTP 工作，主线程轮询结果。
    /// </summary>
    public static IEnumerator MapPortCoroutine(int port, Action<Result> onDone)
    {
        Result shared = null;
        bool finished = false;

        Thread worker = new Thread(delegate ()
        {
            Result result;
            try
            {
                result = MapPort(port);
            }
            catch (Exception e)
            {
                result = new Result { Success = false, Error = "未预期异常：" + e.Message };
            }

            shared = result;
            finished = true;
        });
        worker.IsBackground = true;
        worker.Start();

        float waited = 0f;
        const float timeout = 20f;

        while (!finished && waited < timeout)
        {
            waited += Time.unscaledDeltaTime;
            yield return null;
        }

        if (!finished)
        {
            onDone(new Result { Success = false, Error = "UPnP 超时（路由器可能不支持）" });
            yield break;
        }

        onDone(shared);
    }

    // ------------------------------------------------------------------
    // 主流程
    // ------------------------------------------------------------------

    public static Result MapPort(int port)
    {
        Result result = new Result { ExternalPort = port };

        string location;
        string discoverError;
        if (!DiscoverGateway(out location, out discoverError))
        {
            result.Error = discoverError;
            return result;
        }

        Debug.Log("[UPnP] 发现网关描述地址：" + location);

        string description;
        string httpError;
        if (!HttpGet(location, out description, out httpError))
        {
            result.Error = "读取网关描述失败：" + httpError;
            return result;
        }

        string controlUrl;
        string serviceType;
        string friendlyName;
        string parseError;
        if (!ParseGatewayDescription(location, description, out controlUrl, out serviceType, out friendlyName, out parseError))
        {
            result.Error = parseError;
            return result;
        }

        result.ControlUrl = controlUrl;
        result.ServiceType = serviceType;
        result.GatewayFriendly = friendlyName;
        Debug.Log("[UPnP] 网关：" + friendlyName + "，控制地址：" + controlUrl);

        result.LocalIp = GetLocalIpToward(location);
        if (string.IsNullOrEmpty(result.LocalIp))
        {
            result.Error = "无法确定本机内网地址";
            return result;
        }

        string externalIp;
        if (TryGetExternalIp(controlUrl, serviceType, out externalIp))
        {
            result.ExternalIp = externalIp;
        }

        string mappingError;
        if (!TryAddPortMapping(controlUrl, serviceType, port, result.LocalIp, out mappingError))
        {
            result.Error = "添加端口映射失败：" + mappingError;
            return result;
        }

        result.Success = true;
        Debug.Log("[UPnP] 端口映射成功：" + (string.IsNullOrEmpty(result.ExternalIp) ? "?" : result.ExternalIp)
                  + ":" + port + " > " + result.LocalIp + ":" + port);
        return result;
    }

    /// <summary>退出时调用，删除端口映射（保持路由器干净）</summary>
    public static void TryRemoveMapping(string controlUrl, string serviceType, int port)
    {
        if (string.IsNullOrEmpty(controlUrl) || string.IsNullOrEmpty(serviceType))
        {
            return;
        }

        try
        {
            string body =
                "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
                "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body><u:DeletePortMapping xmlns:u=\"" + serviceType + "\">" +
                "<NewRemoteHost></NewRemoteHost>" +
                "<NewExternalPort>" + port + "</NewExternalPort>" +
                "<NewProtocol>UDP</NewProtocol>" +
                "</u:DeletePortMapping></s:Body></s:Envelope>";

            string response;
            string error;
            HttpSoap(controlUrl, serviceType + "#DeletePortMapping", body, out response, out error);
        }
        catch (Exception)
        {
            // 忽略
        }
    }

    // ------------------------------------------------------------------
    // SSDP 发现
    // ------------------------------------------------------------------

    private static bool DiscoverGateway(out string location, out string error)
    {
        location = null;
        error = null;

        string[] searchTargets = new string[]
        {
            "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
            "urn:schemas-upnp-org:service:WANIPConnection:1",
            "urn:schemas-upnp-org:service:WANPPPConnection:1",
        };

        for (int t = 0; t < searchTargets.Length; t++)
        {
            try
            {
                using (UdpClient client = new UdpClient(0))
                {
                    client.Client.ReceiveTimeout = 2000;

                    string request =
                        "M-SEARCH * HTTP/1.1\r\n" +
                        "HOST: " + SsdpAddress + ":" + SsdpPort + "\r\n" +
                        "MAN: \"ssdp:discover\"\r\n" +
                        "MX: 2\r\n" +
                        "ST: " + searchTargets[t] + "\r\n" +
                        "\r\n";

                    byte[] payload = Encoding.ASCII.GetBytes(request);
                    IPEndPoint target = new IPEndPoint(IPAddress.Parse(SsdpAddress), SsdpPort);

                    for (int retry = 0; retry < 2; retry++)
                    {
                        client.Send(payload, payload.Length, target);
                    }

                    DateTime deadline = DateTime.UtcNow.AddMilliseconds(2500);

                    while (DateTime.UtcNow < deadline)
                    {
                        IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        byte[] response = client.Receive(ref from);
                        string text = Encoding.ASCII.GetString(response);

                        Match match = Regex.Match(text, @"(?im)^LOCATION:\s*(\S+)\s*$");
                        if (match.Success)
                        {
                            location = match.Groups[1].Value.Trim();
                            return true;
                        }
                    }
                }
            }
            catch (SocketException)
            {
                // 换下一个 target 再试
            }
            catch (Exception e)
            {
                error = "SSDP 搜索异常：" + e.Message;
            }
        }

        if (string.IsNullOrEmpty(error))
        {
            error = "没有发现支持 UPnP 的网关（路由器可能关闭了 UPnP）";
        }

        return false;
    }

    // ------------------------------------------------------------------
    // 网关描述解析
    // ------------------------------------------------------------------

    private static bool ParseGatewayDescription(string location, string xml,
        out string controlUrl, out string serviceType, out string friendlyName, out string error)
    {
        controlUrl = null;
        serviceType = null;
        friendlyName = "(未知网关)";
        error = null;

        Match friendly = Regex.Match(xml, @"<friendlyName>([^<]*)</friendlyName>");
        if (friendly.Success)
        {
            friendlyName = friendly.Groups[1].Value.Trim();
        }

        // 优先找 WANIPConnection，其次 WANPPPConnection
        string[] preferred = new string[]
        {
            "urn:schemas-upnp-org:service:WANIPConnection:1",
            "urn:schemas-upnp-org:service:WANPPPConnection:1",
        };

        Uri baseUri = new Uri(location);

        for (int i = 0; i < preferred.Length; i++)
        {
            // 在 service 块里找对应的 controlURL
            MatchCollection services = Regex.Matches(xml, @"<service>(.*?)</service>", RegexOptions.Singleline);
            for (int s = 0; s < services.Count; s++)
            {
                string block = services[s].Groups[1].Value;

                Match typeMatch = Regex.Match(block, @"<serviceType>([^<]*)</serviceType>");
                if (!typeMatch.Success)
                {
                    continue;
                }

                string foundType = typeMatch.Groups[1].Value.Trim();
                if (!foundType.StartsWith(preferred[i], StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Match urlMatch = Regex.Match(block, @"<controlURL>([^<]*)</controlURL>");
                if (!urlMatch.Success)
                {
                    continue;
                }

                string url = urlMatch.Groups[1].Value.Trim();
                if (url.Length == 0)
                {
                    continue;
                }

                serviceType = foundType;
                controlUrl = new Uri(baseUri, url).ToString();
                return true;
            }
        }

        error = "网关描述里没有找到 WANIPConnection / WANPPPConnection 服务";
        return false;
    }

    // ------------------------------------------------------------------
    // SOAP 调用
    // ------------------------------------------------------------------

    private static bool TryGetExternalIp(string controlUrl, string serviceType, out string externalIp)
    {
        externalIp = null;

        string body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body><u:GetExternalIPAddress xmlns:u=\"" + serviceType + "\">" +
            "</u:GetExternalIPAddress></s:Body></s:Envelope>";

        string response;
        string error;
        if (!HttpSoap(controlUrl, serviceType + "#GetExternalIPAddress", body, out response, out error))
        {
            return false;
        }

        Match match = Regex.Match(response, @"<NewExternalIPAddress>([^<]*)</NewExternalIPAddress>");
        if (match.Success)
        {
            externalIp = match.Groups[1].Value.Trim();
            return true;
        }

        return false;
    }

    private static bool TryAddPortMapping(string controlUrl, string serviceType, int port, string localIp,
        out string error)
    {
        error = null;

        string body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body><u:AddPortMapping xmlns:u=\"" + serviceType + "\">" +
            "<NewRemoteHost></NewRemoteHost>" +
            "<NewExternalPort>" + port + "</NewExternalPort>" +
            "<NewProtocol>UDP</NewProtocol>" +
            "<NewInternalPort>" + port + "</NewInternalPort>" +
            "<NewInternalClient>" + localIp + "</NewInternalClient>" +
            "<NewEnabled>1</NewEnabled>" +
            "<NewPortMappingDescription>Kitchenchaotic</NewPortMappingDescription>" +
            "<NewLeaseDuration>0</NewLeaseDuration>" +
            "</u:AddPortMapping></s:Body></s:Envelope>";

        string response;
        string httpError;
        if (!HttpSoap(controlUrl, serviceType + "#AddPortMapping", body, out response, out httpError))
        {
            error = httpError;
            return false;
        }

        if (response.IndexOf("<u:AddPortMappingResponse", StringComparison.OrdinalIgnoreCase) >= 0
            || response.IndexOf("AddPortMappingResponse", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return true;
        }

        // 某些路由器返回 200 但没有明确的 Response 节点，认为成功
        return true;
    }

    // ------------------------------------------------------------------
    // HTTP 工具
    // ------------------------------------------------------------------

    private static bool HttpGet(string url, out string body, out string error)
    {
        body = null;
        error = null;

        try
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.Timeout = HttpTimeoutMs;
            request.ReadWriteTimeout = HttpTimeoutMs;

            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                body = reader.ReadToEnd();
            }

            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    private static bool HttpSoap(string controlUrl, string soapAction, string body, out string responseText,
        out string error)
    {
        responseText = null;
        error = null;

        try
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(controlUrl);
            request.Method = "POST";
            request.ContentType = "text/xml; charset=\"utf-8\"";
            request.Headers.Add("SOAPAction", "\"" + soapAction + "\"");
            request.Timeout = HttpTimeoutMs;
            request.ReadWriteTimeout = HttpTimeoutMs;
            request.ContentLength = payload.Length;

            using (Stream stream = request.GetRequestStream())
            {
                stream.Write(payload, 0, payload.Length);
            }

            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                responseText = reader.ReadToEnd();
            }

            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 内网地址
    // ------------------------------------------------------------------

    /// <summary>
    /// 通过与网关同网段推断本机内网 IP。
    /// 用一个 UDP socket「连接」网关地址（不会真的发包），再读本地端点即可。
    /// </summary>
    private static string GetLocalIpToward(string url)
    {
        try
        {
            Uri uri = new Uri(url);
            IPAddress gatewayAddress = IPAddress.Parse(uri.Host);

            using (Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                socket.Connect(new IPEndPoint(gatewayAddress, 1900));
                IPEndPoint local = (IPEndPoint)socket.LocalEndPoint;
                return local.Address.ToString();
            }
        }
        catch (Exception)
        {
            return null;
        }
    }
}
