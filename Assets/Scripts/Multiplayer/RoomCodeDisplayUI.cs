using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// 角色选择场景里的房间信息面板（中继模式专用）。
///
/// 显示三样东西：
///  1. 房间码（房主需要把它发给朋友，另外提供一键复制）
///  2. 双方在服务器看来各自的公网 UDP 地址 —— 这是 P2P 打洞的基础数据，
///     打通之后游戏数据就能绕过中继直连，延迟从 ~65ms 降到 ~30ms
///  3. 当前中继服务器地址
///
/// 纯代码构建 + 自动注入，不改场景文件。
/// </summary>
public class RoomCodeDisplayUI : MonoBehaviour
{
    private const float RefreshInterval = 3f;
    private const int MaxRefreshAttempts = 12;

    private GameObject root;
    private TextMeshProUGUI copyFeedback;
    private TextMeshProUGUI myEndpointText;
    private TextMeshProUGUI peerEndpointText;
    private TextMeshProUGUI peerStatusText;

    private int refreshAttempts;
    private bool peerQueryInFlight;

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
        if (sceneName != Loader.Scene.CharacterSelectScene.ToString())
        {
            return;
        }

        if (!KitchenGameMultiplayer.IsRelayConnect)
        {
            return;
        }

        if (FindObjectOfType<RoomCodeDisplayUI>() != null)
        {
            return;
        }

        GameObject go = new GameObject("RoomCodeDisplayUI");
        go.AddComponent<RoomCodeDisplayUI>();
    }

    private void Start()
    {
        string code = KitchenGameMultiplayer.currentRoomCode;
        if (string.IsNullOrEmpty(code))
        {
            enabled = false;
            return;
        }

        bool isHost = KitchenGameMultiplayer.connectionMode == KitchenGameMultiplayer.ConnectionMode.RelayHost;
        BuildUI(code, isHost);
        StartCoroutine(RefreshPeerLoop());

        // 顺手跑一次打洞可行性测试：验证这两台机器能不能直连
        RelayHolePunchProbe.Begin(code, isHost);
    }

    private void BuildUI(string code, bool isHost)
    {
        GameObject canvasObject = new GameObject("RoomCodeCanvas");
        canvasObject.transform.SetParent(transform, false);

        Canvas canvas = canvasObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 120;

        CanvasScaler scaler = canvasObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        canvasObject.AddComponent<GraphicRaycaster>();

        // 放在左上角【主菜单】按钮下方，避开顶部中线和底部颜色选择区
        root = CreateRect("Panel", canvasObject.transform);
        RectTransform rect = root.GetComponent<RectTransform>();
        rect.anchorMin = new Vector2(0f, 1f);
        rect.anchorMax = new Vector2(0f, 1f);
        rect.pivot = new Vector2(0f, 1f);
        rect.anchoredPosition = new Vector2(36f, -104f);
        rect.sizeDelta = new Vector2(460f, 360f);

        Image background = root.AddComponent<Image>();
        background.color = new Color(0.06f, 0.06f, 0.08f, 0.88f);

        VerticalLayoutGroup layout = root.AddComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(16, 16, 12, 12);
        layout.spacing = 5f;
        layout.childAlignment = TextAnchor.UpperCenter;
        layout.childControlHeight = true;
        layout.childControlWidth = true;
        layout.childForceExpandHeight = false;

        CreateLabel(root.transform, isHost ? "把房间码发给朋友" : "已加入房间",
            19f, new Color(0.85f, 0.85f, 0.9f));

        CreateLabel(root.transform, code, 44f, new Color(1f, 0.9f, 0.5f));

        if (isHost)
        {
            CreateButton(root.transform, "复制房间码",
                new Color(0.16f, 0.42f, 0.24f), () =>
                {
                    try
                    {
                        GUIUtility.systemCopyBuffer = code;
                        if (copyFeedback != null)
                        {
                            copyFeedback.text = "房间码已复制";
                        }
                    }
                    catch (System.Exception)
                    {
                        // 剪贴板不可用时静默失败，玩家仍可手抄
                    }
                });

            copyFeedback = CreateLabel(root.transform, "", 14f, new Color(0.6f, 0.75f, 0.6f));
        }

        CreateDivider(root.transform);

        myEndpointText = CreateLabel(root.transform, "我的公网地址：查询中…", 15f,
            new Color(0.75f, 0.8f, 0.88f));
        peerEndpointText = CreateLabel(root.transform, "对方地址：等待对方连入…", 15f,
            new Color(0.75f, 0.8f, 0.88f));
        peerStatusText = CreateLabel(root.transform, "", 13f, new Color(0.6f, 0.65f, 0.72f));

        CreateLabel(root.transform, MultiplayerServerConfig.GetServerDisplayText(),
            13f, new Color(0.55f, 0.6f, 0.68f));
    }

    // ------------------------------------------------------------------
    // 公网地址查询
    // ------------------------------------------------------------------

    private IEnumerator RefreshPeerLoop()
    {
        // 地址要等 UDP 通道真正跑起来服务器才记得住，所以周期性轮询
        while (refreshAttempts < MaxRefreshAttempts)
        {
            refreshAttempts++;

            yield return new WaitForSecondsRealtime(RefreshInterval);

            if (peerQueryInFlight)
            {
                continue;
            }

            peerQueryInFlight = true;
            RoomRelayService.QueryPeer(KitchenGameMultiplayer.currentRoomCode, OnPeerQueryResult);
        }
    }

    private void OnPeerQueryResult(bool success, string error, RelayPeerEndpoints endpoints)
    {
        peerQueryInFlight = false;

        if (this == null)
        {
            return;
        }

        if (!success)
        {
            SetText(peerStatusText, "地址查询失败：" + error);
            return;
        }

        bool isHost = KitchenGameMultiplayer.connectionMode == KitchenGameMultiplayer.ConnectionMode.RelayHost;

        string myIp = isHost ? endpoints.HostIp : endpoints.ClientIp;
        int myPort = isHost ? endpoints.HostPort : endpoints.ClientPort;
        string peerIp = isHost ? endpoints.ClientIp : endpoints.HostIp;
        int peerPort = isHost ? endpoints.ClientPort : endpoints.HostPort;

        if (myPort > 0 && !string.IsNullOrEmpty(myIp) && myIp != "-")
        {
            SetText(myEndpointText, "我的公网地址：" + myIp + ":" + myPort);
        }
        else
        {
            SetText(myEndpointText, "我的公网地址：尚未登记");
        }

        if (peerPort > 0 && !string.IsNullOrEmpty(peerIp) && peerIp != "-")
        {
            SetText(peerEndpointText, "对方地址：" + peerIp + ":" + peerPort);
            SetText(peerStatusText, "两端地址都已获取，具备打洞条件");
            StopAllCoroutines();
        }
        else
        {
            SetText(peerEndpointText, "对方地址：等待对方连入…");
            SetText(peerStatusText, "（等朋友加入房间后这里会显示对方地址）");
        }
    }

    private void Update()
    {
        // 打洞探针的结果实时显示
        if (peerStatusText == null)
        {
            return;
        }

        RelayHolePunchProbe probe = RelayHolePunchProbe.Instance;
        if (probe == null)
        {
            return;
        }

        string line = probe.StatusText;

        if (!string.IsNullOrEmpty(probe.MyProbeEndpoint))
        {
            line += "\n我的探针地址：" + probe.MyProbeEndpoint;
        }

        if (!string.IsNullOrEmpty(probe.PeerProbeEndpoint))
        {
            line += "\n对方探针地址：" + probe.PeerProbeEndpoint;
        }

        switch (probe.Result)
        {
            case RelayHolePunchProbe.ProbeResult.DirectReachable:
                line = "【直连可行】" + line;
                if (!string.IsNullOrEmpty(probe.ConfirmedPeerEndpoint))
                {
                    line += "\n实测直连来源：" + probe.ConfirmedPeerEndpoint;
                }
                break;

            case RelayHolePunchProbe.ProbeResult.NotReachable:
                line = "【直连不可行】" + line;
                break;
        }

        peerStatusText.text = line;
    }

    private void OnDestroy()
    {
        RelayHolePunchProbe.StopAll();
    }

    // ------------------------------------------------------------------
    // UI 工具
    // ------------------------------------------------------------------

    private static GameObject CreateRect(string name, Transform parent)
    {
        GameObject go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return go;
    }

    private static void SetText(TextMeshProUGUI label, string text)
    {
        if (label != null)
        {
            label.text = text;
        }
    }

    private void CreateDivider(Transform parent)
    {
        CreateLabel(parent, "----------------------", 13f, new Color(0.4f, 0.45f, 0.5f));
    }

    private TextMeshProUGUI CreateLabel(Transform parent, string text, float size, Color color)
    {
        GameObject go = CreateRect("Label", parent);
        TextMeshProUGUI label = go.AddComponent<TextMeshProUGUI>();
        label.text = text;
        label.fontSize = size;
        label.alignment = TextAlignmentOptions.Center;
        label.color = color;
        label.raycastTarget = false;
        label.enableWordWrapping = true;

        LayoutElement element = go.AddComponent<LayoutElement>();
        element.minHeight = size + 6f;
        element.preferredHeight = -1f;

        return label;
    }

    private static Button CreateButton(Transform parent, string text, Color color,
        UnityEngine.Events.UnityAction onClick)
    {
        GameObject go = CreateRect("Button", parent);

        Image background = go.AddComponent<Image>();
        background.color = color;

        Button button = go.AddComponent<Button>();
        button.targetGraphic = background;
        button.onClick.AddListener(onClick);

        GameObject labelObject = CreateRect("Text", go.transform);
        RectTransform labelRect = labelObject.GetComponent<RectTransform>();
        labelRect.anchorMin = Vector2.zero;
        labelRect.anchorMax = Vector2.one;
        labelRect.offsetMin = Vector2.zero;
        labelRect.offsetMax = Vector2.zero;

        TextMeshProUGUI label = labelObject.AddComponent<TextMeshProUGUI>();
        label.text = text;
        label.fontSize = 19f;
        label.alignment = TextAlignmentOptions.Center;
        label.color = Color.white;
        label.raycastTarget = false;

        LayoutElement element = go.AddComponent<LayoutElement>();
        element.minHeight = 38f;
        element.preferredHeight = 38f;

        return button;
    }
}
