# 视觉规范、主题令牌与统一动效系统

日期：2026-12-11（合并自 v0.2.0 前端重构定稿；早期演进记录归档于 `archive/P9-visual-parity.md`、`archive/P9-neutral-accent.md` 与 `archive/visual-lightening.md`）。

范围：全站浏览界面、播放层与设置页的视觉层级、材质、颜色令牌、动效语言及 WinUI 3 / Native AOT 实现铁律。具体颜色与字号数值以 `src/Mambo.App/Themes/Tokens.xaml`、`Typography.xaml` 与 `Controls.xaml` 为唯一事实源。

## 1. 视觉基调与色彩体系

- **中性强调色**：浅色主题主强调色近黑 `#202124`，深色主题近白 `#F2F2F2`，压在其上的前景相应反色。**不要把 `AccentBrush` 改回彩色**；语义状态（危险红、警告琥珀、成功绿、评分星金）使用各自独立的语义令牌。高对比度主题始终跟随系统颜色，不写死颜色或玻璃透明度。
- **窗口与材质**：无边框亚克力窗口（`DesktopAcrylicController` 保持 `IsInputActive=true`，不支持时回退至 Mica 与主题实色）；自绘 40px 标题栏由 `WindowChrome` 通过 `InputNonClientPointerSource` 登记 Caption / Passthrough / Maximize 区域（**禁止**混用 `ExtendsContentIntoTitleBar` / `SetTitleBar`，规避 Windows App SDK 全屏切换原生释放崩溃）。
- **画面上禁亚克力**：播放视频区域上方禁止使用 XAML 亚克力（采样不到外部交换链，全屏会闪白），控制层、菜单、音量卡片与状态提示一律采用深色半透明纯色与轻柔渐变。
- **轻量化层次**：
  - 控件撤除冗余外阴影，采用轻描边（浅色黑 7% / 深色白 8%）与中性轻雾分段滑块（浅色无纯白硬块）。
  - 标题与字重克制：页面标题 28 Regular、分区标题 24 Medium、导航 14 Regular、控件 13 Medium；固定页头仅展示标题 + 同行灰色计数（无英文眉标和胶囊外框）。
  - 字体：MiSans 逐字重打包（`MiSans-Regular/Medium/Semibold/Bold.ttf`），字重与字体族成对设置避免 DirectWrite 伪粗体；图标以 Feather Icons 4.29.2 线性路径（`Icons.xaml`）与重心光学居中的圆角实心三角为主。
  - 输入框竖线光标随主题适配柔和灰色（`InputCaret`），选中高亮保留系统默认。

## 2. 页面与组件核心约定

- 开关继承 WinUI 的 `DefaultToggleSwitchStyle`，保留 44×24 DIP 轨道、20 DIP 行程与按压滑块拉伸。当前 SDK 的完整模板采用 40×20 轨道和额外的内容列，会改变弹幕面板的右侧对齐。模板直接使用主题画刷，避免以画刷覆盖系统需要 `Color` 的悬停及按压资源。触感、对齐和高对比度观感仍需人工核对。
- **单轴 24px 网格线**：首页 Hero 与详情页 Hero 均收拢在左侧 24px 单轴网格线上（Logo 底部贴齐，无 Logo 时自然回落为片名高度），与下方卡片轨、季页签严格对齐。
- **加载占位**：资料库、最近播放与搜索的骨架卡片使用结果网格的列宽、间距和图片比例，随窗口宽度变化；搜索在首屏结果到达前显示一组占位。首页卡片轨和详情剧集轨按各自卡片的固定尺寸占位。
- **卡片交互**：
  - 竖版海报、横版剧照和剧集卡片的占位底、图片与叠层共用外沿圆角，尺寸跟随网格列宽。避免每层独立裁剪拖慢高刷滚动，保留描边和悬停态。
  - `PosterCard`：右上角轻透悬浮评分胶囊、底部半透深底轨进度条。
  - `LandscapeCard` / `EpisodeCard`：快捷播放钮常态隐藏不截获点击，悬停/聚焦由 GPU 轻盈浮现（`Opacity 0↔1`、`Scale 0.86↔1.0`）；最近播放横版卡右上角悬停出现移除钮，移出后由 `ReflowAnimator` 执行 GPU FLIP 补位。
  - `EpisodeCard` 选中态采用剧照内 2px 强调色内轮廓环 + 标题圆点，不在卡片外围画溢出灰底板。
  - 横向卡片轨固定高度需比「卡片 + 上下留白」多留 2 DIP，防止缩放取整裁切上浮顶边；`RailScroller` 采用 100ms 采样手速追踪与按刷新率驱动的指数阻尼惯性拖动，竖向滚轮留给整页。
- **悬浮下拉菜单统一**：收起态融入周围 `ControlFillBrush` 轻材质与同心圆角；展开后留出 6–8 DIP 呼吸间距，外圆角 10 / 内项圆角 6（播放页暗色卡片外圆角 14），由 `MenuTransition` 在 GPU 合成器同步驱动透明度、位移与微缩放。
- **侧栏导航**：滚动区内悬停由 `NavHoverHighlight` 柔滑磁吸跟随；跨项切换由 `SidebarView` 顶层 `MotionLayer` 驱动共享底色滑移与纵向液滴选中条。选中条前端先伸出，尾端随后收拢，到位不回弹，再交还目标项。
- **播放页轻盈外壳**：标题栏、窗口亚克力与右侧 `EpisodePanel`（264 DIP 宽、统一 12 DIP 栅格与打开/切集自动定位当前集）完整沿用应用浅/深原生主题（无硬外框）；播放态下标题栏自动隐藏「前进」按钮并将返回钮提示切为「退出播放（Esc）」，窗口画框顶部收紧至 4 DIP 留白以平衡 40px 标题栏；画面内采用多段羽化渐变、按钮居上 + 置底 3→5 DIP 进度条、38px 柔光玻璃播放钮、60px 轻烟中央播放章，以及在触发钮正上方 8 DIP 齐平浮起的音量与 5 项功能卡片。

## 3. 统一动效语言

浏览 ↔ 播放采用统一的空间景深模式切换（`PlayerModeTransition`，280ms、`ModeEase`）：浏览层微缩淡退（`1.0 → 0.965`），播放层从 `0.96 → 1.0` 与 `+10 → 0` DIP 轻抬定焦，标题栏居中区随同一标量时钟在交接中点柔和淡变、按钮以 `PopupTransition` 平顺显隐；全站动效保持同一套轻盈克制的空间语言。

| 令牌 | 时长 | 用途 |
|---|---:|---|
| `Press` | 80 ms | 按压缩放（0.90–0.985）与轻按反馈 |
| `Exit` | 120 ms | 弹层、Toast、控制栏、指示态退出 |
| `Feedback` | 160 ms | 悬停、刷色、冷图就绪淡入、弹层进入 |
| `Content` | 240 ms | 页面空间感转场、Hero 前景切换、筛选展开、液体指示滑移 |
| `Mode` | 280 ms | 浏览 ↔ 播放空间景深切换（`ModeEase` `0.22,0.52,0.32,1`） |
| `Image` | 400 ms | 唯一共享 `HeroBackdropPresenter` 的背景淡变（`Symmetric`） |

- **语义化空间转场**：`BrowseTransitionCoordinator` 与 `PageHost` 在 GPU 合成器执行四类空间转场：列表 → 详情景深放大进入、详情 → 列表微缩退场、同级页面双向轻移、详情间水平横移；最多保留两层呈现页，快速连续切换只提交最新目标。
- **高刷滚动与防抖**：浏览页和侧栏的 `ScrollView` 由合成器驱动。竖向鼠标滚轮单格可微调，快速连拨按刻度加速，细分滚轮按比例移动。`SmoothWheelScroller` 将同帧输入合并到同一次滚动，避免快拨时反复起步或丢失刻度。精密触控板/触摸/键盘保持原生。`ScrollHoverGuard` 在滚动期间和停下后 180ms 内抑制静止指针下卡片悬停抖动；`HeroBackdropPresenter` 跟随 `ScrollView` 的 `MinPosition.Y - Position.Y`，不经 UI 线程 `ViewChanged` 挪动。
- **生命周期收尾**：系统关闭动画（`UISettings.AnimationsEnabled == false`）、窗口失活、离页或释放时，所有 `IMotionParticipant` 必须立即落到最新有效终态。

## 4. WinUI 3 / Native AOT 前端实现铁律

1. **禁止对交接 Visual 元素叠加 XAML `OpacityTransition` / `ScaleTransition`**：模板元素若使用 `ElementCompositionPreview.GetElementVisual` 驱动透明度/缩放，绝不可附加 XAML 过渡属性，否则视觉状态撤销后透明度卡死或抛 `UnauthorizedAccessException`。
2. **用交接 Visual 动画，不用 `UIElement.StartAnimation`**：后者结束后 XAML 会回写属性原值，导致选中态或隐藏态回弹。
3. **禁止用 `ConditionalWeakTable` 绑定 `ItemsRepeater` 模板子元素状态**：虚拟化模板内元素的托管包装可能被 GC 回收，下次事件 `sender` 为新包装对象导致状态丢失；状态必须存于元素自身附加属性或由宿主按视觉树查找。
4. **`PressMotion` 挂在控件本身而非模板子元素**：按钮按下后捕获指针，释放与失捕事件只发给控件本体。
5. **Native AOT 资源查找走 `XamlResources`**：对 `ResourceDictionary` 中 WinRT 引用类型（`Style`、`DataTemplate`、`FontFamily`、`Brush`、`SolidColorBrush`）不得直接 C# 强转，须通过 `XamlResources` 使用 `.As<T>()`。
6. **避免 `init` record 直接作 `x:DataType`**：WinUI 生成绑定 setter 会报 CS8852，始终通过 getter-only partial ViewModel 投影。
