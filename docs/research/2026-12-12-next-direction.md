# Mambo 下一步，先让续播位置可信

> **实施后复核** 下文保留改动前的复现结果。播放进度和浏览两批改动已进入开发版，现行行为见[进度同步与停止记录恢复](../decisions/stop-recovery.md)。同一限速样片连续三次仍停在 0 秒，停止上报也都为 0 秒。本地及快速传输命中 180 秒时，停止上报均为 180 秒。
>
> 只读复核时真实账号有 3 条续播记录。以 16 和 120 为上限分别读取，旧字段与逐剧补查共需 3 次冷请求，新版本每处仅需 1 次，主动刷新时也各需 1 次。列表解压后均从 21,689 降至 3,937 字节，顺序、剧名、集名、进度和最终选图一致。结果仅代表这组样本。真实账号未执行上报或清除。

2026-12-12 · 对照 [上一轮 11 个客户端的调研](2026-12-12-media-clients.md)和动效、播放器技术选型。基线为 `v0.2.1`（`25bc315`）加调研时的本地改动，开始时已有 182 个已跟踪文件发生变化、13 个新文件。本文给出排期建议，现行规格与技术决策保持不变。

**建议先修复跳转后保存错误进度的问题。** 本地限速视频从 0 秒跳到 180 秒，一秒后 mpv 仍在 0 秒，Mambo 却已把 180 秒发给模拟上报接口。三次结果一致。沿着同一条进度记录继续检查，还复现了清除后补发旧位置、关播后分页丢失和跨页进度不一致。

| 顺序 | 建议交付 | 能判定完成的结果 |
|---|---|---|
| 1 | 跳转确认与停止位置 | 未到达的目标不进入停止记录，成功跳转仍即时反馈 |
| 2 | 清除续播与补发排序 | 同一账号、同一条目清除成功后，旧位置不再发出，离线恢复不丢其他记录 |
| 3 | 各页进度一致，保留深分页 | 两个库各保留 130 项，无关库列表请求为 0，搜索、首页、详情和恢复的快照一致 |
| 可并行 | 精简最近播放的请求和补图 | 去掉列表不用的片源，片名、剧照和进度一致，可选补图失败不拖垮整行 |
| 暂缓 | 内置播放器的「播放信息」 | 保留调研结论，暂不排期 |

如果只能开一个改动，选第 1 项。当前开发版已经加强了[停止记录恢复](../decisions/stop-recovery.md)、[设置文件保护](../decisions/settings-recovery.md)和[账号隔离](../ARCHITECTURE.md#4-网络缓存与图片管线)。现在应先检查写入记录的值是否正确，再把这个值传播到更多页面。按需创建首页控件和预读快照也已落地，仍需单独衡量联网刷新。

## 1. 真实 libmpv 已经接受命令，位置仍在原点

对同一个 240 秒的合成视频，从暂停的 0 秒发出绝对跳转到 180 秒。用真实 [LibMpvEngine](../../src/Mambo.Player/LibMpv/LibMpvEngine.cs#L51-L114)、[PlaybackSession](../../src/Mambo.Core/Playback/PlaybackSession.cs#L821-L827)、[PlaybackReporter](../../src/Mambo.Core/Playback/PlaybackReporter.cs#L48-L67) 和 [StopOutbox](../../src/Mambo.Core/Reliability/StopOutbox.cs#L143-L193)。替换片源准备与 Emby 上报端，保留原始会话逻辑。收到首条 `Progress` 后等 1 秒，读 mpv 的 `time-pos`，再关会话并检查实际发出的 `Stopped`。

| 来源，每组 3 次 | mpv 的 seekable / partially-seekable | mpv 位置 | 会话位置及 IsSeeking | Progress / Stopped |
|---|---|---:|---|---|
| 本地文件 | 是 / 否 | 180 秒 | 180 秒，否 | 180 / 180 秒 |
| 本机 HTTP，无 Range，快速传输 | 否 / 否 | 180 秒 | 180 秒，否 | 180 / 180 秒 |
| 本机 HTTP，无 Range，限速传输 | 否 / 否 | **0 秒** | **180 秒，是** | **180 / 180 秒** |

两种 HTTP 都只返回 200，声明不支持 Range。快速组在跳转前服务端已写出约 49.45 MiB，限速组只写出 4.25 MiB。三组上报均为 `CanSeek=true`。打包后重新解压再跑，三组结果相同。这里证实了关闭时的上报差异，无法据此推断真实 Emby 会怎样保存，也没有测量日常片库中这种流占多少。

**两个直观改法都有问题。** 收到命令成功就记入目标会出现第三行。只看 `seekable=false` 就禁用进度条又会挡住第二行。mpv [先把绝对跳转排队](https://github.com/mpv-player/mpv/blob/41f6a645068483470267271e1d09966ca3b9f413/player/command.c#L5653-L5666)，[后续才由解复用器尝试执行](https://github.com/mpv-player/mpv/blob/41f6a645068483470267271e1d09966ca3b9f413/player/playloop.c#L374-L385)。[可跳转属性](https://github.com/mpv-player/mpv/blob/41f6a645068483470267271e1d09966ca3b9f413/DOCS/man/input.rst#L3600-L3609)也有缓存范围限制。

在模拟引擎中再把初始位置设为 30 秒，请求 180 秒。不再返回位置、返回 31 秒、返回 179 秒三种情况下，首条进度都是 180 秒，最终停止分别为 180、31、179 秒。原因是 [SeekAsync](../../src/Mambo.Core/Playback/PlaybackSession.cs#L821-L827) 收到应答后直接覆写条目位置，只有后续 [TimePosition](../../src/Mambo.Core/Playback/PlaybackSession.cs#L647-L650) 才能纠正。[Payload](../../src/Mambo.Core/Playback/PlaybackSession.cs#L594-L604) 同时沿用了 [CanSeek 默认值](../../src/Mambo.Core/Networking/EmbyDtos.cs#L75)。

### 第一项怎么改

1. **分开展示目标与上报位置。** 沿用 [PlayerViewModel 的拖动预览](../../src/Mambo.App/ViewModels/PlayerViewModel.cs#L142-L158)即时显示目标。Core 保留最近一次可信的引擎位置，单独记录待确认目标，按当前条目代次和最新请求序号处理。切集、回退和重试使旧请求失效。
2. **保证失败能收尾。** 结合位置变化、跳转结束或播放恢复事件，必要时在后台读一次当前值。不要要求落点与目标精确相等，也不要把任意一次播放恢复当作落点。超时或关闭仍无新位置时，使用最近可信位置，清除等待状态并恢复控制。不能让等待跳转延长退出预算。
3. **保持拖动即时上报的规格。** 建议立即上报当时已知位置，确认落点后及时补一次有效变化。暂停、定时上报、切集和停止共用同一个可信位置。若改为推迟首条上报，需调整 [SPEC A.9](../SPEC.md#a9-播放) 与[既有顺序测试](../../tests/Mambo.Core.Tests/RealPlaybackSessionTests.cs#L395-L416)。应为 [Emby CanSeek](https://dev.emby.media/reference/RestAPI/PlaystateService/postSessionsPlaying.html) 明确一般可跳、受限、未知的映射，避免照抄偏好或常量。
4. **在执行时再检查。** 参考 AndroidX Media3 [按能力控制按钮](https://github.com/androidx/media/blob/8c6678b657ede1e7883fc164ef73ed483c7796c3/libraries/ui/src/main/java/androidx/media3/ui/PlayerControlView.java#L1326-L1350)和[提交时复核](https://github.com/androidx/media/blob/8c6678b657ede1e7883fc164ef73ed483c7796c3/libraries/ui/src/main/java/androidx/media3/ui/PlayerControlView.java#L1680-L1704)。像[当前选轨命令](../../src/Mambo.Core/Contracts/PlaybackContracts.cs#L17-L23)一样在会话队列内复核条目身份。对键盘连按、连续拖动、暂停时跳转、切集迟到和立刻关闭各加用例。

第一项的核心验收是限速组关播时不再发送未到达的 180 秒，快速组仍能到达 180 秒。无头技术测试之外，真实直放、重定向、强制转码、键鼠手感和后台进度仍按 [STATUS](../STATUS.md) 验收。

## 2. 清零成功后仍能重发旧位置

[清除续播](../../src/Mambo.Core/Data/LibraryService.cs#L130-L141)与[停止记录重试](../../src/Mambo.Core/Reliability/StopOutbox.cs#L105-L193)走不同路径。开发版已经区分实时通知和补发通知，[BackendRuntime](../../src/Mambo.Core/BackendRuntime.cs#L96-L104) 按报告 ID 去重。另一个问题是同一部影片上两类写操作的先后顺序。

| 模拟 HTTP 场景 | 实际观察 |
|---|---|
| 停在 10 分钟，第一次上报返回 503，清除返回 0，再次补发 | 清除完成后仍发出 10 分钟的 Stopped |
| 清除后销毁发件箱，再从同一临时文件构造新实例 | 仍发出 10 分钟的 Stopped |
| 先发出 Stopped，挂起响应，再请求清除 | 清除已完成，旧请求尚未返回。仅能确定时序重叠，服务器写入顺序未知 |

**首版建议采取保守策略。** 按账号作用域和 ItemId 协调入队、在途请求、重试和清除。清除前有界等待同项旧报告完成并确认本地移除。未确认时保留记录，恢复卡片并提示「播放进度还在同步，请稍后再试」。不能只等一次 `FlushAsync` 返回，它在已有发送轮次时会直接返回。也不能只给两个 HTTP 调用加锁，重启后磁盘仍可能有待发旧记录。

同一账号再次播放产生的新进度必须允许写入，其他影片和其他账号不受牵连。保留[先落盘、再发送](../decisions/stop-recovery.md)及转码清理，不静默丢弃旧停止记录。可参考 TanStack Query 的[同一作用域串行执行](https://github.com/TanStack/query/blob/56db3b870cb63519e3adb17dadbdaeba9bbe2ebb/packages/query-core/src/mutationCache.ts#L227-L259)，持久化和退出约束由本项目处理。

[按钮提示与无障碍名称](../../src/Mambo.App/Views/Controls/LandscapeCard.xaml#L55-L60)建议改为「清除续播进度并移除」。[当前操作](../../src/Mambo.Core/Networking/EmbyApi.cs#L52-L76)本身会清零。保留进度的隐藏操作另行验证。

## 3. 关播后，相关页没更新，无关库却退回了第一页

给同一个账号打开两个电影库，各加载 60 + 60 + 10 项。让 A 库第 89 项同时出现在首页「最新」、搜索和详情，初始进度为 10 分钟。停播分支的模拟服务器改为 20 分钟，清除分支改为 0。让库请求延迟到通知发出后返回。

| 观察点 | 停播后 | 清除后 |
|---|---:|---:|
| 详情 | 20 分钟 | 0 分钟 |
| 最新、搜索 | 10 分钟 | 10 分钟 |
| 写盘后新建查询缓存，再读最新 | 10 分钟，未请求网络 | 10 分钟，未请求网络 |
| 主动刷新最新和搜索 | 20 分钟 | 0 分钟 |
| A 库 / 无关的 B 库 | 60 / 60 项 | 60 / 60 项 |

在这个时序下，两次实验各发出一次详情请求和两次库首页请求。两类列表的分页丢失已在数据层复现，实际窗口滚动偏移仍需真机确认。[播放目标解析](../../src/Mambo.Core/Playback/PlaybackTargetResolver.cs#L7-L32)会另查详情，卡片过期不能直接推断实际从旧位置开播。

[两处刷新逻辑](../../src/Mambo.Core/Data/LibraryService.cs#L398-L437)都会清扫描缓存、刷新所有库，却遗漏 `latest` 和 `search`。[QueryCache](../../src/Mambo.Core/Data/QueryCache.cs#L48-L78) 会把磁盘快照作为起始值，默认在 [60 秒内视为新鲜](../../src/Mambo.Core/Data/QueryCache.cs#L363-L377)。仅给这两类页面也加全量刷新，会增加请求并让搜索失去分页。

### 如何回读正确的进度

[Emby 列表接口](https://dev.emby.media/reference/RestAPI/ItemsService/getUsersByUseridItems.html)支持 `Ids` 和 `EnableUserData`，本轮对当前账号做了只读交叉检查。

| 样本 | 批量查 ID | 其他读取方式 |
|---|---|---|
| 普通浏览首批取 4 项 | 4/4 返回，用户数据一致 | 与原列表对照 |
| 续播 3 项，其中 2 项为单集 | 仅返回 1/3，缺少两个单集 | 逐项按单个 ID 调同一列表接口仍只匹配 1/3 |
| 同一批续播 | 改为显式包含 Episode 或增加 Recursive 仍缺单集 | [逐条详情](https://dev.emby.media/reference/RestAPI/UserLibraryService/getUsersByUseridItemsById.html)匹配 3/3，两季各自的首批列表也能找到对应单集 |

比较了进度、已播放状态、播放次数和上次播放时间。单台服务器的小样本无法解释缺项原因。**批量读取可作为优化，缺项必须按未知处理，不能当作已清零。** 首版优先复用已有详情回读。仅在必要时合并多个条目，按 ID 校验结果，缺项按需补详情。详情只请求 `RunTimeTicks` 和使用当前详情字段时，三项合计都返回 33,816 字节，别把缩减列表字段的收益套用到详情。

### 如何只更新受影响的卡片

- **确认消息含义。** [PlaybackReporter 的 finally](../../src/Mambo.Core/Playback/PlaybackReporter.cs#L133-L161) 在上报未成功时也会发出 `PlaybackStopped`。区分本地结束、服务端确认及补发成功。未确认时保留待同步状态，按账号和条目标识拒绝旧响应。补发多条可合并回读。
- **按用途更新。** 普通库、筛选扫描、搜索、最新、单集列表及快照更新相应条目的 `UserData`，保留排序、游标和已见 ID。搜索折叠到剧时单独获取剧级状态。继续观看、最近播放与相关 NextUp 的成员可能改变，可重查。缺父级的补发保留现有兜底，账号切换与主动 F5 语义保持不变。
- **通知必须传到界面。** [分页契约](../../src/Mambo.Core/Contracts/Queries.cs#L30-L40)规定同代只追加，[PagedCards](../../src/Mambo.App/ViewModels/PagedCards.cs#L134-L159)会跳过已处理部分。首版可以保留所有页，只在进度变化时更新快照代次并复用卡片对账。它会扫描已加载项，应测 5,000 项大库。[FirstUpdated](../../src/Mambo.Core/Data/LibraryService.cs#L595-L604)还要区分局部更新与重新取第一页。
- **改验收目标。** [PlaybackRefreshSmoke](../../src/Mambo.App/Debug/PlaybackRefreshSmoke.cs#L193-L201) 目前强制要求发生库列表请求。改为断言进度、页数、选中项和无关库零请求，同时验证旧 GET 晚到、写盘恢复、离线补发、跨账号与主动刷新。

可借鉴 Emby for Kodi 的[逐片更新书签和播放状态](https://github.com/MediaBrowser/plugin.video.emby/blob/3bba0989bf6c66f1a66de30a631847807d7174d6/core/movies.py#L142-L172)、TanStack Query 的[批量更新匹配缓存](https://github.com/TanStack/query/blob/56db3b870cb63519e3adb17dadbdaeba9bbe2ebb/packages/query-core/src/queryClient.ts#L343-L362)和 Jellyfin Android TV 的[单项更新与整行刷新分开](https://github.com/jellyfin/jellyfin-androidtv/blob/492e53a2532d3a0604fc6168eeddbb17ae265b7e/app/src/main/java/org/jellyfin/androidtv/ui/home/HomeRowsFragment.kt#L219-L237)。Mambo 现有 Core 和不可变快照足以实现，无需引入这些项目的运行时。

## 4. 首页精简可以并行做

这次按[最近播放的参数](../../src/Mambo.Core/Data/LibraryService.cs#L461-L463)请求上限 120 项，当时只有 3 项。一次先完整后精简，再反向复测。只去掉 [ResumeFields](../../src/Mambo.Core/Networking/EmbyApi.cs#L13-L16) 中的 `MediaSources`，两轮解压后 JSON 都从 **21,689 降到 3,937 字节，减少 81.8%**。按 [EmbyMapper](../../src/Mambo.Core/Networking/EmbyMapper.cs#L31-L49) 比较，顺序及映射字段一致。两部剧的单集已有剧名和自身剧照，可省去两次候选补查，实际次数受缓存影响。

上一轮的 88.1% 是不同批次、上限 16 条的续播样本。两组均只说明冗余字段的成本，无法换算成启动时间。主轮播随机取样，本轮未做同条目对照。

- 将继续观看和最近播放的列表字段与主轮播拆开。先做这两处，保留真正播放前的 `PlaybackInfo`、详情和 NextUp 行为。
- [MapItemsAsync](../../src/Mambo.Core/Data/LibraryService.cs#L301-L312) 会等待所有父剧补查。仅对续播横卡按[实际选图规则](../../src/Mambo.App/ViewModels/MediaCardViewModel.cs#L131-L137)判断是否缺资料。可选补查失败仍展示单集，取消和鉴权失败按原流程处理。
- 比较冷暖缓存下联网更新完成时间、元数据请求次数、缺图率与最终选图。保留[窗口和首页启动指标](../STATUS.md)，另记续播行拿到新数据的时刻。[HasFirstContent](../../src/Mambo.App/Views/HomePage.xaml.cs#L93) 只要求任意一行已有卡片。

## 5. 其他候选方向

**「播放信息」面板暂缓。** [MpvCore](../../src/Mambo.Player/LibMpv/MpvCore.cs#L89-L104) 已观察画面参数、实际硬解和缓存，[LibMpvEngine](../../src/Mambo.Player/LibMpv/LibMpvEngine.cs#L223-L231)已转发。Core 知道当前真正选中的候选。如果后续需要排查选源或解码问题，可以复用这些数据。诊断信息中不得包含地址、路径、请求头和会话标识。

| 后续方向 | 本轮判断与重启条件 |
|---|---|
| 手动跳过片头 | 排在跳转确认之后。[Emby 章节](https://dev.emby.media/reference/RestAPI/MediaInfoService/postItemsByIdPlaybackinfo.html)支持标记，本轮两集详情和两季列表的 9 + 24 项未返回非空章节。未调用真实 PlaybackInfo，无法估算片源级覆盖率。拿到同一剪辑的可靠起止对后再开放，参考 [Jellyfin Android TV 的手动与自动区分](https://github.com/jellyfin/jellyfin-androidtv/blob/492e53a2532d3a0604fc6168eeddbb17ae265b7e/app/src/main/java/org/jellyfin/androidtv/ui/playback/PlaybackControllerHelper.kt#L205-L231)。 |
| Windows 媒体键 | 首选桌面原型。已核对本地 DLL 与[锁定哈希](../../third_party/libmpv/libmpv.lock.json#L4-L6)一致，内嵌构建特性缺少 [win32-smtc](https://github.com/mpv-player/mpv/blob/41f6a645068483470267271e1d09966ca3b9f413/osdep/win32/meson.build#L4-L8)。即便编入，mpv 的[下一项优先跳章节](https://github.com/mpv-player/mpv/blob/41f6a645068483470267271e1d09966ca3b9f413/osdep/win32/smtc.cpp#L399-L432)。App 层试用 [GetForWindow](https://learn.microsoft.com/en-us/windows/win32/api/systemmediatransportcontrolsinterop/nf-systemmediatransportcontrolsinterop-isystemmediatransportcontrolsinterop-getforwindow)，只接管内置会话。[Bili.Copilot](https://github.com/Richasy/Bili.Copilot/blob/896a06290ba440cb17776d292dff119bbd3383d6/src/Desktop/BiliCopilot.UI/ViewModels/Core/PlayerViewModel/PlayerViewModel.Methods.cs#L285-L301) 把播放与暂停合并为切换，Mambo 应分开执行，连收两次暂停仍暂停。先测未打包 AOT、失焦收键和退出解绑。 |
| 动效与图片 | 继续用自研 Motion。[当前转场](../../src/Mambo.App/Shell/PlayerModeTransition.cs#L230-L279) 已用 [280 ms 单一进度](../../src/Mambo.App/Themes/Tokens.xaml#L726-L730)驱动景深和标题交接，[测试约束单调与可反解](../../tests/Mambo.App.Tests/MotionCurvesTests.cs#L23-L37)。[架构文档的 480 ms 翻折](../ARCHITECTURE.md#L148)已过时，以[视觉决策](../decisions/visual-design-system.md#L35)与代码为准。原生弹簧只试独立控件。图片仅在自适应海报试向上 8 像素分档，测实际解码次数、内存和 P95 帧间隔，保留[精确像素检查](../../src/Mambo.App/Debug/UiLabImageResolution.cs#L54-L76)。 |
| 多版本、画中画与音效 | 选源需能验证最终版本、回退、字幕和预览归属。小窗先解决窄窗口控件和三种窗口状态恢复。夜间压缩可单独试听，避免和[仅接收立体声、输出三声道的对白增强](https://ffmpeg.org/ffmpeg-filters.html#dialoguenhance)混成同一个功能。双字幕、Lottie、AI 字幕暂不占用本轮。 |

## 复核范围

- Windows x64、.NET 10.0.405、仓库锁定的 libmpv 0.41.0。产品工程复制到系统临时目录原样编译，只有临时测试工程与夹具注入了本地片源和测试引擎。原生组使用无窗口、无声输出，合成 160 × 90、10 fps、240 秒的 Y4M。限速组分块 256 KiB，前约 4 MiB 直发，随后每块间隔 170 ms。
- 本地复现包在 `artifacts/research/2026-12-12-progress-probes.zip`，由 Git 忽略。含 9 个原生对照、3 个模拟跳转、5 个写入和查询用例。解压复测共 17 项，0 跳过。核对 Core 与 Player 的 120 个源码、项目与 Lua 文件，实验副本与工作区哈希一致。部分断言专门复现现状，修复后应替换为上文的目标。未运行整个解决方案回归或真实 WinUI 窗口。
- 真实 Emby 只读查询元数据，凭据仅从 Windows 凭据管理器读取。未对真实媒体执行播放、跳转、清除或写入。复现包不含真实服务器探针、响应、凭据、媒体或二进制。所有 [【需用户】项目](../STATUS.md) 保留。
