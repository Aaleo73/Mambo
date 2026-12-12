# Mambo 架构

> 本文描述 Mambo 当前（v0.2.0+）的模块划分、运行管线与硬性约束。产品行为与交互规则见 [SPEC.md](SPEC.md)，当前进度与待验收项见 [STATUS.md](STATUS.md)，专项技术决策见 [decisions/README.md](decisions/README.md)。

## 1. 技术选型与核心原则

- **技术栈**：WinUI 3 + C# / .NET 10 + libmpv（仅 Windows 10 22H2 / Windows 11 x64）。
- **单窗口视频合成**：libmpv 0.41+ 启用 `--d3d11-output-mode=composition`，直接输出 DXGI 合成交换链（`display-swapchain`）并绑定到 WinUI 3 的 `SwapChainPanel`，无 HWND airspace 问题，保留 `gpu-next`、`d3d11va` 零拷贝硬解、离线画质着色器与 HDR 直通/映射。
- **外置播放器并存**：支持用户显式选择并校验的外部 `mpv.exe`，经命名管道 JSON IPC 与 `mambo-playlist.lua` 接管队列与进度上报。
- **Native AOT 分发**：Release 产物使用 Native AOT（`Mambo.App` 与 `Mambo.Updater`），SDK、NuGet 依赖、libmpv 原生运行时与画质着色器全部按 lock 文件校验 SHA-256。

## 2. 解决方案与依赖边界

### 2.1 目录结构

```
Mambo/
├─ global.json · Directory.Build.props · Directory.Packages.props · .editorconfig · .gitattributes · Mambo.slnx
├─ third_party/
│  ├─ libmpv/      libmpv.lock.json · include/mpv/*.h · bin/（脚本下载并验哈希，不入库）
│  └─ shaders/     画质模式着色器：upstream/ · adapters/ · runtime/ · shaders.lock.json
├─ scripts/        fetch-libmpv.ps1 · publish.ps1 · build-update-packages.ps1 · prepare-github-release.ps1；
│                  test-*.ps1（本机 UI/播放验收脚本）；diagnostics/（独立诊断工程）
├─ installer/      Mambo.iss（Inno Setup）
├─ LICENSES/       受 SHA-256 锁定的第三方许可与原生组件来源记录（随应用分发，不可改写）
├─ docs/           ARCHITECTURE.md · SPEC.md · STATUS.md · decisions/ · releases/
├─ src/
│  ├─ Mambo.Core/       net10.0，无 WinUI 依赖
│  │  ├─ Contracts/     共享契约：服务接口、不可变领域 record、IQuery/IPagedQuery、消息与错误码
│  │  ├─ Networking/    EmbyApi、EmbyDtos、EmbyMapper、EmbyEpisodeReader、AuthHeader、ServerAddress、HttpErrorMapper、RequestScheduler
│  │  ├─ Session/       SessionManager、AccountContext
│  │  ├─ Data/          LibraryService（含筛选与移除最近播放）、ObservableQuery、ObservablePagedQuery、QueryCache、QueryPersistence
│  │  ├─ Images/        ImageByteCache（内存 + 磁盘 8 路并发读）、ImageFetcher（HTTP/2 12 路并发）
│  │  ├─ Playback/      PlaybackCoordinator、PlaybackTargetResolver、SeasonPlan、MediaSourceSelector、StreamCandidateBuilder、
│  │  │                 StreamUrlResolver、EntryPreparer、PlaybackSession、PlaybackReporter、DeviceProfileFactory、EngineContracts
│  │  ├─ Reliability/   StopOutbox（先落盘再上报）
│  │  ├─ Persistence/   SettingsStore、SettingsMigrations、AppPaths、AtomicFile、LibraryPreferences、VideoQualityPreferences、StorageJsonContext
│  │  ├─ BulletChat/    弹幕匹配、取数、解析与本地历史（DandanplayClient 等）
│  │  ├─ Updates/       GitHubUpdateService、组件清单校验、UpdateTransaction（事务替换与恢复）
│  │  ├─ Diagnostics/   AppLog、UrlRedactor
│  │  ├─ Fakes/         确定性假实现（DemoCatalog 含 5000 项大库，供 --fake 与预览播放使用）
│  │  └─ BackendRuntime.cs
│  ├─ Mambo.Player/     net10.0
│  │  ├─ LibMpv/        LibMpvNative（LibraryImport）、MpvStructs、MpvNodeReader/Builder、MpvRuntime、MpvCore、MpvSwapChain、
│  │  │                 LibMpvEngine、AssScriptCompatibility/AssSubtitleRecovery、VideoQualityController
│  │  └─ External/      ExternalMpvEngine、MpvIpcClient、MpvExecutableApproval、mambo-playlist.lua
│  ├─ Mambo.Updater/    独立 Native AOT 原位更新器（无 XAML）
│  └─ Mambo.App/        net10.0-windows10.0.26100.0，WinUI 3，全部 XAML 位于此处
│     ├─ Program.cs · App.xaml · MainWindow.xaml · app.manifest（PerMonitorV2）
│     ├─ Composition/   BackendServices、UiServices、AppShutdownCoordinator、UiScheduler、UpdateBootstrap
│     ├─ Shell/         ShellView、SidebarView、PageHost、Navigator、PageFactory、CardActions、DialogHost/Service、ToastHost/Service、
│     │                 TitleBarService、ThemeService、PlaybackLauncher、PlayerModeTransition、BrowseTransitionCoordinator、HeroBackdropPresenter
│     ├─ Windowing/     WindowChrome、NonClientHook、MamboBackdrop、WindowIcon、LabWindow
│     ├─ Video/         VideoSurface、SwapChainPanelInterop、VideoFrameFit、HdrController、PlaybackVideoBridge
│     ├─ BulletChat/    BulletChatLayer、BulletChatClock、BulletChatLanePlanner、文字栅格化
│     ├─ Images/        ImageLoader（在途合并 + 6 路并发解码）、RemoteImage、DecodedImageCache（双层 LRU）
│     ├─ Platform/      WindowsCredentialStore、ExternalMpvPicker、PowerRequest、SingleInstanceLifetime、WindowResizeHook、AppExceptionMonitor
│     ├─ Views/         HomePage、LibraryPage、RecentPage、SearchPage、DetailPage、SettingsPage、PlayerOverlay（按输入/控制/选集/下拉/诊断分部拆分）、BulletChatPanel、PlayerChoicePanel
│     ├─ Views/Controls/ PosterCard、LandscapeCard、EpisodeCard、CardBase、CardRail、RailScroller、HeroCarousel、HeroDots、SmoothWheelScroller、
│     │                  ScrollHoverGuard、ReflowAnimator、AnchoredChoice、PageHeader、StateView 等
│     ├─ ViewModels/
│     ├─ Themes/        Tokens.xaml、Typography.xaml、Icons.xaml、Controls.xaml、Navigation.xaml、Cards.xaml、Popups.xaml、PlayerPanels.xaml、Motion、MenuTransition、PopupTransition、PressMotion、XamlResources 等
│     ├─ Debug/         VideoLab、FakeLab 与各项 Smoke/Probe 诊断入口（仅 Debug 或 -p:MamboIncludeDiagnostics=true 编入，正式 Release 默认裁剪）
│     └─ Assets/        Fonts/MiSans-*.ttf、AppIcon.ico
└─ tests/  Mambo.Core.Tests · Mambo.App.Tests · Mambo.Player.Tests（xUnit v3 + Microsoft.Testing.Platform）
```

### 2.2 硬性边界与 Native AOT 规则

- **依赖方向**：`App → Core, Player`；`Player → Core`；`Updater → Core`。所有 XAML 只放在 `Mambo.App`。
- **契约隔离**：`Mambo.App` 的页面（`Views/`）和 ViewModel（`ViewModels/`）**只能依赖 `Mambo.Core.Contracts` 与 `VideoSurface` 公开 API**，不得引用 Core 实现类、网络 DTO 或 Player 内部类型（具体装配收口于 `Composition/`、`Platform/`、`Video/`）。
- **Native AOT 兼容**：
  - 互操作仅用 `[LibraryImport]` 和函数指针，禁用 `[ComImport]`。
  - 全部 JSON 走 `System.Text.Json` 源生成（`<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>`）。
  - 绑定一律 `{x:Bind}`；ViewModel 用 CommunityToolkit.Mvvm 8.4 的 partial `[ObservableProperty]` / `[RelayCommand]`；不直接以带 `init` 属性的 Contracts record 作 `x:DataType`。
  - 从 `ResourceDictionary` 读取 WinRT 引用类型（`Style`、`DataTemplate`、`FontFamily`、`Brush`、`SolidColorBrush`）必须经 `XamlResources` 使用 `.As<T>()`，禁止直接 C# 强转。
  - 禁止引入依赖反射的框架（如 `Microsoft.Extensions.Hosting`、`Polly`、`Serilog.Settings.Configuration`）。
  - 发布产物由 `Mambo.App.csproj` 的 `PublishXamlResources` 目标补齐 `Mambo.pri` 与 `.xbf`，并排除 `mpv/`、`LICENSES/` 进入 PRI 资源索引。

## 3. 视频与播放管线

### 3.1 libmpv 加载与事件模型

- **动态解析**：通过 `NativeLibrary.SetDllImportResolver` 按 `<BaseDir>\mpv\libmpv-2.dll` → `<BaseDir>\libmpv-2.dll` 加载。`MpvRuntime.TryCreate` 校验 API 版本，在同一个句柄上设置 `d3d11-output-mode=composition` 并交给 `MpvCore` 初始化。独立诊断 `Probe()` 用完即释放句柄。
- **句柄与生命周期**：每个播放会话拥有独立的主播放实例，由 `MpvHandle : SafeHandleZeroOrMinusOneIsInvalid` 保护；所有属性写入与命令均为异步，UI 线程永不阻塞等待 mpv。
- **进度条预览**：优先用服务器预览帧，按移动方向预取相邻一张。开播后确认预览集为空或返回 404 时，直连 MKV/WebM 在后台预读当前片源的文件头与定位索引（最多 4 MiB 索引，分段读取），不提前解码画面。悬停时按索引只取一张关键帧，单帧解码器用完即释放；回拖命中最近 8 个关键帧时不再请求片源。索引和画面只保留在当前条目的内存中。无可用索引时按需启动通用静音解码器，闲置 20 秒释放。只排队最新位置，换片时取消；不向主播放实例发 seek，也不重复上报播放。
- **专用事件线程**：`MpvCore` 后台循环调用 `mpv_wait_event`，立即拷贝事件数据为 `EngineEvent` 写入单读者 `Channel<EngineEvent>`；收到 `VIDEO_RECONFIG` 时读取 `display-swapchain`（借用指针，事件线程 `AddRef` 后经 `MpvSwapChain` 交 UI 线程绑定后释放）。
- **DPI、无闪烁缩放与圆角黑框**：
  - 引擎通知新交换链时尝试绑定。仅当前交换链实际绑定失败才每隔 50 ms 重试，最多 60 次。仍失败则会话停止播放和上报，保留位置与错误，允许重试。过期引擎或旧交换链的延迟通知不影响新会话。
  - 交换链经 `SwapChainPanelInterop` 绑定到 `SwapChainPanel`，并用 `IDXGISwapChain2::SetMatrixTransform(1/scale, 1/scale)` 适配 `XamlRoot.RasterizationScale`。
  - 选集开合共用同一视频缓冲区，只做等比缩放和居中平移。拖动窗口（`WM_ENTERSIZEMOVE..WM_EXITSIZEMOVE`）期间临时等比缩放，松手后更新 `d3d11-composition-size` 并轮询 `GetDesc1` 缓冲区到位后提交。
  - `VideoFrameFit` 纯计算自然黑边与选集展开/收起共用圆角（最大 12 DIP，全屏 0），保证视频画面保持完整矩形不裁切影片内容，详见 [decisions/player-card-frame.md](decisions/player-card-frame.md)。
- **HDR 与画质模式**：`HdrController` 经 `DisplayInformation.CreateForWindowId` 动态响应显示器高级色彩变化并推送 `target-*` 属性；`VideoQualityController` 驱动标准 / 清晰 / 动画三档离线着色器（详见 [decisions/video-quality-modes.md](decisions/video-quality-modes.md)）。
- **异常 ASS 自动兼容**：`AssScriptCompatibility` / `AssSubtitleRecovery` 对缺少 `[Events]` 段的异常内封 ASS 自动在内存中补齐声明并保留原轨道身份，详见 [decisions/ass-subtitle-compatibility.md](decisions/ass-subtitle-compatibility.md)。
- **安全关闭顺序**：会话 `stop`（最多等 2s `END_FILE`）→ 写入 `StopOutbox` 并上报 / 清理转码 → UI 线程 `SetSwapChain(null)` 解绑 → 后台发送 `quit` 等事件线程退出 → 销毁 `MpvHandle`。

### 3.2 播放会话与外部播放器

- 手选媒体源以条目和源的组合摘要随播放请求传递。每次开播重新验证，再生成该版本的候选。章节标记、预览和副字幕按当前条目隔离。详见[多版本与连播控制](decisions/episode-playback.md)和[双字幕](decisions/secondary-subtitles.md)。
- Windows 媒体控制由主窗口绑定实际开播的内置会话。系统按钮和播放页切集命令均按条目代次核验。取消连播清除原生预载后由 `IPlaylistEntryReader` 回读保留条目，处理原生切集早于事件转发的情况。
- 普通启动由 `BackendRuntime` 注入引擎工厂并使用 `PlaybackCoordinator`。首次打开设置页播放预览并完成必要的替换确认后才创建演示目录与预览服务。演示启动仍由 `--fake` 独立装配，查询与正式服务复用 `ObservableQuery` 和 `ObservablePagedQuery`。
- 窗口关闭时，`AppShutdownCoordinator` 等待后端停止播放、保存偏好和查询快照。主窗口随后释放外壳，最后由依赖注入容器释放服务，避免首页渲染回调仍在请求已释放的图片或查询服务。启动诊断在清理完成后写报告，脚本另行确认进程正常退出。
- 容器等待异步服务后可能在线程池继续清理。通知计时器、WinUI 异常订阅、窗口主题和动画设置均通过 `UiThreadDisposal` 回到所属窗口线程，等待释放完成后才能销毁窗口。
- 内置与外置引擎共用 `Mambo.Core.Playback.MpvValue`。原生节点仍在事件线程复制成托管值，命令参数用调用方的分配器释放，播放器不再为同一属性递归构建第二棵托管对象树。
- **编排链路**：`PlaybackCoordinator` → `PlaybackTargetResolver` → `SeasonPlan`（完整分页，失败降级单集）→ `EntryPreparer`（每次请求 `PlaybackInfo` → `MediaSourceSelector` → `StreamCandidateBuilder` → `StreamUrlResolver`）。
- **重定向凭据安全**：`StreamUrlResolver` 对同源带令牌候选先做不自动跳转探测（`Range: bytes=0-0` → `HEAD` → `GET`），跨域 302 清除 `X-Emby-Token` 与 `RequiredHttpHeaders`，仅信任登录服务器签发的完整 Location，详见 [decisions/playback-issued-redirect.md](decisions/playback-issued-redirect.md)。
- **单读者会话状态机**：`PlaybackSession` 以单读者通道串行处理引擎事件、用户命令、计时器与异步结果；内置模式保持“当前集 + 下一集”，外置模式通过 `ExternalMpvEngine` + `mambo-playlist.lua` 将后续剧集按内存 M3U 写入原生队列，详见 [decisions/P7-external-handoff.md](decisions/P7-external-handoff.md)。
- 内置播放在替换成功后释放旧条目和失效预载，跳集失败时保留旧片与原生队列。会话跟踪新任务时清除已成功完成的任务，未完成和失败任务留给关闭流程处理。按条交付字幕的归属与选轨规则见[字幕与音轨](decisions/playback-tracks.md)。
- 播放页按快照差异通知界面，播放计划复用同一不可变数组时，单纯更新进度不扫描分集行。时间文本按显示秒变化刷新。音量立即作用于引擎，设置写入合并到最后一次变化的 300 ms 后，已开始的会话结束或应用退出时提交尾值。
- 内置和外置 mpv 均观察跳转状态与能力。会话分开保存请求目标和播放位置。原生跳转期间忽略临时位置，等待结束后按本条目的时间事件更新。换集、重试和关闭撤销旧等待。
- `StopOutbox` 先原子落盘，再按账号发送。登录、恢复、注销、退出与定时补发均与清除续播共用同一条目的写入顺序。`PlaybackStopped.IsConfirmed` 区分本地结束与服务器已确认的停止记录。
- 停止记录损坏时保留原件，启动读取失败时禁止覆盖。停止记录持久化失败与播放器释放失败分别处理，见 [停止记录的故障恢复](decisions/stop-recovery.md)。

## 4. 网络、缓存与图片管线

### 4.1 Emby 网络与调度

- 双 `SocketsHttpHandler`（禁用自动重定向与 Cookie、启用 HTTP/2 与压缩）：API 客户端永不跟随重定向；图片客户端手动跟随同主机同端口重定向（防 `X-Emby-Token` 跨源泄露）。
- `RequestScheduler`：`metadata` 通道 4 并发（保留 1 路给 Foreground）、`reliability` 通道 2 并发；仅对 `idempotent: true` 的请求做单次重试，非幂等写操作（如 `RemoveFromRecentAsync` 的清除进度/兼容回退）显式关闭整组重试并带失败补偿。
- 凭据经 `WindowsCredentialStore` 写入 Windows 凭据管理器（`Mambo:emby-session:v1`，不保存密码）；所有日志经 `UrlRedactor` 脱敏。

### 4.2 SWR 查询缓存与持久化

- `QueryCache` 按账号隔离维护共享 SWR 观察。恢复会话时在后台读取凭据和该账号的查询快照，再通知界面并验证网络。预读期间若观察或清理已创建作用域，旧数据不会覆盖它。`Invalidate` 立即作废在途 GET 并标记过期，避免迟到响应覆盖新数据。无订阅者的空闲条目按 LRU 保留最多 64 项。
- 首页和库首屏查询取得新结果后，静止 2 秒或退出时由 `QueryPersistence` 原子保存。按作用域串行写入，只确认本次写出的版本。单纯恢复快照不会续写文件时间，写入失败或写入期间刷新的数据仍可在下次保存。清理时作废旧代次并等待在途写入。
- `LibraryService` 在确认停播后回读条目，清除成功时直接将该项置为未看、进度归零。`MediaProgress` 按账号和条目更新查询、分页观察、筛选扫描、在途结果与已缓存的首屏。保留原有新鲜期和分页游标。继续观看、最近播放和下一集的成员或顺序可能改变，按需重新查询。剧级状态单独回读，避免把单集进度套给整部剧。
- 首页和最近播放页先筛选或去重，再为缺少剧名或单集剧照的卡片共享父剧图片查询。播放仍通过 `PlaybackInfo` 获取片源。

### 4.3 高刷大库图片管线

- **账号隔离**。图片请求合并、压缩字节内存和磁盘缓存的键都包含 `AccountSession.Scope`，由规范化服务器地址、服务器标识和用户标识共同确定。旧版未区分用户的键不再命中，原文件由缓存淘汰或清理回收。注销时查询缓存和图片缓存独立清理。
- **Core 层**：`ImageFetcher` 按 Hero > Visible > Prefetch 优先级合并在途请求，最多 12 路 HTTP/2 并发。下载完成后将字节放入 64 MiB 内存 LRU 并交付解码。带 Tag 的图片进入单写入者队列，待写及在写合计上限为 32 项、32 MiB，满时跳过本次磁盘缓存。磁盘预算为 512 MiB，支持 8 路并发读；写入者累计写入 32 MiB 后检查预算。清缓存时统一失效旧代写入。
- **App 层**：
  - `DecodedImageCache`：UI 线程 O(1) 双层 LRU（**240 张强引用 + 512 张弱引用上限**），按 `(ImageRef, 物理像素宽)` 缓存并带代次隔离（换账号/清缓存立即失效）。
  - `ImageLoader`：卡片冷图每帧最多启动 4 个请求，同图同物理像素宽在途合并。创建 WinRT 流、写入和解码共用 6 路门控，流和位图在同一 UI 套间创建。已解码命中、Hero 和时间轴预览不排卡片队列。
  - 单个控件取消时只退出自己的等待，最后一个等待者离开才停止共享解码。注销和清缓存通过缓存代际取消旧任务，旧位图与背景流按缺图处理，避免页面把正常的账号变更误判为故障。
  - 图片加载器在所属 UI 线程释放。即使取图任务已成功返回字节，回到 UI 线程后也要在申请解码资源前复核取消状态，避免与关窗释放信号量冲突。
  - `RemoteImage`：已有成图时调整窗口宽度防抖 **110ms** 避免拖拽风暴；滚动中或本地缓存命中直接落位，冷图只在静止且无父级转场时淡入；容器换绑或卸载时取消请求。

## 5. 界面、导航、动效与更新器

- 登录引导、连接错误、首页加载失败、轮播骨架和确认框使用 `x:Load="False"`。首次显示时由控件所在名称作用域的 `FindName` 加载，随后复用。`ShellView` 代理确认请求，`DialogHost` 在退场完成前仍持有输入焦点和请求。

- **启动与单实例**　`Program.Main` 禁用 XAML 生成入口，依次执行更新恢复检查（`UpdateBootstrap`）、COM 包装器初始化、`SingleInstanceLifetime` 注册、`DispatcherQueueSynchronizationContext` 和显式 DI 装配。主窗口先让 `ShellViewModel` 订阅会话变化，随后后台恢复账号，界面线程同时配置标题栏、外壳、位置与主题。验证通过后补发发件箱。窗口激活后开始检查更新。
  - 未确定账号时不预建空首页。安装账号后，外壳通过原有账号切换流程直接恢复缓存首页，无需等待网络校验。没有凭据时仍显示登录引导。如果用户已进入设置，恢复完成时保留设置页。轮播的两块前景面板各自首次展示时才创建文字阴影。
  - 确认退出后，窗口依次保存位置和偏好、停止播放、卸载外壳、释放容器。各步骤失败时记录异常类型与错误码并继续清理。播放结束回调失败时，仍会尝试补发停止记录和写入首页快照。关窗请求在清理结束后排队，避免重入原生关闭回调。
- **自建导航与 6 页热缓存**：`Navigator` + `PageHost` 取代 `Frame`，LRU 保留最多 **6 个活跃页面实例**（首页常驻），返回活跃页瞬时恢复滚动与布局；淘汰页面从 ViewState 重建并由 `PagedScrollRestorer` 恢复偏移。
- **空间感转场与高刷滚轮**：
  - `BrowseTransitionCoordinator` + `PageHost` 驱动 GPU 合成空间转场（列表 ↔ 详情景深缩放、同级双向轻移、详情间横移）；`HeroBackdropPresenter` 作为窗口唯一背景宿主经表达式绑定随滚动同帧移动。
  - 浏览页与侧栏使用 `ScrollView`。`SmoothWheelScroller` 让一次连续滚轮共用一次合成器滚动，后续刻度叠加位移，反向从当前位置重新起步。列表虚拟化、滚动条与命中测试都跟随真实滚动位置；触控板、触摸、键盘保留原生行为。`ScrollHoverGuard` 在滚动期间和停下后 180ms 内抑制静止指针下卡片悬停抖动。
  - 最近播放移除卡片由 `ReflowAnimator` 执行 GPU FLIP 补位；侧栏由 `SidebarView` 驱动悬停磁吸与跨项液滴滑移。
  - 详细视觉令牌与 WinUI/AOT 避坑规则见 [decisions/visual-design-system.md](decisions/visual-design-system.md)。
- **播放层覆盖架构** `PlayerOverlay` 作为 `ShellView` 的覆盖层与底层浏览页共存。`PlayerModeTransition` 用 280 ms 单一进度驱动景深与标题交接。画中画沿用主窗口、视频表面和播放会话，退出时还原窗口布局。关闭时先停焦点并解绑 `VideoSurface`，冻结静态 XAML 退场后释放全部资源。
- **海报尺寸** 仅资料库自适应海报将目标物理宽度向上取整到 8 的倍数，避免连续缩放反复解码相邻宽度。固定尺寸海报和其他图片保持精确请求。
- **设置兼容性**。在修复字段之前判断文档版本。主文件版本较新、被占用或不可读时禁止覆盖，优先使用可读备份，启动后提示本次修改只在内存生效。主文件正常时仍可保存，首次写入前检查备份，保留无法识别的新版备份。
- **应用内组件更新**：`GitHubUpdateService` 校验公开稳定版 Releases 与双层 SHA-256，按 `app / runtime / mpv / assets / licenses` 五类组件复用本地未变文件；由独立 Native AOT 程序 `Mambo.Updater` 等待主进程退出后经 `UpdateTransaction` 执行备份、原子替换、清单核验与重启，详见 [decisions/component-updates.md](decisions/component-updates.md)。

## 6. 测试体系

- `pwsh scripts/test-startup.ps1` 使用同版本诊断包，测量进程创建到窗口 Loaded、已加载首页首次有内容的 Rendering 回调。脚本核对首页只创建一次、有缓存卡片可见、关窗后注销单实例。启动记录不包含账号或媒体内容。
- `pwsh scripts/test-ui-lab.ps1 -Focus Shutdown` 使用假服务和真实 XAML，检查无账号引导、后台释放通知、同图共享等待、清缓存、首页加载时注销和重新登录，以及播放时连续点击关闭、取消与确认。加 `-InjectShutdownFailure` 后，容器移除通知时会主动抛错，要求应用报告对应异常并正常退出。通过控件自动化调用按钮，不使用物理输入。
- `pwsh scripts/test-ui-lab.ps1 -Focus PlaybackRefresh` 用假会话和合成 HTTP 驱动 XAML 播放与关播，检查详情、最近播放、资料库卡片及已加载的 130 项。独立运行，无需真实账号或物理输入。
- `pwsh scripts/test-playback-lab.ps1 -Stress` 让同一 libmpv 实例在两集本地样片间额外切换 200 次，核对预载项目 ID、会话身份、播放代际和停止上报。取样时不强制 GC。常规检查中的退出、重试和画面解绑在最后一个样本之后执行。与 `test-video-lab.ps1` 每轮重建播放器的生命周期检查分开解释。

- 命令行和 CI 统一执行 `dotnet test`。由 `global.json` 选择 Microsoft.Testing.Platform，三个 xUnit v3 项目均使用其内置运行入口。仓库不再引入 VSTest 适配器和 Microsoft.NET.Test.Sdk，未单独验证依赖这些包的 IDE 测试资源管理器。
- `pwsh scripts/test-media-diagnostics.ps1` 可用 `-Suite` 单独选择 `Images`、`Sessions`、`Native`、`Gpu` 或 `Quality`。图片、会话、句柄和耗时报告放在 `artifacts/media-diagnostics/`，专项任务遇到跳过或未发现测试会失败。
  - `Sessions` 使用真实会话和模拟引擎，交替顺播、跳集 200 次，每 50 次将准备条目、加载条目和跟踪任务数写入 `sessions.csv`。默认测试只切换 4 次。`subtitles.csv` 记录从模拟文件加载到首次观察到外部字幕选中的时间，包含轮询延迟。
  - `Native` 测 20 轮原生生命周期，报告循环前、释放并回收后和静置 6 秒后的句柄数。默认测试检查重复释放和关闭后的命令，不触发这组强制 GC 与系统句柄采样。`Gpu` 读回画面做对照，临时截图用完删除。`Quality` 测量渲染耗时。
- **单元测试（xUnit v3 / MTP）**：
  - `Mambo.Core.Tests`：纯核心层测试（不依赖 `Mambo.Player` 或 `libmpv`），覆盖地址/认证、选源与重定向、连播分页、会话状态机（FakeEngine + `FakeTimeProvider`）、发件箱、SWR 缓存时序/竞态/空闲淘汰、设置迁移、筛选/搜索、弹幕与组件更新事务。
  - `Mambo.App.Tests`：纯 C#（无 WinUI 依赖）应用层逻辑测试，覆盖 `Navigator`、`DecodedImageCache`、`PagedScrollRestorer`、`VideoFrameFit`、`BulletChatClock` 与 `BulletChatLanePlanner`。
  - `Mambo.Player.Tests`：覆盖无头真实 libmpv（`vo=null, ao=null, av://lavfi:testsrc`）、原生句柄探针、异常 ASS 自动兼容、外置 mpv 路径审批与命名管道 IPC、以及可选的本机 GPU 着色器验证（需 `MAMBO_TEST_GPU=1`）。
- **本机界面与原生播放诊断**：`scripts/test-*.ps1` 配合 `src/Mambo.App/Debug/` 在本机执行真实窗口、键鼠输入、AOT 冒烟与安装包生命周期验证；正式 Release 构建默认关闭 `MamboIncludeDiagnostics` 以裁剪诊断页面与烟测入口，诊断 AOT 包需显式传入 `-p:MamboIncludeDiagnostics=true -o publish/aot`。诊断脚本检查 `Windowing/LabWindow.xbf`，不自动挑选正式发布目录。正式程序在更新恢复、单实例注册和账号恢复之前以退出码 2 拒绝除 `--fake` 外的长选项。正式包只运行安装生命周期或单实例检查时分别使用 `-LifecycleOnly` 和 `-SkipLifetimeTrace`。
