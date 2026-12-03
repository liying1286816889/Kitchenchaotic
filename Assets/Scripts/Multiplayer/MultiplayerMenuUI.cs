using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// 主菜单的【多人联机】面板（纯代码构建，不改场景文件）。
///
/// 两种玩法：
///  1) 房间模式（需要 server.txt 里的中继服务器）：房主点【创建房间】拿到 6 位房间码，
///     朋友输入房间码即可加入。任何人在家都能开房，不需要配路由器。
///  2) 局域网直连（备用）：同一 WiFi 下直接填房主 IP，不走服务器。
///
/// 入口：接管主菜单原有的 PlayMultiplayerButton。
/// </summary>
public class MultiplayerMenuUI : MonoBehaviour
{
    private const string MultiplayerButtonName = "PlayMultiplayerButton";

    /// <summary>用来当按钮模板的主菜单按钮（克隆它，外观就和主菜单一致）。</summary>
    private const string ButtonTemplateName = "PlaySingleplayerButton";

    // 配色跟着主菜单的朴素风格走：白字为主，辅助信息压灰，只有状态提示用一点暖色
    private static readonly Color MutedTextColor = new Color(0.72f, 0.75f, 0.80f, 1f);
    private static readonly Color SectionTextColor = new Color(0.60f, 0.64f, 0.70f, 1f);
    private static readonly Color StatusTextColor = new Color(0.94f, 0.87f, 0.60f, 1f);

    private GameObject buttonTemplate;
    private Image templateImage;

    private GameObject panelRoot;
    private TMP_InputField roomCodeField;
    private TMP_InputField hostIpField;
    private TextMeshProUGUI statusText;
    private TextMeshProUGUI serverText;
    private TextMeshProUGUI localIpText;

    private Button createRoomButton;
    private Button joinRoomButton;
    private Button lanHostButton;
    private Button lanJoinButton;

    private bool busy;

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
        if (sceneName != Loader.Scene.MainMenuScene.ToString())
        {
            return;
        }

        if (FindObjectOfType<MultiplayerMenuUI>() != null)
        {
            return;
        }

        GameObject go = new GameObject("MultiplayerMenuUI");
        go.AddComponent<MultiplayerMenuUI>();
    }

    #endregion

    private void Start()
    {
        RoomRelayService.EnsureInstance();

        FindButtonTemplate();
        RewireMultiplayerButton();
        BuildPanel();
        RefreshInfo();
        SetStatus("点【创建房间】拿到房间码，或输入朋友的房间码加入");
    }

    /// <summary>
    /// 取主菜单现成的按钮当模板。
    /// 克隆它，面板里的按钮就和【单人游戏】【退出】长得一模一样：
    /// 同一个灰底、同一个圆角贴图、同一套黑描边和投影、同一款白色粗体字，
    /// 而且被选中时同样会变绿——这是一整套现成的视觉语言，不必在代码里重写一遍。
    /// </summary>
    private void FindButtonTemplate()
    {
        buttonTemplate = null;
        templateImage = null;

        GameObject candidate = GameObject.Find(ButtonTemplateName);

        if (candidate == null || candidate.GetComponent<Image>() == null)
        {
            candidate = GameObject.Find(MultiplayerButtonName);
        }

        if (candidate == null || candidate.GetComponent<Image>() == null)
        {
            Debug.LogWarning("[联机] 主菜单里没找到可用的按钮模板，面板按钮将使用简化样式。");
            return;
        }

        buttonTemplate = candidate;
        templateImage = candidate.GetComponent<Image>();
    }

    private void RewireMultiplayerButton()
    {
        GameObject buttonObject = GameObject.Find(MultiplayerButtonName);
        if (buttonObject == null)
        {
            Debug.LogWarning("[联机] 主菜单里没找到 " + MultiplayerButtonName + "，面板仍可使用。");
            return;
        }

        TextMeshProUGUI label = buttonObject.GetComponentInChildren<TextMeshProUGUI>(true);
        if (label != null)
        {
            label.text = "多人联机\n（房间码）";
        }

        Button button = buttonObject.GetComponent<Button>();
        if (button != null)
        {
            button.onClick.RemoveAllListeners();
            button.onClick.AddListener(TogglePanel);
        }
    }

    private void TogglePanel()
    {
        if (panelRoot == null)
        {
            return;
        }

        bool willShow = !panelRoot.activeSelf;
        panelRoot.SetActive(willShow);

        if (willShow)
        {
            RefreshInfo();
            SetStatus("点【创建房间】拿到房间码，或输入朋友的房间码加入");

            // 默认停在【创建房间】上：这块会亮成主菜单那种绿色，
            // 一眼就能看出该先点哪里，用键盘/手柄也能直接回车。
            if (createRoomButton != null)
            {
                createRoomButton.Select();
            }
        }
    }

    #region UI 构建

    private void BuildPanel()
    {
        GameObject canvasObject = new GameObject("MultiplayerCanvas");
        canvasObject.transform.SetParent(transform, false);

        Canvas canvas = canvasObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 150;

        CanvasScaler scaler = canvasObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        canvasObject.AddComponent<GraphicRaycaster>();

        // ---------------- 整屏容器 ----------------
        panelRoot = CreateRect("MultiplayerPanelRoot", canvasObject.transform);
        Stretch(panelRoot);

        // 背板：把主菜单压暗，让注意力落到面板上。
        // 顺手接住面板外的点击——点空白处就是关掉，符合直觉。
        GameObject backdropObject = CreateRect("Backdrop", panelRoot.transform);
        Stretch(backdropObject);

        Image backdrop = backdropObject.AddComponent<Image>();
        backdrop.color = new Color(0f, 0f, 0f, 0.6f);

        Button backdropButton = backdropObject.AddComponent<Button>();
        backdropButton.transition = Selectable.Transition.None;
        backdropButton.onClick.AddListener(TogglePanel);

        // 背板只接鼠标点击。不禁用导航的话，键盘上下选择会跑到它身上，
        // 出现「焦点落在看不见的空白处」这种怪事。
        Navigation backdropNavigation = backdropButton.navigation;
        backdropNavigation.mode = Navigation.Mode.None;
        backdropButton.navigation = backdropNavigation;

        // ---------------- 面板本体 ----------------
        GameObject panelBox = CreateRect("Panel", panelRoot.transform);
        RectTransform panelRect = panelBox.GetComponent<RectTransform>();
        panelRect.anchorMin = new Vector2(0.5f, 0.5f);
        panelRect.anchorMax = new Vector2(0.5f, 0.5f);
        panelRect.pivot = new Vector2(0.5f, 0.5f);
        panelRect.anchoredPosition = Vector2.zero;

        // 高度交给 ContentSizeFitter 按内容算：不写死数值，
        // 以后改字号、加减按钮、或者服务器没配好时多出几行诊断，都不会顶出面板。
        panelRect.sizeDelta = new Vector2(820f, 0f);

        Image background = panelBox.AddComponent<Image>();
        background.color = new Color(0.08f, 0.08f, 0.10f, 0.97f);
        ApplyRoundedSprite(background);

        // 主菜单按钮是靠「黑描边 + 黑投影」撑出体积感的，
        // 面板跟着用同一套，看起来才像同一个界面的东西。
        ApplyOutline(panelBox, new Vector2(4f, 4f));
        ApplyShadow(panelBox, new Vector2(6f, -6f));

        VerticalLayoutGroup layout = panelBox.AddComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(40, 40, 32, 26);
        layout.spacing = 7f;
        layout.childAlignment = TextAnchor.UpperCenter;
        layout.childControlHeight = true;
        layout.childControlWidth = true;
        layout.childForceExpandHeight = false;
        layout.childForceExpandWidth = true;

        ContentSizeFitter fitter = panelBox.AddComponent<ContentSizeFitter>();
        fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;   // 宽度固定 820
        fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;     // 高度跟着内容走

        Transform content = panelBox.transform;

        // ---------------- 标题 ----------------
        TextMeshProUGUI title = CreateLabel(content, "多人联机", 46f,
            TextAlignmentOptions.Center, Color.white);
        title.fontStyle = FontStyles.Bold;
        ApplyOutline(title.gameObject, new Vector2(2.5f, 2.5f));
        ApplyShadow(title.gameObject, new Vector2(3f, -3f));
        SetHeight(title.gameObject, 60f);

        // 服务器信息只留一行最关键的。完整诊断（从哪个文件读的、没读到为什么）
        // 在没配置时会展开显示，平时不占地方。
        serverText = CreateLabel(content, "", 19f, TextAlignmentOptions.Center, MutedTextColor);

        // ---------------- 房间码模式 ----------------
        createRoomButton = CreateMenuButton(content, "创建房间（我是房主）", 88f, 38f,
            OnCreateRoomClicked);

        roomCodeField = CreateInputField(content, "填朋友的 6 位房间码", 34f,
            TextAlignmentOptions.Center, TMP_InputField.ContentType.IntegerNumber, 6);
        SetHeight(roomCodeField.gameObject, 70f);

        joinRoomButton = CreateMenuButton(content, "加入房间", 80f, 36f, OnJoinRoomClicked);

        // ---------------- 局域网直连 ----------------
        CreateSectionLabel(content, "局域网直连 · 同一 WiFi 下更稳，不走服务器");

        // 本机 IP 和【复制】放在同一行，省一块纵向空间
        GameObject ipRow = CreateRect("IpRow", content);
        SetHeight(ipRow, 44f);

        HorizontalLayoutGroup rowLayout = ipRow.AddComponent<HorizontalLayoutGroup>();
        rowLayout.spacing = 10f;
        rowLayout.childAlignment = TextAnchor.MiddleCenter;
        rowLayout.childControlHeight = true;
        rowLayout.childControlWidth = true;
        rowLayout.childForceExpandHeight = false;
        rowLayout.childForceExpandWidth = false;

        localIpText = CreateLabel(ipRow.transform, "", 19f,
            TextAlignmentOptions.MidlineRight, MutedTextColor);
        SetPreferredWidth(localIpText.gameObject, 540f);

        Button copyButton = CreateMenuButton(ipRow.transform, "复制 IP", 44f, 22f, OnCopyIpClicked);
        SetPreferredWidth(copyButton.gameObject, 150f);

        lanHostButton = CreateMenuButton(content, "开局域网房间（我是房主）", 76f, 32f,
            OnLanHostClicked);

        hostIpField = CreateInputField(content, "房主 IP，例如 192.168.1.5", 28f,
            TextAlignmentOptions.Left, TMP_InputField.ContentType.Standard, 15);
        SetHeight(hostIpField.gameObject, 64f);

        lanJoinButton = CreateMenuButton(content, "直连加入", 76f, 32f, OnLanJoinClicked);

        // ---------------- 关闭 ----------------
        Button closeButton = CreateMenuButton(content, "关闭", 76f, 32f, TogglePanel);

        statusText = CreateLabel(content, "", 20f, TextAlignmentOptions.Center, StatusTextColor);
        statusText.fontStyle = FontStyles.Bold;

        panelRoot.SetActive(false);
    }

    private static GameObject CreateRect(string name, Transform parent)
    {
        GameObject go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return go;
    }

    /// <summary>铺满父物体（给输入框里的文字/占位提示用）。</summary>
    private static void Stretch(GameObject go)
    {
        RectTransform rect = go.GetComponent<RectTransform>();
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    /// <summary>固定高度（按钮、输入框用，不允许被布局拉伸）。</summary>
    private static LayoutElement SetHeight(GameObject go, float height)
    {
        LayoutElement element = go.GetComponent<LayoutElement>();

        if (element == null)
        {
            element = go.AddComponent<LayoutElement>();
        }

        element.minHeight = height;
        element.preferredHeight = height;
        element.flexibleHeight = 0f;

        return element;
    }

    /// <summary>给横向排列的行指定宽度（行内 childForceExpandWidth 是关的，必须显式给宽度）。</summary>
    private static void SetPreferredWidth(GameObject go, float width)
    {
        LayoutElement element = go.GetComponent<LayoutElement>();

        if (element == null)
        {
            element = go.AddComponent<LayoutElement>();
        }

        element.preferredWidth = width;
    }

    private static TextMeshProUGUI CreateLabel(Transform parent, string text, float size,
        TextAlignmentOptions alignment, Color color)
    {
        GameObject go = CreateRect("Label", parent);
        TextMeshProUGUI label = go.AddComponent<TextMeshProUGUI>();
        label.text = text;
        label.fontSize = size;
        label.alignment = alignment;
        label.color = color;
        label.raycastTarget = false;

        LayoutElement element = go.AddComponent<LayoutElement>();
        element.minHeight = size + 8f;
        element.preferredHeight = -1f;

        return label;
    }

    /// <summary>分组小标题：一行小字，用来分隔「房间码」和「局域网」两种玩法。</summary>
    private static void CreateSectionLabel(Transform parent, string text)
    {
        CreateLabel(parent, text, 19f, TextAlignmentOptions.Center, SectionTextColor);
    }

    /// <summary>黑色描边，和主菜单按钮的处理一致。</summary>
    private static void ApplyOutline(GameObject target, Vector2 distance)
    {
        UnityEngine.UI.Outline outline = target.AddComponent<UnityEngine.UI.Outline>();
        outline.effectColor = Color.black;
        outline.effectDistance = distance;
        outline.useGraphicAlpha = true;
    }

    /// <summary>黑色投影，和主菜单按钮的处理一致。</summary>
    private static void ApplyShadow(GameObject target, Vector2 distance)
    {
        UnityEngine.UI.Shadow shadow = target.AddComponent<UnityEngine.UI.Shadow>();
        shadow.effectColor = new Color(0f, 0f, 0f, 0.5f);
        shadow.effectDistance = distance;
        shadow.useGraphicAlpha = true;
    }

    /// <summary>借用主菜单按钮的九宫格圆角贴图，圆角样式才对得上。</summary>
    private void ApplyRoundedSprite(Image image)
    {
        if (image == null || templateImage == null || templateImage.sprite == null)
        {
            return;
        }

        image.sprite = templateImage.sprite;
        image.type = Image.Type.Sliced;
    }

    /// <summary>
    /// 造一个和主菜单长得一样的按钮：直接克隆主菜单的按钮原件，
    /// 底色、圆角贴图、黑描边、黑投影、白色粗体字全部原样继承，
    /// 不用在代码里把主菜单的样式再描述一遍，也就不会慢慢跑偏。
    /// </summary>
    private Button CreateMenuButton(Transform parent, string text, float height, float fontSize,
        UnityEngine.Events.UnityAction onClick)
    {
        GameObject buttonObject;
        Button button;

        if (buttonTemplate != null)
        {
            buttonObject = Instantiate(buttonTemplate, parent);

            // 克隆体会带上原按钮的 RectTransform 锚点/位置，
            // 但它在布局组里，下一帧就会被布局覆盖成正确的位置和尺寸。
            button = buttonObject.GetComponent<Button>();
        }
        else
        {
            // 主菜单按钮没找到时的兜底：手工拼一个，尽量贴近主菜单的样子
            buttonObject = CreateRect("Button", parent);

            Image image = buttonObject.AddComponent<Image>();
            image.color = new Color(0.376f, 0.376f, 0.376f, 1f);
            ApplyRoundedSprite(image);

            button = buttonObject.AddComponent<Button>();
            button.targetGraphic = image;

            ApplyOutline(buttonObject, new Vector2(3f, 3f));
            ApplyShadow(buttonObject, new Vector2(5f, -5f));

            GameObject labelObject = CreateRect("Text", buttonObject.transform);
            Stretch(labelObject);

            TextMeshProUGUI label = labelObject.AddComponent<TextMeshProUGUI>();
            label.color = Color.white;
            label.raycastTarget = false;
        }

        buttonObject.name = "Button_" + text;

        if (button != null)
        {
            button.onClick.RemoveAllListeners();
            button.onClick.AddListener(onClick);
            button.interactable = true;
        }

        TextMeshProUGUI buttonLabel = buttonObject.GetComponentInChildren<TextMeshProUGUI>(true);

        if (buttonLabel != null)
        {
            buttonLabel.text = text;
            buttonLabel.fontSize = fontSize;
            buttonLabel.fontStyle = FontStyles.Bold;
            buttonLabel.alignment = TextAlignmentOptions.Center;
            buttonLabel.color = Color.white;
            buttonLabel.enableAutoSizing = false;
            buttonLabel.raycastTarget = false;
        }

        SetHeight(buttonObject, height);

        return button;
    }

    /// <summary>
    /// 输入框：底色比按钮深一点、边框改成浅灰（深色面板上黑描边看不见），
    /// 空着的时候显示占位提示，让玩家知道这里该填什么。
    /// </summary>
    private TMP_InputField CreateInputField(Transform parent, string placeholderHint, float fontSize,
        TextAlignmentOptions alignment, TMP_InputField.ContentType contentType, int characterLimit)
    {
        GameObject go = CreateRect("Input", parent);

        // TMP_InputField 在 OnEnable 里才创建光标，先关掉再配好
        go.SetActive(false);

        Image background = go.AddComponent<Image>();
        background.color = new Color(0.15f, 0.16f, 0.19f, 1f);
        ApplyRoundedSprite(background);

        UnityEngine.UI.Outline border = go.AddComponent<UnityEngine.UI.Outline>();
        border.effectColor = new Color(0.42f, 0.45f, 0.52f, 1f);
        border.effectDistance = new Vector2(2f, 2f);
        border.useGraphicAlpha = true;

        TMP_InputField input = go.AddComponent<TMP_InputField>();

        GameObject viewportObject = CreateRect("Text Area", go.transform);
        RectTransform viewportRect = viewportObject.GetComponent<RectTransform>();
        viewportRect.anchorMin = Vector2.zero;
        viewportRect.anchorMax = Vector2.one;
        viewportRect.offsetMin = new Vector2(16f, 4f);
        viewportRect.offsetMax = new Vector2(-16f, -4f);
        viewportObject.AddComponent<RectMask2D>();

        GameObject placeholderObject = CreateRect("Placeholder", viewportObject.transform);
        Stretch(placeholderObject);

        TextMeshProUGUI placeholder = placeholderObject.AddComponent<TextMeshProUGUI>();
        placeholder.text = placeholderHint;
        placeholder.fontSize = fontSize * 0.82f;
        placeholder.color = new Color(1f, 1f, 1f, 0.30f);
        placeholder.alignment = alignment;
        placeholder.raycastTarget = false;

        GameObject textObject = CreateRect("Text", viewportObject.transform);
        Stretch(textObject);

        TextMeshProUGUI text = textObject.AddComponent<TextMeshProUGUI>();
        text.fontSize = fontSize;
        text.fontStyle = FontStyles.Bold;
        text.color = Color.white;
        text.alignment = alignment;
        text.raycastTarget = false;

        input.textViewport = viewportRect;
        input.textComponent = text;
        input.placeholder = placeholder;
        input.targetGraphic = background;
        input.lineType = TMP_InputField.LineType.SingleLine;
        input.contentType = contentType;
        input.characterLimit = characterLimit;
        input.text = string.Empty;

        go.SetActive(true);

        return input;
    }

    #endregion

    #region 信息刷新

    private void RefreshInfo()
    {
        if (serverText != null)
        {
            // 平时只显示一行服务器地址，不占地方。
            // 没配好时才把完整诊断（从哪读的、为什么没读到）摊开——
            // 那种时候玩家正需要它。平时完整的诊断走 Console 日志。
            if (MultiplayerServerConfig.IsConfigured)
            {
                serverText.text = "中继服务器 " + MultiplayerServerConfig.ServerAddress
                                  + ":" + MultiplayerServerConfig.RelayControlPort
                                  + GetBuildTagText();
                serverText.color = SectionTextColor;
            }
            else
            {
                serverText.text = MultiplayerServerConfig.GetDiagnosticText();
                serverText.color = new Color(0.95f, 0.64f, 0.56f);
            }
        }

        if (localIpText != null)
        {
            // 只显示主 IP。另外那几张网卡（虚拟网卡之类）会把这一行撑得很长，
            // 需要的时候点【复制 IP】会在下方提示里再说一遍。
            localIpText.text = "本机 IP  " + NetworkAddressUtility.GetPrimaryLocalIPv4();
        }

        RefreshButtons();
    }

    /// <summary>
    /// 构建指纹。两个人玩的时候最常见的坑就是【版本不一致】，
    /// 而版本不一致在外表上完全看不出来。
    /// Application.buildGUID 每次打包都会变，不需要手动维护版本号——
    /// 双方对一下这一串，不一样就说明有一边装的是旧包。
    /// </summary>
    private static string GetBuildTagText()
    {
        string guid = Application.buildGUID;

        if (string.IsNullOrEmpty(guid))
        {
            return string.Empty;
        }

        if (guid.Length > 8)
        {
            guid = guid.Substring(0, 8);
        }

        return "   ·   构建 " + guid;
    }

    private void RefreshButtons()
    {
        // 注意：房间按钮【不】因为没配置而变灰。
        // 变灰的话玩家点下去毫无反应，很难排查；宁可让他点，然后明确告诉他缺什么。
        if (createRoomButton != null)
        {
            createRoomButton.interactable = !busy;
        }

        if (joinRoomButton != null)
        {
            joinRoomButton.interactable = !busy;
        }

        if (lanHostButton != null)
        {
            lanHostButton.interactable = !busy;
        }

        if (lanJoinButton != null)
        {
            lanJoinButton.interactable = !busy;
        }

        if (roomCodeField != null)
        {
            roomCodeField.interactable = !busy;
        }

        if (hostIpField != null)
        {
            hostIpField.interactable = !busy;
        }
    }

    private void SetStatus(string text)
    {
        if (statusText != null)
        {
            statusText.text = text;
        }
    }

    #endregion

    #region 房间模式

    private void OnCreateRoomClicked()
    {
        if (busy)
        {
            return;
        }

        busy = true;
        RefreshButtons();
        SetStatus("正在向服务器申请房间…");

        RoomRelayService.CreateRoom(OnRoomCreated);
    }

    private void OnRoomCreated(bool success, string error, RelayRoomEndpoints endpoints)
    {
        busy = false;
        RefreshButtons();

        if (this == null)
        {
            return;
        }

        if (!success)
        {
            SetStatus("创建房间失败：" + error);
            return;
        }

        KitchenGameMultiplayer.connectionMode = KitchenGameMultiplayer.ConnectionMode.RelayHost;
        KitchenGameMultiplayer.relayRoom = endpoints;
        KitchenGameMultiplayer.currentRoomCode = endpoints.RoomCode;
        KitchenGameMultiplayer.playMultiplayer = true;

        // 清掉上一次可能残留的直连状态
        KitchenGameMultiplayer.publishedDirectEndpoint = string.Empty;
        KitchenGameMultiplayer.directMappedPort = 0;

        // 拿到房间码后先试着用 UPnP 打开一个端口：
        // 成功 -> 升级为直连，延迟从 ~65ms 降到 ~30ms
        // 失败 -> 什么都不做，照旧走中继（对玩家完全无感）
        busy = true;
        RefreshButtons();
        SetStatus("房间已创建（" + endpoints.RoomCode + "），正在尝试直连优化…");

        StartCoroutine(TryUpnpThenEnterLobby(endpoints.RoomCode));
    }

    private void OnJoinRoomClicked()
    {
        if (busy)
        {
            return;
        }

        string code = roomCodeField != null ? roomCodeField.text.Trim() : string.Empty;

        if (code.Length == 0)
        {
            SetStatus("请先输入房主给你的 6 位房间码");
            return;
        }

        busy = true;
        RefreshButtons();
        SetStatus("正在加入房间 " + code + " …");

        RoomRelayService.JoinRoom(code, OnRoomJoined);
    }

    private void OnRoomJoined(bool success, string error, ushort clientPort)
    {
        busy = false;
        RefreshButtons();

        if (this == null)
        {
            return;
        }

        if (!success)
        {
            SetStatus("加入房间失败：" + error);
            return;
        }

        string code = roomCodeField != null ? roomCodeField.text.Trim() : string.Empty;

        KitchenGameMultiplayer.connectionMode = KitchenGameMultiplayer.ConnectionMode.RelayClient;
        KitchenGameMultiplayer.relayClientPort = clientPort;
        KitchenGameMultiplayer.currentRoomCode = code;
        KitchenGameMultiplayer.playMultiplayer = true;

        KitchenGameMultiplayer.useDirectRoute = false;
        KitchenGameMultiplayer.directRouteIp = string.Empty;
        KitchenGameMultiplayer.directRoutePort = 0;

        // 新的一次加入，线路比对从零开始
        KitchenGameMultiplayer.ResetRouteMeasurement();

        busy = true;
        RefreshButtons();
        SetStatus("已加入房间 " + code + "，正在选择最佳线路…");

        // 问服务器：房主有没有打通直连？有就直连，没有就走中继
        RoomRelayService.QueryRoute(code, OnRouteResolved);
    }

    /// <summary>房主：试一次 UPnP 端口映射，然后进入大厅。</summary>
    private System.Collections.IEnumerator TryUpnpThenEnterLobby(string roomCode)
    {
        int candidatePort = NetworkAddressUtility.FindFreeUdpPort(
            NetworkAddressUtility.DefaultPort, System.Net.IPAddress.Any);

        if (candidatePort == 0)
        {
            candidatePort = NetworkAddressUtility.DefaultPort;
        }

        UpnpPortMapper.Result upnpResult = null;

        if (!MultiplayerServerConfig.IsUpnpEnabled)
        {
            Debug.Log("[UPnP] server.txt 里关闭了 UPnP，直接走中继");
            busy = false;
            RefreshButtons();
            SetStatus("房间已创建（" + roomCode + "），线路：中继，正在进入房间…");
            Loader.Load(Loader.Scene.LobbyScene);
            yield break;
        }

        yield return UpnpPortMapper.MapPortCoroutine(candidatePort, delegate (UpnpPortMapper.Result r)
        {
            upnpResult = r;
        });

        if (upnpResult != null && upnpResult.Success)
        {
            string publicIp = upnpResult.ExternalIp;

            // 路由器没报公网 IP 时，退而用「我们看到的出口地址」——这里先用本地记录
            if (string.IsNullOrEmpty(publicIp) || publicIp == "0.0.0.0")
            {
                Debug.LogWarning("[UPnP] 路由器没返回公网 IP，放弃直连");
            }
            else
            {
                KitchenGameMultiplayer.publishedDirectEndpoint = publicIp + ":" + candidatePort;
                KitchenGameMultiplayer.directMappedPort = (ushort)candidatePort;
                Debug.Log("[UPnP] 已升级为直连：" + KitchenGameMultiplayer.publishedDirectEndpoint);
            }
        }
        else
        {
            Debug.Log("[UPnP] 直连不可用，使用中继：" + (upnpResult != null ? upnpResult.Error : "未知"));
        }

        busy = false;
        RefreshButtons();

        bool direct = !string.IsNullOrEmpty(KitchenGameMultiplayer.publishedDirectEndpoint);
        SetStatus("房间已创建（" + roomCode + "），线路：" + (direct ? "直连" : "中继") + "，正在进入房间…");

        Loader.Load(Loader.Scene.LobbyScene);
    }

    /// <summary>朋友：根据服务器给的路由决定直连还是走中继。</summary>
    private void OnRouteResolved(bool success, string error, bool isDirect, string ip, int port, int hostRtt)
    {
        busy = false;
        RefreshButtons();

        if (this == null)
        {
            return;
        }

        // 房主登记的「房主到服务器」延迟，用来和实测直连延迟比较
        KitchenGameMultiplayer.hostRelayRtt = hostRtt > 0 ? hostRtt : 0;

        if (success && isDirect && port > 0 && !string.IsNullOrEmpty(ip))
        {
            KitchenGameMultiplayer.useDirectRoute = true;
            KitchenGameMultiplayer.directRouteIp = ip;
            KitchenGameMultiplayer.directRoutePort = port;
            Debug.Log("[直连] 房主已打通直连，先走 " + ip + ":" + port + "（连上后自动比对延迟）");
            SetStatus("已加入房间，线路：直连（" + ip + "），正在进入房间…");
        }
        else
        {
            KitchenGameMultiplayer.useDirectRoute = false;
            Debug.Log("[中继] 房主未打通直连，走中继");
            SetStatus("已加入房间，线路：中继，正在进入房间…");
        }

        Loader.Load(Loader.Scene.LobbyScene);
    }

    #endregion

    #region 局域网直连

    private void OnCopyIpClicked()
    {
        string ip = NetworkAddressUtility.GetPrimaryLocalIPv4();
        string others = NetworkAddressUtility.GetAlternativeAddressesHint();

        try
        {
            GUIUtility.systemCopyBuffer = ip;

            // 面板上只留主 IP，另外那几张网卡在这里补一句：
            // 万一朋友连不上，很可能是房主选错了网卡，复制时提醒一下最有帮助。
            SetStatus("已复制 " + ip + "，发给朋友填进【直连加入】"
                      + (string.IsNullOrEmpty(others) ? string.Empty : "（其它网卡：" + others + "）"));
        }
        catch (System.Exception)
        {
            SetStatus("本机 IP：" + ip);
        }
    }

    private void OnLanHostClicked()
    {
        if (busy)
        {
            return;
        }

        KitchenGameMultiplayer.connectionMode = KitchenGameMultiplayer.ConnectionMode.DirectHost;
        KitchenGameMultiplayer.directConnectAddress = string.Empty;
        KitchenGameMultiplayer.directConnectPort = NetworkAddressUtility.DefaultPort;
        KitchenGameMultiplayer.currentRoomCode = string.Empty;
        KitchenGameMultiplayer.playMultiplayer = true;

        SetStatus("正在本机开房…");
        Loader.Load(Loader.Scene.LobbyScene);
    }

    private void OnLanJoinClicked()
    {
        if (busy)
        {
            return;
        }

        string raw = hostIpField != null ? hostIpField.text : string.Empty;

        string address;
        string error;
        if (!NetworkAddressUtility.SanitizeAddress(raw, out address, out error))
        {
            SetStatus("IP 格式不对：" + error);
            return;
        }

        if (hostIpField != null)
        {
            hostIpField.text = address;
        }

        KitchenGameMultiplayer.connectionMode = KitchenGameMultiplayer.ConnectionMode.DirectClient;
        KitchenGameMultiplayer.directConnectAddress = address;
        KitchenGameMultiplayer.directConnectPort = NetworkAddressUtility.DefaultPort;
        KitchenGameMultiplayer.currentRoomCode = string.Empty;
        KitchenGameMultiplayer.playMultiplayer = true;

        SetStatus("正在直连 " + address + " …");
        Loader.Load(Loader.Scene.LobbyScene);
    }

    #endregion
}
