#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// 一键打包工具。菜单栏 →「打包」。
/// 输出目录：工程根目录下的 Build/Windows/
/// </summary>
public static class BuildHelper
{
    private const string OutputDir = "Build/Windows";
    private const string ExeName = "Kitchenchaotic.exe";
    private const string IconPath = "Assets/Branding/AppIcon.png";
    private const string ServerConfigFileName = "server.txt";

    [MenuItem("打包/Windows 64 位（正式版）", false, 1)]
    public static void BuildWindows64()
    {
        RunBuild(BuildOptions.None, "正式版");
    }

    [MenuItem("打包/Windows 64 位（开发版，带调试信息）", false, 2)]
    public static void BuildWindows64Development()
    {
        RunBuild(BuildOptions.Development | BuildOptions.ConnectWithProfiler, "开发版");
    }

    [MenuItem("打包/设置应用图标", false, 20)]
    public static void ApplyIconMenu()
    {
        if (ApplyIcon())
        {
            EditorUtility.DisplayDialog("应用图标", "已把 AppIcon.png 设为 Windows 应用图标。", "好");
        }
        else
        {
            EditorUtility.DisplayDialog("应用图标", "没找到 " + IconPath + "，仍使用 Unity 默认图标。", "好");
        }
    }

    [MenuItem("打包/打开输出目录", false, 40)]
    public static void OpenOutputFolder()
    {
        string dir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), OutputDir));
        Directory.CreateDirectory(dir);
        EditorUtility.RevealInFinder(dir);
    }

    /// <summary>
    /// 把 Assets/Branding/AppIcon.png 设为 Standalone 平台的应用图标。
    /// 构建前会自动调用一次，所以直接打包就有图标。
    /// </summary>
    private static bool ApplyIcon()
    {
        Texture2D icon = AssetDatabase.LoadAssetAtPath<Texture2D>(IconPath);
        if (icon == null)
        {
            Debug.LogWarning("[打包] 找不到图标 " + IconPath + "，沿用 Unity 默认图标");
            return false;
        }

#pragma warning disable 0618
        PlayerSettings.SetIconsForTargetGroup(BuildTargetGroup.Standalone, new Texture2D[] { icon });
#pragma warning restore 0618

        AssetDatabase.SaveAssets();
        Debug.Log($"[打包] 已设置应用图标 {icon.width}x{icon.height}");
        return true;
    }

    private static void RunBuild(BuildOptions options, string label)
    {
        string[] scenes = GetEnabledScenes();
        if (scenes.Length == 0)
        {
            Debug.LogError("[打包] 构建场景列表为空，请检查 File → Build Settings");
            return;
        }

        ApplyIcon();

        string fullDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), OutputDir));
        Directory.CreateDirectory(fullDir);
        string exePath = Path.Combine(fullDir, ExeName);

        Debug.Log($"[打包] 开始构建{label}：{exePath}");
        Debug.Log("[打包] 场景顺序：" + string.Join(" → ", scenes));

        BuildPlayerOptions buildOptions = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = exePath,
            target = BuildTarget.StandaloneWindows64,
            options = options,
        };

        BuildReport report = BuildPipeline.BuildPlayer(buildOptions);
        BuildSummary summary = report.summary;

        if (summary.result == BuildResult.Succeeded)
        {
            Debug.Log($"[打包] 成功：{exePath}\n" +
                      $"包体大小 {summary.totalSize / (1024f * 1024f):F1} MB，耗时 {summary.totalTime}");

            CopyServerConfig(fullDir);
        }
        else
        {
            Debug.LogError($"[打包] 失败：{summary.result}，错误数 {summary.totalErrors}。" +
                           "详细原因见 Console 里的编译错误或 Build 窗口。");
        }
    }

    /// <summary>
    /// 把工程根目录的 server.txt 复制到打包输出目录。
    /// 没有这文件，游戏里「创建房间」按钮会是灰的（读不到中继服务器地址）。
    /// </summary>
    private static void CopyServerConfig(string outputDir)
    {
        string source = Path.Combine(Directory.GetCurrentDirectory(), ServerConfigFileName);

        if (!File.Exists(source))
        {
            Debug.LogWarning("[打包] 工程根目录没有 " + ServerConfigFileName +
                             "，打包出来的游戏将无法使用房间码联机（只能局域网直连）。");
            return;
        }

        string target = Path.Combine(outputDir, ServerConfigFileName);
        File.Copy(source, target, true);
        Debug.Log("[打包] 已写入联机配置：" + target + "（内容：" + File.ReadAllText(target).Trim() + "）");
    }

    private static string[] GetEnabledScenes()
    {
        List<string> scenes = new List<string>();
        foreach (EditorBuildSettingsScene scene in EditorBuildSettings.scenes)
        {
            if (scene.enabled)
            {
                scenes.Add(scene.path);
            }
        }
        return scenes.ToArray();
    }
}
#endif
