# Mambo 当前状态

> 开工前先看这里，区分“已发布/已自动验证”与“仍待人工确认的【需用户】项”。架构设计见 [ARCHITECTURE.md](ARCHITECTURE.md)，行为规格见 [SPEC.md](SPEC.md)，专题决策见 [decisions/README.md](decisions/README.md)。

## 当前版本

- **开发版（未发布）** 内置播放支持 [Windows 系统媒体键](decisions/system-media-controls.md)、[画中画](decisions/picture-in-picture.md)、[F1 快捷键速查](decisions/player-shortcuts.md)、[手动跳过片头、片尾提示与取消连播](decisions/episode-playback.md)和[双字幕](decisions/secondary-subtitles.md)。详情页可为当前待播条目选择媒体版本。资料库自适应海报按 8 个物理像素向上取整，减少相邻尺寸重复解码。
- **开发版（未发布）** 跳转后按播放器实际位置上报。清除续播前先确认同一条目的旧停止记录。停播或清除后，资料库、筛选和搜索结果保留已加载的分页。首页和最近播放页按需补查剧名与图片。详见[进度同步与停止记录恢复](decisions/stop-recovery.md)。
  - 其他改进包括账号隔离、设置恢复、连播、字幕和关窗清理。启动时后台读取账号快照，首页按需加载。设置文件过新或不可读时保留原件，停止记录超限时仍可补发已保存的记录。详见[设置恢复](decisions/settings-recovery.md)。
- **最新发布**：[v0.2.1](releases/v0.2.1.md)（2026-12-12）——全库搜索与滚动自动分页、播放时间轴预览、移除最近播放记录，以及大库浏览、侧栏切换和更新可靠性改进。

## 自动验证的限制

- 缓存启动目标为窗口 600 ms、首页 800 ms。[本轮诊断 AOT 采样](research/2026-12-12-desktop-playback.md)共 15 次，窗口 7 次达标、首页 13 次达标，10 次续播联网均返回有效结果。未清系统文件缓存，冷机表现未知。
- 并行编译期间曾分别出现一次 720p 清晰模式回退和一次字幕切换测试失败。独立复测通过，原因未确认。
- 本地连播和自动化控件检查不能代替真实服务器的进度核对、物理输入和画面验收。
- 跳过片头需要服务器返回可归属当前版本的成对标记。无标记时保留最后 20 秒的连播提示。副字幕暂限 SRT、SubRip、VTT、WebVTT 文本轨，仅在本集有效。

## 尚未完成的人工验收【需用户】

标【需用户】的项需要真实服务器、人工观感或物理键鼠环境，不得用自动化结果替代。

| 项 | 待人工确认内容 | 记录 |
|---|---|---|
| 系统媒体键与小窗【需用户】 | 窗口最小化或失焦后用实体媒体键、耳机按键测试播放和切集。跨不同 DPI 的显示器拖动、缩放画中画，核对恢复后的窗口、字幕和焦点 | [系统控制](decisions/system-media-controls.md) · [画中画](decisions/picture-in-picture.md) |
| 版本、片头、连播与字幕【需用户】 | 核对真实多版本节目的画面、音轨、字幕与预览归属。在带标记的片源上确认跳过片头、取消连播和进度。检查双字幕与弹幕、特效字幕、黑边的遮挡 | [连播](decisions/episode-playback.md) · [副字幕](decisions/secondary-subtitles.md) |
| v0.2.0 全站视觉与动效手感【需用户】 | 在真实窗口核对浅色/深色/高对比度主题下的首页、资料库、搜索、详情、播放页与设置页观感及动效手感（含新增的侧栏液滴滑移与最近播放移除补位） | [视觉规范与动效](decisions/visual-design-system.md) |
| 播放页圆角黑框与控制体验【需用户】 | 真实 Emby 与不同 DPI/HDR 显示器下核对选集展开/收起的共同圆角、黑边内字幕、音量向上悬浮滑块跨区拖动，以及进度条/标题栏焦点后的左右键 5 秒跳转与长按连发 | [player-card-frame](decisions/player-card-frame.md)、[playback-tracks](decisions/playback-tracks.md) |
| 字幕、音轨与异常 ASS 兼容【需用户】 | 真实片库复验单字幕/批量字幕拖入、重启采用、晚到服务器外挂、手选保护、暂停时 SRT/ASS 样式效果，以及异常内封 ASS 快速选轨/连播观感 | [playback-tracks](decisions/playback-tracks.md)、[ass-subtitle-compatibility](decisions/ass-subtitle-compatibility.md) |
| 长篇剧集分页与真实大库浏览【需用户】 | 在真实片库核对长剧分页定位、组合筛选响应、滚过分页边界及回滚时的物理滚轮手感 | [episode-pagination](decisions/episode-pagination.md)、[library-filter-responsiveness](decisions/library-filter-responsiveness.md) |
| 真实服务器核心播放链路【需用户】 | 直链播放、302 CDN 重定向、强制转码、整季连播、断网恢复，并在 Emby 后台核对会话、进度与已播放标记 | [SPEC.md](SPEC.md#a9-播放) |

## 长期已知限制

- **NVIDIA App 注入句柄增长**：装有 NVIDIA App（`nvspcap64.dll`）的机器上，每次新建 D3D11 composition 设备会留下 1 个 Section 与 1 个 Mutant 句柄（重启应用清空）。经独立探针证实为第三方注入模块行为，非 Mambo/WinUI/libmpv 泄漏；`test-video-lab.ps1 -RequireStableResources` 在这类机器上仍会失败，详见 [P0-video-spike](decisions/P0-video-spike.md)。
- **冷机启动与非 NVIDIA GPU**：启动性能与画质模式着色器目前仅在本机热缓存与 RTX 4060 环境验证，冷机首次启动及 AMD/Intel 显卡尚未实测（见 [video-quality-modes](decisions/video-quality-modes.md)）。
- **干净系统安装器**：安装包仅在本机验证安装、升级与卸载；干净虚拟机验证已按用户要求取消。

## 常用构建与验证命令

```powershell
# 获取锁定的 libmpv 原生运行时
pwsh scripts/fetch-libmpv.ps1

# 标准构建与单元测试
dotnet build -p:Platform=x64
dotnet test

# 可选媒体专项，完整运行需要 Windows、libmpv 和可用的 D3D11 GPU
pwsh scripts/test-media-diagnostics.ps1   # -Suite Images、Sessions、Native、Gpu 或 Quality

# 假数据模式运行
dotnet run --project src/Mambo.App -p:Platform=x64 -- --fake

# 真实账号的缓存首页，按启动、首页、进程退出三项检查
pwsh scripts/test-startup.ps1 -AppDirectory <诊断版目录> -Runs 5  # 使用同版本诊断包，可加 -Aot 要求 Native AOT
pwsh scripts/test-startup.ps1 -Aot -Runs 3 -MeasureContinueNetwork  # 单独测量续播行联网刷新，不将缓存命中计为网络结果

# 本机定向验收（需保持窗口在前台；加 -Aot 或 -AppDirectory 验带诊断开关构建的 Native AOT 产物）
pwsh scripts/test-player-controls.ps1     # 加 -PointerInput 验证短按、长按倍速和双击全屏；-KeyboardInput 验证快捷键
pwsh scripts/test-ui-lab.ps1 -Focus ImageResolution  # 固定尺寸精度和自适应海报解码次数对照
pwsh scripts/test-ui-lab.ps1 -Focus PlaybackRefresh  # 停播同步和详情版本选择
pwsh scripts/test-native-overlay.ps1       # 本地样片的交换链、画中画与主副字幕
pwsh scripts/test-ui-lab.ps1 -Focus Shutdown  # 无账号启动、假账号刷新、注销与播放中退出
pwsh scripts/test-ui-lab.ps1 -Focus Shutdown -InjectShutdownFailure  # 要求捕获指定释放故障并正常退出
pwsh scripts/test-video-lab.ps1 -NoAudio -Cycles 1  # 本地样片和画面解绑
pwsh scripts/test-playback-lab.ps1 -Stress  # 本地样片，复用同一引擎连续切集 200 次
pwsh scripts/test-ui-lab.ps1 -Focus HomeScroll  # 24 个假库，连续模拟滚轮刻度至末行再反向，记录 XAML 帧间隔
pwsh scripts/test-ui-lab.ps1 -Aot -Focus Performance
# 使用两份包含同版探针的诊断 AOT 目录，固定显示器、缩放和窗口大小。可加 -FromStartup 测刚启动即切库。
pwsh scripts/compare-library-performance.ps1 -BaselineDirectory <基线目录> -CandidateDirectory <候选目录>

# 打包发布（自动处理 vswhere PATH、Native AOT、更新器、组件包与安装包）
pwsh scripts/publish.ps1 -Version 0.2.1 -Installer -UpdateRepository Aaleo73/Mambo
```

## 历史发布记录

各历史版本的详细变更与验证记录均保存在 `docs/releases/`（[v0.2.1](releases/v0.2.1.md)、[v0.2.0](releases/v0.2.0.md)、[v0.1.9](releases/v0.1.9.md)、[v0.1.8](releases/v0.1.8.md)、[v0.1.7](releases/v0.1.7.md)、[v0.1.6](releases/v0.1.6.md)），更早期重构阶段过程文档归档在 [docs/decisions/archive/](decisions/archive/) 及 Git 标签（`v0.1.0–v0.2.1`、`qt-prototype`）。
