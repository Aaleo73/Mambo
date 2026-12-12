# Mambo 当前状态

> 开工前先看这里，区分“已发布/已自动验证”与“仍待人工确认的【需用户】项”。架构设计见 [ARCHITECTURE.md](ARCHITECTURE.md)，行为规格见 [SPEC.md](SPEC.md)，专题决策见 [decisions/README.md](decisions/README.md)。

## 当前版本

- **最新发布**：[v0.2.0](releases/v0.2.0.md)（2026-12-11）——整站前端视觉轻量化重构、大库性能与 165Hz 平滑滚轮优化、GPU 空间感页面转场与 6 页热缓存、Native AOT 资源强转修复。
- **开发分支最新进展（`main`，未发布）**：完成侧栏悬停磁吸/液滴滑移、最近播放卡片移除 + FLIP 补位动效，并完成全仓系统整理：重写并归档文档体系、补齐 CI Native AOT 门禁与最小权限发布流、修复更新器事务/TOCTOU/缓存上限/播放关闭与 IPC 竞态、将正式 Release 构建与 `Debug/` 诊断工具解耦，并拆分前后端大文件与单元测试工程。

## 大库浏览性能（开发版）

首页按可见区域预加载相邻媒体库，不再启动时读取所有库的「最新」。资料库在展开筛选面板时补全选项，翻页整批追加卡片。滚动时海报分帧加载，命中已解码缓存直接显示。无窗口 CI 用例按每页 60 项加载 5,000 项，要求投影恰好 5,000 张卡片、遍历旧卡片 0 次，并检查刷新、去重及最近播放移除失败后的恢复。

- **测量环境**用 `5a63aca` 的浏览实现和候选版在同机同 SDK 10.0.405、x64 Release Native AOT 下启用相同的计时探针，使用 5,000 项假电影库，视口约 1,276 × 691 DIP、缩放 150%、刷新率 165 Hz。每版五轮交错运行，各指标取五轮中位数。帧间隔来自 XAML 回调。
- **早期对照**中，启动后立即切库时，追加 60 项对旧卡片的检查从 120 次降到 0 次。跨分页滚动 P95 从 16.56 ms 降到 13.72 ms，峰值私有内存从 304.2 MiB 升到 316.9 MiB。首批卡片和首屏 90% 海报就绪时间分别从 256/375 ms 升到 298/548 ms。从已加载首页切库时，中段和底部滚动超过回归线。排查发现假服务为每张电影海报扫描演员，测量代码也会在滚动中遍历可视树。后续对照在两版中同时去掉这两项干扰。假服务仍现场生成 BMP。
- **真实图片管线的本地 HTTP 对照**使用独立磁盘目录和 256 KiB 响应，各场景预热一次、测五次。正文读完至字节交付的中位数，普通写入从 4.77 ms 降到 0.16 ms，触发淘汰从 3.95 ms 降到 0.20 ms。该口径止于解码前。测试验证了新缓存实例可从磁盘读回图片。
- **启动与播放回归**使用真实账号的缓存首页，每版启动三次，窗口与首页中位数分别从 684/961 ms 变为 701/832 ms。两版均超出现有的 600/800 ms 目标。两版各播放同一 4K HEVC HDR10 本地样片一次，交换链和三档画质检查通过。引擎创建至首次 `PlaybackRestart` 分别为 3,148 ms 和 2,388 ms。

## 尚未完成的人工验收【需用户】

标【需用户】的项需要真实服务器、人工观感或物理键鼠环境，不得用自动化结果替代。

| 项 | 待人工确认内容 | 记录 |
|---|---|---|
| v0.2.0 全站视觉与动效手感【需用户】 | 在真实窗口核对浅色/深色/高对比度主题下的首页、资料库、搜索、详情、播放页与设置页观感及动效手感（含新增的侧栏液滴滑移与最近播放移除补位） | [视觉规范与动效](decisions/visual-design-system.md) |
| 播放页圆角黑框与控制体验【需用户】 | 真实 Emby 与不同 DPI/HDR 显示器下核对选集展开/收起的共同圆角、黑边内字幕、音量向上悬浮滑块跨区拖动，以及进度条/标题栏焦点后的左右键 5 秒跳转与长按连发 | [player-card-frame](decisions/player-card-frame.md)、[playback-tracks](decisions/playback-tracks.md) |
| 字幕、音轨与异常 ASS 兼容【需用户】 | 真实片库复验单字幕/批量字幕拖入、重启采用、晚到服务器外挂、手选保护、暂停时 SRT/ASS 样式效果，以及异常内封 ASS 快速选轨/连播观感 | [playback-tracks](decisions/playback-tracks.md)、[ass-subtitle-compatibility](decisions/ass-subtitle-compatibility.md) |
| 长篇剧集分页与真实大库浏览【需用户】 | 在真实片库核对长剧分页定位、组合筛选响应、滚过分页边界及回滚时的物理滚轮手感 | [episode-pagination](decisions/episode-pagination.md)、[library-filter-responsiveness](decisions/library-filter-responsiveness.md) |
| 真实服务器核心播放链路【需用户】 | 直链播放、302 CDN 重定向、强制转码、整季连播、断网恢复，并在 Emby 后台核对会话、进度与已播放标记 | [SPEC.md](SPEC.md#a9-播放) |

## 长期已知限制

- **NVIDIA App 注入句柄增长**：装有 NVIDIA App（`nvspcap64.dll`）的机器上，每次新建 D3D11 composition 设备会留下 1 个 Section 与 1 个 Mutant 句柄（重启应用清空）。经独立探针证实为第三方注入模块行为，非 Mambo/WinUI/libmpv 泄漏；`test-video-lab.ps1 -RequireStableResources` 在这类机器上仍会失败，详见 [P0-video-spike](decisions/P0-video-spike.md)。
- **冷机启动与非 NVIDIA GPU**：启动性能（500–620ms）与画质模式着色器目前仅在本机热缓存与 RTX 4060 环境验证，冷机首次启动及 AMD/Intel 显卡尚未实测（见 [video-quality-modes](decisions/video-quality-modes.md)）。
- **干净系统安装器**：安装包仅在本机验证安装、升级与卸载；干净虚拟机验证已按用户要求取消。

## 常用构建与验证命令

```powershell
# 获取锁定的 libmpv 原生运行时
pwsh scripts/fetch-libmpv.ps1

# 标准构建与单元测试
dotnet build -p:Platform=x64
dotnet test

# 假数据模式运行
dotnet run --project src/Mambo.App -p:Platform=x64 -- --fake

# 本机定向验收（需保持窗口在前台；加 -Aot 或 -AppDirectory 验带诊断开关构建的 Native AOT 产物）
pwsh scripts/test-player-controls.ps1
pwsh scripts/test-ui-lab.ps1               # 支持 -Focus All|InputCaret|LibraryFilters|HomeScroll|Performance
pwsh scripts/test-ui-lab.ps1 -Focus HomeScroll  # 24 个假库，连续模拟滚轮刻度至末行再反向，记录 XAML 帧间隔
pwsh scripts/test-ui-lab.ps1 -Aot -Focus Performance
# 使用两份包含同版探针的诊断 AOT 目录，固定显示器、缩放和窗口大小。可加 -FromStartup 测刚启动即切库。
pwsh scripts/compare-library-performance.ps1 -BaselineDirectory <基线目录> -CandidateDirectory <候选目录>

# 打包发布（自动处理 vswhere PATH、Native AOT、更新器、组件包与安装包）
pwsh scripts/publish.ps1 -Version 0.2.0 -Installer -UpdateRepository Aaleo73/Mambo
```

## 历史发布记录

各历史版本的详细变更与验证记录均保存在 `docs/releases/`（[v0.2.0](releases/v0.2.0.md)、[v0.1.9](releases/v0.1.9.md)、[v0.1.8](releases/v0.1.8.md)、[v0.1.7](releases/v0.1.7.md)、[v0.1.6](releases/v0.1.6.md)），更早期重构阶段过程文档归档在 [docs/decisions/archive/](decisions/archive/) 及 Git 标签（`v0.1.0–v0.2.0`、`qt-prototype`）。
