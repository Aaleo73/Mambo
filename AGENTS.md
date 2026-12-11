# AGENTS.md

这个仓库是 Mambo（Windows 上的 Emby 媒体客户端）的 **WinUI 3 + C#/.NET 10 + libmpv** 实现，画面通过 mpv 的 `d3d11-output-mode=composition` 交换链挂到 `SwapChainPanel` 上。

## 开工前

- [docs/STATUS.md](docs/STATUS.md)：当前版本状态、待人工确认的【需用户】项与已知限制。
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)：现行模块架构、管线与约束。
- [docs/SPEC.md](docs/SPEC.md)：产品功能、Emby API 与交互行为规格。
- [docs/decisions/README.md](docs/decisions/README.md)：现行专题决策索引（早期阶段归档在 `docs/decisions/archive/`）。
- **【需用户】**：`docs/STATUS.md` 中标注【需用户】的人工观感、物理键鼠或真机验收不得用自动化结果代办。

## 已有用户授权

- **实际 Emby 服务器访问**：用户明确长期授权，可使用本机 Mambo 现有安全存储中的登录信息连接真实 Emby 服务器，进行浏览、播放、故障排查与技术验证，无需逐次询问。
- 凭据仅通过 Windows 凭据管理器读取；服务器地址、令牌、密码绝不得写入本文件、代码、日志、测试数据或提交信息。此授权不包括删除媒体、修改服务器权限或其他破坏性管理操作。

## 仓库与分支

- 界面、核心服务、播放器与更新器均在 `src/` 下，主分支 `main`，远端 `Aaleo73/Mambo`。
- 如需并行开发或隔离执行，使用任务分支和仓库外的 `../Mambo-worktrees/<任务名>`；禁止在主仓库内嵌套 worktree。

## 硬性约束

- **依赖边界**：`Mambo.App` 的界面代码（`Views/`、`ViewModels/`）只能依赖 `Mambo.Core.Contracts` 与 `VideoSurface` 的公开 API，不得引用 Core 的实现类、网络 DTO 或 Player 内部类型。
- **XAML 位置**：所有 XAML 只放在 `src/Mambo.App`。
- **敏感信息**：服务器地址、令牌、密码不得写入仓库、日志、测试数据或提交信息。
- **受锁定第三方文件禁区**：`LICENSES/` 与 `third_party/` 下受 SHA-256 锁定的许可文件、着色器与锁文件（见 `LICENSES/release-readiness.json`）不得随意删除、改写内容或转换换行符。
- **Native AOT 与 WinUI 铁律**（详见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#22-硬性边界与-native-aot-规则) 与 [docs/decisions/visual-design-system.md](docs/decisions/visual-design-system.md#4-winui-3--native-aot-前端实现铁律)）：
  - 互操作仅用 `[LibraryImport]` 与函数指针，不用 `[ComImport]`；JSON 一律走源生成；绑定只用 `{x:Bind}` 与 partial 类型。
  - 从 `ResourceDictionary` 获取 WinRT 引用类型（`Style`、`DataTemplate`、`FontFamily`、`Brush`、`SolidColorBrush`）必须经 `XamlResources` 使用 `.As<T>()`，禁止直接强转。
  - 对使用交接 Visual 动画的元素，禁止叠加 XAML `OpacityTransition` / `ScaleTransition`；`ItemsRepeater` 模板子元素状态禁止用 `ConditionalWeakTable` 存储。
- **旧项目边界**：不从历史 Tauri 仓库复制代码或资产（字体使用本仓库 `MiSans`）。
- **提交质量**：不要提交编译不过或测试失败的代码；未经用户明确要求不推送远端。

## 工具链与常用命令（纯命令行，不依赖 Visual Studio IDE）

- 获取 libmpv：`pwsh scripts/fetch-libmpv.ps1`（需联网，按 lock 校验 SHA-256）
- 构建：`dotnet build -p:Platform=x64`
- 测试：`dotnet test`
- 运行（假数据模式加 `-- --fake`）：`dotnet run --project src/Mambo.App -p:Platform=x64 -- --fake`
- 排查 XAML/构建问题：加 `-bl` 生成二进制日志

## 约定

- **语言**：界面文案与错误信息用简体中文，代码标识符用英文。
- **C#**：遵循 `.editorconfig`（Nullable 开启、文件范围命名空间、4 空格缩进；ViewModel 用 CommunityToolkit.Mvvm partial 属性）。
- **提交**：中文 conventional commits，scope 标明模块，如 `feat(core): …`、`fix(player): …`、`refactor(ui): …`、`docs: …`、`ci: …`。
- **决策记录**：重要的长期技术决策记录在 `docs/decisions/` 并在 `docs/decisions/README.md` 登记，写清决定、原因、限制与未验收项，不记录逐轮验收流水。
