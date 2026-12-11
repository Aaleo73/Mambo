# Mambo 状态

当前进度和尚未完成的验收。开工前先看这里；完成一项后在这里更新，验证细节记在 `docs/decisions/` 对应的记录里。

最新发布版本为 [v0.2.0](https://github.com/Aaleo73/Mambo/releases/tag/v0.2.0)（2026-12-11），包含整站前端视觉重构、大库性能与 165Hz 平滑滚动优化，以及 GPU 空间感页面转场。模块设计见 [ARCHITECTURE.md](ARCHITECTURE.md)，行为规格见 [SPEC.md](SPEC.md)。

逐轮验收的原始记录（候选构建编号、截图、报告文件路径、各阶段任务清单）已从文档中移除。需要追溯时查看 `v0.1.7` 标签下的 `docs/PLAN.md`、`docs/decisions/` 和 `docs/handoff/`。

## 尚未完成的验收

标【需用户】的项需要用户参与（真实服务器、人工观感、物理键鼠），不要用自动化结果代替，也不要擅自代办。

2026-10-07，用户确认此前列出的【需用户】人工验收全部通过。用户给的是整体结论，没有逐项记录；这些项已移到「已完成」。之后新增的功能仍按同样的规则登记。

| 项 | 待办 | 记录 |
|---|---|---|
| 界面减重与动效补充【需用户】 | 在真实窗口里与 Salt Player 并排确认观感和动效手感；高对比度主题、搜索页、筛选片、对话框和播放页没有实际查看，深色主题只看了设置页，完整界面回归和 AOT 构建没有跑 | [界面减重与动效补充](decisions/visual-lightening.md) |
| 异常内封 ASS 自动兼容【需用户】 | 真实窗口里复验快速选轨、关闭、恢复和连播的观感，覆盖不同 DPI、字体和 ASS 特效；服务器两集原片自动恢复及截图已验证 | [ASS 自动兼容](decisions/ass-subtitle-compatibility.md) |
| 详情页拖动与播放设置【需用户】 | 真实片库确认演职人员按住左右拖动、滚轮上下滚页；确认内置/外置切换时路径行显隐、首次外置配置，以及软解/硬解的实际播放体验 | [详情与设置交互](decisions/detail-settings-interaction.md) |
| 播放进度快捷键【需用户】 | 使用本轮新构建在真实播放中复验左右键每次跳转 5 秒和长按连发，覆盖焦点留在进度条或标题栏后的操作 | [P4–P6 集成](decisions/P4-P6-integration.md) |
| 播放页圆角黑框【需用户】 | 真实 Emby 下复验选集展开 / 收起后的共同圆角，覆盖近似铺满、控制条底角与黑边内字幕；不同 DPI、HDR 显示器及背景下复验 | [player-card-frame](decisions/player-card-frame.md) |
| 字幕与音轨体验【需用户】 | 真实 Emby 上拖入单字幕/多集字幕、重启后采用、晚到服务器外挂与手选保护；暂停时检查 SRT/ASS 字体、描边、位置和覆盖效果；实际键鼠输入及高 DPI 布局，包括音量向上展开、跨入滑块和拖出释放，以及选集展开/收起和窗口缩放后的画面覆盖 | [playback-tracks](decisions/playback-tracks.md) |
| 5000 项资料库滚动 60 fps | GPU 呈现帧率没有验收：本机没有 PresentMon，当前账户也没有启动实时 ETW 跟踪的权限。已测的是 UI 回调间隔，不等于呈现帧率 | [P4–P6 集成](decisions/P4-P6-integration.md) |
| 长篇剧集分页 | 真实片库复验。需要真实服务器，但原先没有标【需用户】，不确定是否包含在 2026-10-07 的确认里 | [episode-pagination](decisions/episode-pagination.md) |
| 筛选响应优化 | 真实服务器耗时复验。同上 | [library-filter-responsiveness](decisions/library-filter-responsiveness.md) |

## 已知限制

- **系统键盘诊断稳定性**：v0.1.8 发布验证中出现过输入获取中止和一次音量按键断言失败；同一 AOT 候选包随后连续两轮完整通过 80 项检查，原因尚未确定。失败报告已保留，真实键鼠体验仍按上方【需用户】项复验。
- **v0.1.9 完整界面回归**：AOT 候选的三轮完整界面输入回归均被资源管理器或终端抢占前台中断，未取得完整通过结论，报告已保留；独立 50 项播放控件检查及实际本地视频播放、连播、上报、画面解绑已通过。已有 Debug 完整界面回归结论不等同于本轮 AOT 验收。
- **硬件渲染的句柄增长**：装有 NVIDIA App 的机器上，每次播放多一个 Section 和一个 Mutant 句柄。它们是 NVIDIA App 注入的 `nvspcap64.dll` 打开后没有关闭的，不是 Mambo、WinUI 或 libmpv 的泄漏；探针测到每次还多几十 KB 内存，重启应用清空，接受为已知限制。`test-video-lab.ps1 -RequireStableResources` 在这类机器上会继续失败。见 [P0 视频技术验证](decisions/P0-video-spike.md)。
- **启动耗时**：热文件缓存下达标（窗口 Loaded 501–567 ms，缓存首页 565–623 ms）。更新后第一次启动和冷机启动没有测。
- **画质模式**：只在本机 RTX 4060 上测过，AMD、Intel 显卡和专用显存没有测。见 [画质模式](decisions/video-quality-modes.md)。
- **安装包**：只在本机验证过安装、升级、卸载；干净系统（专用虚拟机）验收已按用户要求取消。见 [P8-packaging](decisions/P8-packaging.md)。

## 已完成

| 项 | 完成 | 记录 |
|---|---|---|
| 阶段 6B：空间感页面转场、6 页热缓存与窗口缩放防抖（实现与自动验证） | 2026-12-11，`PageHost` 与 `BrowseTransitionCoordinator` 升级为纯 GPU 合成空间转场（列表 ↔ 详情景深缩放、同级双向轻移、详情间横移），页面热缓存扩至 6 页；`RemoteImage` 已有成图时调整窗口宽度防抖 110ms；修复 `ImageLoader.FetchStreamAsync` 跨套间流创建偶发死锁。Debug 与 Release Native AOT 均 0 错误、0 裁剪告警，799 项测试与 9 项 Native AOT 冒烟全部通过，用户已实机体验确认 | [发行说明 v0.2.0](releases/v0.2.0.md) |
| 阶段 6A：大库性能、图片缓存与 165Hz 平滑滚轮优化（实现与自动验证） | 2026-12-11，完整保留窗口 `DesktopAcrylicController` 亚克力材质；`DecodedImageCache` 升级为 O(1) 双层 LRU（240 强引用 + 512 弱引用），`ImageLoader` 增加在途合并与 6 路并发解码门控，`ImageByteCache` 改为 8 路并发读与访问时间节流，`ImageFetcher` 并发提升至 12；`LibraryViewModel` 增量扫描筛选项，移除卡片进度条冗余离屏阴影；新增 `SmoothWheelScroller` 与 `ScrollHoverGuard`，本机 165Hz 实测 5,000 项滚动中位帧间隔 6.09ms，用户已实机体验确认 | [发行说明 v0.2.0](releases/v0.2.0.md) |
| 阶段 5：去除白底胶囊块、设置/弹窗收尾与 AOT 全量回归（实现与自动验证） | 2026-12-11，将浅色分段滑块 `SegmentThumbBrush` 由纯白块改为无框中性轻雾底（设置页分段选择与播放页选集切换一并生效）；设置页改为固定页头并收轻分割线，弹窗/通知圆角收敛至 14，海报评分胶囊补齐高对比度系统色令牌；并在 Native AOT 实机冒烟中修复 5 处 CsWinRT `ResourceDictionary` 引用类型强转问题（收口至 `XamlResources`）。Debug 与 Release Native AOT 均 0 错误、0 裁剪告警，799 项单元测试及全部 10 项 Native AOT 专项（首页、播放、详情、浏览、筛选、设置、巡检、播放控件、画质、弹幕）100% 通过；真实窗口观感见上方验收 | [界面减重与动效补充](decisions/visual-lightening.md#阶段-5去除白底胶囊块设置弹窗收尾与-native-aot-全量验证) |
| 阶段 4：首页、通用卡片与资料库/搜索页抛光（实现与自动验证） | 2026-12-11，统一首页 `HeroInfoPanel` 为 24px 左网格线单轴排版；`LandscapeCard` 快捷播放钮改为悬停/聚焦 GPU 轻现，与 `PosterCard` 一并补齐半透深底轨进度条；`PosterCard` 评分角标改为右上角轻透悬浮胶囊避开进度条；资料库筛选增加激活指示点、撤除分组硬横线、芯片默认边框以及「正在加载筛选项…」「正在筛选…」提示行，并将页头数量统一为 `xx 项`；搜索页改为固定页头补齐搜索词与分组计数并留足首行悬停空间。构建 0 错误，799 项单元测试及阶段 1/3/4 与资料库筛选专项回归全部通过，浅/深色截图已复核；真实窗口观感见上方验收 | [界面减重与动效补充](decisions/visual-lightening.md#阶段-4首页-hero通用卡片与资料库--搜索页抛光) |
| 阶段 3：详情页杂志式重排与剧集卡精修（实现与自动验证） | 2026-12-10，将详情页 Hero 收拢为统一 24px 左网格线的单轴排版（底部贴齐 Logo、评分/元数据紧贴其下、单行集数与剩余时长、可展开/收起简介、44px 主白胶囊与无框轻透磨砂白玻璃「↺ 从头播放」并列）；剧集卡片撤除 -6px 溢出灰底板改为剧照内轮廓环 + 标题圆点，补齐带底轨进度条并改为悬停/聚焦 GPU 轻现快捷播放钮；季切换改为无框文字页签 + 底部细短线，同步重构公共横轨 `RailScroller` 为物理阻尼惯性拖动（消除松手倒吸乱跳）。构建 0 错误，799 项单元测试及详情页/首页专项全部通过，浅/深色剧集与电影截图已复核；真实窗口观感见上方验收 | [界面减重与动效补充](decisions/visual-lightening.md#阶段-3详情页杂志式左对齐重排剧集卡片与分段季栏) |
| 阶段 2：播放页轻盈化重构（实现与自动验证） | 2026-12-10，按「原生主题通透外壳 + 无框轻盈底栏」重构播放页：保留窗口与选集侧栏的浅/深原生主题亚克力连续感，选集侧栏采用无硬外框排布、分段网格/列表切换、柔和方块与固定宽集号对齐列表；画面内撤除厚黑墙与深灰盒子，按钮行居上、3→5px 进度条置底，38px 柔光玻璃播放钮、60px 轻烟中央播放章，悬浮音量与 5 项功能面板全部紧贴按钮正上方 8 DIP 齐平展开，并精修字幕 6 色快捷色板与状态卡。构建 0 错误；浅/深主题保持、播放控件、画质界面与弹幕回归全部通过，实机截图已复核；真实窗口观感见上方验收 | [界面减重与动效补充](decisions/visual-lightening.md#阶段-2播放页轻盈化重构原生主题外壳与无框通透控制层) |
| 阶段 1：底座细节与无框流体轮播圆点（实现与自动验证） | 2026-12-10，首页标题栏轮播指示器重做为无外框、无进度条的等距流体圆点（GPU 液滴式前伸后收弹性滑移 + 相邻圆点同步让位 + 悬停/聚焦轻现左右箭头），Hero 前景切换补齐同向滑入；新增轻量化 `ToggleSwitch` 模板，收轻卡片描边与标题栏片名字重。构建 0 错误，首页轮播、设置开关、弹幕与播放控件专项通过，浅色/深色截图已复核；真实窗口观感见上方验收 | [界面减重与动效补充](decisions/visual-lightening.md#阶段-1底座细节开关与首页无框流体轮播圆点) |
| 应用下拉菜单统一（实现与自动验证） | 2026-12-10，按「轻控件 + 悬浮轻菜单」重做资料库排序、设置选项、字幕字体和播放控制条面板：收起态回归周围轻材质与圆角，菜单留出间距并使用同心圆角（10/6）、柔化阴影与合成器同步动效，播放面板移除异形拼接并补齐对称退场。构建 0 错误；假片库下设置 16 项、播放控件、画质界面、弹幕与轨道面板专项均通过，浅色/深色截图已复核；真实窗口观感仍见上方验收 | [界面减重与动效补充](decisions/visual-lightening.md#悬浮下拉菜单统一) |
| v0.1.9 发布 | 2026-10-08，构建与发布工作流成功，12 项发行资产已公开并核验摘要；主源码和应用文件逐项校验通过，自动更新最新版已确认。本地 AOT 冒烟及隔离安装、升级、卸载通过；完整界面输入回归的前台中断限制见上方 | [发行说明与核验范围](releases/v0.1.9.md) |
| 异常内封 ASS 自动兼容（实现与自动验证） | 2026-10-08，自动补齐格式头里带完整对白却缺事件声明的内封 ASS，在内存中加载并保留原轨道身份；构建 0 警告、0 错误，799 项测试通过、23 项既有专项跳过（新增 13 项回归），AOT 发布构建通过；实际服务器两集原片的双语显示已复验。v0.1.9 发布，真实窗口观感见上方【需用户】 | [ASS 自动兼容](decisions/ass-subtitle-compatibility.md) |
| 详情页拖动与播放设置（实现与自动验证） | 2026-10-08，演职人员改用拖动轨道，滚轮留给整页；mpv 路径只在选择外置时显示，支持未验证时先配置；解码改为软解/硬解下拉菜单并保留旧偏好。构建 0 警告、0 错误；786 项测试通过、23 项既有专项跳过；Debug 完整界面回归通过，浅色/深色设置页截图已检查。v0.1.9 发布，真实体验见上方【需用户】 | [详情与设置交互](decisions/detail-settings-interaction.md) |
| v0.1.8 发布与分支收拢 | 2026-10-08，12 项发行资产已公开，自动更新最新版已确认；AOT 冒烟与隔离安装、升级、卸载通过。6 个临时分支和 5 个工作树已清理，诊断资料保留在本地归档 | [发行说明与核验范围](releases/v0.1.8.md) |
| P0 工具链、骨架与视频技术验证 | 2026-10-02，用户批准携遗留项进入 P1 | [P0-video-spike](decisions/P0-video-spike.md) |
| P1a 契约与假实现 | 2026-10-02，契约 v1 冻结 | [P1a-contracts](decisions/P1a-contracts.md) |
| P1 Core 平台层 | 2026-10-02，用户确认真实登录、列库、重启恢复 | [P1-core-platform](decisions/P1-core-platform.md) |
| P2 设计稿 | 2026-10-02，用户确认定稿 | [P2-design](decisions/P2-design.md) |
| P3 播放引擎与会话 | 2026-10-02，用户确认真实服务器验收 | [P3-playback](decisions/P3-playback.md) |
| P7 外部播放器 | 2026-10-05，改为外置 mpv 接管 | [P7-external-handoff](decisions/P7-external-handoff.md)、[P7-external-player](decisions/P7-external-player.md)、[P7-external-process-smoke](decisions/P7-external-process-smoke.md) |
| P8 本地打包交付 | 2026-10-03 | [P8-packaging](decisions/P8-packaging.md)、[P8-installer-validation](decisions/P8-installer-validation.md) |
| 筛选与搜索修复 | 2026-10-04 | [library-filter-responsiveness](decisions/library-filter-responsiveness.md) |
| 筛选响应优化 | 2026-10-05 | 同上 |
| 海报清晰度修复 | 2026-10-05 | [P6-image-resolution](decisions/P6-image-resolution.md) |
| 完整原生对应源码 | 2026-10-05 | [native-distribution](decisions/native-distribution.md) |
| GitHub 托管与自动更新 | 2026-10-05，v0.1.3 起公开发布二进制 | [github-auto-update](decisions/github-auto-update.md) |
| 三种画质模式（实现与自动验收） | 2026-10-05；修订后会激活窗口的三项诊断在 2026-10-07 补跑通过 | [video-quality-modes](decisions/video-quality-modes.md) |
| 应用内组件更新 | 2026-10-06 | [component-updates](decisions/component-updates.md) |
| 长篇剧集分页修复 | 2026-10-06，v0.1.6 | [episode-pagination](decisions/episode-pagination.md) |
| 应用图标 | 2026-10-06，v0.1.7 | [app-icon](decisions/app-icon.md) |
| 输入框竖线光标 | 2026-10-07，v0.1.8 发布 | [input-caret](decisions/input-caret.md) |
| 播放进度快捷键修复（实现与自动验证） | 2026-10-07，进度条聚焦后沿用 5 秒跳转，标题栏未处理按键转交播放器；构建 0 警告、0 错误，786 项测试通过、23 项既有专项跳过，Debug 与 AOT 各通过 80 项播放控件及系统键盘输入检查；v0.1.8 发布，真实播放复验见上方【需用户】 | [P4–P6 集成](decisions/P4-P6-integration.md) |
| 播放控制条精简 | 2026-10-07，移除最右侧最大化按钮，字幕/音轨拆为独立入口，模式按钮置首并显示标准/清晰/动画，其余按钮图标化（音轨为双音符），音量向上竖向展开；撤掉额外播放器外框和视频内缩，影片保持完整矩形；v0.1.8 发布 | [播放页交互](SPEC.md#a10-播放页交互)、[外框](decisions/player-card-frame.md) |
| 播放页圆角黑框（实现与自动验证） | 2026-10-07，圆角只切自然黑边；选集展开、收起共用两种布局都能容纳的较小圆角，最大 12 DIP，任一种铺满时两者均为 0，全屏为 0。影片大小保持不变，真实比例事件与界面裁剪已接入。构建 0 警告，786 项测试通过、23 项既有专项跳过；Debug 与 AOT 的六阶段原生截图通过，两种窗口尺寸下展开、收起的圆角一致；Debug 播放控件与 Video Lab 回归通过（资源稳定性仍为上方 NVIDIA 已知限制）。用户确认本轮修改可以提交；v0.1.8 发布，其他环境的观感见上方【需用户】 | [player-card-frame](decisions/player-card-frame.md) |
| 字幕与音轨体验（实现与自动验证） | 2026-10-07，静默选轨偏好、现有组件内的时间/样式、按项目保存并自动加载拖入字幕；v0.1.8 发布，真实体验待上方人工验收 | [playback-tracks](decisions/playback-tracks.md) |
| 人工验收 | 2026-10-07，用户确认此前全部【需用户】项通过：P5 真实键鼠与光标、P6 讲述人、P0 遗留的 DPI / 多显示器 / 闪烁 / 跨域令牌抓包、P9 动画设置与 Snap、P10 弹幕、画质模式、输入光标、海报清晰度、应用图标、外部播放器 | 各项对应的记录 |
| 完整界面输入回归 | 2026-10-07，Debug 与 AOT 各跑通；脚本能识别桌面被打断并自动重跑 | [P4–P6 集成](decisions/P4-P6-integration.md) |
| 启动性能（600 / 800 ms） | 2026-10-07，AOT 两批共 10 轮全部达标 | [P4–P6 集成](decisions/P4-P6-integration.md) |
| 硬件渲染句柄增长的定性 | 2026-10-07，接受为已知限制 | [P0-video-spike](decisions/P0-video-spike.md) |

## 验证方式

- **每次改动后**：`dotnet build -p:Platform=x64` 成功，`dotnet test` 全部通过。
- **界面与播放**：`scripts/test-*.ps1` 是本机验收脚本，配合 `src/Mambo.App/Debug/` 下的入口运行，会激活窗口，不在 CI 里。
- **播放控件定向检查**：`pwsh scripts/test-player-controls.ps1`（加 `-Aot` 检查 AOT），只运行控制条布局、竖向音量、字幕/音轨组件及其全屏、输入隔离路径，不重复完整 UiLab。加 `-KeyboardInput` 会额外通过系统输入验证播放快捷键、焦点切换和编辑控件隔离；运行期间保持测试窗口在前台。
- **完整界面回归**：`pwsh scripts/test-ui-lab.ps1`（加 `-Aot` 验 AOT 产物），一轮约 3 分钟，用真实键鼠输入，窗口必须全程在前台。运行期间不要操作这台电脑，包括点聊天或终端窗口；被打断时脚本会报出占用前台的进程并自动重跑，最多 3 次。
- **AOT 诊断目录**：带 `-Aot` 的验收脚本读取 `publish/aot`，需要先发布：`dotnet publish src/Mambo.App/Mambo.App.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishAot=true -p:WindowsAppSDKSelfContained=true -o publish/aot`。链接步骤报「文件名、目录名或卷标语法不正确」时，把 `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` 加进 PATH 再试；`scripts/publish.ps1` 已自动处理。
- **真实服务器**【需用户】：直链播放、302 到 CDN、强制转码、带外挂字幕的片源、一整季连播、断网后恢复；在 Emby 后台核对会话、进度和已播放标记。
- **显示**【需用户】：HDR 开 / 关；100 / 150 / 200% 缩放；在两台显示器之间拖动；最大化 ↔ 全屏。
- **发布前**：AOT 发布冒烟；在本机完成安装、升级与卸载验证。
