# CleanDrop

像手机一样优雅卸载 Windows 软件 —— 选择应用，点击卸载，后台静默完成卸载与残留清理，无弹窗打扰。

## 特性

- **无感静默卸载**：自动识别 MSI、NSIS、Inno Setup、WiX、InstallShield、Squirrel、Chromium 与 Microsoft Store 应用，后台静默执行卸载，告别一步步“下一步”。
- **深度残留清理**：卸载后自动扫描注册表残留、AppData / ProgramData / 安装目录与开始菜单快捷方式，一键彻底清理。
- **Win11 原生质感**：WPF + WebView2 混合架构，支持 Win11 Mica 材质、深浅色主题切换与流畅微动效。
- **单文件免装**：独立可执行文件，无需额外安装 .NET 运行时，双击即用。

## 快速使用

前往 [Releases](../../releases/latest) 下载最新的 `CleanDrop.exe`，双击运行即可（涉及系统级应用卸载时会请求管理员权限）。

> 运行要求：Windows 10 / Windows 11（64 位），系统需内置 Microsoft Edge WebView2 运行时（Win11 默认自带）。

## 从源码构建

环境要求：.NET 8 SDK、Node.js 18+。

```powershell
# 1. 构建前端界面（输出至 wwwroot）
cd ui
npm install
npm run build
cd ..

# 2. 打包单文件独立版
dotnet publish CleanDrop.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:PublishReadyToRun=false `
  -o dist
```

## 项目结构

```text
CleanDrop/
├── Assets/          # 应用图标资源
├── Bridge/          # WPF 与 WebView2 消息桥接
├── Models/          # 应用与残留项数据模型
├── Services/        # 应用扫描、图标提取、静默卸载与残留清理服务
├── ui/              # React + Vite 前端源码
└── wwwroot/         # 前端构建产物（打包时内嵌至 exe）
```
