# Mambo

Windows 上的 Emby 媒体客户端，使用 WinUI 3、C# / .NET 10 和 libmpv。支持大库流畅浏览、高刷平滑滚轮、筛选搜索、空间感页面转场、内置硬件加速播放、外部 mpv 接管、弹幕、本地受管字幕与按内容记忆的画质模式。

支持 Windows 10 22H2 / Windows 11 x64。

## 仓库结构

界面、内部服务、播放器与更新器都在本仓库 `src/` 下，主分支为 `main`：

- `src/Mambo.App`：WinUI 3 页面、窗口、动效与视频合成显示层。
- `src/Mambo.Core`：Emby API、登录与凭据、资料库、SWR 缓存、图片管线、播放会话、弹幕与更新事务。
- `src/Mambo.Player`：内置 libmpv（D3D11 composition）与外置 mpv JSON IPC 引擎。
- `src/Mambo.Updater`：独立 Native AOT 原位更新器。
- `tests/`：xUnit v3 自动化测试；`scripts/`、`installer/`、`.github/`：构建、验证、打包与发布。
- `third_party/`、`LICENSES/`：按 SHA-256 锁定的原生运行时、画质着色器与第三方许可。
- `docs/`：[架构](docs/ARCHITECTURE.md)、[行为规格](docs/SPEC.md)、[当前状态](docs/STATUS.md)、[决策索引](docs/decisions/README.md)与发行说明。

## 本地开发

需要 .NET 10 SDK（由 `global.json` 锁定）、Windows SDK 与 Visual Studio Build Tools 的 C++ Native AOT 工具链；不依赖 Visual Studio IDE。

```powershell
pwsh scripts/fetch-libmpv.ps1
dotnet restore --locked-mode
dotnet build -p:Platform=x64
dotnet test
dotnet run --project src/Mambo.App -p:Platform=x64 -- --fake
```

正式运行时在设置页输入服务器地址与账号。凭据保存在 Windows 凭据管理器中，切勿将服务器地址、令牌或密码提交到仓库。

## 更新与发布

设置页提供「启动时自动检查更新」「检查更新」「下载更新」「重启并更新」与发行页入口。客户端仅读取本仓库公开稳定版 Releases，清单、组件包与文件均经过双层 SHA-256 校验，自动复用本地未变化的组件，原位更新并保留账号、设置与受管字幕（安装版保留目录与卸载项，便携版保持便携）。

本地构建安装包与组件包：

```powershell
pwsh scripts/publish.ps1 -Version 0.2.1 -Installer -UpdateRepository Aaleo73/Mambo
```

下载入口见 [GitHub Releases](https://github.com/Aaleo73/Mambo/releases)：普通安装使用 `setup.exe`，免安装使用 `portable.zip`。内置播放器采用带完整匹配源码、补丁、构建记录与 Rust 锁定依赖的 MSYS2 原生运行时，源码由 `sources.zip` 与 `native-sources-*.zip` 组成并附 `SHA256SUMS.txt` 校验，详见 [原生源码与发布记录](docs/decisions/native-distribution.md) 与 [应用内组件更新](docs/decisions/component-updates.md)。

## 许可

Mambo 采用 GPL-3.0-or-later。第三方组件保留各自许可，见 [LICENSE](LICENSE)、[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 和 [LICENSES](LICENSES)。
