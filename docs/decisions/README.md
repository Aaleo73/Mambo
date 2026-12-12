# 架构决策记录（ADR）索引

这里记录影响当前实现的关键技术决策、边界与已知限制。历史重构阶段（P1–P9）已被吸收或取代的过程文档已归档在 [archive/](archive/)。

## 现行决策

| 分类 | 文档 | 主题 |
|---|---|---|
| 视觉与交互 | [visual-design-system.md](visual-design-system.md) | 现行视觉规范、中性强调色、空间感转场与 WinUI/AOT 避坑铁律 |
| 视觉与交互 | [player-card-frame.md](player-card-frame.md) | 播放页圆角黑框（仅切自然黑边）、选集展开/收起共同圆角与标题栏开关 |
| 视觉与交互 | [app-icon.md](app-icon.md) | 应用图标图形、导出流程与接入方式 |
| 播放与视频 | [P0-video-spike.md](P0-video-spike.md) | libmpv D3D11 composition 交换链引用约定与 NVIDIA `nvspcap64.dll` 已知句柄限制 |
| 播放与视频 | [video-quality-modes.md](video-quality-modes.md) | 标准 / 清晰 / 动画画质模式、离线着色器与性能约束 |
| 播放与视频 | [bullet-chat.md](bullet-chat.md) | 内置播放器弹幕匹配、取数与合成层架构 |
| 播放与视频 | [playback-tracks.md](playback-tracks.md) | 独立字幕/音轨控制、静默选轨偏好与受管本地字幕库 |
| 播放与视频 | [secondary-subtitles.md](secondary-subtitles.md) | 当前条目的第二条文本字幕、顶部位置和独立校时 |
| 播放与视频 | [episode-playback.md](episode-playback.md) | 多版本选择、片头片尾标记与取消连播 |
| 播放与视频 | [system-media-controls.md](system-media-controls.md) | Windows 系统媒体键、隐私和播放会话生命周期 |
| 视觉与交互 | [picture-in-picture.md](picture-in-picture.md) | 置顶小窗、视频表面复用与窗口状态恢复 |
| 视觉与交互 | [player-shortcuts.md](player-shortcuts.md) | 快捷键速查、重复按键与文本编辑保护 |
| 播放与视频 | [ass-subtitle-compatibility.md](ass-subtitle-compatibility.md) | 缺失 `[Events]` 头的异常内封 ASS 内存自动兼容 |
| 播放与视频 | [playback-issued-redirect.md](playback-issued-redirect.md) | 已认证登录服务器签发跨域 302 重定向的凭据边界 |
| 播放与视频 | [P7-external-handoff.md](P7-external-handoff.md) | 外置 mpv 接管、原生 IPC 队列与 `mambo-playlist.lua` |
| 播放与视频 | [stop-recovery.md](stop-recovery.md) | 跳转落点、停止记录恢复、补发与清除顺序、跨页进度同步 |
| 数据与性能 | [settings-recovery.md](settings-recovery.md) | 新版或暂时不可读的设置文件、备份保护与临时偏好 |
| 数据与性能 | [episode-pagination.md](episode-pagination.md) | 长篇剧集完整分页与防服务器短页截断 |
| 数据与性能 | [library-filter-responsiveness.md](library-filter-responsiveness.md) | 资料库按需筛选、增量翻页、海报交付与大库性能测量 |
| 更新与分发 | [component-updates.md](component-updates.md) | 安装版与便携版的分组件应用内原位更新与事务恢复 |
| 更新与分发 | [github-auto-update.md](github-auto-update.md) | GitHub Releases 自动更新与 HTTPS 来源安全边界 |
| 更新与分发 | [native-distribution.md](native-distribution.md) | MSYS2 精确版本原生组件、对应源码分包与发布审查绑定 |

## 历史归档

[archive/](archive/) 保留早期重构阶段（P1–P9）已被新架构或现行 ADR 取代的历史记录（如初版设计稿、原版视觉对齐流水、早期打包/外置播放器草稿等），仅供考古追溯，不再作为当前开发依据。
