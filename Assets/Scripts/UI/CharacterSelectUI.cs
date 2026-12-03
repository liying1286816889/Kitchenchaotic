using System.Collections;
using System.Collections.Generic;
using TMPro;
using Unity.Netcode;
using Unity.Services.Lobbies.Models;
using UnityEngine;
using UnityEngine.UI;

public class CharacterSelectUI : MonoBehaviour {


    [SerializeField] private Button mainMenuButton;
    [SerializeField] private Button readyButton;
    [SerializeField] private TextMeshProUGUI lobbyNameText;
    [SerializeField] private TextMeshProUGUI lobbyCodeText;


    private void Awake() {
        mainMenuButton.onClick.AddListener(() => {
            // 直连 / 单人模式没有 UGS 大厅，LeaveLobby() 内部已判空，这里再判一次对象本身
            if (KitchenGameLobby.Instance != null) {
                KitchenGameLobby.Instance.LeaveLobby();
            }
            if (NetworkManager.Singleton != null) {
                NetworkManager.Singleton.Shutdown();
            }
            Loader.Load(Loader.Scene.MainMenuScene);
        });
        readyButton.onClick.AddListener(() => {
            CharacterSelectReady.Instance.SetPlayerReady();
        });
    }

    private void Start() {
        Debug.Log("[联机] 角色选择场景已就绪，连接方式=" + KitchenGameMultiplayer.connectionMode
                  + "，玩家数=" + (Unity.Netcode.NetworkManager.Singleton != null ? Unity.Netcode.NetworkManager.Singleton.ConnectedClientsIds.Count : -1));

        Lobby lobby = KitchenGameLobby.Instance != null ? KitchenGameLobby.Instance.GetLobby() : null;

        if (lobby == null) {
            // 没有 UGS 大厅时按实际连接方式显示。之前这里只特判了 DirectClient，
            // 其余全走局域网房主文案，导致中继房主被误显示成【局域网房间】。
            switch (KitchenGameMultiplayer.connectionMode) {
                case KitchenGameMultiplayer.ConnectionMode.RelayHost:
                    lobbyNameText.text = "房间已创建（中继）";
                    lobbyCodeText.text = "房间码：" + KitchenGameMultiplayer.currentRoomCode;
                    break;

                case KitchenGameMultiplayer.ConnectionMode.RelayClient:
                    lobbyNameText.text = "已加入房间（中继）";
                    lobbyCodeText.text = "房间码：" + KitchenGameMultiplayer.currentRoomCode;
                    break;

                case KitchenGameMultiplayer.ConnectionMode.DirectClient:
                    lobbyNameText.text = "局域网直连";
                    lobbyCodeText.text = "房主：" + KitchenGameMultiplayer.directConnectAddress;
                    break;

                default:
                    lobbyNameText.text = "局域网房间（你是房主）";
                    lobbyCodeText.text = "本机 IP：" + NetworkAddressUtility.GetPrimaryLocalIPv4()
                                         + "　端口：" + KitchenGameMultiplayer.directConnectPort;
                    break;
            }

            return;
        }

        lobbyNameText.text = "大厅名称: " + lobby.Name;
        lobbyCodeText.text = "大厅代码: " + lobby.LobbyCode;
    }
}