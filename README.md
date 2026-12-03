<p align="center">
  <img src="Assets/Branding/AppIcon.png" width="180" alt="Kitchenchaotic">
</p>

<h1 align="center">Kitchenchaotic · 胡闹厨房</h1>

<p align="center">
  一个 4 人合作做菜游戏，<b>联机部分完全自建</b>——不依赖任何国内不可用的在线服务。
</p>

<p align="center">
  <img alt="Unity" src="https://img.shields.io/badge/Unity-2022.3.56f1c1-000?logo=unity&logoColor=white">
  <img alt="URP" src="https://img.shields.io/badge/URP-14.0.11-4B8BBE">
  <img alt="Netcode" src="https://img.shields.io/badge/Netcode%20for%20GameObjects-1.12.0-2C5F8D">
  <img alt="Platform" src="https://img.shields.io/badge/Platform-Windows-0078D6?logo=windows">
  <img alt="C#" src="https://img.shields.io/badge/C%23-90%20files-239120?logo=csharp">
</p>

---

## 这是什么

切菜、炒菜、装盘、送单。每局 90 秒，和队友分工把订单送出去，比拼能在时限内完成多少道菜。

玩法原型来自 Unity 的经典教学项目，**本项目在其之上把单机玩法重做成了完整可用的联机游戏**：房间码开房、断线重连、线路自动择优、结算后返回房间续下一局，以及配套的自建中继服务器。

---

## 玩法

| | |
|---|---|
| **操作** | `WASD` 移动 · `E` 交互 / 拾取 / 放下 · 长按 `E` 切菜 |
| **暂停** | `Esc` |
| **网络面板** | `F1` 显示实时 Ping / Tick / 线路对比 |

6 张菜谱：汉堡、芝士汉堡、超级汉堡、沙拉、蔬菜三明治、芝士沙拉。原料经过「切 → 炒 → 装盘 → 送单」四道工序，炒过头会烧糊。

---

## 联机是怎么做的

这是本项目花力气最多的部分。

### 三条可行的联机路径

```
① 单人          本地起一个 host，不联外网
② 局域网直连     房主监听 0.0.0.0，朋友填房主内网 IP
③ 房间码（推荐）  房主开房拿到 6 位房间码，朋友输码加入，
                 数据经自建中继服务器转发，任何人在家都能连
```

### 为什么自建中继

Unity 官方的 **UGS（Lobby / Relay）在中国大陆不可用**，所以联机链路整条自己实现，不依赖任何境外服务：

- **控制通道**：TCP `7800`，一条行协议（`HOST` / `JOIN` / `ROUTE` / `DIRECT` / `PEER` / `STATS` …）
- **数据通道**：UDP `20000-20099`，每个房间独占 **6 个端口**（3 条房主侧 + 3 条访客侧）

每房间拆成多个端口是刻意的设计：UnityTransport 会按「远端 IP:端口」区分连接，如果所有访客共用同一个端口，它会把多个玩家认成同一条连接。分开之后 **NGO 侧完全不需要改，天然支持多人**。

服务端源码在 [`Tools/RelayServer/`](Tools/RelayServer/)，单文件 C#，无需装 .NET SDK，Windows 自带编译器即可构建，1 核 1G 的机器就能跑（只转发数据包，不渲染画面）。

### 直连 + 自动择优

房主开房时会尝试用 **UPnP** 在路由器上打通一个端口：

- 打通成功 → 同时登记公网地址，朋友可以绕开中继直连（延迟大约减半）
- 打通失败 → 老实用中继，玩家完全无感

关键点：**两条线路会同时保活**。朋友连上之后会测一次真实 RTT，和「我方→服务器 + 房主→服务器」估出的中继延迟比较，**谁低用谁**；如果直连压根连不上（运营商拦截、映射失效），20 秒内自动退回中继，不会卡死。

### 断线与异常处理

| 场景 | 处理 |
|---|---|
| 朋友加入时房主通道没起来 | 重试 8 次后给出**定位到具体一侧**的提示，而不是黑屏 |
| 房主创建房间后 UDP 出不去 | 开局前自检，当场告知房主问题在他这边 |
| 中途掉线 | 自动重连 |
| 一局结束 | 可选「返回房间」全体回到角色选择，房间码不变，直接续下一局 |

---

## 踩过的坑（工程笔记）

这部分比玩法本身更有意思，都是实际调试出来的：

**1. NGO 换场景会「偷偷保住」动态对象**
`NetworkSceneManager.MoveObjectsToDontDestroyOnLoad()` 在切场景前会把**无父级、`DestroyWithScene=false`** 的动态对象搬进 DontDestroyOnLoad 保住。玩家正是这样生成的——所以「从游戏场景切回房间」如果不手动 `Despawn`，上一局的玩家会跟过去，下一局就会冒出重影。而且 DontDestroyOnLoad 对象从网络同步的视角看仍然「存活」，只是不渲染。

**2. 清理顺序必须由深到浅**
食材常常挂在玩家或盘子底下。父物体先销毁会让子物体被 Unity 直接带走，NGO 那边就少了 `Despawn` 这一步——轻则刷警告，重则留下幽灵对象。所以要按层级深度排序后再撤。

**3. 端口探测的假阳性**
排查「房主启动失败」时发现：探测代码绑 `0.0.0.0:端口`，而 UnityTransport 绑 `127.0.0.1:端口`——Windows 允许两者同时存在，于是探测说「端口空闲」、实际绑定却失败。改成**地址感知**的探测（按同样的 IP 去绑）才准。

**4. 同一台机器测两个客户端是无效测试**
两个客户端共用同一个公网 IP，直连会走 NAT 回环，实测延迟反而**比中继更高**。所以「自动择优」在本机双开测试时必然会切到中继——那不是 bug，是特性在正常工作。真正验证需要两个不同网络。

**5. 中继服务器的房间被误回收**
房间刚建好、房主还没发第一次心跳的那约 1 秒里，`hostEndpoints` 全是 null。回收线程（每 5 秒扫一次）如果落在这个窗口，会把**完全正常的房间**当成僵尸房间删掉。表现就是房主一切正常、朋友死活连不上，而且**时好时坏**——取决于回收线程刚好在哪个时刻扫。复现率约 20%（10 次开房必挂 2 次）。

---

## 网络性能

联机手感调优后的参数与做法：

| 项 | 设置 | 原因 |
|---|---|---|
| Tick 频率 | **60 Hz**（默认 30） | 提高远端动作的采样密度 |
| 同步方式 | `UseUnreliableDeltas = true` | 默认走可靠通道，丢一个包会卡住整条位置流（队头阻塞），表现就是「瞬移」 |
| 插值 | `Interpolate = true` | 平滑远端位移 |
| 权威 | `ClientNetworkTransform`（客户端权威） | 本地操作零延迟，适合无对抗的合作玩法 |
| UDP 缓冲 | 服务端 512 KB | 默认 8 KB 在突发流量下会溢出丢包 |

实测两人跨网约 **60-65 ms RTT**。

---

## 运行

**编辑器**：Unity `2022.3.56f1c1` 打开，直接 Play 即可玩单人。

**联机**：需要在游戏 exe 同目录放一个 `server.txt`，内容是中继服务器地址：

```
你的服务器IP:7800
```

可选一行 `upnp=off` 关掉直连优化（用于对比两条线路的延迟）。

中继服务器的部署步骤见 [`Tools/RelayServer/部署说明.md`](Tools/RelayServer/部署说明.md)。

---

## 目录结构

```
Assets/
├── Scripts/
│   ├── KitchenGameMultiplayer.cs      联机核心：三条路径、重连、线路择优
│   ├── KitchenGameManager.cs          对局状态机（等待/倒计时/进行/结算）
│   ├── ClientNetworkTransform.cs      客户端权威 + 不可靠增量
│   ├── Multiplayer/                   中继、隧道、UPnP、测速、各类 UI
│   ├── Counters/                      台面交互（切菜板、炉灶、装盘、送单）
│   └── UI/                            菜单、房间、角色选择、结算
├── Scenes/                            主菜单 / 大厅 / 加载 / 角色选择 / 游戏
├── ScriptableObjects/                 菜谱、食材、切菜与炒菜配方
└── TextMesh Pro/                      中文字体与材质
Tools/RelayServer/                     自建中继服务端（源码 + 部署说明）
```

**规模**：90 个 C# 脚本 / 约 8300 行 · 93 个预制体 · 5 个场景 · 6 张菜谱

---

## 已知限制

- 目前只面向 **Windows PC**
- 中继服务器需要自己部署（4 处 `server.txt` 里的地址要换）
- 若要上微信小程序：WebGL 不支持裸 UDP，需要另做 **WSS + 已备案域名**的方案，现有 P2P 打洞无法直接沿用

---

## 致谢

- 玩法原型：Unity 教学项目 **Kitchen Chaos**
- 字体：[Noto Sans SC](https://fonts.google.com/noto)（SIL Open Font License）
- 角色与场景美术：教学项目自带资源

---

<p align="center"><sub>如果你也在做 Unity 联机，希望上面「踩过的坑」能帮你少走点弯路。</sub></p>
