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
│     │                 TitleBarService、ThemeService、PlaybackLauncher、PlayerFoldTransition、BrowseTransitionCoordinator、HeroBackdropPresenter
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

- **动态解析**：通过 `NativeLibrary.SetDllImportResolver` 按 `<BaseDir>\mpv\libmpv-2.dll` → `<BaseDir>\libmpv-2.dll` 加载，并由 `MpvRuntime.Probe()` 校验 API 版本与 `d3d11-output-mode=composition` 可用性（启动后台预热）。
- **句柄与生命周期**：每个播放会话拥有独立的主播放实例，由 `MpvHandle : SafeHandleZeroOrMinusOneIsInvalid` 保护；所有属性写入与命令均为异步，UI 线程永不阻塞等待 mpv。
- **进度条预览**：优先用服务器的预览图和章节图；两者都不可用时，按需用独立的静音解码器读取同一条已解析的直连片源，不向主播放实例发 seek，也不重复上报播放。只排队最新位置，换片时取消，闲置 20 秒释放解码器。界面只接收当前条目的小尺寸像素，取帧结果仅缓存在内存中。
- **专用事件线程**：`MpvCore` 后台循环调用 `mpv_wait_event`，立即拷贝事件数据为 `EngineEvent` 写入单读者 `Channel<EngineEvent>`；收到 `VIDEO_RECONFIG` 时读取 `display-swapchain`（借用指针，事件线程 `AddRef` 后经 `MpvSwapChain` 交 UI 线程绑定后释放）。
- **DPI、无闪烁缩放与圆角黑框**：
  - 交换链经 `SwapChainPanelInterop` 绑定到 `SwapChainPanel`，并用 `IDXGISwapChain2::SetMatrixTransform(1/scale, 1/scale)` 适配 `XamlRoot.RasterizationScale`。
  - 拖动窗口（`WM_ENTERSIZEMOVE..WM_EXITSIZEMOVE`）期间用 XAML 变换临时拉伸，松手后更新 `d3d11-composition-size` 并轮询 `GetDesc1` 缓冲区到位后提交。
  - `VideoFrameFit` 纯计算自然黑边与选集展开/收起共用圆角（最大 12 DIP，全屏 0），保证视频画面保持完整矩形不裁切影片内容，详见 [decisions/player-card-frame.md](decisions/player-card-frame.md)。
- **HDR 与画质模式**：`HdrController` 经 `DisplayInformation.CreateForWindowId` 动态响应显示器高级色彩变化并推送 `target-*` 属性；`VideoQualityController` 驱动标准 / 清晰 / 动画三档离线着色器（详见 [decisions/video-quality-modes.md](decisions/video-quality-modes.md)）。
- **异常 ASS 自动兼容**：`AssScriptCompatibility` / `AssSubtitleRecovery` 对缺少 `[Events]` 段的异常内封 ASS 自动在内存中补齐声明并保留原轨道身份，详见 [decisions/ass-subtitle-compatibility.md](decisions/ass-subtitle-compatibility.md)。
- **安全关闭顺序**：会话 `stop`（最多等 2s `END_FILE`）→ 写入 `StopOutbox` 并上报 / 清理转码 → UI 线程 `SetSwapChain(null)` 解绑 → 后台发送 `quit` 等事件线程退出 → 销毁 `MpvHandle`。

### 3.2 播放会话与外部播放器

- **编排链路**：`PlaybackCoordinator` → `PlaybackTargetResolver` → `SeasonPlan`（完整分页，失败降级单集）→ `EntryPreparer`（每次请求 `PlaybackInfo` → `MediaSourceSelector` → `StreamCandidateBuilder` → `StreamUrlResolver`）。
- **重定向凭据安全**：`StreamUrlResolver` 对同源带令牌候选先做不自动跳转探测（`Range: bytes=0-0` → `HEAD` → `GET`），跨域 302 清除 `X-Emby-Token` 与 `RequiredHttpHeaders`，仅信任登录服务器签发的完整 Location，详见 [decisions/playback-issued-redirect.md](decisions/playback-issued-redirect.md)。
- **单读者会话状态机**：`PlaybackSession` 以单读者通道串行处理引擎事件、用户命令、计时器与异步结果；内置模式保持“当前集 + 下一集”，外置模式通过 `ExternalMpvEngine` + `mambo-playlist.lua` 将后续剧集按内存 M3U 写入原生队列，详见 [decisions/P7-external-handoff.md](decisions/P7-external-handoff.md)。
- **可靠停止上报**：`StopOutbox` 遵循“先原子落盘、再按当前账号作用域发送”语义，支持登录/恢复/注销/退出/定时补发，并经 `WeakReferenceMessenger` 广播 `PlaybackStopped` 使相关缓存失效。

## 4. 网络、缓存与图片管线

### 4.1 Emby 网络与调度

- 双 `SocketsHttpHandler`（禁用自动重定向与 Cookie、启用 HTTP/2 与压缩）：API 客户端永不跟随重定向；图片客户端手动跟随同主机同端口重定向（防 `X-Emby-Token` 跨源泄露）。
- `RequestScheduler`：`metadata` 通道 4 并发（保留 1 路给 Foreground）、`reliability` 通道 2 并发；仅对 `idempotent: true` 的请求做单次重试，非幂等写操作（如 `RemoveFromRecentAsync` 的清除进度/兼容回退）显式关闭整组重试并带失败补偿。
- 凭据经 `WindowsCredentialStore` 写入 Windows 凭据管理器（`Mambo:emby-session:v1`，不保存密码）；所有日志经 `UrlRedactor` 脱敏。

### 4.2 SWR 查询缓存与持久化

- `QueryCache` 按账号隔离维护共享 SWR 观察，`Invalidate` 会立即作废当前在途 GET 并标记过期，避免写前迟到响应覆盖写后新数据，并对无活跃订阅者的空闲条目施加 64 项 LRU 上限；`QueryPersistence` 在静止 2 秒后将白名单首页/库首屏快照原子落盘，支持冷启动先渲染缓存再后台校验刷新。

### 4.3 高刷大库图片管线

- **Core 层**：`ImageFetcher` 按 Hero > Visible > Prefetch 优先级合并在途请求，最多 12 路 HTTP/2 并发。下载完成后将字节放入 64 MiB 内存 LRU 并交付解码。带 Tag 的图片进入单写入者队列，待写及在写合计上限为 32 项、32 MiB，满时跳过本次磁盘缓存。磁盘预算为 512 MiB，支持 8 路并发读；写入者累计写入 32 MiB 后检查预算。清缓存时统一失效旧代写入。
- **App 层**：
  - `DecodedImageCache`：UI 线程 O(1) 双层 LRU（**240 张强引用 + 512 张弱引用上限**），按 `(ImageRef, 物理像素宽)` 缓存并带代次隔离（换账号/清缓存立即失效）。
  - `ImageLoader`：卡片冷图每帧最多启动 4 个请求，同图同物理像素宽在途合并。创建 WinRT 流、写入和解码共用 6 路门控，流和位图在同一 UI 套间创建。已解码命中、Hero 和时间轴预览不排卡片队列。
  - `RemoteImage`：已有成图时调整窗口宽度防抖 **110ms** 避免拖拽风暴；滚动中或本地缓存命中直接落位，冷图只在静止且无父级转场时淡入；容器换绑或卸载时取消请求。

## 5. 界面、导航、动效与更新器

- **启动与单实例**：`Program.Main` 禁用 XAML 生成入口，依次执行更新恢复检查（`UpdateBootstrap`）→ COM 包装器初始化 → `SingleInstanceLifetime` 注册 → `DispatcherQueueSynchronizationContext` → 显式 DI 装配（无反射激活）→ 恢复窗口位置与主题 → 后台恢复会话、补发发件箱与检查更新。
- **自建导航与 6 页热缓存**：`Navigator` + `PageHost` 取代 `Frame`，LRU 保留最多 **6 个活跃页面实例**（首页常驻），返回活跃页瞬时恢复滚动与布局；淘汰页面从 ViewState 重建并由 `PagedScrollRestorer` 恢复偏移。
- **空间感转场与高刷滚轮**：
  - `BrowseTransitionCoordinator` + `PageHost` 驱动 GPU 合成空间转场（列表 ↔ 详情景深缩放、同级双向轻移、详情间横移）；`HeroBackdropPresenter` 作为窗口唯一背景宿主经表达式绑定随滚动同帧移动。
  - 浏览页与侧栏使用 `ScrollView`。`SmoothWheelScroller` 让一次连续滚轮共用一次合成器滚动，后续刻度叠加位移，反向从当前位置重新起步。列表虚拟化、滚动条与命中测试都跟随真实滚动位置；触控板、触摸、键盘保留原生行为。`ScrollHoverGuard` 在滚动期间和停下后 180ms 内抑制静止指针下卡片悬停抖动。
  - 最近播放移除卡片由 `ReflowAnimator` 执行 GPU FLIP 补位；侧栏由 `SidebarView` 驱动悬停磁吸与跨项液滴滑移。
  - 详细视觉令牌与 WinUI/AOT 避坑规则见 [decisions/visual-design-system.md](decisions/visual-design-system.md)。
- **播放层覆盖架构**：`PlayerOverlay` 作为 `ShellView` 的覆盖层与底层浏览页共存，通过 `PlayerFoldTransition` 执行 480ms Y 轴翻折切换；关闭时先停焦点并解绑 `VideoSurface`，冻结静态 XAML 退场后释放全部资源。
- **应用内组件更新**：`GitHubUpdateService` 校验公开稳定版 Releases 与双层 SHA-256，按 `app / runtime / mpv / assets / licenses` 五类组件复用本地未变文件；由独立 Native AOT 程序 `Mambo.Updater` 等待主进程退出后经 `UpdateTransaction` 执行备份、原子替换、清单核验与重启，详见 [decisions/component-updates.md](decisions/component-updates.md)。

## 6. 测试体系

- **单元测试（xUnit v3 / MTP）**：
  - `Mambo.Core.Tests`：纯核心层测试（不依赖 `Mambo.Player` 或 `libmpv`），覆盖地址/认证、选源与重定向、连播分页、会话状态机（FakeEngine + `FakeTimeProvider`）、发件箱、SWR 缓存时序/竞态/空闲淘汰、设置迁移、筛选/搜索、弹幕与组件更新事务。
  - `Mambo.App.Tests`：纯 C#（无 WinUI 依赖）应用层逻辑测试，覆盖 `Navigator`、`DecodedImageCache`、`PagedScrollRestorer`、`VideoFrameFit`、`BulletChatClock` 与 `BulletChatLanePlanner`。
  - `Mambo.Player.Tests`：覆盖无头真实 libmpv（`vo=null, ao=null, av://lavfi:testsrc`）、原生句柄探针、异常 ASS 自动兼容、外置 mpv 路径审批与命名管道 IPC、以及可选的本机 GPU 着色器验证（需 `MAMBO_TEST_GPU=1`）。
- **本机界面与原生播放诊断**：`scripts/test-*.ps1` 配合 `src/Mambo.App/Debug/` 在本机执行真实窗口、键鼠输入、AOT 冒烟与安装包生命周期验证；正式 Release 构建默认关闭 `MamboIncludeDiagnostics` 以裁剪诊断页面与烟测入口，如需对 AOT 产物执行诊断验收可显式传入 `-p:MamboIncludeDiagnostics=true`。
