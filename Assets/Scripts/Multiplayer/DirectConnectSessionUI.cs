using System.Collections;
using TMPro;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// 直连（局域网）模式下的连接状态界面。
///
/// 只在 LobbyScene 且处于直连模式时自动创建，纯代码构建，不改场景文件。
/// 职责：盖住大厅 UI、显示【房间已创建 / 正在连接 / 连接失败】，
/// 并在客户端连不上时自动重试（房主可能还没开好房间）。
/// </summary>
public class DirectConnectSessionUI : MonoBehaviour
{
    private const int MaxConnectAttempts = 8;
    private const float RetryDelaySeconds = 2f;

    private TextMeshProUGUI statusText;
    private Button backButton;
    private int attempt;

    #region 自动注入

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
        if (sceneName != Loader.Scene.LobbyScene.ToString())
        {
            return;
        }

        if (!KitchenGameMultiplayer.IsDirectConnect && !KitchenGameMultiplayer.IsRelayConnect)
        {
            return;
        }

        if (FindObjectOfType<DirectConnectSessionUI>() != null)
        {
            return;
        }

        GameObject go = new GameObject("DirectConnectSessionUI");
        go.AddComponent<DirectConnectSessionUI>();
    }

    #endregion

    private void BuildUI()
    {
        Canvas canvas = gameObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 200;

        CanvasScaler scaler = gameObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 1f;

        gameObject.AddComponent<GraphicRaycaster>();

        // 全屏黑底，盖住大厅界面
        GameObject backgroundObject = CreateRect("Background", transform);
        Stretch(backgroundObject.GetComponent<RectTransform>());
        Image background = backgroundObject.AddComponent<Image>();
        background.color = Color.black;
        background.raycastTarget = true;

        // 状态文字
        GameObject statusObject = CreateRect("Status", transform);
        RectTransform statusRect = statusObject.GetComponent<RectTransform>();
        statusRect.anchorMin = new Vector2(0.5f, 0.5f);
        statusRect.anchorMax = new Vector2(0.5f, 0.5f);
        statusRect.pivot = new Vector2(0.5f, 0.5f);
        statusRect.anchoredPosition = Vector2.zero;
        statusRect.sizeDelta = new Vector2(1200f, 320f);

        statusText = statusObject.AddComponent<TextMeshProUGUI>();
        statusText.alignment = TextAlignmentOptions.Center;
        statusText.fontSize = 36f;
        statusText.color = new Color(0.92f, 0.92f, 0.95f);
        statusText.text = "正在准备…";

        // 返回主菜单按钮（失败时才显示）
        GameObject buttonObject = CreateRect("BackToMenu", transform);
        RectTransform buttonRect = buttonObject.GetComponent<RectTransform>();
        buttonRect.anchorMin = new Vector2(0.5f, 0f);
        buttonRect.anchorMax = new Vector2(0.5f, 0f);
        buttonRect.pivot = new Vector2(0.5f, 0f);
        buttonRect.anchoredPosition = new Vector2(0f, 100f);
        buttonRect.sizeDelta = new Vector2(360f, 84f);

        Image buttonBackground = buttonObject.AddComponent<Image>();
        buttonBackground.color = new Color(0.42f, 0.18f, 0.18f);

        backButton = buttonObject.AddComponent<Button>();
        backButton.targetGraphic = buttonBackground;
        backButton.onClick.AddListener(ReturnToMainMenu);

        GameObject labelObject = CreateRect("Text", buttonObject.transform);
        Stretch(labelObject.GetComponent<RectTransform>());
        TextMeshProUGUI label = labelObject.AddComponent<TextMeshProUGUI>();
        label.text = "返回主菜单";
        label.alignment = TextAlignmentOptions.Center;
        label.fontSize = 32f;
        label.color = Color.white;

        buttonObject.SetActive(false);
    }

    private static GameObject CreateRect(string name, Transform parent)
    {
        GameObject go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return go;
    }

    private static void Stretch(RectTransform rect)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    private void Awake()
    {
        BuildUI();
    }

    private void Start()
    {
        if (KitchenGameMultiplayer.Instance != null)
        {
            KitchenGameMultiplayer.Instance.OnFailedToJoinGame += KitchenGameMultiplayer_OnFailedToJoinGame;
        }

        switch (KitchenGameMultiplayer.connectionMode)
        {
            case KitchenGameMultiplayer.ConnectionMode.RelayHost:
                SetStatus("房间已创建\n\n"
                          + "房间码：" + KitchenGameMultiplayer.currentRoomCode + "\n\n"
                          + "把这个 6 位房间码发给朋友，让他点【加入房间】输入。\n正在进入角色选择…");
                break;

            case KitchenGameMultiplayer.ConnectionMode.DirectHost:
                SetStatus("房间已创建（局域网）\n\n"
                          + "本机 IP：" + NetworkAddressUtility.GetPrimaryLocalIPv4() + "\n"
                          + "端口：" + KitchenGameMultiplayer.directConnectPort + "\n\n"
                          + "把这个 IP 发给朋友，让他点【加入房间】填入。\n正在进入角色选择…");
                break;

            default:
                attempt = 0;
                SetStatus("正在连接 " + GetTargetDescription() + " …\n\n"
                          + "房主可能还没开好房间，连不上会自动重试。");
                break;
        }
    }

    /// <summary>连接目标的描述文字（中继模式显示房间码，直连模式显示 IP）。</summary>
    private static string GetTargetDescription()
    {
        if (KitchenGameMultiplayer.IsRelayConnect)
        {
            return "房间 " + KitchenGameMultiplayer.currentRoomCode;
        }

        return KitchenGameMultiplayer.directConnectAddress;
    }

    private void OnDestroy()
    {
        if (KitchenGameMultiplayer.Instance != null)
        {
            KitchenGameMultiplayer.Instance.OnFailedToJoinGame -= KitchenGameMultiplayer_OnFailedToJoinGame;
        }
    }

    private void KitchenGameMultiplayer_OnFailedToJoinGame(object sender, System.EventArgs e)
    {
        bool isDirectClient = KitchenGameMultiplayer.connectionMode == KitchenGameMultiplayer.ConnectionMode.DirectClient;
        bool isRelayClient = KitchenGameMultiplayer.connectionMode == KitchenGameMultiplayer.ConnectionMode.RelayClient;

        if (!isDirectClient && !isRelayClient)
        {
            return;
        }

        // 联机房主如果开了【直连优化】，客户端会先试直连房主。
        // 那一次失败由 KitchenGameMultiplayer 负责自动退回中继，
        // 这里不要插手重试，否则两条流程会互相抢着 StartClient。
        if (isRelayClient && KitchenGameMultiplayer.useDirectRoute)
        {
            return;
        }

        StartCoroutine(RetryConnect());
    }

    private IEnumerator RetryConnect()
    {
        attempt++;

        if (attempt >= MaxConnectAttempts)
        {
            string reason;

            if (KitchenGameMultiplayer.IsRelayConnect)
            {
                // 能走到这里，说明 JOIN 已经成功拿到了端口——
                // 也就是说房间码是对的、服务器上确实有这个房间。
                // 唯一断掉的地方是【房主没把游戏通道连到服务器】，指向很明确。
                ShowFailure("加入房间失败\n\n"
                            + "房间码没问题：服务器上确实有这个房间（" + KitchenGameMultiplayer.currentRoomCode + "）。\n"
                            + "断掉的是【房主那边没有把游戏通道连上服务器】。\n\n"
                            + "请让房主确认：\n"
                            + "· 创建房间后一直停在房间里，没有退出或卡在加载条\n"
                            + "· 房主的游戏版本和你的完全一致（两边要用同一个安装包，"
                            + "打开【多人联机】面板看上面那行【构建 xxxxxxxx】能不能对上）\n"
                            + "· 房主那边能看到房间码和来访玩家\n\n"
                            + "让房主打开 Player.log，找 [中继] 开头的行，"
                            + "里面应该有「房间已创建」和「通道自检通过」。没有的话就是那一步失败了。");
            }
            else
            {
                reason = "· 房主还没点【创建房间】\n"
                         + "· IP 填错了（房主点【复制本机 IP】发给你最稳）\n"
                         + "· Windows 防火墙挡住了房主（第一次创建房间要允许【专用网络】）\n"
                         + "· 双方不在同一个局域网";

                ShowFailure("连接失败\n\n"
                            + "已尝试 " + MaxConnectAttempts + " 次，连不上 " + GetTargetDescription() + "。\n\n"
                            + "可能原因：\n" + reason);
            }

            yield break;
        }

        SetStatus("正在连接 " + GetTargetDescription() + " …\n\n"
                  + "第 " + (attempt + 1) + " / " + MaxConnectAttempts + " 次尝试，连不上会自动重试。");
        yield return new WaitForSecondsRealtime(RetryDelaySeconds);

        if (NetworkManager.Singleton == null)
        {
            yield break;
        }

        if (NetworkManager.Singleton.IsListening)
        {
            yield break;
        }

        if (KitchenGameMultiplayer.Instance != null)
        {
            KitchenGameMultiplayer.Instance.StartClient();
        }
    }

    private float elapsedSeconds;
    private bool failureShown;

    /// <summary>
    /// 盯住启动过程中每一步的错误：一旦失败就立刻显示在屏幕上，
    /// 不用再去翻日志。另外给房主加了个看门狗，防止卡住后画面一直黑着。
    /// </summary>
    private void Update()
    {
        if (failureShown)
        {
            return;
        }

        elapsedSeconds += Time.unscaledDeltaTime;

        string error = KitchenGameMultiplayer.LastStartupError;
        if (string.IsNullOrEmpty(error))
        {
            error = Loader.LastError;
        }

        if (!string.IsNullOrEmpty(error))
        {
            failureShown = true;
            ShowFailure("启动失败\n\n" + error
                        + "\n\n详细日志：游戏目录同级的 Player.log，或 Console 里 [中继]/[直连]/[联机] 开头的行");
            return;
        }

        // 正常启动过程中，把当前进行到哪一步显示出来，
        // 这样万一卡住，一眼就能看出卡在哪一步。
        if (KitchenGameMultiplayer.IsLocalHosting)
        {
            string step = KitchenGameMultiplayer.StartupStep;
            if (!string.IsNullOrEmpty(step) && statusText != null)
            {
                statusText.text = step + "\n\n（如果一直停在这里，说明这一步没走完）";
            }
        }

        // 看门狗：房主启动后迟迟没切到角色选择场景，说明卡在某个环节。
        // 20 秒而不是 8 秒：创建房间现在要串行做 UPnP 映射 + 通道自检，
        // 慢网络下这两步加起来就可能超过 10 秒，太短的看门狗会误报。
        if (KitchenGameMultiplayer.IsLocalHosting && elapsedSeconds > 20f)
        {
            failureShown = true;
            string step = KitchenGameMultiplayer.StartupStep;
            ShowFailure("卡住了：20 秒内没有完成启动。\n\n"
                        + "最后进行到的步骤：" + (string.IsNullOrEmpty(step) ? "（无）" : step)
                        + "\n\n请把日志里 [中继] / [直连] / [联机] 开头的行发我。");
        }
    }

    private void ShowFailure(string message)
    {
        SetStatus(message);

        if (statusText != null)
        {
            statusText.color = new Color(1f, 0.5f, 0.5f);
            statusText.fontSize = 30f;
        }

        if (backButton != null)
        {
            backButton.gameObject.SetActive(true);
        }
    }

    private void SetStatus(string text)
    {
        if (statusText != null)
        {
            statusText.text = text;
        }
    }

    private void ReturnToMainMenu()
    {
        RelayHostTunnel.StopTunnel();

        KitchenGameMultiplayer.connectionMode = KitchenGameMultiplayer.ConnectionMode.Singleplayer;
        KitchenGameMultiplayer.directConnectAddress = string.Empty;
        KitchenGameMultiplayer.currentRoomCode = string.Empty;

        if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening)
        {
            NetworkManager.Singleton.Shutdown();
        }

        Loader.Load(Loader.Scene.MainMenuScene);
    }
}
