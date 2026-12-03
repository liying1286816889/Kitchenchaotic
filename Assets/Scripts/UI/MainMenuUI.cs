using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

public class MainMenuUI : MonoBehaviour {


    [SerializeField] private Button playMultiplayerButton;
    [SerializeField] private Button playSingleplayerButton;
    [SerializeField] private Button quitButton;


    private void Awake() {
        playMultiplayerButton.onClick.AddListener(() => {
            // 多人：走 Unity 云服务（Lobby + Relay）。
            // 中国大陆自 2026-06-30 起该服务已停服，实际入口是 MultiplayerMenuUI
            // （运行时会把这个按钮的监听器换成房间码面板），这里保留原逻辑，
            // 将来在海外或迁移到 UOS 之后仍然可用。
            KitchenGameMultiplayer.connectionMode = KitchenGameMultiplayer.ConnectionMode.UGS;
            KitchenGameMultiplayer.playMultiplayer = true;
            Loader.Load(Loader.Scene.LobbyScene);
        });
        playSingleplayerButton.onClick.AddListener(() => {
            KitchenGameMultiplayer.connectionMode = KitchenGameMultiplayer.ConnectionMode.Singleplayer;
            KitchenGameMultiplayer.playMultiplayer = false;
            Loader.Load(Loader.Scene.LobbyScene);
        });
        quitButton.onClick.AddListener(() => {
            Application.Quit();
        });

        Time.timeScale = 1f;
    }

}