using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class Loader
{


    public enum Scene
    {
        MainMenuScene,
        GameScene,
        LoadingScene,
        LobbyScene,
        CharacterSelectScene,
    }


    private static Scene targetScene;



    public static void Load(Scene targetScene)
    {
        Loader.targetScene = targetScene;

        SceneManager.LoadScene(Scene.LoadingScene.ToString());
    }

    /// <summary>最近一次网络场景切换失败的原因（显示在连接界面上）。</summary>
    public static string LastError = string.Empty;

    public static void LoadNetwork(Scene targetScene)
    {
        LastError = string.Empty;

        // 主机启动失败（例如端口被占用）时 NetworkManager 会自行关闭，
        // 此时 SceneManager 为 null，直接调用会抛空引用，这里先拦下来。
        if (NetworkManager.Singleton == null)
        {
            LastError = "NetworkManager 不存在，无法切换到 " + targetScene;
            Debug.LogError("[联机] " + LastError);
            return;
        }

        if (NetworkManager.Singleton.SceneManager == null)
        {
            LastError = "NetworkManager.SceneManager 为 null（主机没启动成功），无法切换到 " + targetScene;
            Debug.LogError("[联机] " + LastError);
            return;
        }

        if (!NetworkManager.Singleton.IsListening)
        {
            LastError = "NetworkManager 未在监听状态，无法切换到 " + targetScene;
            Debug.LogError("[联机] " + LastError);
            return;
        }

        Debug.Log("[联机] 请求网络场景切换 > " + targetScene
                  + "（当前场景 " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "）");

        NetworkManager.Singleton.SceneManager.LoadScene(targetScene.ToString(), LoadSceneMode.Single);
    }

    public static void LoaderCallback()
    {
        SceneManager.LoadScene(targetScene.ToString());
    }

}