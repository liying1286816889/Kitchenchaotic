using System.Collections;
using System.Collections.Generic;
using TMPro;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 一局结束后的结算界面。
///
/// 联机时给两个选择：
///   返回房间     —— 全体回到角色选择房间（房间码不变），重新准备就能开下一局
///   退出到主菜单 —— 断开这一局，回到主菜单
/// 单人没有「房间」这个概念（大厅场景只在自己开局时渲染几帧就被盖掉了），所以只留退出。
/// </summary>
public class GameOverUI : MonoBehaviour
{


    [SerializeField] private TextMeshProUGUI recipesDeliveredText;
    [SerializeField] private Button playAgainButton;


    /// <summary>联机时额外生成的「返回房间」按钮（克隆自原按钮，外观天然一致）。</summary>
    private Button returnToRoomButton;


    private void Awake()
    {
        // 这个按钮原本写着「再来一局」，实际做的却是回主菜单，文案和实际动作对不上。
        // 现在文案改成它真正做的事，另外新建一个按钮专门负责「回房间」。
        SetButtonLabel(playAgainButton, "退出到主菜单");

        if (playAgainButton != null)
        {
            playAgainButton.onClick.AddListener(OnExitToMainMenu);
        }

        CreateReturnToRoomButton();
    }

    private void Start()
    {
        if (KitchenGameManager.Instance != null)
        {
            KitchenGameManager.Instance.OnStateChanged += KitchenGameManager_OnStateChanged;
        }

        Hide();
    }

    private void OnDestroy()
    {
        // 与 Start 里的订阅成对退订。
        // 返回房间时 GameScene 会被卸载，这个对象先没，
        // 不退订的话 KitchenGameManager 还握着指向已销毁对象的回调。
        if (KitchenGameManager.Instance != null)
        {
            KitchenGameManager.Instance.OnStateChanged -= KitchenGameManager_OnStateChanged;
        }
    }

    /// <summary>
    /// 直接克隆原按钮，而不是在代码里重新拼一个：
    /// 预制体上设好的字体、材质、颜色、圆角边框都能原样继承，
    /// 不用把外观再描述一遍，以后改了预制体这边也跟着变。
    /// </summary>
    private void CreateReturnToRoomButton()
    {
        if (playAgainButton == null || !KitchenGameMultiplayer.playMultiplayer)
        {
            return;
        }

        RectTransform sourceRectTransform = playAgainButton.GetComponent<RectTransform>();
        Transform parent = playAgainButton.transform.parent;

        if (sourceRectTransform == null || parent == null)
        {
            return;
        }

        GameObject buttonObject = Instantiate(playAgainButton.gameObject, parent);
        buttonObject.name = "ReturnToRoomButton";

        returnToRoomButton = buttonObject.GetComponent<Button>();

        if (returnToRoomButton != null)
        {
            // 克隆体不会带上原按钮的回调（监听是 Awake 里用代码加的，只挂在原对象上），
            // 这里再清一次纯属保险，然后挂上真正要做的动作。
            returnToRoomButton.onClick.RemoveAllListeners();
            returnToRoomButton.onClick.AddListener(OnReturnToRoomClicked);
        }

        SetButtonLabel(returnToRoomButton, "返回房间");

        RectTransform buttonRectTransform = buttonObject.GetComponent<RectTransform>();

        if (buttonRectTransform != null)
        {
            // 叠在原按钮正上方，间距 = 一个按钮高 + 20
            float step = sourceRectTransform.sizeDelta.y + 20f;

            if (step < 40f)
            {
                // 原按钮被拉成弹性尺寸（sizeDelta 为 0）时的兜底
                step = 120f;
            }

            buttonRectTransform.anchoredPosition =
                sourceRectTransform.anchoredPosition + new Vector2(0f, step);

            // 排在原按钮前面，手柄/键盘上下切换时的顺序才和看到的顺序一致
            buttonRectTransform.SetSiblingIndex(sourceRectTransform.GetSiblingIndex());
        }
    }

    private static void SetButtonLabel(Button button, string text)
    {
        if (button == null)
        {
            return;
        }

        // includeInactive = true：按钮在结算面板里可能是关闭状态
        TextMeshProUGUI label = button.GetComponentInChildren<TextMeshProUGUI>(true);

        if (label != null)
        {
            label.text = text;
        }
    }

    private void KitchenGameManager_OnStateChanged(object sender, System.EventArgs e)
    {
        if (KitchenGameManager.Instance != null && KitchenGameManager.Instance.IsGameOver())
        {
            Show();

            if (recipesDeliveredText != null && DeliveryManager.Instance != null)
            {
                recipesDeliveredText.text = DeliveryManager.Instance.GetSuccessfulRecipesAmount().ToString();
            }
        }
        else
        {
            Hide();
        }
    }

    private void OnReturnToRoomClicked()
    {
        SetButtonsInteractable(false);

        if (KitchenGameMultiplayer.Instance == null)
        {
            Debug.LogWarning("[联机] 找不到 KitchenGameMultiplayer，无法返回房间");
            SetButtonsInteractable(true);
            return;
        }

        KitchenGameMultiplayer.Instance.ReturnToRoom();

        // 客户端点这个按钮本质是【请求房主换场景】。
        // 万一房主已经掉线或者卡住了，按钮不能一直灰着把玩家锁死，
        // 过几秒还没动静就放开，让人可以改选【退出到主菜单】。
        // 正常情况下场景几秒内就切走了，这个协程会随本对象一起销毁。
        StartCoroutine(ReenableButtonsIfStillHere());
    }

    private IEnumerator ReenableButtonsIfStillHere()
    {
        yield return new WaitForSecondsRealtime(4f);

        SetButtonsInteractable(true);
    }

    private void OnExitToMainMenu()
    {
        SetButtonsInteractable(false);

        // 之前暂停过的话 Time.timeScale 可能停在上一次的状态，
        // 切场景前先复位，免得主菜单里的按钮点不动。
        Time.timeScale = 1f;

        // 直连 / 中继模式下没有 UGS 大厅，LeaveLobby() 内部已判空
        if (KitchenGameLobby.Instance != null)
        {
            KitchenGameLobby.Instance.LeaveLobby();
        }

        if (NetworkManager.Singleton != null)
        {
            NetworkManager.Singleton.Shutdown();
        }

        Loader.Load(Loader.Scene.MainMenuScene);
    }

    private void SetButtonsInteractable(bool interactable)
    {
        if (playAgainButton != null)
        {
            playAgainButton.interactable = interactable;
        }

        if (returnToRoomButton != null)
        {
            returnToRoomButton.interactable = interactable;
        }
    }

    private void Show()
    {
        gameObject.SetActive(true);

        SetButtonsInteractable(true);

        // 联机时默认停在「返回房间」上——结算后绝大多数人想做的就是这件事
        Button focusButton = returnToRoomButton != null ? returnToRoomButton : playAgainButton;

        if (focusButton != null)
        {
            focusButton.Select();
        }
    }

    private void Hide()
    {
        gameObject.SetActive(false);
    }


}
