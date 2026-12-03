using System;
using TMPro;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// 联机时的网络状态显示（右下角）。
///
/// 目的：把【感觉有延迟】变成具体数字——Ping、tick 频率、玩家数、帧率。
/// 调优之前先量化，否则只能瞎猜。
///
/// 按 F1 可以开关。
/// </summary>
public class NetworkStatsUI : MonoBehaviour
{
    private const float RefreshInterval = 0.25f;

    private TextMeshProUGUI statsText;
    private bool visible = true;
    private float refreshTimer;
    private float fpsAccumulator;
    private int fpsFrames;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void AutoInject()
    {
        SceneManager.sceneLoaded -= HandleSceneLoaded;
        SceneManager.sceneLoaded += HandleSceneLoaded;
        TryCreate(SceneManager.GetActiveScene().name);
    }

    private static void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        TryCreate(scene.name);
    }

    private static void TryCreate(string sceneName)
    {
        // 只在自己真的联网时才显示（单机不看这个）
        if (!KitchenGameMultiplayer.IsDirectConnect && !KitchenGameMultiplayer.IsRelayConnect)
        {
            return;
        }

        // 只在真正玩得到游戏的场景里创建。
        // 不要在 LoadingScene 就生成这个 DontDestroyOnLoad 的 Canvas——
        // 它会让其它【盖黑屏】的逻辑误挂到常驻对象上，导致后续场景全黑。
        if (sceneName != Loader.Scene.GameScene.ToString()
            && sceneName != Loader.Scene.CharacterSelectScene.ToString())
        {
            return;
        }

        if (FindObjectOfType<NetworkStatsUI>() != null)
        {
            return;
        }

        // 这个组件纯粹用来显示延迟数字，绝不能因为它出问题影响联机主流程
        try
        {
            GameObject go = new GameObject("NetworkStatsUI");
            DontDestroyOnLoad(go);
            go.AddComponent<NetworkStatsUI>();
        }
        catch (Exception e)
        {
            Debug.LogWarning("[联机] 网络状态显示创建失败（不影响游戏）：" + e.Message);
        }
    }

    private void Start()
    {
        BuildUI();
    }

    private void BuildUI()
    {
        Canvas canvas = gameObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 300;

        CanvasScaler scaler = gameObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        GameObject textObject = new GameObject("Stats", typeof(RectTransform));
        textObject.transform.SetParent(transform, false);

        RectTransform rect = textObject.GetComponent<RectTransform>();
        rect.anchorMin = new Vector2(1f, 0f);
        rect.anchorMax = new Vector2(1f, 0f);
        rect.pivot = new Vector2(1f, 0f);
        rect.anchoredPosition = new Vector2(-24f, 24f);
        rect.sizeDelta = new Vector2(460f, 150f);

        statsText = textObject.AddComponent<TextMeshProUGUI>();
        statsText.fontSize = 20f;
        statsText.alignment = TextAlignmentOptions.BottomRight;
        statsText.color = new Color(0.75f, 0.95f, 0.75f, 0.9f);
        statsText.raycastTarget = false;
        statsText.text = "…";
    }

    private void Update()
    {
        if (Input.GetKeyDown(KeyCode.F1))
        {
            visible = !visible;
            if (statsText != null)
            {
                statsText.gameObject.SetActive(visible);
            }
        }

        fpsAccumulator += Time.unscaledDeltaTime;
        fpsFrames++;

        refreshTimer += Time.unscaledDeltaTime;
        if (refreshTimer < RefreshInterval)
        {
            return;
        }

        refreshTimer = 0f;

        if (statsText == null || !visible)
        {
            fpsAccumulator = 0f;
            fpsFrames = 0;
            return;
        }

        int fps = fpsFrames > 0 ? Mathf.RoundToInt(fpsFrames / Mathf.Max(fpsAccumulator, 0.0001f)) : 0;
        fpsAccumulator = 0f;
        fpsFrames = 0;

        statsText.text = BuildStatsText(fps);
    }

    private string BuildStatsText(int fps)
    {
        NetworkManager manager = NetworkManager.Singleton;
        if (manager == null || !manager.IsListening)
        {
            return "网络：未连接\nFPS: " + fps + "\n(F1 隐藏)";
        }

        bool isServer = manager.IsServer;
        string role = isServer
            ? (manager.IsClient ? "主机（房主）" : "专用服务端")
            : "客户端";

        bool directRoute = KitchenGameMultiplayer.useDirectRoute
                           || !string.IsNullOrEmpty(KitchenGameMultiplayer.publishedDirectEndpoint)
                           || KitchenGameMultiplayer.connectionMode == KitchenGameMultiplayer.ConnectionMode.DirectHost
                           || KitchenGameMultiplayer.connectionMode == KitchenGameMultiplayer.ConnectionMode.DirectClient;

        string mode = directRoute ? "直连" : "中继";
        string pingText = "—";
        string tickText = "";
        string lossText = "";

        try
        {
            NetworkTransport transport = manager.NetworkConfig != null ? manager.NetworkConfig.NetworkTransport : null;

            if (transport != null)
            {
                // 客户端：测到服务器的 RTT；主机：测到本地客户端的 RTT（基本是 0）
                ulong target = isServer ? manager.LocalClientId : NetworkManager.ServerClientId;
                ulong rtt = transport.GetCurrentRtt(target);

                if (!isServer)
                {
                    pingText = rtt + " ms";
                    tickText = (rtt > 0 ? "往返" : "");
                }
                else
                {
                    pingText = "主机本地";
                }
            }
        }
        catch (System.Exception)
        {
            pingText = "读取失败";
        }

        uint tickRate = manager.NetworkConfig != null ? manager.NetworkConfig.TickRate : 0u;

        // 确认【不可靠增量】是否生效。关闭时位移走可靠通道，丢一个包就会卡住整条位置流。
        string unreliableText = "未知";
        try
        {
            var networkObject = manager.LocalClient != null ? manager.LocalClient.PlayerObject : null;
            if (networkObject != null)
            {
                var clientTransform = networkObject.GetComponent<Unity.Multiplayer.Samples.Utilities.ClientAuthority.ClientNetworkTransform>();
                if (clientTransform != null)
                {
                    unreliableText = clientTransform.UseUnreliableDeltas ? "开" : "关(会卡)";
                }
            }
        }
        catch (System.Exception)
        {
            unreliableText = "读取失败";
        }

        System.Text.StringBuilder builder = new System.Text.StringBuilder();
        builder.Append("模式: ").Append(mode).Append("    ").Append(role).Append('\n');
        builder.Append("Ping: ").Append(pingText).Append('\n');

        // 线路比对：让玩家看到「为什么选这条路」
        if (!isServer)
        {
            int relayPath = KitchenGameMultiplayer.EstimateRelayPathRtt();
            if (relayPath > 0)
            {
                string currentText = KitchenGameMultiplayer.measuredRouteRtt > 0
                    ? KitchenGameMultiplayer.measuredRouteRtt + "ms"
                    : "测量中";

                builder.Append("线路比对: 当前 ").Append(currentText)
                    .Append("  vs 中继约 ").Append(relayPath).Append("ms").Append('\n');
            }
        }

        builder.Append("Tick: ").Append(tickRate).Append(" Hz    玩家: ").Append(manager.ConnectedClientsIds.Count).Append('\n');
        builder.Append("不可靠增量: ").Append(unreliableText).Append('\n');
        builder.Append("FPS: ").Append(fps).Append("    (F1 隐藏)");

        return builder.ToString();
    }
}
