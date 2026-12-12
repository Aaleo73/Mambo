# Mambo 行为规格

> 功能、API 协议与交互行为的依据，自动化测试按这里的规则编写。视觉令牌、材质与动效细则见 [decisions/visual-design-system.md](decisions/visual-design-system.md) 与 `src/Mambo.App/Themes/`；模块设计见 [ARCHITECTURE.md](ARCHITECTURE.md)。
>
> 小节沿用 `A.1–A.11` 编号，便于与其他文档和测试交叉引用。

## A.1 Emby API

**地址规范化**
- 去掉首尾空白，长度 ≤ 2048 字节；未填协议补 `https://`，仅接受 `http` / `https`；必须有主机名；拒绝 userinfo、查询参数和片段；去掉末尾 `/`；允许带路径（如 `https://host/emby`）。
- 错误文案：「请输入服务器地址」「服务器地址过长」「服务器地址格式无效」「服务器地址仅支持 HTTP 或 HTTPS」「服务器地址缺少主机名」「服务器地址不能包含用户名或密码」「服务器地址不能包含查询参数或片段」。
- 其它输入上限：用户名 ≤ 256 字符，密码 ≤ 4096 字节，id ≤ 256 字节，搜索词 ≤ 256 字符，分页 limit 在 1–500 之间。

**端点**

| 方法与路径 | 参数 / 说明 |
|---|---|
| `POST /Users/AuthenticateByName` | body `{"Username","Pw"}`，返回 `{AccessToken, User{Id,Name}, ServerId}`；401/403 →「用户名或密码错误」 |
| `GET /Users/{uid}` | 恢复会话校验，只看状态码 |
| `POST /Sessions/Logout` | 2xx、401、403 均视为成功 |
| `GET /Users/{uid}/Views` | 媒体库列表 |
| `GET /Users/{uid}/Items`（浏览） | `Fields=ITEM_FIELDS`；`ParentId`、`IncludeItemTypes`、`SortBy`、`SortOrder`、`StartIndex`、`Limit`、`Recursive`、`Filters`、`Genres`（`\|` 分隔）、`Years`（`,` 分隔）、`OfficialRatings`（`\|` 分隔） |
| `GET /Users/{uid}/Items`（继续观看） | `Recursive=true`、`SortBy=DatePlayed`、`SortOrder=Descending`、`Filters=IsResumable`、`IncludeItemTypes=Movie,Episode,Video`、`Fields=RESUME_FIELDS`、`Limit`、`StartIndex` |
| `DELETE /Users/{uid}/PlayedItems/{id}` | 移除最近播放 / 清除续播进度；若服务器返回残留 `PlaybackPositionTicks > 0`，按非幂等路径兼容回退为 `POST` 后再 `DELETE`（带失败补偿），最终保持未看且进度归零 |
| `GET /Users/{uid}/Items/Latest` | `ParentId`、`Limit`、`Fields=LATEST_FIELDS`；返回数组 |
| `GET /Users/{uid}/Items`（搜索） | `SearchTerm`（规范化，不额外加引号）、`Recursive=true`、`IncludeItemTypes=Movie,Series,Video,Episode`、`Limit`、`StartIndex`、`Fields=ITEM_FIELDS`；全库搜索，不带 `ParentId` |
| `GET /Users/{uid}/Items/{id}` | `Fields=DETAIL_FIELDS` |
| `GET /Shows/NextUp` | `UserId`、`SeriesId`、`Limit=1`，用精简字段 |
| `GET /Users/{uid}/Items`（季） | `ParentId=剧集 id`、`IncludeItemTypes=Season`、`SortBy=IndexNumber`、`SortOrder=Ascending`、`Limit=100` |
| `GET /Users/{uid}/Items`（集） | `ParentId=季 id`、`IncludeItemTypes=Episode`、`Recursive=true`、`SortBy=ParentIndexNumber,IndexNumber,SortName`、`SortOrder=Ascending`、`StartIndex`、`Limit`，用精简字段 |
| `GET /Items/Filters` | `UserId`、`ParentId`、`IncludeItemTypes`；超时 3 秒；值兼容字符串或 `{Name}`。失败时退回完整分页扫描或增量已加载卡片推导 |
| `POST /Items/{id}/PlaybackInfo?UserId=` | body `{UserId, StartTimeTicks, IsPlayback:true, AutoOpenLiveStream:true, MaxStreamingBitrate:140000000, DeviceProfile}` |
| `POST /Sessions/Playing`、`/Progress`、`/Stopped` | 附 `?reqformat=json`；载荷见 A.9 |
| `DELETE /Videos/ActiveEncodings?DeviceId&PlaySessionId` | 转码会话停止后调用 |
| `GET /Items/{id}/Images/{type}?Tag&MaxWidth&MaxHeight&Index&Quality` | 类型：`Primary`/`Backdrop`/`Thumb`/`Logo`；参数按固定顺序拼接 |
| 播放时间轴（可选） | 优先采用当前[播放片源的章节](https://dev.emby.media/reference/RestAPI/MediaInfoService/getItemsByIdPlaybackinfo.html)，单版本也可用 `GET /Users/{uid}/Items/{id}?Fields=Chapters`。服务器不提供时保留视频内封章节。当前片源的[预览时间点](https://dev.emby.media/reference/RestAPI/BifService/getItemsByIdThumbnailset.html)来自 `GET /Items/{id}/ThumbnailSet?Width=320&MediaSourceId=…` |
| 进度条图片 | 按时间点从 `/Items/{id}/Images/Thumbnail` 取 `PositionTicks` 对应的帧；章节图用 `/Items/{id}/Images/Chapter/{原始章节序号}`。仅在需要预览时加载 |
| 字幕 | 优先 `MediaStream.DeliveryUrl`，否则 `/Videos/{id}/{mediaSourceId}/Subtitles/{index}/Stream.{format}` |

**字段集**
- `ITEM_FIELDS` = `Genres,CommunityRating,OfficialRating,RunTimeTicks,PremiereDate,DateCreated,ProductionYear,BackdropImageTags,PrimaryImageItemId,PrimaryImageTag,ParentBackdropItemId,ParentBackdropImageTags,SortName`
- `DETAIL_FIELDS` = `ITEM_FIELDS` + `,Overview,MediaSources,People,ParentLogoItemId,ParentLogoImageTag`
- `LATEST_FIELDS` = `Overview,Genres,BackdropImageTags,PrimaryImageItemId,PrimaryImageTag,ParentLogoItemId,ParentLogoImageTag,ParentBackdropItemId,ParentBackdropImageTags`
- `RESUME_FIELDS` = `LATEST_FIELDS` 加 `RunTimeTicks`。首页主轮播另用 `HeroFields`，保留 `MediaSources` 与评分、年份、分级等信息。
- 剧集列表与 `NextUp` 不请求 `MediaSources`，播放前由 `PlaybackInfo` 获取。

**DeviceProfile**
- `DirectPlayProfiles`：一个 Video 配置，容器 `mp4,mkv,avi,mov,wmv,m4v,ts,m2ts,webm,flv,ogm,ogv,mpg,mpeg,3gp`，不限制编码。
- `TranscodingProfiles`：HLS 与 HTTP 两个，容器 `ts`，`VideoCodec=h264`、`AudioCodec=aac,mp3,ac3,eac3,flac,opus,vorbis`、`MaxAudioChannels="6"`、`MinSegments="1"`、`BreakOnNonKeyFrames=true`、`Context=Streaming`。
- `SubtitleProfiles`：`srt/ass/ssa/sub/vtt` 为 `External`；全格式支持 `Embed`。

**媒体库分类**
- **可播放库**：`CollectionFolder` 且 `CollectionType` 不是 `books/boxsets/channels/folders/livetv/music/photos/playlists`。首页「最新」与侧栏只列出可播放库。
- **资料库 `IncludeItemTypes`**：`movies` → `Movie,Video`；`tvshows` → `Series`；其它 → `Movie,Series,Video`。客户端丢弃三类以外的条目。

## A.2 登录、恢复、注销

- **登录表单**：字段「服务器地址」（placeholder `https://your-emby-server`，提示默认 HTTPS）、「用户名」、「密码」（可空）；按钮「连接」/「连接中...」（地址和用户名非空时可用）；预填上次地址与用户名。
- **登录流程**：规范化地址 → `AuthenticateByName` → 写入 Windows 凭据管理器 → 进入已登录状态 → 后台 flush 发件箱 → 跳转首页。已登录时拒绝重复登录。
- **恢复会话**：读取凭据 → 先渲染缓存快照 → 后台 `GET /Users/{uid}`（401/403 删凭据转未登录；网络/5xx 保留凭据并按 1s/2s/4s 重试，全失败显示「无法连接服务器」+「重试」）→ 成功后 flush 发件箱。
- **已登录状态**：显示用户名和连接状态钮（平时「已连接」，悬停「断开连接」，进行中「断开中...」/「恢复中...」）。
- **注销**：播放中先二次确认（「注销并结束播放？」）→ 停止播放并 flush 发件箱（仍用旧令牌）→ 删凭据并清该账号查询与图片缓存 → `POST /Sessions/Logout`（失败仅提示「本地已断开，但服务器会话可能仍有效」）。
- **单账号隔离**。换账号时清空搜索词、待消费的播放提示和旧播放重试。旧会话迟到的错误不能在新账号下发起播放。更新提醒等全局通知不受影响。

## A.3 首页

- **状态优先级**：恢复会话中（空白）→ 恢复失败（「无法连接服务器」+「重试」）→ 未登录（引导页「前往连接你的 / Emby 服务器」）→ 全部加载中（骨架屏）→ 媒体库列表加载失败（「首页加载失败」+「重试」）→ 无内容（空白）→ 正常内容。
- **Hero 轮播**：
  - 数据：随机取 32 条有图项，按 `Backdrop > Thumb > Primary` 排序取前 8 项。
  - 排版：统一 24px 左网格线单轴排版（底部贴齐 Logo 或回落片名、元数据行 `★ 评分 / 年份 / 最多 3 类型 / 分级徽标`、最多 2 行简介），整块点击进详情。
  - 切换：每 7 秒自动切换；悬停、聚焦、可见度 < 15%、窗口失活/隐藏、悬停分页点或关闭系统动画时暂停。
  - 指示器：≥ 2 项时标题栏中央显示无外框等距流体圆点（GPU 液滴滑移，悬停/聚焦轻现左右箭头）；预取后续幻灯片背景与 Logo。
- **「最近播放」行**：
  - 数据：继续观看 `Limit=16`，按剧集去重，仅留未看完且进度 0–100% 之间的项。
  - 首页和最近播放页都优先使用列表里的剧名与单集剧照。缺少其中一项才按剧补查，同页同剧共享一次查询。补查共用 3 秒等待时间，超时或图片资料不可用时保留已有卡片，认证失败和用户取消仍交由上层处理。
  - 卡片：横版卡片，单集标题为剧名、副标题 `S01E02 · 集名`，带半透深底轨进度条；悬停/聚焦轻现快捷播放钮与右上角移除钮（点击清除续播进度，卡片退场后触发 GPU FLIP 补位并同步最近播放页；失败则 Toast 提示并刷新恢复）。
  - 播放结束后自动刷新。
- **各可播放库「最新」行**：按侧栏顺序展示，每库 `Latest`（`Limit=16`，最多 4 库并发）。只加载视口附近的行，滚远或离页时停止该行未完成的请求，回滚先复用已有内容。F5 刷新当前区域，远处的行滚近后再刷新。海报右上角显示评分胶囊、底部显示进度条；单行独立错误重试；点击行标题进入对应库。
- **卡片行通用交互**：`RailScroller` 支持鼠标拖动惯性滑行与左右翻页箭头（每次约 82% 宽），竖向滚轮留给整页；前 4 张优先加载；悬停 300ms 后台预取详情。

## A.4 最近播放页

- **页头**：固定页头「最近播放」+ 同行灰色计数「N 项」。
- **网格**：虚拟化横版卡片网格，列数自适应宽度；支持快捷播放与移除最近播放（退场后 `ReflowAnimator` 执行 FLIP 补位）。
- **分页与错误**：接近末尾自动加载下一页（`Limit=120`，按 id 去重）；首屏失败「最近播放加载失败」+「重试」，后续页失败「重试加载」。
- 首页和本页的移除按钮均提示「清除续播进度并移除」。同账号同条目有旧停止记录时，先等待或补发，最多等待 3 秒。未确认时不发清除请求，恢复卡片并提示「播放进度还在同步，请稍后再试。」清除成功后仍能记录下一次播放。

## A.5 资料库页

- 停播上报确认后按服务器回读的用户状态更新已有卡片。清除续播成功后，立即将对应卡片的进度归零并标为未看。普通库、筛选结果和搜索保留已加载各页、原有排序和下一页游标。首页最新、详情、分集和已保存的首屏同步更新。最近播放和下一集单独刷新，手动 F5 仍可重新加载。

- **页头**：固定页头显示库名与同行计数（`xx 项`），右侧为筛选按钮（激活时右上角带指示点与数量提示）与排序胶囊。从侧栏选库时，页头与侧栏选中态同步开始切换；首屏数据未到时显示目标库的骨架，不等待旧转场结束。
- **筛选面板**：类型、年代（请求时展开具体年份）、分级三组。组内「或」、组间「与」，每组的「全部」清除该组条件。后台静默应用并在客户端二次校验元数据，推进原始分页直至找到匹配项或真正读完。
- **排序**：悬浮轻菜单，含添加日期（默认 `DateCreated` 降序）、名称（`SortName` 升序）、评分（`CommunityRating` 降序）、年份（`ProductionYear` 降序）、时长（`Runtime` 降序，仅电影库）。排序/筛选按 `server|user|library` 记忆，切换时保留旧结果至新结果到达后滚回顶部。
- **网格与筛选项**：进入资料库时按保存的条件加载海报卡片（`Limit=60`），空态区分「当前筛选没有内容」与「暂无内容」。首次展开筛选面板即可使用已加载卡片和保存条件提供的选项，同时从 `/Items/Filters` 补全选项，接口不可用时复用分页扫描并逐批补充。收起面板或离开页面会释放这次观察。再次展开或返回仍展开的热缓存页时，复用账号和资料库对应的五分钟缓存及已完成的扫描批次。F5 在面板展开时刷新结果和选项，在收起时先刷新结果，下次展开再更新选项。

## A.6 详情页

- **版本选择** 电影或当前待播集有多个可区分的媒体源时，播放按钮旁显示「版本」。默认自动选择，可按分辨率、编码、容器、码率和时长手动选择。播放、从头播放和重试沿用选择。切换到另一集不沿用本集选择。当前版本暂时从详情数据中消失时显示「版本待确认」，可切回自动。
- **背景图优先级**：自身 Backdrop → 父级 Backdrop →（单集）所属剧集 Backdrop → 剧集 Primary → 自身 Primary。
- **杂志式左对齐 Hero**：统一收敛至左下方 24px 单轴网格线，自上而下依次为：底部贴齐 Logo（或片名）→ 评分/年份/类型/分级徽标 → 单行上下文（如 `第 N 季 · 第 M 集 · 剩余时长`）→ 可展开/收起的 2 行简介（超出 2 行自动出现「展开 / 收起」）→ 并列的 44px 亮白主播放胶囊（带内置进度环，启动中脉动）与无框磨砂白玻璃「↺ 从头播放」次胶囊。
- **剧集区**（剧集/单集详情）：
  - **季切换**：无框文字页签 + 当前季底部强调短线；默认优先 `NextUp` 所在季，手动切季在数据刷新后保留并清空旧选集。新季加载中、为空或请求失败时，不能从主按钮或旧集卡启动上一季。
  - **剧集横向轨**：卡片显示「N. 集名」（集名与集号重复时去重）、「yyyy-MM-dd · 45 分钟」、带底轨进度条；选中态为剧照内 2px 强调色内轮廓环 + 标题圆点，并同步更新 Hero 简介与播放目标；快捷播放钮悬停/聚焦轻现；分页加载（`Limit=30`）并自动翻页定位目标集。
- **演职人员**：横向拖动轨道（132px 宽、3:4 圆角头像，无头像显示剪影），显示姓名与角色/职务；竖向滚轮交给整页。
- **错误文案**：「详情加载失败」「剧集加载失败」「无法确定接下来播放的剧集：…」「无法加载剧集季：…」均带「重试」；后续页失败「重试加载」。
- **暂未实现范围**：收藏、标记已看、相似推荐、媒体详细技术信息。

## A.7 搜索

- **输入**：侧栏搜索框按 Enter 或点击图标提交，未登录时禁用。统一全半角，忽略汉字之间、汉字与数字之间的空格和标点，例如 `星　际，回声` 查 `星际回声`；其余词间分隔合并为一个空格。只有标点或空白不发请求。
- **结果**：固定页头保留原输入；所有媒体库共用一个结果网格，不重复显示库名。每页 24 条，单集折叠到所属剧集，跨页按媒体 ID 去重，同名不同条目保留。页内完整片名优先，接近末尾时自动加载下一页，不移动旧卡片。失败可重试；返回恢复已加载页与滚动位置。

## A.8 设置

- 顶部固定页头「设置」，表单左对齐列布局、轻分割线。
- **服务器配置**：见 A.2。
- **播放器设置**：
  - 播放方式分段选择：「内置播放器」（默认）/「外置 MPV」。选中外置方式时才显示路径行（输入框 +「选择文件」+「验证并启用」），400ms 防抖保存草稿，仅选择文件/点击验证/Enter 执行校验，校验通过才实际启用；验证失败或切回内置时安全回退内置。
  - 仅内置方式显示「HDR」（自动/始终/关闭）与「解码方式」（硬解/软解）悬浮下拉菜单；以及「首选音轨语言」（默认自动）、「首选字幕语言」（默认中文→英文，可选关闭），修改对应语言使该类旧选轨偏好失效。
  - 「预览播放页」：使用假播放会话打开内置播放层。
- **关于与更新**：版本号（读取自程序集）、许可与第三方声明入口、日志目录入口、「清除缓存」（仅统计和清除当前账号的查询、全部图片和弹幕缓存，保留其他账号查询、弹幕历史、着色器及受管字幕）；以及「启动时自动检查更新」「检查更新」「下载更新」「重启并更新」与发行页入口（演示模式不连网）。

## A.9 播放

- **手选版本** 开播时重新核对当前条目的源，限定该版本的候选、字幕和时间轴。该版本已不可用时提示重新选择。续播点超出所选版本时长时从头播放。同一条目显式切换版本也需确认替换。
- **系统媒体键** 实际开播后，Windows 可控制内置播放器播放、暂停、上一集和下一集。系统仅显示 Mambo、播放状态及可用按钮。外置 mpv 和演示会话不注册。
- **启动与防重复**：入口含首页最近播放、最近播放页、详情页 Hero 与剧集卡。启动中/确认中/同项播放中防重；切换不同项目弹窗确认（「切换播放？」）；失败显示带「重试」Toast；播放中关闭窗口弹窗确认（「退出应用？」）。
- **目标解析**：Movie/Episode/Video 取显式起点或 `PlaybackPositionTicks`；Series 先查 `NextUp`，无结果则完整分页读取剧集并按「续播 ≥ 30s → 首个未看 → 首集」选择；Season 同理。
- **标题格式**：媒体标题 `{SeriesName} S{季:02}E{集:02} - {Name}`；播放页顶栏「剧名 · 第3集 标题」。
- **连播计划**：有 `SeasonId` 的 Episode 按实际返回条数完整分页读取该季全部剧集（防服务器短页截断，详见 [decisions/episode-pagination.md](decisions/episode-pagination.md)），失败降级单集。
- **媒体源资格与候选排序**：按 `DirectStreamUrl > http Path > Static DirectPlay/DirectStream > TranscodingUrl` 及分辨率/码率排序去重，支持 `RequiredHttpHeaders`；拒绝无显式 URL 的无视频流源或 iso/dvd/bluray/bdmv。
- **上报载荷与节奏** 首次确认开播发 `Playing`，之后至少每 10 秒发 `Progress`，暂停、继续、提交跳转时立即上报已知位置。跳转落点变化后再补报。结束发 `Stopped`，若 `Playing` 未成功先补发。从未确认开播不上报。本地导入字幕索引不回传服务器。转码停止后清理 `ActiveEncodings`。1 秒 = $10^7$ ticks。
- **跳转** 拖动时显示目标时间。等待实际落点最多 1.2 秒，超时后恢复显示已知位置。上报、停止记录和重试均使用已知位置，迟到的实播位置仍可更新。只有明确支持完整跳转的片源才上报 `CanSeek=true`，其余片源仍允许尝试在缓存内跳转。
- **轨道菜单、样式与本地字幕**：
  - 内置播放器允许再选一条 SRT / SubRip / VTT / WebVTT 文本字幕。副轨默认关闭，支持独立关闭、顶部位置 0–40% 和时间偏移 ±60 秒。两轨不能重复选同一条。副轨只对当前条目有效，不影响主轨偏好与上报。
  - 选中轨道不改变菜单次序。快捷键按菜单顺序循环，最后一条音轨之后回到首条，最后一条字幕之后先关闭再回到首条。截断时保留选中轨道。
  - 系统字体枚举失败或找不到原字体时保留偏好。调整字号和颜色不会改写字体，只有主动另选字体或重置样式才会替换。
  - 字幕、音轨各最多 32 条（截断 96 字符，不暴露本地路径）；选轨偏好静默按账号与整剧/单片保存，本地采用绑定具体 ItemId；优先级：当前手选 → 当前项目明确选择 → 已采用本地字幕 → 整剧/单片选择 → 首选语言 → 原生默认。
  - 字幕时间 `-60.0 ~ +60.0s`（步进 `0.1s`，不持久化，切轨/换集/重试归零）；文本样式全局保存并即时生效（含暂停时）：默认 MiSans、38 号、`#FFFFFF`、描边 1.65、底部距离 34（整数）；ASS 默认保留原排版，开启「覆盖 ASS 样式」后改样式；缺失 `[Events]` 头的异常内封 ASS 内存自动兼容。
  - 拖入 SRT/ASS/SSA/VTT 复制到 `Mambo.exe` 同级 `Subtitles/` 按账号与 ItemId 保存（不改源文件）；单文件无冲突归当前项，批量仅在真实剧集元数据唯一精确匹配时分配，其余静默跳过；退出、注销、清缓存、升级和卸载均保留受管字幕。
- 用户选集失败时，原片仍在播放就恢复操作，保留已排队的下一集。原片已结束时等待原生连播接手，或进入可重试的失败态。
- 外置播放器按实际正有限倍速上报。停止记录保存失败时提示进度可能未同步，继续尝试清理转码，允许注销、换片和退出。启动时发现停止记录损坏或不可读时提示用户，仍可浏览，详见 [停止记录的故障恢复](decisions/stop-recovery.md)。
- 跳集提示「有一集无法加入连播，已跳过」。意外中断提示「播放意外中断，请重试。」（8 秒）。

## A.10 播放页交互

- **片头与连播** 内置播放在可靠片头标记范围内显示「跳过片头」，点击后跳到片头结束点。有下一集时，在片尾标记开始的前 8 秒及最后 20 秒显示下一集、剩余时间、「立即播放」和「取消连播」。不自动跳过片头或片尾。取消后本集播完即停止，仍可手动切集。
- **画中画** 内置播放器可切为 480 × 270 DIP 的置顶小窗，最小 320 × 180 DIP。保留播放、上下集、静音和进度，暂时收起选集、弹幕、片头片尾提示和大面板。`Esc` 或退出按钮恢复原窗口状态，`F11` 或双击进入全屏。
- **外壳与选集侧栏**：标题栏、窗口亚克力与右侧 `EpisodePanel` 沿用应用浅/深原生主题（无硬外框）。多集时点击标题栏选集开关或按 `E`，侧栏从右侧滑入或滑出，标题同步让位。影片保持居中、等比缩放，开合结束不重新刷新画面。侧栏顶栏显示集数，切换网格 / 列表时滑块跟随，内容横移淡变并定位当前集；切集时高亮淡变。展开状态与布局跨重启记忆，全屏临时隐藏不改偏好。
- **圆角黑框**：`VideoViewport` 最大 12 DIP 圆角（全屏 0），仅切自然黑边且展开/收起共用较小圆角，影片保持完整矩形。
- **状态层**：打开中（加载指示 + 20 秒追加「片源响应较慢，仍在等待画面」+「关闭播放页」）；失败（默认「这部片子暂时打不开」+「重试」/「关闭」）；缓冲（「缓冲中…」胶囊）；暂停（控制层可见时中央 60px 轻烟播放章）。
- **无框底栏与浮层**：
  - 按钮行居上，全宽 3→5 DIP 悬停增粗进度条沉底。内置播放器在缓冲区间上标出章节分界，没有章节则不画刻度。悬停时标出指针落点，按钮行上方显示目标时间、所在章节和预览画面。悬停不会跳转，拖动只在松手时提交。解码帧和过渡画面均按实际取样时间核对章节，无法确定属于新章节时保留当前章节图或时间提示。
  - 优先使用 Emby 预览帧，沿移动方向预取相邻一张。缓存命中时直接显示，不等其他位置加载。同一关键帧覆盖多个时间点时共用画面，时间仍跟随指针。换图时保持预览框大小，同章近邻画面和章节图带标识，不跨章沿用旧图。服务器图片比目标时间早 10 秒以上时标为「参考画面」。
  - 开播后确认服务器没有预览集时，直连 MKV/WebM 会提前读取文件头和最多 4 MiB 的定位索引，悬停时才取画面。没有图片或图片不可用时按需从可随机访问的直连视频独立取帧；只有章节图或时间点稀疏时，指针停稳后再补取目标附近的画面。可能产生额外流量，画面不写入磁盘，不为直播或转码额外开流。没有可用图片和片源时只显示时间与章节。
  - 左侧：上一集、38px 柔光玻璃播放/暂停钮、下一集、时间（`m:ss / m:ss` 或 `h:mm:ss`）。
  - 右侧依次为当前模式（标准、清晰或动画）、倍速、弹幕、字幕、音轨、快捷键速查、画中画、静音与竖向悬浮音量卡片、全屏。倍速菜单常用档为 `0.5–2x`，可调范围为 `0.25–4x`。6 项功能面板与音量卡片互斥打开。
- **自动隐藏与光标**：空闲 3000ms 淡出（240ms），仅画面区域内指针移动/按下/按键重置计时（选集栏移动不唤出）；按住、悬停音量或焦点在控制层内不隐藏；播放中且控制层隐藏时切换空光标。
- **画面手势**：短按画面切换暂停 / 继续（等待 250ms 区分双击），双击切换全屏。内置播放器播放时，按住画面 400ms 临时以 2× 播放，松手、失去指针捕获、窗口失活或切集时恢复原速，不触发暂停。暂停时长按不恢复播放；原速已达 2× 或更高时不改变速度。长按期间手动调速以新速度为准。
- **按键** `F1` 速查、`Space` 暂停、`M` 静音、`[`/`]` 倍速、`C` 主字幕循环、`V` 音轨循环、`D` 弹幕、`,`/`.` 逐帧、`←`/`→` ±5 秒、`↑`/`↓` 音量 ±5、`E` 窗口模式选集开关、`F11` 全屏、`Esc` 依次关闭浮层、退出画中画、退出全屏或结束播放、`Alt+←`/鼠标后退键关播放层。仅方向键、倍速、逐帧可连发。文本编辑时优先交给输入控件。
- **结束与全屏**：季末自动关闭；全屏隐藏标题栏和侧栏，关闭前先退全屏。

## A.11 外壳、导航与通用组件

- **窗口**：默认 1500×860 居中、最小 1100×720，无边框亚克力，记住正常窗口位置与最大化状态。
- **标题栏（40px）**：左后退/前进（播放时后退关闭播放层）；中按场景显示详情片名、播放标题或首页流体轮播圆点；右多集选集钮（播放态）与最小化/最大化（支持 Snap Layouts）/关闭钮。
- **侧栏（208px）**：搜索框、「首页」、「最近播放」（未登录禁用）、可播放库列表（按库名关键词/类型选图标）、底部固定「设置」；具备滚动区悬停磁吸与跨项液滴滑移选中态。
- **导航与快捷键**：路由 `home | recent | library(id) | detail(id) | search(q) | settings`；后退/前进栈各最多 12 条，不持久化；输入含标题栏钮、`Alt+←/→`、`Esc`、鼠标侧键；全局快捷键 `Ctrl+F` 或 `/` 聚焦搜索、`Ctrl+,` 设置、`Ctrl+1..9` 切第 n 库、`F5` / `Ctrl+R` 刷新当前页。
- **对话框、Toast 与兜底页**：模态排队 `DialogHost`（危险操作红字确认，焦围栏）；右下角 `ToastHost`（最多 3 条，错误需手动关，其余自动消失且悬停暂停）；异常兜底页「出了点问题」+「返回首页」/「重试」。

## 附录：核心防回归红线

改动网络、播放或界面逻辑时，不得回归以下边界：
1. 凭据必须真实持久化于 Windows 凭据管理器，不落内存假存，绝不把令牌/密码写入日志、URL 参数或仓库。
2. 所有网络请求与外置 mpv IPC 均须有超时、取消与连接失效保护；302 跨域重定向绝不重发 `X-Emby-Token`。
3. 播放始终调用真实 `PlaybackInfo`，不伪造 `PlaySessionId`；无 DirectPlay/DirectStream 时转码必须可达；`END_FILE(ERROR)` 必须触发候选回退或失败态；连播计划失败不得阻断首集播放。
4. 上报须包含真实 `PlaybackRate` 与暂停/拖动事件，停止先落 `StopOutbox` 再上报并清理转码会话，结束后刷新相关页面缓存。
5. 选集栏移动鼠标不唤出控制层；播放态禁用前进键；全屏隐藏外壳且 `Esc` 优先退全屏；侧栏只列可播放视频库并与搜索词双向同步。
