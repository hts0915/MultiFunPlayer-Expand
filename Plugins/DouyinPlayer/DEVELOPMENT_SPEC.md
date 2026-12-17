# MultiFunPlayer 内置插件：抖音风本地视频播放器（DouyinPlayer）可执行开发文档

> **文档版本**：v1.1（2026-12-16 依据 MFP 源码复核修订：移除老板键；补充托管依赖解析、`PluginViewBase`、可回收加载上下文、回中行为、自回声等宿主约束；持久化由 SQLite 改为 JSON；修正热力图公式与脚本匹配配置路径）  
> **目标宿主**：`D:\Application\OSR6\MultiFunPlayer 中文增强版`（.NET 9.0 WPF x64，源码位于 `D:\AI\Antigravity\Project\multifunplayer`）  
> **工程工作区**：`d:\AI\cooperation\抖音播放器`  
> **文档性质**：可直接交给研发人员或 Coding Agent 分阶段落地执行的详细技术规格书与施工蓝图。

---

## 1. 项目定位与已确认需求总览

### 1.1 产品定位
在 `MultiFunPlayer 中文增强版` 内部以**原生轻量插件**形态，打造一款**PC 桌面抖音风格**的本地全格式视频刷流播放器。用户无需配置外部播放器端口/协议，打开 MFP 即可在插件栏一键弹出独立沉浸式播放窗口，实现“滚轮上下刷本地视频 + 毫秒级自动匹配并同步多轴 `.funscript` 体感脚本 + 进度条实时热力图可视化”。

### 1.2 核心需求矩阵（已与需求方确认）

| 维度 | 最终拍板方案 | 关键约束与目标 |
| :--- | :--- | :--- |
| **运行形态** | **纯 MFP 内置插件（单进程）** | 插件区新增「抖音刷视频」标签页；点击弹出独立无边框/可全屏桌面窗；零端口零协议，直通 MFP 内存事件总线；不修改 MFP 主程序源码，兼容 `update.ps1` 升级 |
| **视频解码引擎** | **`libmpv` 全格式硬解引擎** | 原生流畅解码 MP4 / MKV / MOV / WebM / AVI / TS / HEVC 10bit / AV1 / 高码率 4K 及 AC3/DTS/FLAC 全音轨，彻底杜绝浏览器内核黑屏/有画无声问题 |
| **界面与交互** | **PC 桌面抖音风** | 可折叠左侧栏 + 居中沉浸视频视口（兼容横/竖屏）+ 滚轮/上下键切集 + 右侧悬浮互动栏 + 底部信息与展开式脚本热力图进度条 |
| **视频与脚本来源** | **本地文件夹扫描 + 自动匹配** | 递归扫描本地目录；读取 MFP 脚本库目录配置，并**直接调用 MFP 公开的轴名匹配 API**（`DeviceAxis.All` / `DeviceAxisUtils.FindNamesMatchingAxis` / `FunscriptReader`），按与 `LocalScriptRepository` 一致的规则匹配同目录及脚本库中的单轴/多轴 `.funscript` 与 `.zip`；实际播放以 MFP 返回的 `PostScriptSearchMessage` 为准并回写索引 |
| **无脚本视频策略** | **停机静止，交由 MFP 自动回中** | 刷到无脚本视频时清空脚本、设备停止不误动，并由 MFP `AutoHome` 按用户的轴设置回中（回中快慢取决于 MFP 中 `AutoHomeDelay` / `AutoHomeDuration`，插件不擅自修改）；UI 显示醒目「无脚本」徽章，支持一键手动绑定脚本或一键开启 MFP「音频随动 (`AudioReactive`)」 |
| **切视频体感衔接** | **平滑启停衔接** | 滑走立即停播并清空旧脚本（回中交由 MFP `AutoHome`），滑入新视频自动触发 MFP 脚本加载，并借助 MFP Sync 过渡（`SyncSettings.Duration`）从准确时间戳接管 |
| **高频刷流增强** | **完整桌面刷片体验** | 支持随机/顺序/单曲循环、点赞收藏、自定义标签、筛选（仅看有脚本/收藏/历史/文件夹）、播放历史续播、倍速、进度条脚本热力图 |

### 1.3 非目标边界（V1 暂不做）
- 不修改 `D:\AI\Antigravity\Project\multifunplayer` 宿主源码。
- 不内置在线视频爬取或 Emby/Jellyfin/Stash 远程媒体服务器接入（架构层面预留 `IMediaSourceProvider` 接口以便 V2 扩展）。
- 不做脚本编辑（Keyframes 修改/保存仍交由 OpenFunscripter）。
- 不支持插件热重载：更新 `DouyinPlayer.Core.dll` 或入口壳后必须重启 MFP（原因见 3.1 暗坑 7）。
- 插件不修改用户的 MFP 轴设置、同步设置与媒体源设置（只读取、只提示）。

---

## 2. 系统总体架构设计

### 2.1 插件分层架构图

```mermaid
flowchart TB
    subgraph MFP["MultiFunPlayer 中文增强版 (.NET 9 WPF 宿主进程)"]
        PM["PluginManager / Roslyn Compiler"]
        EA["IEventAggregator (内存事件总线)"]
        SM["IShortcutManager / Runner"]
        PROP["IPropertyManager"]
        SVM["ScriptViewModel + LocalScriptRepository"]
        AR["AudioReactiveViewModel (音频随动)"]
        OUT["OutputTarget (OSR6 USB/蓝牙/WiFi/3D模拟器)"]

        subgraph Shell["Plugins/DouyinPlayer.cs (极薄 Roslyn 入口壳 ~120行)"]
            Entry["DouyinPlayerPlugin : PluginBase"]
        end

        subgraph Core["Plugins/DouyinPlayer/DouyinPlayer.Core.dll (预编译 .NET 9 WPF 库)"]
            Bridge["MfpSyncBridge (事件双向桥接 + 状态机)"]
            Scanner["MediaLibraryScanner (视频/脚本联合索引)"]
            Store["LibraryStore (JSON 持久化 + 缩略图缓存)"]
            TabUI["DouyinPluginTabView (MFP 插件页控制卡片)"]
            Win["DouyinPlayerWindow (主播放窗体)"]
            Host["MpvVideoHost : HwndHost (原生渲染视口)"]
            Overlay["VideoOverlayWindow (透明抖音风叠加层)"]
            Heatmap["DouyinHeatmapSeekBar (脚本热力图进度条)"]
            Mpv["MpvEngine (libmpv-2.dll P/Invoke 封装)"]
        end
    end

    PM -->|"//#r 加载 DLL"| Entry
    Entry --> TabUI
    Entry --> Bridge
    Bridge <-->|"Media*Changed / ScriptChanged / MediaSeek..."| EA
    Bridge -->|"InvokeAction(AudioReactive::*)"| SM
    Bridge -->|"ReadProperty(Axis::Script / PotPlayer::*)"| PROP
    EA <--> SVM
    SVM --> OUT
    SM --> AR
    Win --> Host
    Win --> Overlay
    Overlay --> Heatmap
    Host --> Mpv
    Mpv --> Bridge
    Scanner --> Store
    Win --> Scanner
```

### 2.2 源码仓库目录结构（`d:\AI\cooperation\抖音播放器`）

```text
d:\AI\cooperation\抖音播放器\
├── DEVELOPMENT_SPEC.md                     # 本文档
├── DouyinPlayer.sln                        # Visual Studio / dotnet 解决方案
├── scripts/
│   ├── download-libmpv.ps1                 # 下载/校验 Windows x64 libmpv-2.dll
│   └── deploy.ps1                          # 编译 Release 并自动部署到 MFP Plugins 目录
├── src/
│   ├── DouyinPlayer.PluginEntry/
│   │   └── DouyinPlayer.cs                 # 部署到 MFP Plugins\ 的极薄 Roslyn 入口壳
│   └── DouyinPlayer.Core/                  # 核心 .NET 9 WPF 类库 (net9.0-windows)
│       ├── DouyinPlayer.Core.csproj
│       ├── Bootstrap/
│       │   ├── PluginController.cs         # 核心协调器（生命周期、窗体单例、快捷键）
│       │   └── CoreBootstrap.cs            # 入口最先调用：注册托管依赖解析 + libmpv-2.dll 原生库路径解析
│       ├── MfpBridge/
│       │   ├── IMfpHostBridge.cs           # 抽象宿主回调接口（解耦 Core 与 PluginBase）
│       │   ├── MfpSyncStateMachine.cs      # 视频切换/同步/回中/反控状态机
│       │   └── MfpConfigReader.cs          # 读取 MultiFunPlayer.config.json 获取脚本库目录（轴名直接用 MFP 内存 API）
│       ├── Playback/
│       │   ├── MpvNative.cs                # libmpv-2.dll C API P/Invoke 定义
│       │   ├── MpvEngine.cs                # 线程安全播放器封装 + 事件循环 + 节流上报
│       │   ├── MpvVideoHost.cs             # WPF HwndHost 原生子窗口容器
│       │   └── PlaybackModels.cs           # 播放状态、轨信息、循环模式枚举
│       ├── Library/
│       │   ├── MediaItem.cs                # 视频实体 + 关联脚本元数据
│       │   ├── ScriptMatcher.cs            # 复用 MFP DeviceAxisUtils/FunscriptReader 的脚本匹配（与 LocalScriptRepository 规则一致）
│       │   ├── MediaLibraryScanner.cs      # 异步增量目录扫描 + FileSystemWatcher
│       │   ├── FeedPlaylistEngine.cs       # 刷流队列引擎（筛选/随机无重复/顺序/历史栈）
│       │   └── ThumbnailGenerator.cs       # 独立无窗口 libmpv 实例截帧 + 磁盘缓存（带容量上限）
│       ├── Storage/
│       │   ├── AppSettings.cs              # 插件配置（目录列表、快捷键、界面偏好）
│       │   └── LibraryStore.cs             # JSON 本地持久化（索引缓存 + 收藏/标签/历史/手动脚本映射，原子写入）
│       └── UI/
│           ├── Themes/
│           │   └── DouyinDarkTheme.xaml    # 抖音暗黑毛玻璃配色、图标 Path、按钮样式
│           ├── PluginTab/
│           │   └── DouyinPluginTabView.xaml(.cs) # MFP 内嵌插件页控制卡片（必须继承 MultiFunPlayer.Plugin.PluginViewBase）
│           ├── Window/
│           │   ├── DouyinPlayerWindow.xaml(.cs)  # 独立主窗体（左侧导航 + 右侧 HwndHost）
│           │   ├── VideoOverlayWindow.xaml(.cs)  # 严格同步伴随透明叠加窗（抖音风交互层）
│           │   └── OverlaySyncHelper.cs          # DPI/位置/尺寸/全屏/最小化/Z-Order 同步器
│           ├── Controls/
│           │   ├── DouyinHeatmapSeekBar.xaml(.cs)# 展开式脚本热力图进度条 + 悬停预览
│           │   ├── SideActionBar.xaml(.cs)       # 右侧抖音风悬浮互动栏
│           │   ├── ScriptPickerPopover.xaml(.cs) # 一键切换/绑定脚本与音频随动浮层
│           │   └── TagManagerDialog.xaml(.cs)    # 标签管理/打标弹窗
│           └── ViewModels/
│               ├── PlayerViewModel.cs
│               └── SidebarViewModel.cs
└── tests/
    └── DouyinPlayer.Core.Tests/            # 单元测试（脚本匹配、状态机、热力图分桶、队列引擎）
```

### 2.3 MFP 绿色便携部署目录结构（不污染宿主、兼容 `update.ps1`）

```text
D:\Application\OSR6\MultiFunPlayer 中文增强版\
├── MultiFunPlayer.exe                      # 宿主程序（完全不修改）
├── MultiFunPlayer.config.json              # 宿主配置（只读解析其脚本库列表；MFP 仅在保存/退出时写入，可能滞后）
├── Plugins/
│   ├── DouyinPlayer.cs                     # 【新增】极薄入口壳（含 //#r 指令）
│   └── DouyinPlayer/                       # 【新增】插件私有依赖目录（无 .cs 文件，避免被 Roslyn 误编）
│       ├── DouyinPlayer.Core.dll           # 唯一的私有托管程序集（其余全部复用宿主 DLL）
│       └── native/
│           └── libmpv-2.dll                # Windows x64 libmpv 运行库
└── Data/
    └── DouyinPlayer/                       # 【新增】放 Plugins 外部，用户数据与程序文件分离
        ├── library-index.json              # 可重建的视频/脚本索引缓存（丢失可重新扫描）
        ├── user-data.json                  # 不可重建的用户数据（收藏/标签/历史/续播/手动脚本绑定）
        ├── user-data.json.bak              # 上一次成功写入的备份
        ├── settings.json                   # 播放器设置
        └── thumbs/                         # 视频缩略图缓存（JPG，默认上限 500MB，LRU 清理）
```

> **架构关键点**：
> - 用户数据目录刻意放在 `<MFP根目录>\Data\DouyinPlayer\` 而不是 `Plugins\` 下，既保持 100% 绿色便携（拷贝整个 MFP 文件夹即可迁移），又避免 `PluginManager` 对 `Plugins\` 开启的 `Filter = "*.*"`、`IncludeSubdirectories = true` 文件监听器收到大量无关写入事件（非 `.cs` 文件不会触发重编译，但仍会产生事件开销）。
> - **持久化采用 JSON 而非 SQLite**：万级视频索引仅数 MB，内存 LINQ 筛选足够快；序列化直接复用宿主自带的 `Newtonsoft.Json`，插件因此**没有任何私有托管依赖与 SQLite 原生库**，整体规避了插件加载上下文无法解析私有依赖的问题（见暗坑 5）。
> - **入口配置文件**：MFP 的 `PluginContainer` 会把插件类上标注 `[JsonProperty]` 的属性写到 `Plugins\DouyinPlayer.config.json`，且设置在 `OnInitialize()` **之后**才加载。本插件入口壳不声明 `[JsonProperty]`，全部设置存 `Data\DouyinPlayer\settings.json`，因此不会生成该文件。
> - **`update.ps1` 备份体积**：MFP 的 `update.ps1` 每次会把整个目录（含 `Data\DouyinPlayer\thumbs` 与 `libmpv-2.dll`）备份并保留 3 份，因此缩略图缓存必须有容量上限，插件页提供「清理缩略图缓存」按钮。该脚本只覆盖同名的 `Plugins\*.cs` / `*.json`，不会删除 `Plugins\DouyinPlayer\` 子目录。

---

## 3. 核心技术方案与宿主避坑指南（基于 MFP 源码核实）

以下所有接口与坑点均已对照 `D:\AI\Antigravity\Project\multifunplayer` 源码逐行核验，研发阶段必须严格遵循。

### 3.1 MFP 插件加载机制与 8 大必避暗坑

#### 暗坑 1：多 `.cs` 文件会被当成多个独立插件
- **源码事实**（`PluginManager.cs`）：MFP 扫描 `Plugins\` 下**第 1~2 层目录**中的 `*.cs`，并把每个 `.cs` 文件独立编译成一个插件标签页（每个文件中必须恰好一个继承 `PluginBase` 的类，且该类不允许定义构造函数）。
- **解法**：所有业务逻辑与 WPF 界面编译成 `DouyinPlayer.Core.dll` 放在 `Plugins\DouyinPlayer\`（该目录内禁止出现任何 `.cs`）；`Plugins\` 下仅放单个极薄入口壳 `DouyinPlayer.cs`，顶部通过 Roslyn 引用指令加载（路径相对入口壳所在目录）：
  ```csharp
  //#r "DouyinPlayer/DouyinPlayer.Core.dll"
  ```
- **宿主 DLL 引用规范**：`PluginAssemblyLoadContext.Load()` 直接返回 `null`，按名称解析的程序集一律回落到宿主默认上下文，因此 `MultiFunPlayer` / `Stylet` / `Newtonsoft.Json` / `NLog` / `MaterialDesignThemes.Wpf` / `MahApps.Metro` 天然与宿主是同一份类型。`DouyinPlayer.Core.csproj` 引用这些 DLL 时必须设置 `<Private>false</Private>`，禁止把它们复制到 `Plugins\DouyinPlayer\`（冗余且一旦被 `//#r` 误引用会造成类型身份不一致）。

#### 暗坑 2：`PluginAssemblyLoadContext` 不会自动解析子目录下的原生 DLL（`libmpv-2.dll`）
- **源码事实**（`PluginCompiler.cs`）：`PluginAssemblyLoadContext` 仅重写了托管 `Load()`（且返回 `null`），未重写 `LoadUnmanagedDll()`。`//#r` 按路径加载的程序集 `Location` 有效，可用于定位插件目录。
- **解法**：在 `CoreBootstrap.EnsureInitialized()`（入口壳 `CreateView()` / `OnInitialize()` 的第一行调用，早于任何 P/Invoke）中注册 `NativeLibrary.SetDllImportResolver`（每个程序集只能注册一次，需用静态标志防重复）：
  ```csharp
  NativeLibrary.SetDllImportResolver(typeof(MpvNative).Assembly, (libraryName, assembly, searchPath) =>
  {
      if (libraryName is "libmpv-2.dll" or "libmpv-2" or "mpv")
      {
          var baseDir = Path.GetDirectoryName(assembly.Location)!;
          var nativePath = Path.Combine(baseDir, "native", "libmpv-2.dll");
          if (File.Exists(nativePath))
              return NativeLibrary.Load(nativePath);
      }
      return IntPtr.Zero;
  });
  ```

#### 暗坑 3：`PluginBase.InternalDispose()` 存在集合遍历修改 Bug
- **源码事实**（`PluginBase.cs` & `ScriptPreset.cs` 实证）：宿主关闭或热卸载插件时，`InternalDispose()` 会执行 `CancellationSource.Cancel()`，随后 `foreach (var actionName in _registeredActions) UnregisterAction(actionName);`，而 `UnregisterAction` 会从 `_registeredActions` 移除元素，导致必然抛出 `InvalidOperationException`。
- **解法**：在 `OnInitialize()` 注册全部动作后，立即把注销逻辑挂载到 `CancellationToken.Register(...)` 中（早于 `foreach` 执行）：
  ```csharp
  CancellationToken.Register(() =>
  {
      foreach (var name in ActionNames)
          UnregisterAction(name);
  });
  ```

#### 暗坑 4：与外部已连接的媒体源（如 PotPlayer）抢占冲突
- **源码事实**（`AbstractMediaSource.cs` & `MultiFunPlayer.config.json`）：用户配置默认激活了 `PotPlayer` 媒体源，且 MFP 还有 `MPV`、`MPC-HC`、`VLC`、`DeoVR`、`HereSphere`、`Whirligig`、`OFS`、`Plex`、`Emby`、`Jellyfin`、`Internal` 等媒体源。如果外部媒体源同时处于 `Connected`，两者都会往 `IEventAggregator` 发 `MediaPositionChangedMessage`，会导致脚本指针抽搐。另外，**MFP 并未提供断开某个媒体源的 Shortcut Action**（仅提供 `{Name}::AutoConnectEnabled::Set/Toggle`），且若插件主动发 `MediaPlayPauseMessage(false)`，**该消息也会回传到本插件自身的 `HandleMessage(MediaPlayPauseMessage)`** 造成自暂停！
- **解法**：
  1. 未打开抖音播放窗时，插件**绝对不主动发送任何 `Media*` 消息**，确保零干扰。
  2. 播放窗激活播放前，通过 `AvailableHostProperties` 先检查目标属性存在（**注意**：`PropertyManager.GetValue` 对不存在的键会直接抛 `KeyNotFoundException`，禁止盲读），再轮询已知外部媒体源的 `"{Name}::Connection::Status"` 检测是否有处于 `Connected` 的实例。
  3. 若检测到活跃外部媒体源：顶部胶囊弹出轻量非阻塞提示「检测到 {Name} 正在连接，可能存在进度抢占，请先暂停或断开该外部播放器」，提供「尝试暂停外部播放 / 忽略」按钮——若用户点击「尝试暂停外部播放」，状态机**必须先置位一次性自发控制消息忽略标记**（防止自身 `HandleMessage(MediaPlayPauseMessage)` 响应自回声），再通过 `PublishMediaPlayPause(false)` 发 `MediaPlayPauseMessage(false)`。

#### 暗坑 5：`PluginAssemblyLoadContext` 不会自动解析插件私有托管依赖 DLL
- **源码事实**（`PluginCompiler.cs`）：`PluginAssemblyLoadContext.Load(AssemblyName)` 直接返回 `null`，运行时只会去宿主默认加载上下文里按名查找程序集，**绝不会**去 `Plugins\DouyinPlayer\` 目录探测插件自带的第三方托管 DLL（如未显式 `//#r` 的 NuGet 依赖，首次 JIT 到相关类型时会直接抛 `FileNotFoundException`）。
- **解法**：
  1. **V1 零私有托管依赖设计**：持久化改用 JSON 并直接复用宿主已加载的 `Newtonsoft.Json.dll`，使 `DouyinPlayer.Core.dll` 成为 `Plugins\DouyinPlayer\` 下**唯一的私有托管程序集**，从根源消除托管依赖解析风险。
  2. **兜底解析器（面向未来扩展）**：仍在 `CoreBootstrap.EnsureInitialized()` 中为当前加载上下文注册 `Resolving` 回调（`AssemblyLoadContext.GetLoadContext(typeof(CoreBootstrap).Assembly)?.Resolving += ...`），按需从 `Plugins\DouyinPlayer\` 目录加载私有 DLL（或在新引入强依赖时在 `DouyinPlayer.cs` 补齐 `//#r`）。

#### 暗坑 6：插件视图必须继承 `PluginViewBase` 与严格的生命周期/线程时序
- **源码事实**（`PluginCompiler.cs` & `PluginContainer.cs`）：
  1. 编译器在加载视图后会强制校验 `view.GetType().IsAssignableTo(typeof(PluginViewBase))`，不继承则直接抛 `PluginCompileException("插件视图必须继承 PluginViewBase")` 导致插件加载失败。
  2. 实例化与初始化的严格顺序为：
     - ① 后台编译线程执行 `Activator.CreateInstance(pluginType)`（插件类**严禁定义构造函数**，否则编译报错）。
     - ② UI 线程同步调用 `CreateView()`，随后立即执行 `ViewManager.BindViewToModel(view, pluginInstance)`——注意：此时 `[Inject]` 注入的 `EventAggregator` / `PropertyManager` / `ShortcutManager` **全部仍为 `null`**，且 `BindViewToModel` 会**覆盖 `view.DataContext` 为插件实例本身**！
     - ③ 后台编译线程完成 `[Inject]` 属性注入（仅扫描 `NonPublic` 实例属性），再调用 `InternalInitialize()` → `OnInitialize()`（**运行在后台编译线程，不是 UI 线程**！）。
     - ④ 最后调用 `HandleSettings(Loading)`（晚于 `OnInitialize()`）。
- **解法**：
  - `DouyinPluginTabView` 必须继承或直接构建 `MultiFunPlayer.Plugin.PluginViewBase`（利用 `ToolBarContent` 展示状态摘要，`Content` 放控制卡片）；把卡片 ViewModel 绑定在**内部子元素 `Content.DataContext`** 上，不要设在 `PluginViewBase` 根节点上，防止被 `ViewManager.BindViewToModel` 覆盖。
  - `CreateView()` 内**禁止**调用任何 `PublishMessage` / `ReadProperty` / `RegisterAction`。
  - `OnInitialize()` 中凡涉及 WPF 控件或窗体的操作必须封送至 `Application.Current.Dispatcher`；`OnDispose()` 关闭播放窗/叠加窗时须先判断 `Dispatcher.CheckAccess()` 避免退出死锁。

#### 暗坑 7：可回收 `AssemblyLoadContext` 下的 WPF XAML/BAML 兼容风险与禁热重载约束
- **源码事实**（`PluginCompiler.cs`）：`PluginAssemblyLoadContext` 使用 `isCollectible: true` 创建。在可回收 `AssemblyLoadContext` 中，预编译进 DLL 的 WPF BAML（`InitializeComponent()`）和 `pack://application:,,,/DouyinPlayer.Core;component/...` 资源 URI 存在解析异常或资源表查找失败的历史风险；此外，若用户在不重启 MFP 的情况下触发插件重编译，新旧 `PluginAssemblyLoadContext` 会同时加载两份同名 `DouyinPlayer.Core.dll`，极易引发 WPF 主题资源冲突和原生句柄残留。
- **解法**：
  - **Milestone 1 首日必做最小验证**：先写一个最小 XAML `Window` + `ResourceDictionary` 部署到真实 MFP 进程验证能否正常渲染。
  - **明确降级方案**：若可回收上下文下 BAML/pack URI 出现异常，立即改用**纯 C# 构建控件树**（宿主自带的 `ScriptPreset.cs`、`AyvaRandom.cs` 均采用此模式，100% 稳定）或用 `XamlReader.Parse` 加载内嵌 XAML 文本。
  - **不支持热重载**：文档与 `deploy.ps1` 明确规定，更新插件后必须先关闭并重启 `MultiFunPlayer.exe`。

#### 暗坑 8：宿主从源码升级（`update.ps1`）带来的二进制兼容性（ABI 漂移）
- **源码事实**（`update.ps1`）：`MultiFunPlayer 中文增强版` 通过 `update.ps1` 从本地源码重新 `dotnet publish`。由于 `DouyinPlayer.Core.dll` 是预编译二进制且直接编译期引用 `MultiFunPlayer.dll`，若后续宿主修改了公开消息 `record` 的构造参数或 `PluginBase` 方法签名，未重新编译的 `DouyinPlayer.Core.dll` 会在运行时抛出 `MissingMethodException` / `TypeLoadException`。
- **解法**：`deploy.ps1` 部署时一并写入当前 `MultiFunPlayer.dll` 的 SHA256 指纹到 `Plugins\DouyinPlayer\host-fingerprint.txt`；插件启动时比对指纹，若检测到 MFP 已升级，在插件页给出温和提示「检测到宿主已更新，如遇异常请重新运行 `scripts/deploy.ps1`」。

---

### 3.2 `libmpv` 全格式 4K 硬解引擎封装设计

#### 3.2.1 选用 `libmpv` 的核心原因
- 覆盖 99.9% 本地封装与编码：MP4 / MKV / MOV / WebM / FLV / AVI / TS / WMV / M4V；视频编码 H.264 / HEVC (H.265 8bit & 10bit) / VP9 / AV1 / ProRes；音频编码 AAC / MP3 / Opus / FLAC / AC3 / EAC3 / DTS。
- 单动态库零安装依赖：仅需 Windows x64 `libmpv-2.dll`（约 40MB，采用 `shinchiro` 官方构建）。

#### 3.2.2 必须绑定的核心 C API 清单（`MpvNative.cs`）
```csharp
// 核心生命周期与参数
mpv_create() -> IntPtr
mpv_set_option_string(IntPtr ctx, string name, string data) -> int
mpv_set_property(IntPtr ctx, string name, MpvFormat format, ref long/double data) -> int
mpv_set_property_string(IntPtr ctx, string name, string data) -> int
mpv_get_property(IntPtr ctx, string name, MpvFormat format, out double/long data) -> int
mpv_initialize(IntPtr ctx) -> int
mpv_terminate_destroy(IntPtr ctx) -> void

// 指令与属性观测
mpv_command(IntPtr ctx, string[] args) -> int           // null-terminated UTF-8 argv
mpv_command_async(IntPtr ctx, ulong replyUserdata, string[] args) -> int
mpv_observe_property(IntPtr ctx, ulong replyUserdata, string name, MpvFormat format) -> int
mpv_wait_event(IntPtr ctx, double timeout) -> IntPtr    // 独立后台线程消费事件
mpv_wakeup(IntPtr ctx) -> void                          // 关闭时立即唤醒 wait_event
```

#### 3.2.3 推荐初始化参数（面向 4K 流畅切换优化）
| 参数名 | 推荐值 | 作用说明 |
| :--- | :--- | :--- |
| `wid` | `(long)hwnd` | 绑定到 `MpvVideoHost` 原生子窗口句柄，D3D11 零拷贝直出 |
| `vo` | `gpu`（可选 `gpu-next`） | GPU 硬件渲染管线，兼顾稳定性与色彩准确性 |
| `gpu-api` | `d3d11` | Windows 原生 Direct3D 11，避免 OpenGL 驱动兼容性问题 |
| `hwdec` | `auto-safe` | 优先 D3D11VA 硬解，遇异常编码自动安全回退软解，不崩进程 |
| `keep-open` | `yes` | 播完停在最后一帧不黑屏（配合单曲循环或自动切下一条） |
| `idle` | `yes` | 无视频时保持引擎常驻，切下一条无需重建上下文 |
| `osc` / `osd-level` | `no` / `0` | 关闭 mpv 自带控制栏与文字，完全交由抖音风 UI 控制 |
| `input-default-bindings` / `input-vo-keyboard` | `no` / `no` | 禁用 mpv 内部快捷键，避免与 WPF 快捷键冲突 |
| `hr-seek` | `yes` | 精准帧级跳转（对 `.funscript` 体感动作对齐至关重要！） |
| `demuxer-max-bytes` | `128MiB` | 平衡 4K 高码率缓冲与单进程内存占用 |
| `audio-pitch-correction` | `yes` | 倍速播放时保持人声音调不变 |
| `video-sync` | `audio` | 音频主时钟同步，时间戳稳定单调 |

#### 3.2.4 高频属性监听与位置上报策略
`MpvEngine` 监听以下 6 组属性（`mpv_observe_property`）：
1. `time-pos`（double）：内部按 **20~30Hz（每 33~50ms）** 或位置突变 > 0.25s 时触发 `PositionChanged` 事件给状态机（保证 MFP 内部插值收敛精度）；同时与透明叠加层 UI 解耦——UI 进度指针限频至 **15~20Hz**、时间文字仅在显示秒数变化时刷新，避免 4K 分层窗口重绘过载。
2. `duration`（double）：视频加载完即刻上报总时长，驱动热力图时间轴缩放。
3. `pause`（flag）：同步播放/暂停状态。
4. `speed`（double）：同步倍速（0.5x ~ 2.0x）。
5. `eof-reached`（flag）：触发单曲循环或自动上滑下一条。**注意 `keep-open=yes` 特性**：播到结尾时 `libmpv` 会同时将 `pause` 置为 `yes`，因此单曲循环必须连续执行 `seek 0 absolute` + `set pause no` + `MediaPositionChangedMessage(0, ForceSeek: true)`，否则回到 0 秒后会停在暂停态。
6. `video-params/w`、`video-params/h`、`container-fps`、`video-codec`、`audio-codec-name`：在底部信息栏展示真实分辨率、帧率与编码（如 `4K 60fps`、`HEVC`）及横/竖屏方向判定。

> **崩溃隔离加固**：
> - 切换视频时采用 `loadfile <path> replace`（非阻塞），且所有 `mpv_*` 调用包裹序列化锁/命令队列，严禁在 UI 线程同步阻塞等待 `mpv` 初始化或大文件解封装。
> - 检测到 `MPV_EVENT_END_FILE` 且 `reason == MPV_END_FILE_REASON_ERROR` 时，自动弹出底部 Toast「文件无法解码，已跳过」并平滑切下一条，不卡死播放流。

---

### 3.3 解决 WPF Airspace 空域问题的生产级 UI 架构

由于 `libmpv` 使用原生 `HwndHost` 零拷贝渲染，WPF 常规控件无法直接绘制在 `HwndHost` 上方（Win32 Airspace 限制）。本设计采用 **“左侧原生栏 + 右侧原生视口 + 严格伴随透明叠加窗”** 的成熟生产架构：

1. **窗体分工**：
   - **`DouyinPlayerWindow`（主窗口）**：
     - 无边框现代暗黑窗体（`WindowChrome` 实现原生阴影、拖拽、边缘缩放、Win11 贴靠布局）。
     - **严禁开启 `AllowsTransparency="True"`**：WPF 分层窗体无法承载 Win32 `HwndHost`，一旦开启会导致视频区彻底黑屏不渲染。
     - **Column 0（宽度 0 或 248px，可平滑折叠）**：纯 WPF 左侧导航栏，完全位于 `HwndHost` 外部，无任何空域冲突。
     - **Column 1（宽度 `*`）**：仅放置纯黑背景的 `MpvVideoHost`（占满视口）。
   - **`VideoOverlayWindow`（伴随透明叠加窗）**：
     - `Owner = mainWindow`、`WindowStyle="None"`、`AllowsTransparency="True"`、`Background="Transparent"`、`ShowInTaskbar="False"`、`ResizeMode="NoResize"`。
     - 几何边界始终与主窗体 **Column 1 视频视口区域** 1:1 精确对齐！
     - 承载全部悬浮在视频之上的抖音 UI：顶部状态胶囊、中间双击心形动效/播放暂停图标/无脚本提示、右侧悬浮操作栏、底部视频信息与脚本热力图进度条。
     - **4K 分层窗口性能红线**：`AllowsTransparency="True"` 走软件分层合成，大分辨率下全屏高频重绘极吃 CPU。**严禁**对整窗或大面积卡片挂 `BlurEffect`（改用高质感半透明深色背景 + 细描边模拟毛玻璃）；静息态进度条与时间文字须严格限频（时间按秒更新、进度条指针 15~20Hz），仅在用户悬停/拖拽/双击动画期间开启短时动画。

2. **伴随叠加窗精确同步器（`OverlaySyncHelper.cs`）**：
   - 监听主窗体：`LocationChanged`、`SizeChanged`、`StateChanged`、`Activated`、`IsVisibleChanged`、`DpiChanged`，以及 `Column 0` 折叠动画/布局变更时的 `LayoutUpdated`。
   - 坐标换算：通过 `PresentationSource.FromVisual(videoViewportHost)` 获取准确 DPI 缩放系数，调用 `videoViewportHost.PointToScreen(new Point(0, 0))` 转回 DIP（设备无关像素）设置 `OverlayWindow.Left / Top / Width / Height`。
   - 窗口生命周期同步：
     - 主窗 `Minimized` → 立即 `OverlayWindow.Hide()`。
     - 主窗恢复 → 立即更新坐标并 `OverlayWindow.Show()`（不抢夺焦点）。
     - 切全屏模式 → 主窗自动折叠左侧栏并全屏，`OverlayWindow` 同步铺满整个显示器。
   - **键鼠事件统一路由与手势冲突仲裁**：
     - 因为 `OverlayWindow` 盖在视频区上方，需在透明背景层设置 `Background="#01000000"`（极微不透明，肉眼纯透明但可命中鼠标点击与滚轮！），从而**原生捕获单击暂停、双击点赞、长按倍速、滚轮上下切视频、右键菜单、拖拽文件入窗**，完全规避 Win32 `HwndHost` 吞鼠标事件的问题！
     - **单击暂停 vs 双击收藏消歧**：左键单击启动 `230ms` 延迟定时器再触发暂停/播放；若在窗口内收到第二次左键点击，立即取消单击定时器并触发双击点赞/收藏动效（避免双击时画面误闪暂停）。
     - **右键长按 2x vs 右键菜单消歧**：右键按下启动 `300ms` 定时器；按住 ≥ `300ms` 进入临时 2x 倍速模式，松手恢复原倍速并抑制右键菜单；按住 < `300ms` 松手则正常弹出右键菜单。
     - **键盘事件与焦点控件仲裁**：`DouyinPlayerWindow` 与 `VideoOverlayWindow` 共享同一个 `PreviewKeyDown` 路由处理器。当焦点位于左侧搜索框或标签输入 `TextBox` 时，放行字符键、`Space`、`←/→`；非输入场景统一消费 `Tab`（折叠侧栏）、`Space`（播放/暂停）、`Enter`（全屏）并置 `e.Handled = true`，防止触发 WPF 默认焦点遍历或重复激活已获焦按钮。

---

### 3.4 MFP 内存事件总线精准同步与平滑衔接状态机

#### 3.4.1 可直接调用的宿主公开 API 清单（已源码核实）

| 能力 | 宿主公开 API | 用途 |
| :--- | :--- | :--- |
| 切换视频并自动匹配脚本 | `PublishMessage(new MediaPathChangedMessage(fullPath, ReloadScripts: true))` | 触发 MFP `LocalScriptRepository` 自动加载同目录 + 脚本库的全部匹配轴脚本 |
| 上报视频时长 | `PublishMessage(new MediaDurationChangedMessage(TimeSpan.FromSeconds(sec)))` | 同步脚本总时长，支持 MFP 内置「自动跳到脚本起点」等功能 |
| 上报播放/暂停 | `PublishMessage(new MediaPlayingChangedMessage(bool isPlaying))` | 控制设备启停（触发 `SyncOnMediaPlayPause` 柔和同步） |
| 上报播放时间戳 | `PublishMessage(new MediaPositionChangedMessage(TimeSpan.FromSeconds(pos), ForceSeek: isSeek))` | 实时驱动多轴插值；拖动进度条/循环回零时设 `ForceSeek: true` 触发防突变软同步 |
| 上报倍速 | `PublishMessage(new MediaSpeedChangedMessage(double speed))` | 0.5x~2.0x 变速时脚本动作等比变速 |
| 停播清空与回中 | `PublishMessage(new MediaResetMessage())` | 切视频前/关窗时清空旧轴脚本，并交由 MFP 按用户各轴配置（`AutoHomeEnabled` / `AutoHomeDelay` / `AutoHomeDuration` 与 `SyncOnAutoHomeStartEnd`）执行回中（注：实际回中快慢取决于用户的 MFP 设置，例如 `AutoHomeDuration = 0` 时会快速归位并由 `SyncSettings.Duration` 提供过渡，插件不擅自修改用户配置） |
| 手动绑定/替换脚本 | `FunscriptReader.Default.FromPath(path)` + `PublishMessage(new ChangeScriptMessage(dict))` | 无脚本或一视频多脚本时手动加载指定 `.funscript`；需区分 `result.IsMultiAxis`（用 `result.Resources`）与单轴（映射到目标轴或 `L0`）；若视频已有持久化手动绑定，切集时发 `MediaPathChangedMessage(path, ReloadScripts: false)` 后再发 `ChangeScriptMessage` |
| 接收匹配完成的脚本 | `HandleMessage(PostScriptSearchMessage)` / `HandleMessage(ScriptChangedMessage)` | **零重复 IO** 直接拿到已加载的各轴 `IScriptResource`（含 `Keyframes`、`Chapters`、`Bookmarks`）渲染热力图和轴徽章；注意 `PostScriptSearchMessage` 在后台线程异步到达，必须校验 `message.MediaResource` 与当前视频一致 |
| 接收 MFP 反向控制 | `HandleMessage(MediaPlayPauseMessage / MediaSeekMessage / MediaChangeSpeedMessage)` | 在 MFP 主窗拖进度条、按手柄/全局快捷键、AI 接管或脚本预设接管暂停时，抖音播放器同步响应（可能来自后台线程，须封送 UI） |
| 开关 MFP 音频随动 | `InvokeAction("AudioReactive::Start" / "Stop" / "Toggle")` | 无脚本视频一键开启/关闭音频随动。**宿主限制**：MFP 未向 `IPropertyManager` 暴露 `AudioReactive::IsEnabled` 状态属性，插件无法反查用户在 MFP 主界面手动改动后的开关状态，建议优先用显式 `Start`/`Stop` 并标注为本地提示态；且宿主音频随动源须选「默认系统输出」或「`MultiFunPlayer` 进程」才能采集本插件声音 |
| 读写全局脚本时间偏移 | `InvokeAction<double>("Media::ScriptOffset::Offset" / "Set", val)` / `ReadProperty<double>("Media::ScriptOffset")` | 脚本浮层中微调或重置全局时间偏移并回显当前偏移值 |
| 读取当前轴脚本/实时值与连接态 | `AvailableProperties` + `ReadProperty<DeviceAxis, IScriptResource>("Axis::Script", axis)` / `"Axis::Value"` / `"{Target}::Connection::Status"` | 界面实时展示 6 轴激活状态、轻量电平指示，以及顶部状态胶囊的 MFP/设备连接态（读取前须用 `AvailableProperties` 校验键存在，避免 `PropertyManager.GetValue` 抛 `KeyNotFoundException`） |

#### 3.4.2 切视频平滑衔接时序图（核心防抖与防抽搐协议）

用户用滚轮快速连续刷 3~5 个视频时，**绝不能每次滚轮都立刻加载脚本驱动硬件突变**！必须引入 **180ms 切集防抖（Switch Debounce） + 清空停机 + 异步结果校验**：

```mermaid
sequenceDiagram
    actor User as 用户
    participant UI as VideoOverlayWindow
    participant SM as MfpSyncStateMachine
    participant MPV as MpvEngine
    participant MFP as MFP ScriptViewModel & 硬件

    User->>UI: 滚轮下滑 / 按 ↓ 切下一个视频
    UI->>UI: 立即播放卡片上滑过渡动效 + 显示目标视频缩略图
    UI->>SM: RequestSwitch(targetVideo)
    SM->>MFP: MediaPlayingChangedMessage(false)
    SM->>MFP: MediaResetMessage() (立即停机清空，按用户 MFP AutoHome 设置回中)
    SM->>MPV: Pause()
    Note over SM: 开启 180ms 防抖计时器（若用户继续狂刷则取消前一次加载）
    SM->>MPV: LoadFile(targetVideo.FullPath) + Unpause()
    MPV-->>SM: Loaded(duration, videoParams)
    alt 存在用户手动脚本覆盖绑定
        SM->>MFP: MediaPathChangedMessage(fullPath, ReloadScripts: false)
        SM->>MFP: MediaDurationChangedMessage(duration)
        SM->>MFP: ChangeScriptMessage(overrideScripts)
        SM->>MFP: MediaPositionChangedMessage(curPos, ForceSeek: true)
        SM->>MFP: MediaPlayingChangedMessage(true)
    else 常规自动匹配
        SM->>MFP: MediaPathChangedMessage(fullPath, ReloadScripts: true)
        SM->>MFP: MediaDurationChangedMessage(duration)
        MFP-->>SM: PostScriptSearchMessage(mediaResource, matchedAxesScripts)
        Note over SM: 校验 mediaResource 路径 == 当前激活视频（丢弃异步过期结果）并回写本地索引缓存
        alt 匹配到至少 1 个轴脚本
            SM->>UI: 更新热力图 + 点亮已匹配轴徽章(L0/L1/R0...)
            SM->>MFP: MediaPositionChangedMessage(curPos, ForceSeek: true)
            SM->>MFP: MediaPlayingChangedMessage(true)
            Note over MFP: 触发 SyncSettings 过渡（SyncOnMediaPlayPause / SyncOnSeek）柔和切入
        else 未匹配到任何脚本
            SM->>UI: 显示「无脚本 · 设备已停止」徽章 + 快捷操作入口
            SM->>MFP: 保持静止（不发 Playing=true，除非用户手动绑脚本）
            Note over User,UI: 用户可随时一键「绑定脚本」或一键「开启音频随动」
        end
    end
```

> **状态机并发与宿主行为边界**：
> 1. **异步过期搜索保护**：MFP 的 `ScriptRepositoryManager.BeginSearchForScripts` 会在后台线程异步执行且**不会取消上一个视频的搜索任务**。因此 `MfpSyncStateMachine` 收到 `PostScriptSearchMessage` 时必须核对 `message.MediaResource.OriginalPath` 与当前播放视频路径一致，不一致则直接丢弃。
> 2. **线程安全**：`HandleMessage(...)` 可能由 MFP 后台线程回调，状态机所有状态读写须加锁，涉及 UI 刷新统一封送回 WPF `Dispatcher`。
> 3. **宿主「自动跳到脚本起点」联动**：若用户在 MFP 主界面开启了 `AutoSkipToScriptStartEnabled`，发送 `MediaDurationChangedMessage` 约 1 秒后 MFP 会反控发出 `MediaSeekMessage`。若当前视频采用断点续播且位置已在脚本起点之后，MFP 内部 `onlyWhenBefore: true` 会自动放行；若用户刚从头开始看，播放器响应跳转即可。

#### 3.4.3 双向防回声机制（Anti-Echo Guard）
1. **入站反控防回声**：当 MFP 发出 `MediaSeekMessage`、`MediaPlayPauseMessage` 或 `MediaChangeSpeedMessage` 反控抖音播放器时，播放器执行 `mpv.Seek()` / `Pause` 后会再次触发属性变更。必须在状态机中维护 `SuppressOutboundUntilUtc`（约 `120ms` 窗口）或目标值比对，避免产生 `Player -> MFP -> Player` 死循环震荡。
2. **自发控制消息防自回声**：`IEventAggregator` 会把插件自己发布的 `IMediaSourceControlMessage`（如提醒横幅触发的 `MediaPlayPauseMessage(false)`）同样投递回本插件自身的 `HandleMessage`。发任何 `IMediaSourceControlMessage` 前必须先标记一次性自发忽略标记，避免把自己暂停。

---

## 4. PC 桌面抖音风 UI/UX 详细设计

### 4.1 视觉规范（抖音 PC 暗黑沉浸风）
- **主背景**：纯黑 `#0B0B0F`（视口）/ 深炭灰 `#14151B`（侧边栏）
- **毛玻璃浮层**：`#CC181A22` 配合 `1px` 细边 `#22FFFFFF` 与圆角 `12px`
- **品牌强调色**：抖音红 `#FE2C55`（点赞收藏、激活状态、热力图高亮峰值）、青蓝 `#25F4EE`（已连接/多轴脚本标识）
- **字体**：`Segoe UI Variable` / `Microsoft YaHei UI`，数字时间戳统一开启等宽数字（Tabular Numerals）防跳动

### 4.2 界面分区线框图

```text
┌───────────────────┬─────────────────────────────────────────────────────────────┐
│ [抖音刷视频] [≡]  │  [● OSR6 已同步] [L0 L1 R0 R1 R2]   🎬 filename.mp4  [- □ ×] │ ← 顶部悬浮状态栏
│                   │                                                             │
│ 🔍 搜索视频/标签   │                                                             │
│                   │                                                             │
│ ── 筛选视图 ──     │                                                       [❤️]  │ ← 右侧抖音风互动栏
│ ● 全部视频 (312)   │                                                        收藏 │
│ ○ 仅看有脚本 (184) │                                                       [🏷️]  │
│ ○ 我的收藏 (42)    │                 libmpv 原生硬解视频视口                 标签 │
│ ○ 最近播放 (25)    │            (9:16 竖屏自动居中 / 16:9 完整适配)         [📈]  │
│                   │                                                        脚本 │
│ ── 文件夹源 ──     │                (单击暂停 / 双击收藏 / 滚轮切集)        [🎵]  │
│ 📁 E:\Videos\...  │                                                        随动 │
│ 📁 D:\Clips\...   │                                                       [🔁]  │
│ [+ 添加文件夹]     │                                                       1.0x │
│                   │                                                       [🔊]  │
│ ── 标签筛选 ──     │                                                       [⚙️]  │
│ #高能 #收藏 #6轴   │                                                             │
│                   │  🎬 视频标题 · 文件夹名  [4K HEVC] [6轴脚本 / ⚠无脚本]         │ ← 底部信息区
│ ── 底部快捷 ──     │  ▓▓▓▓▒▒▒▒█████▓▓░░░▓▓▓█████▓▓▒▒░░░ (悬停展开32px热力图)      │ ← 热力图进度条
│ 🎲 随机刷 | 全屏   │  01:24 / 05:32                                  [下一条 ↓]  │
└───────────────────┴─────────────────────────────────────────────────────────────┘
    可折叠左侧栏                     右侧沉浸视频视口 + 透明悬浮叠加层
```

### 4.3 MFP 插件页控制卡片（`DouyinPluginTabView`）
位于 MFP 主界面插件区的「抖音刷视频」标签页内（`Order => 10`，排在「脚本预设」旁），**视图必须继承/构建为 `MultiFunPlayer.Plugin.PluginViewBase`**（`ToolBarContent` 放置精简状态摘要，卡片主体置于 `Content` 并在内部容器绑定 ViewModel）：
- **主按钮**：大号醒目按钮 **「▶ 打开抖音风播放器」**（窗口已打开时变为「前置窗口」）。
- **状态摘要**：显示当前已索引视频总数 / 有脚本视频数 / 当前正在播放的文件名与同步状态（若检测到宿主 DLL 指纹变化则额外显示温和升级提示）。
- **快捷选项**：
  - 勾选框：「打开播放窗时自动最小化/折叠 MFP」（可选，默认关闭）
  - 勾选框：「检测到外部播放器连接时提醒」
  - 按钮：「管理视频目录」「立即重新扫描」「清理缩略图缓存」「恢复默认窗口位置」
  - 使用提示：简要注明音频随动采集源需设为「默认系统输出」或「`MultiFunPlayer` 进程」。

### 4.4 核心控件：`DouyinHeatmapSeekBar`（展开式脚本热力图进度条）
1. **双态交互**：
   - **静息态**：高度 `6px`（含 `4px` 细热力着色条 + 已播放进度高亮描边），极简不遮画面。
   - **鼠标悬停/拖拽态**：平滑动画展开至 `32px` 高，清晰呈现：
     - **底层热力色带**：将视频时长均分为 `N = Math.Clamp((int)ActualWidth / 2, 120, 400)` 个时间桶；每个桶统计主轴（默认 `L0`，若无 `L0` 则取第一个可用轴）的单位时间平均行程速度 $H_i = \frac{\sum |\Delta \text{pos}|}{\Delta t_{\text{bucket}}}$（其中 $\text{pos} \in [0, 1]$ 为 `Keyframe.Value`，即该桶内累计行程变化除以桶时长），归一化后映射到经典热力色阶：
       - 无动作/极慢：半透明暗灰 `#33FFFFFF`
       - 低速：`#1E88E5`（蓝）
       - 中速：`#43A047`（绿）→ `#FDD835`（黄）
       - 高能：`#FB8C00`（橙）→ `#FE2C55`（亮红）
     - **中层幅度包络线**：叠加半透明白色折线/面积图展示上下行程幅度（Min~Max Range），一眼看穿高潮段位置。
     - **书签/章节竖线**：若 `IScriptResource.Chapters` / `Bookmarks` 非空，在对应位置绘制细刻度，悬停显示章节名。
     - **跟随浮窗 ToolTip**：鼠标悬停任意位置实时显示精确时间点（如 `02:18`）与该段动作速度（如 `4.2 动作/秒`）。
   - **无脚本时**：退化为抖音经典简约细进度条（悬停变粗 + 白色圆点拖拽手柄），不留空白异常。

### 4.5 键鼠与高频刷流交互全表

| 操作 | 触发方式 | 行为 |
| :--- | :--- | :--- |
| **切换上一条 / 下一条** | 鼠标滚轮上/下、`↑` / `↓`、`K` / `J` | 触发 180ms 防抖切视频状态机 + 停机清空（按 MFP 设置回中）+ 上下滑动视觉提示 |
| **播放 / 暂停** | 视频区单击（`230ms` 双击消歧）、`Space` | 切换播放状态并同步 `MediaPlayingChangedMessage`（输入框获焦时放行 `Space`） |
| **快退 / 快进 5 秒** | `←` / `→`（`Shift+←/→` 为 15 秒） | `mpv.Seek` + `MediaPositionChangedMessage(..., ForceSeek: true)`（输入框获焦时放行） |
| **点赞 / 收藏** | 视频区双击、`L` | 取消待触发单击暂停，播放居中红色心形弹出动效 + 写入 `user-data.json` 收藏记录 |
| **临时 2x 倍速 / 右键菜单** | 长按 `→` 超过 `400ms` 或鼠标右键长按 ≥ `300ms` | 松手自动恢复原倍速，实时同步 `MediaSpeedChangedMessage`；右键按住 < `300ms` 松手则弹出常规右键菜单 |
| **切换循环模式** | 按钮或 `R` | 循环切换：`顺序连播` → `随机无重复刷流` → `单曲循环` |
| **全屏 / 退出全屏** | `F`、`Enter`、顶部按钮 | 隐藏标题栏与侧栏全屏沉浸；`Esc` 退出全屏（非输入场景拦截 `Enter` 防误触已获焦按钮） |
| **折叠 / 展开侧边栏** | `Tab` 或左上角图标 | 一键切极简纯视频模式（消费 `Tab` 阻断 WPF 默认焦点跳转） |
| **静音切换 / 调音量** | `M` / 右侧音量条 / `Ctrl+滚轮` | 控制 `mpv` 音量（独立于系统音量） |
| **一键开关音频随动** | 右侧 `[🎵]` 按钮或 `A` | 调用 `InvokeAction("AudioReactive::Start" / "Stop" / "Toggle")`；状态为本地提示态，首次提示采集源须为「默认系统输出」或「`MultiFunPlayer` 进程」 |
| **手动选/换脚本** | 右侧 `[📈]` 按钮 | 弹出脚本菜单：列出同目录候选 `.funscript`、打开文件选择任意脚本、或微调全局时间偏移（`InvokeHostAction<double>("Media::ScriptOffset::Offset", delta)`，回显 `ReadProperty<double>("Media::ScriptOffset")`） |

---

## 5. 数据模型、扫描匹配与持久化设计

### 5.1 脚本匹配规则（直接复用 MFP 公开匹配 API）
为了保证侧边栏的「仅看有脚本」筛选结果与 MFP 实际播放加载的结果**高度一致**：
1. **轴名直接读取 MFP 运行时内存 API（不手写 JSON 解析）**：
   - 运行时直接调用 MFP 公开类 `DeviceAxis.All`（各轴已加载的 `FunscriptNames`）、`DeviceAxisUtils.FindNamesMatchingAxis(axis, scriptNames, mediaName)` 与 `FunscriptReader.Default`（探测单文件多轴 `.funscript` 及 `.zip` 归档），完全复用宿主同源逻辑。
   - 若在脱离 MFP 的单元测试/沙盒模式运行，再回退读取 `MultiFunPlayer.config.json` 中 **`Devices[Name == SelectedDevice].Axes[].FunscriptNames`**（注意：配置 JSON 中轴名在 `Devices` 数组下，并不存在顶层 `DeviceAxis.All` 字段）。
2. **脚本库目录读取与滞后兜底**：
   - 扫描前从 `<MFP根目录>\MultiFunPlayer.config.json` 读取 `Script.Repositories.Local.ScriptLibraries` 列表（每项含 `Directory` 与 `Recursive`）。
   - **一致性兜底**：MFP 并非实时落盘 `MultiFunPlayer.config.json`（通常在保存设置或退出时写入），用户当次会话在 MFP 内新增的脚本库可能尚未写入磁盘。因此实际播放始终以 MFP 返回的 `PostScriptSearchMessage` 为准，并**实时回写校正**本地索引缓存中的 `hasScript` 与 `matchedAxes`。
3. 对每个扫描到的视频文件（扩展名：`.mp4, .mkv, .mov, .webm, .avi, .ts, .m4v, .wmv, .flv`），取不含扩展名的文件名 `<stem>`：
   - 在 **视频所在目录** 以及 **所有已配置 ScriptLibraries 目录** 查找：
     - `<stem>.funscript`（单轴 L0 或单文件多轴 JSON）
     - `<stem>.<axisName>.funscript`（如 `<stem>.surge.funscript`、`*.twist.funscript`）
     - `<stem>.zip`（归档内含一个或多个 `.funscript`）
   - 将匹配到的轴集合（如 `["L0","L1","L2","R0","R1","R2"]`）写入索引缓存，并支持在后台按需异步增量更新。
4. **性能优化**：预先对所有目录和脚本库建立 `Dictionary<string, List<ScriptCandidate>>`（以忽略大小写的 `<stem>` 为 Key，O(1) 匹配），万级视频目录扫描可在 **1~2 秒内完成**；仅在检测到 `<stem>.zip` 或疑似多轴 `.funscript` 时才按需读取其头部/内容，避免扫描阶段全量解析 JSON。

### 5.2 JSON 持久化设计（`<MFP根目录>\Data\DouyinPlayer\`）

采用**数据分层 + 宿主 `Newtonsoft.Json` 序列化 + 原子替换写入**方案，零额外托管/原生依赖，兼顾万级视频筛选速度与数据安全：

1. **`user-data.json`（不可重建的用户数据，写前保留 `user-data.json.bak`）**：
   ```json
   {
     "schemaVersion": 1,
     "folders": [
       { "path": "E:\\Videos", "recursive": true, "enabled": true, "addedAtUtc": "2026-12-16T04:00:00Z" }
     ],
     "tags": [
       { "id": "t1", "name": "高能", "colorHex": "#FE2C55" }
     ],
     "videoMeta": {
       "e:\\videos\\demo.mp4": {
         "isFavorite": true,
         "tagIds": ["t1"],
         "playCount": 3,
         "lastPositionSec": 84.5,
         "lastPlayedUtc": 1797393600,
         "scriptOverrides": {
           "ALL": "E:\\Scripts\\demo_6axis.funscript"
         }
       }
     }
   }
   ```
   - `videoMeta` 以规范化小写绝对路径为 Key；文件被移除/移动时仅在索引缓存标记 `missing: true`，绝不自动清除用户收藏、标签与手动脚本映射。
2. **`library-index.json`（可重建的媒体索引缓存）**：
   - 存储 `videos` 数组：每项含 `filePath`、`folderPath`、`fileName`、`fileStem`、`fileSize`、`modifiedUtc`、`durationSec`、`width`、`height`、`hasScript`、`matchedAxes`（字符串数组）、`thumbFileName`、`missing`。
   - 启动时一次性加载至内存字典/列表，所有筛选视图（全部 / 有脚本 / 收藏 / 历史 / 标签 / 文件夹 / 搜索）在内存 LINQ 毫秒级完成。
3. **`settings.json`（播放器偏好设置）**：
   - 窗口位置/尺寸、侧边栏折叠状态、默认音量/静音、循环模式、外部播放器冲突提醒开关、打开时最小化 MFP 开关、缩略图缓存上限（默认 `500 MB`）。
4. **写入安全与防损坏**：
   - 所有写入先写临时文件 `*.json.tmp` → `Flush(true)` → 备份旧文件为 `*.bak` → `File.Move(tmp, target, overwrite: true)` 原子替换。
   - 进度续播等高频变更做 `500ms` 节流防抖合并落盘；点赞、打标、手动绑定脚本及 `OnDispose()` 立即落盘；启动若主文件解析失败自动从 `.bak` 恢复并记日志。

### 5.3 缩略图生成与缓存策略（`ThumbnailGenerator.cs`）
- **生成方案**：采用**独立无窗口 `libmpv` 后台工作实例**按单队列顺序截帧（`ao=null`、`vo=image`、`vo-image-format=jpg`、`vo-image-jpeg-quality=80`、`hwdec=no`、`keep-open=no`、`vf=scale=360:-2`、`start=15%`、`frames=1`），覆盖全部 MKV / HEVC 10bit / AV1 / 4K 格式且不引入 ffmpeg 等额外二进制。**实现注意**：`vo=image` 输出到目录（`vo-image-outdir`）并固定按帧序命名（如 `00000001.jpg`），每次截帧应指向独立临时子目录（或先清空临时目录再截帧），完成后移动重命名为 `thumbs\<pathHash>.jpg`；可选快路径为优先尝试 Windows Shell `IShellItemImageFactory` 命中系统缩略图缓存，未命中/失败时再回退 `libmpv` 截帧。
- **按需懒生成**：严禁在扫描目录时全量抽帧。仅对侧边栏可视区域条目及当前播放队列前后预取 3~5 条视频异步生成缩略图。
- **容量控制（防止膨胀 `update.ps1` 备份）**：缩略图以路径哈希命名存入 `Data\DouyinPlayer\thumbs\`，默认总容量上限 **`500 MB`**，超限时按最后访问时间（LRU）自动清理；插件页同时提供「清理缩略图缓存」一键按钮。

### 5.4 刷流队列引擎设计（`FeedPlaylistEngine.cs`）
- **历史回退栈（Back/Forward Stack）**：即使处于「随机刷流」模式，用户按 `↑`（上滑）也必须精准回到**刚才看过的上一条视频**，而不是又随机出一条新视频！
- **无重复随机洗牌（Fisher-Yates Deck）**：维护当前筛选条件下的待播卡组，全部刷完一轮后才重新洗牌，避免短时间内重复刷到同一个视频。
- **动态筛选响应**：切换「全部 / 仅看有脚本 / 我的收藏 / 指定文件夹 / 指定标签 / 关键词搜索」时，队列无缝重建；若当前正在播放的视频仍在新筛选结果内，保持连续播放不中断。

---

## 6. 工程配置、入口壳规范与一键部署流程

### 6.1 `DouyinPlayer.Core.csproj` 关键配置

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0-windows</TargetFramework>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <UseWPF>true</UseWPF>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <MfpDir Condition="'$(MfpDir)' == ''">D:\Application\OSR6\MultiFunPlayer 中文增强版</MfpDir>
  </PropertyGroup>

  <!-- 仅编译期引用 MFP 宿主已有的 DLL，禁止复制到插件子目录 -->
  <ItemGroup>
    <Reference Include="MultiFunPlayer"><HintPath>$(MfpDir)\MultiFunPlayer.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="Stylet"><HintPath>$(MfpDir)\Stylet.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="Newtonsoft.Json"><HintPath>$(MfpDir)\Newtonsoft.Json.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="NLog"><HintPath>$(MfpDir)\NLog.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="MaterialDesignThemes.Wpf"><HintPath>$(MfpDir)\MaterialDesignThemes.Wpf.dll</HintPath><Private>false</Private></Reference>
    <Reference Include="MahApps.Metro"><HintPath>$(MfpDir)\MahApps.Metro.dll</HintPath><Private>false</Private></Reference>
  </ItemGroup>

  <!-- 零额外私有 NuGet 依赖：序列化直接复用宿主 Newtonsoft.Json；如未来确需新增私有托管包，须遵循 3.1 暗坑 5 -->
</Project>
```

### 6.2 极薄入口壳 `DouyinPlayer.cs` 骨架规范

```csharp
//#r "DouyinPlayer/DouyinPlayer.Core.dll"
#nullable enable

using System.Windows;
using DouyinPlayer.Core.Bootstrap;
using DouyinPlayer.Core.MfpBridge;

[DisplayName("抖音刷视频")]
[JsonObject(MemberSerialization = MemberSerialization.OptIn)]
public sealed class DouyinPlayerPlugin : PluginBase, IMfpHostBridge
{
    public override int Order => 10;

    private static readonly string[] RegisteredActionNames =
    [
        "DouyinPlayer::OpenWindow",
        "DouyinPlayer::NextVideo",
        "DouyinPlayer::PrevVideo",
        "DouyinPlayer::ToggleFavorite"
    ];

    private PluginController? _controller;

    // 注意：禁止定义构造函数；CreateView() 在 UI 线程执行且早于 [Inject] 与 OnInitialize()，
    // 返回值必须继承 MultiFunPlayer.Plugin.PluginViewBase，且禁止在此处访问宿主消息/属性。
    public override UIElement CreateView()
    {
        CoreBootstrap.EnsureInitialized();
        _controller ??= new PluginController(this);
        return _controller.CreatePluginTabView();
    }

    // 注意：OnInitialize() 在后台编译线程执行，涉及 WPF 界面操作须经 Dispatcher 封送。
    protected override void OnInitialize()
    {
        CoreBootstrap.EnsureInitialized();
        _controller ??= new PluginController(this);
        _controller.Initialize();

        RegisterAction("DouyinPlayer::OpenWindow", () => _controller.OpenOrActivatePlayerWindow());
        RegisterAction("DouyinPlayer::NextVideo", () => _controller.NavigateNext());
        RegisterAction("DouyinPlayer::PrevVideo", () => _controller.NavigatePrev());
        RegisterAction("DouyinPlayer::ToggleFavorite", () => _controller.ToggleFavoriteCurrent());

        // 规避宿主 PluginBase.InternalDispose 遍历同时修改集合的 Bug
        CancellationToken.Register(() =>
        {
            foreach (var action in RegisteredActionNames)
                UnregisterAction(action);
        });
    }

    protected override void OnDispose()
    {
        _controller?.Dispose();
        _controller = null;
    }

    // --- IMfpHostBridge 实现：转发宿主消息总线、快捷键与属性 ---
    public IReadOnlyCollection<string> AvailableHostProperties => AvailableProperties;
    public IReadOnlyCollection<string> AvailableHostActions => AvailableActions;
    public void PublishMediaPath(string path, bool reloadScripts = true) => PublishMessage(new MediaPathChangedMessage(path, reloadScripts));
    public void PublishMediaDuration(TimeSpan duration) => PublishMessage(new MediaDurationChangedMessage(duration));
    public void PublishMediaPlaying(bool isPlaying) => PublishMessage(new MediaPlayingChangedMessage(isPlaying));
    public void PublishMediaPosition(TimeSpan position, bool forceSeek = false) => PublishMessage(new MediaPositionChangedMessage(position, forceSeek));
    public void PublishMediaSpeed(double speed) => PublishMessage(new MediaSpeedChangedMessage(speed));
    public void PublishMediaReset() => PublishMessage(new MediaResetMessage());
    public void PublishMediaPlayPause(bool shouldBePlaying) => PublishMessage(new MediaPlayPauseMessage(shouldBePlaying));
    public void PublishChangeScript(IReadOnlyDictionary<DeviceAxis, IScriptResource> scripts) => PublishMessage(new ChangeScriptMessage(scripts));
    public void InvokeHostAction(string actionName) => InvokeAction(actionName);
    public void InvokeHostAction<T0>(string actionName, T0 arg0) => InvokeAction(actionName, arg0);
    public bool TryReadHostProperty<TOut>(string propertyName, out TOut? value)
    {
        if (!AvailableProperties.Contains(propertyName)) { value = default; return false; }
        try { value = ReadProperty<TOut>(propertyName); return true; }
        catch (KeyNotFoundException) { value = default; return false; }
    }
    public bool TryReadHostProperty<T0, TOut>(string propertyName, T0 arg0, out TOut? value)
    {
        if (!AvailableProperties.Contains(propertyName)) { value = default; return false; }
        try { value = ReadProperty<T0, TOut>(propertyName, arg0); return true; }
        catch (KeyNotFoundException) { value = default; return false; }
    }

    // --- 接收宿主反向控制与脚本变化（注意：可能在后台线程触发，须线程安全处理） ---
    protected override void HandleMessage(PostScriptSearchMessage message) => _controller?.OnHostScriptSearchCompleted(message);
    protected override void HandleMessage(ScriptChangedMessage message) => _controller?.OnHostScriptChanged(message);
    protected override void HandleMessage(MediaPlayPauseMessage message) => _controller?.OnHostPlayPause(message.ShouldBePlaying);
    protected override void HandleMessage(MediaSeekMessage message) => _controller?.OnHostSeek(message.Position);
    protected override void HandleMessage(MediaChangeSpeedMessage message) => _controller?.OnHostSpeed(message.Speed);
}
```

### 6.3 自动化构建与部署脚本（`scripts/deploy.ps1`）
执行流程（与宿主 `update.ps1` 保持一致的安全规范）：
1. 检测 `MultiFunPlayer.exe` 是否在运行；若在运行，提示用户先关闭再部署（避免正在加载的 `DouyinPlayer.Core.dll` / `libmpv-2.dll` 报文件占用错误，同时避免触发不支持的插件热重载）。
2. 检查本地 `vendor\libmpv-2.dll` 是否存在；不存在则提示运行 `scripts/download-libmpv.ps1`。
3. 执行 `dotnet publish src\DouyinPlayer.Core\DouyinPlayer.Core.csproj -c Release -r win-x64 --no-self-contained`。
4. 仅拷贝 `DouyinPlayer.Core.dll` 与 `native\libmpv-2.dll` 到 `<MFP根目录>\Plugins\DouyinPlayer\`（过滤掉宿主已有 DLL，并清理历史遗留多余 DLL）。
5. 拷贝 `src\DouyinPlayer.PluginEntry\DouyinPlayer.cs` 到 `<MFP根目录>\Plugins\DouyinPlayer.cs`。
6. 计算当前 `<MFP根目录>\MultiFunPlayer.dll` 的 SHA256 指纹写入 `<MFP根目录>\Plugins\DouyinPlayer\host-fingerprint.txt`（用于宿主经 `update.ps1` 升级后的 ABI 变更提示）。
7. 输出部署摘要，提示可直接启动 `MultiFunPlayer.exe` 验收。

---

## 7. 分阶段可执行开发路线图（Milestones & 验收标准）

> **联调提示**：开发全过程无需接入实体 OSR6 硬件，直接开启 `MultiFunPlayer 中文增强版` 内置的 **3D OSR 模拟器（SR6 模型）** 即可肉眼验证全部 6 轴同步、自动回中、跳转对齐与音频随动效果！

### Milestone 1：工程骨架、插件注入与 `libmpv` 硬解打通（预计 2~3 天）
- **Day 1 前置技术验证（阻断性）**：
  - 验证 `DouyinPluginTabView` 继承 `PluginViewBase` 且在真实 MFP 进程中正常加载，无编译/视图绑定异常。
  - 验证可回收 `PluginAssemblyLoadContext` 下，预编译 XAML `Window` 与 `ResourceDictionary` 是否可正常加载渲染；若出现 BAML / pack URI 异常，立刻切换至纯 C# 建树方案再推进后续界面开发（见 3.1 暗坑 7）。
- **交付物**：
  - `DouyinPlayer.sln`、`DouyinPlayer.Core.csproj`、`DouyinPlayer.cs`、`scripts/deploy.ps1`、`scripts/download-libmpv.ps1`
  - `CoreBootstrap.cs`、`MpvNative.cs`、`MpvEngine.cs`、`MpvVideoHost.cs`
  - 基础 `DouyinPluginTabView`（继承 `PluginViewBase`）与可播放单个本地视频的 `DouyinPlayerWindow`
- **验收标准**：
  1. `MultiFunPlayer.exe` 启动后，插件栏正常出现「抖音刷视频」标签页，日志无任何编译/加载报错。
  2. 点击「打开播放器」弹出窗口，可顺畅硬解播放 **MP4 (H.264)、MKV (HEVC 10bit + AC3/DTS)、MOV、4K 60fps** 测试片，画音同步、无黑屏无声。
  3. 关闭 MFP 时进程干净退出，日志中不出现 `PluginBase.InternalDispose` 异常，且不残留隐藏播放窗进程。

### Milestone 2：MFP 内存事件总线双向同步与平滑衔接状态机（预计 2~3 天）
- **交付物**：
  - `IMfpHostBridge.cs`、`MfpSyncStateMachine.cs`、`MfpConfigReader.cs`
  - 与 `MpvEngine` 事件闭环对接 + 180ms 切集防抖 + 异步 `PostScriptSearchMessage` 过期校验 + 外部媒体源冲突检测与自回声防护
- **验收标准**：
  1. 在播放窗打开带同名 `.funscript`（单轴与 6 轴）的视频，MFP 自动识别并加载脚本，内置 3D 模拟器同步跟随视频画面运动，误差 < 40ms。
  2. 拖动进度条/倍速/暂停时，3D 模拟器瞬时响应且借助 MFP `SyncSettings` 过渡无猛烈抽搐。
  3. 在 MFP 主界面点击暂停或拖动主进度条，抖音播放器能够反向同步暂停/跳转，且无回声死循环；连续狂切视频时不会发生旧视频异步脚本串到新视频。
  4. 切换到无脚本视频时，3D 模拟器按用户当前 MFP `AutoHome` 配置停机回中（实测默认 `AutoHomeDuration=0` 与非 0 两种配置下的手感）；在宿主音频随动源设为系统输出/`MultiFunPlayer` 进程时，点击测试按钮调用 `AudioReactive::Start/Stop` 可正常启停音频随动。

### Milestone 3：本地视频库扫描、脚本联合匹配、JSON 持久化与缩略图（预计 2~3 天）
- **交付物**：
  - `ScriptMatcher.cs`（复用 `DeviceAxisUtils` / `FunscriptReader`）、`MediaLibraryScanner.cs`、`LibraryStore.cs`（JSON 分层 + `.bak` 原子写入）、`FeedPlaylistEngine.cs`、`ThumbnailGenerator.cs`（按需截帧 + 500MB LRU 上限）
  - 对应单元测试（`DouyinPlayer.Core.Tests`）
- **验收标准**：
  1. 添加含嵌套子目录的本地文件夹，自动扫描入库，正确识别同目录及 `MultiFunPlayer.config.json` 配置脚本库中的单轴、多轴及 `.zip` 脚本；实际播放时以 `PostScriptSearchMessage` 结果回写校正缓存。
  2. 切换「全部 / 仅看有脚本 / 我的收藏 / 最近播放 / 标签 / 文件夹」筛选秒级响应；强杀或异常退出后重开能正常读取 `user-data.json`（或从 `.bak` 恢复）。
  3. 单元测试全部通过：脚本匹配覆盖率、随机无重复刷流及 `↑` 回退历史栈逻辑、状态机防抖/过期搜索丢弃/自回声抑制逻辑、热力图分桶速度计算逻辑。

### Milestone 4：PC 桌面抖音风 UI、透明叠加层与脚本热力图进度条（预计 4~5 天）
- **交付物**：
  - `DouyinDarkTheme.xaml`（或纯 C# 主题资源，依 Milestone 1 验证结论）、`DouyinPlayerWindow` 完整两列布局、`VideoOverlayWindow`、`OverlaySyncHelper`
  - `DouyinHeatmapSeekBar`、`SideActionBar`、`ScriptPickerPopover`、`TagManagerDialog`
- **验收标准**：
  1. 拖拽窗口移动、拉伸尺寸、高分屏跨显示器（100%/125%/150% DPI）、最小化恢复、切全屏时，透明叠加层与视频视口严丝合缝，无错位、无闪烁、无残影；4K 全屏播放时分层叠加窗不引起异常 CPU 飙升。
  2. 滚轮上下切视频丝滑响应（带方向切页过渡提示）；9:16 竖屏与 16:9 横屏视频均居中美观展示；左侧栏可一键折叠；单击暂停与双击点赞、右键长按 2x 与短按右键菜单、搜索框获焦与快捷键均无冲突误触发。
  3. `DouyinHeatmapSeekBar` 静息为细条、悬停平滑展开至 `32px` 显示多色热力图+幅度轮廓+精确时间提示，点击/拖拽精准跳转；无脚本视频明确展示「无脚本」徽章并提供一键选脚本与音频随动入口。

### Milestone 5：高频刷流体验收口、稳定性压测与打包（预计 2 天）
- **交付物**：
  - 断点续播、临时 2x 长按倍速、双击点赞心形动效、异常坏文件自动跳过、缩略图缓存清理与宿主指纹校验提示
  - 完整用户使用说明（内置于插件页帮助弹窗 / `README.md`，含音频随动采集源设置说明）
- **验收标准**：
  1. 连续快速滚轮刷 50 个 4K/MKV/MP4 混合视频，内存占用稳定不持续上涨（无 `libmpv` 或 GDI/Bitmap 句柄泄漏），无崩溃卡死。
  2. 运行 `scripts/deploy.ps1` 后再运行 MFP 自带的 `update.ps1` 验证：插件完整保留；如 `MultiFunPlayer.dll` 变更能给出升级提示，重新运行 `deploy.ps1` 后正常工作；缩略图缓存受 500MB 上限控制且可一键清理。

---

## 8. 风险清单与工程降级预案

| 风险项 | 触发场景 | 预防与降级方案 |
| :--- | :--- | :--- |
| **可回收 ALC 下 WPF XAML/BAML 异常** | `PluginAssemblyLoadContext(isCollectible: true)` 加载编译期 XAML 或 `pack://` URI 失败 | Milestone 1 Day 1 首日实测验证；若失败立即切换为纯 C# 构建控件树（参考 `ScriptPreset.cs`）或 `XamlReader.Parse`，不影响其余全部业务层代码 |
| **原生解码库单进程崩溃** | 极端损坏的 MKV/HEVC 文件导致驱动或解码器硬异常 | 启用 `hwdec=auto-safe`；禁用高危实验性滤镜；切源前校验文件可读且大小 > 0；异常记录黑名单跳过。若后续用户经常播放高危来源视频，V2 可将 `MpvEngine` 拆为轻量 `DouyinPlayer.Host.exe` 子进程，保留全部上层代码不变 |
| **透明伴随窗在极速拖拽时滞后或 4K 下 CPU 偏高** | 高刷新率屏幕剧烈甩动窗口，或 4K 分层窗体高频重绘 | `OverlaySyncHelper` Hook 主窗体 Win32 `WM_WINDOWPOSCHANGING` / `WM_MOVE` 在同次消息循环内 `SetWindowPos` 同步；严禁大面积 `BlurEffect`，时间按秒刷新、进度指针限频 15~20Hz，静息态保持静态 |
| **高频刷视频时重复扫描大目录或缩略图膨胀** | 文件夹包含上万个视频，或长期刷片撑大 `update.ps1` 备份目录 | 扫描全在低优先级后台线程执行，索引缓存增量比对 `fileSize + modifiedUtc`；缩略图仅对可视项与前后预取按需生成，默认上限 `500MB` 按 LRU 清理并提供手动清理按钮 |
| **宿主升级 ABI 漂移或热重载冲突** | 运行 `update.ps1` 重编 MFP 后消息签名变更，或运行中覆盖 DLL | `deploy.ps1` 强制检测 `MultiFunPlayer` 进程并写入 `host-fingerprint.txt`，启动比对提醒重编部署；文档明确不支持热重载；`DouyinPlayer.Core.Tests` + 可选独立调试壳 `DouyinPlayer.SandboxApp` 支持脱离 MFP 秒启调优 UI 与 `libmpv` |
| **音频随动采集源错配或状态不同步** | MFP 音频随动设为指定外部进程（如 PotPlayer），或在 MFP 主界面手动开关随动 | 首次使用音频随动及帮助文档明确提示须在 MFP 中选择「默认系统输出」或「`MultiFunPlayer` 进程」；因 MFP 未暴露 `AudioReactive::IsEnabled` 属性，插件仅展示本地提示态并优先发显式 `Start`/`Stop`；切回有脚本视频时 MFP `AutoYield` 会自动让位 |
