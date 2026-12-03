using System;
using System.IO;
using UnityEngine;

/// <summary>
/// 中继服务器地址配置。
///
/// 优先级：
/// 1) 可执行文件同目录下的 server.txt（第一行，形如 1.2.3.4 或 1.2.3.4:7800）
/// 2) 编辑器里读工程根目录的 server.txt（方便调试）
/// 3) 内置默认值
///
/// 这样打包发给朋友之后，只要改动 server.txt 就能换服务器，不用重新打包。
/// </summary>
public static class MultiplayerServerConfig
{
    /// <summary>中继服务默认控制端口（TCP）。</summary>
    public const ushort DefaultRelayControlPort = 7800;

    /// <summary>中继服务端的常驻 UDP 探针端口（用于 UDP 通路自检和打洞登记）。</summary>
    public const ushort ProbePort = 20099;

    /// <summary>单次请求服务器的超时时间（秒）。</summary>
    public const float RequestTimeoutSeconds = 5f;

    private static bool loaded;
    private static string serverAddress = string.Empty;
    private static ushort relayControlPort = DefaultRelayControlPort;
    private static bool configured;

    /// <summary>实际读到配置的文件路径（诊断用）。</summary>
    public static string LoadedFromPath { get; private set; }

    /// <summary>没读到配置时的原因（诊断用）。</summary>
    public static string LastReason { get; private set; }

    /// <summary>
    /// 是否启用 UPnP 直连优化。可在 server.txt 里加一行 upnp=off 关掉，
    /// 用来对比「直连」和「中继」两种线路的实际延迟，不用重新打包。
    /// </summary>
    public static bool IsUpnpEnabled { get; private set; }

    /// <summary>中继服务器 IP（没配置时为空字符串）。</summary>
    public static string ServerAddress
    {
        get
        {
            EnsureLoaded();
            return serverAddress;
        }
    }

    /// <summary>中继服务控制端口。</summary>
    public static ushort RelayControlPort
    {
        get
        {
            EnsureLoaded();
            return relayControlPort;
        }
    }

    /// <summary>是否配置了中继服务器。</summary>
    public static bool IsConfigured
    {
        get
        {
            EnsureLoaded();
            return configured;
        }
    }

    private static void EnsureLoaded()
    {
        if (loaded)
        {
            return;
        }

        loaded = true;

        string[] candidates = new string[]
        {
            // 最可靠：exe 所在目录（打包后就是游戏根目录）
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? string.Empty, "server.txt"),
            // 打包后：Application.dataPath 的上一级
            Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? string.Empty, "server.txt"),
            // 编辑器里 / 从游戏目录启动时：当前工作目录
            Path.Combine(Directory.GetCurrentDirectory(), "server.txt"),
        };

        for (int i = 0; i < candidates.Length; i++)
        {
            if (string.IsNullOrEmpty(candidates[i]) || !File.Exists(candidates[i]))
            {
                continue;
            }

            string parseError;
            if (TryApply(File.ReadAllText(candidates[i]), out parseError))
            {
                LoadedFromPath = candidates[i];
                LastReason = null;
                Debug.Log("[联机] 已读取服务器配置：" + candidates[i] + " > " + serverAddress + ":" + relayControlPort);
                return;
            }

            LoadedFromPath = null;
            LastReason = candidates[i] + " 内容无法解析：" + parseError;
            Debug.LogWarning("[联机] " + LastReason);
            return;
        }

        LoadedFromPath = null;
        LastReason = "exe 目录和当前目录下都没有 server.txt。已查找：\n  " + string.Join("\n  ", candidates);
        Debug.LogWarning("[联机] " + LastReason + "\n房间功能暂不可用；局域网直连不受影响。");
    }

    private static bool TryApply(string raw, out string error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "文件是空的";
            return false;
        }

        // 去掉可能存在的 UTF-8 BOM，否则开头的不可见字符会让 IP 解析失败
        string cleaned = raw.TrimStart('\uFEFF');
        string firstLine = cleaned.Replace("\r", string.Empty).Split('\n')[0].Trim();
        if (firstLine.Length == 0)
        {
            error = "第一行是空的";
            return false;
        }

        if (firstLine.StartsWith("#"))
        {
            error = "第一行是注释，应该写 IP";
            return false;
        }

        ushort port = DefaultRelayControlPort;

        // 支持 "1.2.3.4:7800" 形式
        int colon = firstLine.IndexOf(':');
        if (colon > 0)
        {
            string portPart = firstLine.Substring(colon + 1).Trim();
            string hostPart = firstLine.Substring(0, colon).Trim();

            ushort parsedPort;
            if (ushort.TryParse(portPart, out parsedPort))
            {
                port = parsedPort;
            }
            else
            {
                error = "端口【" + portPart + "】不是合法数字";
                return false;
            }

            firstLine = hostPart;
        }

        string address;
        string addressError;
        if (!NetworkAddressUtility.SanitizeAddress(firstLine, out address, out addressError))
        {
            error = "IP 不合法：" + addressError;
            return false;
        }

        serverAddress = address;
        relayControlPort = port;
        configured = true;

        // 默认启用 UPnP；如果文件里写了 upnp=off 就关掉
        IsUpnpEnabled = true;
        string lower = raw.ToLowerInvariant();
        if (lower.Contains("upnp=off") || lower.Contains("upnp = off") || lower.Contains("upnp:off"))
        {
            IsUpnpEnabled = false;
            Debug.Log("[联机] server.txt 要求关闭 UPnP，将始终走中继");
        }

        return true;
    }

    /// <summary>供 UI 显示的服务器描述。</summary>
    public static string GetServerDisplayText()
    {
        if (!IsConfigured)
        {
            return "未配置中继服务器（server.txt）";
        }

        return ServerAddress + ":" + RelayControlPort;
    }

    /// <summary>面板上的诊断文字：有没有读到配置、从哪个文件读的。</summary>
    public static string GetDiagnosticText()
    {
        if (IsConfigured)
        {
            return "中继服务器：" + ServerAddress + ":" + RelayControlPort + "  \n"
                   + "配置来源：" + LoadedFromPath;
        }

        return "中继服务器：未配置 \n"
               + (LastReason ?? "未知原因") + "\n"
               + "（把 server.txt 放到 Kitchenchaotic.exe 同一个文件夹里）";
    }
}
