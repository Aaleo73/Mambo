# Mambo

适用于 Windows 的原生 Emby 媒体客户端，基于 WinUI 3、.NET 10 与 libmpv。

## 下载

支持 Windows 10 22H2 / Windows 11（x64）。

前往 [GitHub Releases](https://github.com/Aaleo73/Mambo/releases) 获取：

- **安装版**：`setup.exe`
- **便携版**：`portable.zip`

## 构建

需要 .NET 10 SDK、Windows SDK 与 C++ Native AOT 构建工具。

```powershell
pwsh scripts/fetch-libmpv.ps1
dotnet restore --locked-mode
dotnet build -p:Platform=x64
dotnet run --project src/Mambo.App -p:Platform=x64 -- --fake
```

## 许可

采用 [GPL-3.0-or-later](LICENSE) 开源许可，第三方组件许可见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
