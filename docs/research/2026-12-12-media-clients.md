# Mambo 与 11 个开源媒体客户端的源码对照

2026-12-12 · 基于 v0.2.1（`25bc315`）及当日工作区。本文是调研建议，尚未变更产品规格或技术决策。

**本次对照里，优先精简首页请求，再收窄停播刷新范围。** 两项都有可复现的开销。播放功能里，手动跳过片头能直接复用现有时间轴，播放信息面板能利用已经收到的 mpv 事件。多版本选择涉及播放、字幕、预览和上报，适合单独排期。

| 建议顺序 | 用户能感知的变化 | 依据 | 改动范围 |
|---|---|---|---|
| 1 | 最近播放更少等待，某部剧补图失败时其他卡片仍可用 | 当前 Emby 两轮读取，另有隔离对照 | 小，先改续播字段和补图条件 |
| 2 | 翻过多页后点开影片，关闭后保留已经翻过的页 | 两个活跃库的 Core 模拟 | 中，查询失效、单卡回填和分页状态 |
| 3 | 有可靠标记时显示「跳过片头」 | Emby 协议与三个客户端实现 | 中，时间轴、会话命令和播放层 |
| 4 | 清楚知道目前走直放、直串还是转码，硬解是否生效 | 现有引擎事件与 IINA | 小到中，先做只读摘要 |
| 5 | 详情页可区分并选择不同剪辑和编码 | Plezy、Tsukimi 与现有选源测试 | 中到大，涉及回退和条目身份 |

当前「从最近播放移除」会清除续播进度，可以先在按钮提示里写明后果。保留进度的隐藏功能需要单独验证。

与工作区现有成熟度改进方案衔接时，建议保留故障恢复和账号隔离的优先级。停播刷新可纳入第二批数据一致性，首页精简可纳入第三批启动开销，海报解码对照适合第四批性能测量。

## 样本与取舍

按与 Emby、桌面播放或弹幕的关联度选择公开源码。星数取调研时 GitHub 页面约数，仅供筛选。上游源码链接均固定到本次查看的提交。各项目使用的服务器、系统与渲染方式不同，未做跨客户端跑分。

| 项目 | 约 ★ | 阅读重点 |
|---|---:|---|
| [Plezy](https://github.com/edde746/plezy) | 4.4k | Emby 列表字段、续播、筛选与选版 |
| [Moonfin](https://github.com/Moonfin-Client/Moonfin-Core) | 1.4k | Emby 章节标记、海报解码尺寸 |
| [Tsukimi](https://github.com/tsukinaha/tsukimi) | 3.1k | Linux Jellyfin 客户端，含 [Emby 专用逻辑](https://github.com/tsukinaha/tsukimi/blob/57313de7217e1be3418b2e75dc71935c058e772e/crates/tsukimi/src/client/jellyfin_client.rs#L1032-L1083)，参考多版本展示 |
| [Swiftfin](https://github.com/jellyfin/Swiftfin) | 4.3k | Jellyfin 原生客户端的单项状态与分页刷新 |
| [Jellyfin Web](https://github.com/jellyfin/jellyfin-web) | 4.0k | 单卡更新、播放代次和跳过策略 |
| [Jellyfin MPV Shim](https://github.com/jellyfin/jellyfin-mpv-shim) | 2.6k | 区分恢复进度与用户主动跳转 |
| [IINA](https://github.com/iina/iina) | 47.5k | macOS 上的 mpv 诊断与双字幕 |
| [mpv.net](https://github.com/mpvnet-player/mpv.net) | 5.6k | Windows 快捷键检索与默认值管理 |
| [Screenbox](https://github.com/huynhsontung/Screenbox) | 4.8k | UWP + LibVLC 的系统媒体键与时间轴 |
| [Kazumi](https://github.com/Predidit/Kazumi) | 45.8k | 弹幕文本归一化和重复计数 |
| [KikoPlay](https://github.com/KikoPlayProject/KikoPlay) | 2.3k | 同类型弹幕的时间窗口与相似度 |

## 1. 第一次打开首页，哪些数据必须等

[Plezy 分开声明网格、横排和单集的字段](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/services/jellyfin_client/parts/browse.dart#L60-L114)，[续播查询使用横排字段](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/services/jellyfin_client/parts/browse.dart#L2501-L2519)，[版本不足时单独取详情](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/utils/media_version_resolver.dart#L10-L33)。它还给[缺失的剧集播放日期补查](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/services/jellyfin_client/parts/browse.dart#L2435-L2472)设置数量、并发和总时间限制。Mambo 补的是剧名和图，可以借鉴这项限制。

### 真实 Emby 只读对照

[EmbyApi 的字段集](../../src/Mambo.Core/Networking/EmbyApi.cs#L13-L16)里，`ResumeFields` 比 `LatestFields` 多了 `MediaSources`。它同时用于 [Hero、继续观看与最近播放](../../src/Mambo.Core/Data/LibraryService.cs#L40-L68)。[EmbyMapper.Item](../../src/Mambo.Core/Networking/EmbyMapper.cs#L31-L49) 不向卡片传递媒体源，播放前仍由 [EntryPreparer](../../src/Mambo.Core/Playback/EntryPreparer.cs#L33-L43) 单独取得真实 `PlaybackInfo`。

用当前账号的[续播查询](../../src/Mambo.Core/Data/LibraryService.cs#L454-L458)取首批，`Limit=16`，排序、类型、过滤和 `RunTimeTicks` 保持一致。先完整后精简，再反向重复。两轮结果相同。

| 请求方式 | 解压后 JSON 正文字节 | 映射结果 |
|---|---:|---|
| 当前续播字段 | 115,115 | 基准，含媒体源 |
| 只去掉 `MediaSources` | 13,689 | 顺序、逐项标量、用户进度、图片、类型、人员均一致 |

**正文缩小 88.1%。** 这是一个服务器的一批数据，未测压缩后的传输量、应用启动耗时或首帧。先改继续观看，再分别验证 Hero 和最近播放。单集列表与 NextUp 已经使用精简字段，保持现状。

### 一次列表查询为什么会变成 17 次请求

[MapItemsAsync](../../src/Mambo.Core/Data/LibraryService.cs#L292-L311) 对有剧集 ID 的单集会等待剧集详情，同剧通过缓存合并。即使已经有剧名和自己的剧照，也会等所有补充请求结束。[横卡选图](../../src/Mambo.App/ViewModels/MediaCardViewModel.cs#L131-L137)恰好优先使用单集自己的 `Primary`。本次真实续播样本按不同剧集 ID 计有 7 个补查候选，按这个条件筛选后剩 0 个。这是从响应推导的数量，实际请求还受缓存影响。

在仓库外复制当前 Core，用 [RealLibraryTests 的内存 HTTP 测试环境](../../tests/Mambo.Core.Tests/RealLibraryTests.cs#L1022-L1076) 和原有 `ImagePicker.Landscape` 对照。临时版本只对继续观看增加一条判断，单集已有非空剧名和自己的有效 `Primary` 时直接采用。每组使用空缓存，下表只计元数据请求。

| 合成数据 | 当前实现 | 临时版本 |
|---|---|---|
| 16 集来自 16 部剧，剧名和剧照齐全 | 1 次列表 + 16 次剧集详情 | 1 次列表 |
| 16 集来自 4 部剧，剧名和剧照齐全 | 1 次列表 + 4 次剧集详情 | 1 次列表 |
| 16 部剧中一项补查会返回 404，单集信息齐全 | 整个续播查询进入错误态 | 未触发补查，返回 16 项 |
| 1 集缺剧名和剧照，父级有图 | 补查 1 次，采用父级信息 | 补查 1 次，结果相同 |

成功样本核对了条目顺序、剧名、进度及最终选图。真正缺图时还应隔离可选补图失败，保留原卡片。取消和鉴权失效须按原流程处理。后续用[已有探针](../../src/Mambo.App/Debug/UiPerformanceProbe.cs#L214-L242)和 [STATUS 的启动基线](../STATUS.md)分别测首屏就绪、缺图率及冷暖缓存请求数。首页缓存可先渲染，正文减少不能直接换算成启动加速比例。

## 2. 停播只改受影响的条目

[Swiftfin 根据用户数据是否影响筛选成员决定重查](https://github.com/jellyfin/Swiftfin/blob/97aca4cb2f9351dba42f4e78a8249096b9061f42/Shared/Objects/PagingLibrary/PagingLibraryViewModel.swift#L178-L205)，并且[合并短时间内的刷新](https://github.com/jellyfin/Swiftfin/blob/97aca4cb2f9351dba42f4e78a8249096b9061f42/Shared/Objects/PagingLibrary/PagingLibraryViewModel.swift#L279-L315)。[Jellyfin Web](https://github.com/jellyfin/jellyfin-web/blob/30886459be7ce90f9fb330244d2f63d918c0b381/src/elements/emby-itemscontainer/emby-itemscontainer.js#L147-L162)先把变化交给单卡，再判断容器是否需要刷新。

Mambo 的 [Stopped](../../src/Mambo.Core/Data/LibraryService.cs#L397-L409) 清空扫描缓存，令当前账号所有 `library-first` 和 `library` 失效，并刷新活跃分页观察。[分页刷新](../../src/Mambo.Core/Data/ObservablePagedQuery.cs#L91-L119)从零开始并替换集合，[PagedCards](../../src/Mambo.App/ViewModels/PagedCards.cs#L192-L214)会裁掉尾部。导航离开时[仅停用页面自动加载](../../src/Mambo.App/Views/LibraryPage.xaml.cs#L113-L138)，热缓存中的查询仍可能存活。

在隔离环境中，同一账号打开两个普通电影库，各加载 60 + 60 + 10 项，只发送一次 A 库第 89 项的 `PlaybackStopped`。两个查询均从 130 项缩到 60 项。让响应等到停播通知发完才返回，每库各取一次首页。模拟同步立即返回时，每库各取两次。[失效主动拉取](../../src/Mambo.Core/Data/QueryCache.cs#L443-L454)和[观察者刷新](../../src/Mambo.Core/Data/LibraryService.cs#L558-L570)在请求尚未结束时能合并，已经结束时可能重复。这里只确认了数据集合的变化，尚未判定真实窗口的滚动位置。

建议把刷新按影响范围分开。

- 进度改变时，按账号和条目 ID 更新已加载卡片，保留分页游标、已见 ID 与共享筛选扫描。扫描里的旧进度也要在投影时覆盖。[停播消息](../../src/Mambo.Core/Contracts/Messages.cs#L3-L4)只有身份信息，需从确认结果或定向回读取得状态，不能直接标为已看。停止上报尚在发件箱时避免以旧读覆盖较新进度。
- 当列表成员或顺序可能变化时，按需刷新继续观看、最近播放与关联的 NextUp。涉及剧集时同步处理单集和所属剧，维持账号隔离。用户主动 F5 保留[替换为首页的既有语义](../../tests/Mambo.Core.Tests/RealLibraryTests.cs#L271-L290)。
- 回归测试重复上述用例，要求 A、B 都保留 130 项，B 的列表请求为 0，A 只更新相关项。再检查旧请求晚到、切账号、补报成功、稀疏筛选和 5,000 项大库。实际返回位置与滚轮手感仍需人工看。

## 3. 用当前片源的标记提示「跳过片头」

三个项目分别解决数据来源、用户意图和操作时机。

- [Moonfin 的 Emby 适配](https://github.com/Moonfin-Client/Moonfin-Core/blob/d18c3c69ce68008ad6d7b732e06f4ee8b579de51/packages/server_emby/lib/src/api/emby_items_api.dart#L793-L887)把章节标记转换成区间，[测试](https://github.com/Moonfin-Client/Moonfin-Core/blob/d18c3c69ce68008ad6d7b732e06f4ee8b579de51/test/data/services/emby_media_segments_test.dart#L49-L158)覆盖乱序、缺结束点与普通章节。它允许用下个章节推断片头终点，Mambo 首版建议要求明确的起止对。
- [Jellyfin Web](https://github.com/jellyfin/jellyfin-web/blob/30886459be7ce90f9fb330244d2f63d918c0b381/src/apps/legacy/features/playback/utils/mediaSegmentManager.ts#L25-L85)用播放代次拒绝过期结果，并区分提示和自动跳过。[MPV Shim](https://github.com/jellyfin/jellyfin-mpv-shim/blob/626bc6b6d11ea33a735383fdede738d0efffed4d/jellyfin_mpv_shim/player.py#L2555-L2587)专门标记恢复进度产生的跳转，避免恢复到片头时被当成用户要求跳过。
- [Emby 的 PlaybackInfo](https://dev.emby.media/reference/RestAPI/MediaInfoService/postItemsByIdPlaybackinfo.html) 已定义 `ChapterInfo.MarkerType`，包括 `IntroStart`、`IntroEnd` 和 `CreditsStart`。可沿用已有章节读取，不依赖 Jellyfin 的分段接口。协议支持不能保证每部影片都有标记。

[EmbyChapter](../../src/Mambo.Core/Networking/EmbyDtos.cs#L7-L9) 当前只接收时间、名称和图片标记。在 [PlaybackTimelineReader](../../src/Mambo.Core/Playback/PlaybackTimelineReader.cs#L10-L32) 里先分离标记、保留普通章节原始图序号，再交给[按时间去重的时间轴](../../src/Mambo.Core/Contracts/PlaybackModels.cs#L67-L101)。同时扩充 `Merge` 与[空结果判断](../../src/Mambo.Core/Playback/PlaybackSession.Timeline.cs#L18-L41)，否则同一时刻的两条记录或只有标记的结果会丢失。

仅内置播放、当前剪辑、可跳转且 `0 ≤ 起点 < 终点 ≤ 时长` 时提示。使用会话位置，[指针预览位置](../../src/Mambo.App/ViewModels/PlayerViewModel.cs#L125-L134)只用于显示。点击时在命令队列内复核 `EntryGeneration` 和时间区间，复用[一次绝对跳转及进度上报](../../src/Mambo.Core/Playback/PlaybackSession.cs#L717-L723)。续播、拖回、缺失配对或标题叫「片头」都不会自动跳。片尾仅有起点时保留已有的最后 20 秒下一集提示。

扩展[多剪辑时间轴用例](../../tests/Mambo.Core.Tests/RealPlaybackTimelineTests.cs#L184-L214)，覆盖同刻普通章节与标记并存、仅标记、乱序、零起点、换集后迟到和重复点击。缺少可靠标记时保留现有体验。

## 4. 播放信息与版本选择分两步做

### 现在用的是什么播放方式

IINA [只在检查器打开时按秒更新](https://github.com/iina/iina/blob/cd4f2a3e0f62bdd53e8df256c93196c209d0f614/iina/InspectorWindowController.swift#L92-L130)，区分[编码信息和实际硬件解码器](https://github.com/iina/iina/blob/cd4f2a3e0f62bdd53e8df256c93196c209d0f614/iina/InspectorWindowController.swift#L316-L364)，另有[音画差和丢帧](https://github.com/iina/iina/blob/cd4f2a3e0f62bdd53e8df256c93196c209d0f614/iina/InspectorWindowController.swift#L889-L906)。Mambo 的 [MpvCore](../../src/Mambo.Player/LibMpv/MpvCore.cs#L96-L104) 已观察 `hwdec-current`、`video-params` 和 `video-target-params`，[上报代码](../../src/Mambo.Core/Playback/PlaybackSession.cs#L505-L516)掌握实际播放候选，[正式快照](../../src/Mambo.Core/Contracts/PlaybackModels.cs#L105-L144)尚未对界面提供这些摘要。

先提供「播放信息」小面板，显示当前播放方式、源分辨率、实际解码器和缓冲区间。区分用户偏好与实际生效值，未知就显示「未知」。按白名单从 Core 输出不含路径、地址、请求头及会话标识的值。候选回退和切集清除旧值。后续新增的动态采样只在面板打开时启用，每秒最多一次，UI 线程不等待 mpv。

### 选择要看的版本

[Tsukimi 分媒体源展示视频、音频与字幕](https://github.com/tsukinaha/tsukimi/blob/57313de7217e1be3418b2e75dc71935c058e772e/crates/tsukimi/src/ui/widgets/item.rs#L1055-L1166)。[Plezy 按版本 ID、特征、序号恢复偏好](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/media/media_version_preference.dart#L56-L72)。Mambo 的详情已请求 `MediaSources`，可向 Contracts 单独投影安全摘要和不透明选择标识。电影直接用详情，选中的单集缺资料时仅按需查该集。将「版本」和标准、清晰、动画三档画质分开。

一个容易漏掉的反例是用户选了可直放的 A 版，B 版明确禁用两种直连且有转码地址。[MediaSourceSelector](../../src/Mambo.Core/Playback/MediaSourceSelector.cs#L7-L14) 只决定源排名，[StreamCandidateBuilder](../../src/Mambo.Core/Playback/StreamCandidateBuilder.cs#L29-L48) 先排候选类别，B 版转码仍会优先。这是[自动模式已测试的行为](../../tests/Mambo.Core.Tests/PlaybackPreparationTests.cs#L288-L317)。

1. 自动模式保留原排序。手选时通过 [PlaybackInfoRequest.MediaSourceId](https://dev.emby.media/reference/RestAPI/MediaInfoService/postItemsByIdPlaybackinfo.html) 指定来源并复核响应，在选定版本内构建和去重候选。
2. 所选版本消失或全部不可用时明确提供「改用自动选择」。首版选择只针对当前条目。跨集如要继承，特征必须唯一，避免凭序号或[模糊名称](https://github.com/tsukinaha/tsukimi/blob/57313de7217e1be3418b2e75dc71935c058e772e/crates/tsukimi/src/ui/widgets/item_utils.rs#L33-L47)猜剪辑。
3. 用乱序版本、强制转码、同地址不同源、所选版本失效、重试和下一集做回归。字幕、章节、预览、进度上报和转码清理都要对应最终实际来源。若指定版本后只返回一个源，仍需保留原条目存在多个版本的事实，防止套用默认剪辑的章节。

## 5. 两个需要按服务器能力处理的差异

### 隐藏记录与清除续播进度

[现有按钮](../../src/Mambo.App/Views/Controls/LandscapeCard.xaml#L55-L60)写「从最近播放移除」。[ClearResumeAsync](../../src/Mambo.Core/Networking/EmbyApi.cs#L52-L76)按[当前规格](../SPEC.md#L24)使进度归零并保持未看，必要时先标已看再取消。建议先把工具提示和无障碍名称改为「清除续播进度并移除」。

如另加「隐藏，保留进度」，可参考 [Plezy 的隐藏操作](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/services/jellyfin_client/parts/watch_state.dart#L47-L67)与[列表读取](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/services/jellyfin_client/parts/browse.dart#L2483-L2497)。上游记录的 Emby 4.9.5 行为是普通 `IsResumable` 列表仍会返回隐藏项，专用列表又会[混入零进度下一集](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/services/jellyfin_client/parts/browse.dart#L2572-L2591)。当前账号只读请求 [Items/Resume](https://dev.emby.media/reference/RestAPI/ItemsService/getUsersByUseridItemsResume.html) 返回 200，未调用 [HideFromResume](https://dev.emby.media/reference/RestAPI/UserLibraryService/postUsersByUseridItemsByIdHidefromresume.html)。需在可写测试数据上验证隐藏、撤销、翻页、重播和刷新后的一致性。隐藏失败绝不能转成清除进度。

### 筛选项获取

[Emby 文档](https://dev.emby.media/doc/restapi/Filtering.html)描述聚合接口。[Plezy](https://github.com/edde746/plezy/blob/b3d4e66da12e340c8653c777f85aef5bb777ad97/lib/services/jellyfin_client/parts/browse.dart#L549-L618)在其 Emby 版本上改用多个独立接口。对当前服务器各取一个电影库和剧集库，聚合按现有 Mambo 参数请求，分项按 Plezy 使用用户、父库和 `Recursive=true`。

| 只读请求 | 电影库 | 剧集库 |
|---|---:|---:|
| `/Items/Filters` | 404 | 404 |
| [`/Genres`](https://dev.emby.media/reference/RestAPI/GenresService/getGenres.html) | 200，30 个名称 | 200，30 个名称 |
| `/Years` | 404 | 404 |
| `/OfficialRatings` | 404 | 404 |

两库首批各 60 项分别出现的 15 和 9 个类型均包含在返回值中。这个样本无法证明全库覆盖或类型严格按库隔离。保留[现行扫描与客户端校验](../../src/Mambo.Core/Data/LibraryService.cs#L348-L376)，优先在会话内按账号、库记住明确的 404。分项接口只在能更早给出有用选项时采用，不能把 404 当成空选项。单独增加 `/Genres` 仍需为年份和分级扫描，未必节省请求。

## 6. 另外六个可以独立试做的方向

| 方向 | 上游代码与 Mambo 的差异 | 最小实验与验收 |
|---|---|---|
| 海报解码复用 | [Moonfin](https://github.com/Moonfin-Client/Moonfin-Core/blob/d18c3c69ce68008ad6d7b732e06f4ee8b579de51/lib/ui/widgets/image_source.dart#L54-L109)统一把解码宽向上取整到 20 像素的倍数。Mambo 的[网络请求已分档](../../src/Mambo.Core/Images/ImageFetcher.cs#L47-L67)，[解码缓存](../../src/Mambo.App/Images/ImageLoader.cs#L93-L109)仍按[确切物理宽](../../src/Mambo.App/Images/ImageLoader.cs#L167-L169)查找。 | 只给自适应卡片试 8 或 16 像素分档。比如 225、226、230 像素本已共用 240 档下载，按 8 像素分档可共用 232 的解码。预取和显示要用同一键。保留[已有大图不缩小重载](../../src/Mambo.App/Images/RemoteImage.cs#L96-L104)，排除 Hero 和时间轴。对比反复缩放与回滚的解码次数、内存和 P95 帧间隔。 |
| 收藏 | [Swiftfin 按条目串行写入](https://github.com/jellyfin/Swiftfin/blob/97aca4cb2f9351dba42f4e78a8249096b9061f42/Shared/Objects/ItemStore/ItemStore.swift#L176-L231)，在[已确认状态上叠加待提交修改](https://github.com/jellyfin/Swiftfin/blob/97aca4cb2f9351dba42f4e78a8249096b9061f42/Shared/Objects/ItemStore/ItemRecord.swift#L22-L66)。Mambo 已有[最近播放的先移除、失败恢复](../../src/Mambo.App/Shell/CardActions.cs#L54-L79)。 | 先做详情收藏，按账号和 ItemId 串行，复用第 2 节的单卡更新。[Emby 提供收藏与取消接口](https://dev.emby.media/reference/RestAPI/UserLibraryService.html)。连点两次、首次失败、旧 GET 晚到与切账号都要保持最终意图。 |
| 系统媒体键 | Screenbox 分开处理[播放与暂停](https://github.com/huynhsontung/Screenbox/blob/4fd61e4c7ab6de4902f6a56cd4487aa9de6e64f9/Screenbox.Core/ViewModels/PlayerElementViewModel.cs#L480-L499)、[上下一项](https://github.com/huynhsontung/Screenbox/blob/4fd61e4c7ab6de4902f6a56cd4487aa9de6e64f9/Screenbox.Core/Coordinators/PlayQueueCoordinator.cs#L960-L981)，[按 5 秒节流位置更新](https://github.com/huynhsontung/Screenbox/blob/4fd61e4c7ab6de4902f6a56cd4487aa9de6e64f9/Screenbox.Core/Services/SystemMediaTransportControlsService.cs#L83-L127)。[Mambo 会话](../../src/Mambo.Core/Contracts/PlaybackContracts.cs#L4-L14)仅有暂停切换。 | 在 App/Platform 通过[桌面窗口入口](https://learn.microsoft.com/en-us/windows/win32/api/systemmediatransportcontrolsinterop/nf-systemmediatransportcontrolsinterop-isystemmediatransportcontrolsinterop-getforwindow)对接，在会话队列执行明确的播放或暂停命令。连收两次暂停仍暂停。只管内置会话，停播清空系统状态，默认不在锁屏暴露片名。 |
| 快捷键速查 | [mpv.net 按键名和说明检索](https://github.com/mpvnet-player/mpv.net/blob/ef45baecbdd8e0a249eca9a621fe608143f75c4b/src/MpvNet.Windows/WPF/InputWindow.xaml.cs#L20-L79)，并[合并默认键和自定义项](https://github.com/mpvnet-player/mpv.net/blob/ef45baecbdd8e0a249eca9a621fe608143f75c4b/src/MpvNet/InputHelp.cs#L396-L445)。Mambo 的[按键分派](../../src/Mambo.App/Views/PlayerOverlay.Input.cs#L148-L222)与[按钮提示](../../src/Mambo.App/Views/PlayerOverlay.xaml#L323-L363)分开维护。 | 先让中文速查和提示共用动作、作用域、默认键和连发规则。保留编辑框、进度条焦点与 Esc 优先级。改键可后置，动作限定为应用已支持的命令。 |
| 弹幕合并 | [Kazumi 归一化文本并显示次数](https://github.com/Predidit/Kazumi/blob/289c0e20456a3adf6d5fcef7bcd73c092c0f50ea/lib/utils/danmaku.dart#L11-L98)，[KikoPlay 按模式和时间窗口比较](https://github.com/KikoPlayProject/KikoPlay/blob/a39bf70dc49da5efdb5e0305252f1809f9f27dc2/Play/Danmu/danmupool.cpp#L227-L295)。Mambo 已做[清洗与排序](../../src/Mambo.Core/BulletChat/BulletChatParser.cs#L13-L35)，[排满后丢弃](../../src/Mambo.App/BulletChat/BulletChatLayer.cs#L193-L205)。 | 在分轨和文字测量之前，试验同模式、首条起 3 秒内、文本相同才合并，保留首条时间、颜色和位置。避免连续相邻命中把整段合为一条。核对表情、同文不同模式、跳转重建及独立评论可见率。遵循[弹幕设置约定](../decisions/bullet-chat.md)，仅在播放面板提供选项。 |
| 双字幕 | IINA [区分主副字幕轨](https://github.com/iina/iina/blob/cd4f2a3e0f62bdd53e8df256c93196c209d0f614/iina/PlayerCore.swift#L1308-L1322)并[独立校时](https://github.com/iina/iina/blob/cd4f2a3e0f62bdd53e8df256c93196c209d0f614/iina/PlayerCore.swift#L1504-L1507)。[仓库锁定的 mpv 版本](../../third_party/libmpv/libmpv.lock.json#L4-L5)已有[对应选项](https://github.com/mpv-player/mpv/blob/41f6a645068483470267271e1d09966ca3b9f413/DOCS/man/options.rst#L2455-L2501)。 | 默认关闭，仅内置、本集有效，副轨先限 SRT/VTT。只上报能映射到 Emby 的主轨索引。人工检查副轨与顶部弹幕、ASS 及黑边的重叠。 |

## 证据边界与复核方法

- 在现有 Windows 凭据管理器授权下只读访问元数据。未播放、改进度、操作收藏或隐藏条目。记录仅含汇总，未保留响应正文、媒体身份或连接信息。
- 隔离对照使用 .NET 10.0.405 x64 Debug。基线和临时版本各 9 个用例通过。两种停播时序各 1 例，三种信息齐全的续播场景各测立即返回和延后返回，另测 1 例缺剧名和剧照。两版分别按表中对应预期断言。临时版本只改继续观看的补查条件，停播用例在两版均验证现状。用例用于解释请求行为，未运行全量回归或第三方客户端。
- 保留 Mambo 的 [Native AOT 与依赖边界](../ARCHITECTURE.md#22-硬性边界与-native-aot-规则)、[播放重定向规则](../decisions/playback-issued-redirect.md)和停止上报机制。上述实验未改应用实现，[STATUS 中的人工验收](../STATUS.md)全部保留。
