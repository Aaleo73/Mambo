# Windows 系统媒体控制

## 决定

主窗口通过 Windows SDK 的 [C#/WinRT 桌面投影](https://learn.microsoft.com/windows/apps/desktop/modernize/winrt-com-interop-csharp)和 [GetForWindow](https://learn.microsoft.com/windows/win32/api/systemmediatransportcontrolsinterop/nf-systemmediatransportcontrolsinterop-isystemmediatransportcontrolsinterop-getforwindow) 获取当前 HWND 的 SMTC。绑定跟随已确认播放的内置会话，与播放页可见性、窗口焦点或最小化状态无关。外置 mpv 与演示会话不注册。由 Windows 决定媒体键路由，不安装全局键盘钩子。

应用已掌握连播顺序和播放上报，因而在 [App 层](../../src/Mambo.App/Platform/SystemMediaControls.cs) 将上一项、下一项解释为上一集、下一集。按钮可用性跟随当前连播位置。系统只收到固定标题 Mambo、播放或暂停状态及按钮能力，避免在锁屏暴露片名、封面和播放进度。

## 生命周期和命令

- [原生适配器](../../src/Mambo.App/Platform/WindowsMediaSession.cs) 仅复制按钮值。回调进入 UI 队列后复查会话与条目，后端命令在串行队列中再次检查条目代次、切集状态与原生条目标识。播放和暂停明确指定目标状态，重复指令不再次写入 mpv 或重复上报。
- 切集、替换、播放失败、退出时取消本次订阅的待处理命令，解绑按钮，禁用并清理系统状态。收到下一次已确认播放才重新绑定。用户取消退出确认时保留原有控制。
- WinRT 调用失败时保留应用内控制。对同一次连续播放不随进度通知重试，避免系统组件不可用时反复激活。

## 验证与限制

在 x64 Windows 的交互式用户会话中，可从仓库根目录运行未打包的 Native AOT 探针。需要 Windows SDK、MSVC 和可用的系统媒体会话服务。

```powershell
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"
dotnet publish scripts/diagnostics/Mambo.SystemMediaProbe -c Release -p:Platform=x64 -o artifacts/media-probe
if ($LASTEXITCODE -eq 0) { & .\artifacts\media-probe\Mambo.SystemMediaProbe.exe }
```

[探针](../../scripts/diagnostics/Mambo.SystemMediaProbe/Program.cs) 创建隐藏顶层窗口，使用随机独立的 AppUserModelID。它只向自己的系统媒体会话发送四种控制请求，并验证回调、首末集按钮、固定标题及关闭状态。运行时可能短暂出现系统媒体会话。探针不连接 Emby，不模拟键盘输入。

【需用户】实机确认应用失焦、最小化和其他播放器同时存在时的实体媒体键与耳机按键路由，以及停止后系统卡片的实际消失时机。系统可能选择其他媒体会话接收按键。
