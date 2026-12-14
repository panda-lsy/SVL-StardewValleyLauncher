# Stardew Valley Launcher · Android 开发预览

Android 开发分支为 `android-dev`。SVL 在手机上有两种不同的启动方式：打开系统已安装的 Android 游戏，或在 SVL 的独立进程中运行通过 Steam 安装的 PC 游戏。两者的 SMAPI 和 Mod 不能混用。当前是开发预览，不随启动器分发游戏、存档或 SMAPI 安装包，也不依赖第三方启动器。

## 选择游戏版本

| 版本 | 从哪里开始 | 当前范围 |
| --- | --- | --- |
| Steam PC 原版 | 下载 → 游戏本体 → Steam；安装后在版本选择中选中 Base，从首页启动 | 已在 ARM64 真机上验证原版 1.6.15.24356 的启动、音频和存读档 |
| Steam PC + SMAPI | 选中 Steam Base → 版本设置 → 自动安装 → 新建 SMAPI 实例，导入官方 PC 安装 ZIP | 目前只接受已验证的 4.5.2 载荷；独立测试实例已到标题页并收到一个日志 Mod 的启动事件。手机选取 ZIP 到首次启动的完整流程待验收 |
| 系统安装的 Android 原版 | 版本选择 → 检测安卓版；选中后从首页启动 | 调用系统打开已安装的正版游戏，不加载 SVL 暂存的 Mod |
| 原生 Android + SMAPI | Android 原版的自动安装页，或下载 → SMAPI | 仅准备运行文件和暂存 Mod，尚未开放带 Mod 启动 |

PC SMAPI 实例在 Base 的 `versions` 下保存自己的启动文件、配置和 `Mods`，直接读取 Base 的 `Content`，无需复制资源或建立文件系统链接。请保留 Base。不同实例不保证隔离存档和日志。导入普通 PC 游戏 ZIP 或外部文件夹不会把它变成可启动的 Steam Base。

## 操作与调试

- 「键位」支持按键或摇杆方案、新建、复制、拖动、改键和 JSON 导入导出。角色创建页可用手机输入法编辑文本，「填写」只回填当前字段。
- 首页使用所选版本。加载遮罩在首帧后关闭；「设置 → 其他 → 启用调试模式」可显示启动阶段日志。「键位」中的调试入口始终启动 PC 原版。
- Android 通过 SteamKit2 下载，桌面端仍使用 SteamCMD。网络检测通过不等于 Steam 授权或下载成功。反馈问题时请说明机型、安装版本和失败阶段，勿附账号、密码、二维码、会话数据或存档。

## 构建和验证

准备 .NET 10、Android workload、Android SDK 和 JDK。在仓库根目录执行：

```powershell
dotnet build SVL.Avalonia/SVL.Avalonia.csproj -c Debug
dotnet test SVL.Migration.Tests/SVL.Migration.Tests.csproj -c Debug
dotnet build SVL.Android/SVL.Android.csproj -c Debug -f net10.0-android `
  -p:RuntimeIdentifier=android-arm64 -p:ApplicationId=io.qzz.svl.steaminstallpreview `
  -p:AndroidManifest=Testing/AndroidManifest.SteamInstallPreview.xml `
  -p:EmbedAssembliesIntoApk=true -p:AndroidPackageFormat=apk -m:1
```

SDK 未被自动发现时，追加 `-p:AndroidSdkDirectory=...` 和 `-p:JavaSdkDirectory=...`。预览包和正式包名的应用数据不互通。要保留已有安装，请先核对包名和签名，不要卸载或清除数据。

`scripts/package-android-phone.ps1` 和 `scripts/package-android.ps1` 使用 `io.qzz.svl.launcher` 及正式 Manifest，默认是开发签名，**不是**上面的隔离预览包。`Testing/` 中的 Manifest 仅供测试，不用于正式发布。发布前需单独审核签名、第三方许可、兼容范围和真机结果。
