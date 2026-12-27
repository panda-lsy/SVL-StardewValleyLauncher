# Stardew Valley Launcher · Android 开发预览

Android 开发分支为 `android-dev`。SVL 在手机上有两种不同的启动方式：打开系统已安装的 Android 游戏，或在 SVL 的独立进程中运行通过 Steam 安装的 PC 游戏。两者的 SMAPI 和 Mod 不能混用。当前是开发预览，不随启动器分发游戏、存档或 SMAPI 安装包，也不依赖第三方启动器。

## 选择游戏版本

| 版本 | 从哪里开始 | 当前范围 |
| --- | --- | --- |
| Steam PC 原版 | 下载 → 游戏本体 → Steam；安装后在版本选择中选中 Base，从首页启动 | 已在 ARM64 真机上验证原版 1.6.15.24356 的启动、音频和存读档 |
| Steam PC + SMAPI | 选中 Steam Base → 版本设置 → 自动安装 → 新建 SMAPI 实例，导入官方 PC 安装 ZIP | 目前只接受已验证的 4.5.2 载荷；独立测试实例已验证新建农场、过夜保存和重新读档。手机选取 ZIP 到首次启动的完整流程待验收 |
| 系统安装的 Android 原版 | 版本选择 → 检测安卓版；选中后从首页启动 | 调用系统打开已安装的正版游戏，不加载 SVL 暂存的 Mod |
| 原生 Android + SMAPI | Android 原版的自动安装页，或下载 → SMAPI | 受 Google Play Licensing 跨应用 UID 边界约束，定位为运行文件准备、只读契约审计与 Mod 暂存，不跨包代查许可或拉起原生 Mod 宿主 |

PC SMAPI 实例在 Base 的 `versions` 下保存自己的启动文件、配置和 `Mods`，直接读取 Base 的 `Content`，无需复制资源或建立文件系统链接。请保留 Base。不同实例不保证隔离存档和日志。导入普通 PC 游戏 ZIP 或外部文件夹不会把它变成可启动的 Steam Base。

## 管理手机上的 PC 农场

在「版本选择」选中 Steam Base 或 PC SMAPI 实例，进入「版本设置 → 存档管理」。所有 PC 实例使用同一份游戏存档。切换实例不会迁移或隔离农场。请用创建该农场的游戏版本和相同的 Mod 组合继续游玩。系统安装的 Android 游戏不在此范围内。

- 默认在启动游戏前备份有变化的农场。每个农场保留最近 5 份自动备份，未变更的存档不重复备份。这不会代替游戏内过夜保存。退出游戏后才能操作存档，切到后台仍视为游戏正在运行。
- 更换整合包前可点「立即备份」。从备份历史选择「恢复」，确认目标后才会替换。覆盖前会单独保留当前目录，包括 Mod 附加文件。需要撤销时选刚才的「覆盖前」备份。手动和覆盖前备份不随自动备份轮换。
- 「回到前一天」需要同一农场的两个有效 `_old` 文件。此操作只回退主存档与 `SaveGameInfo`，不会同步回退 Mod 附加文件。需要恢复完整目录时优先使用对应日期的完整备份。
- 「导出存档」会新建手动备份并通过系统文件选择器导出。导入只接受一个 PC 农场文件夹的 ZIP，根目录为 `角色名_数字/`，其中包含与目录同名的主文件和 `SaveGameInfo`。解压内容最多 512 MiB、4096 项，拒绝链接、重复路径和越界路径。只导入可信来源的文件。XML 结构和角色匹配检查不能保证 Mod 兼容。
- 主存档损坏或目录已丢失时仍可从备份历史恢复。备份与原档均在应用私有目录。**卸载或清除应用数据前务必将重要农场导出到外部位置。** ZIP 可能含角色、农场和 Mod 数据，请勿附在公开日志中。

### 跨设备存档同步

退出两端游戏，等待云同步完成，进入「版本设置 → 存档管理 → 同步存档」。手机使用 SVL 的 Steam PC 实例。每次传一个农场，含农场目录内的 Mod 附加文件。请先对齐游戏版本、Mod 和配置。

1. 电脑选择本机监听地址和方向。发送到手机前先在电脑选农场，从手机接收时先在手机选农场。
2. 手机扫电脑二维码，或输入 8 位配对码并点「连接」。手输时逐字比对两端校验值。局域网找不到电脑时可以填电脑 IPv4。电脑需允许 TCP 43871，自动发现另用 UDP 43871。请勿分享二维码、配对码或配对文件。
3. 如要记住设备，首次配对前在两端同时勾选「记住设备」。当前支持一台电脑与一台手机互信。下次电脑仍需主动开启发送或接收，手机点「连接」即可。更换设备、重装后或证书过期时，在两端分别解除配对并重新核对。要撤销手机的访问权限，请在电脑端解除配对。
4. 接收端按游戏内年月日比较进度。相同文件会跳过，收到旧档、同一天有差异或无法判断日期时会额外提醒。较新的日期也可能来自另一条游戏进度，请核对后再确认。替换前会自动备份，必要时可在「备份历史」恢复「覆盖前」版本。发送成功只代表对方已收到并校验 ZIP，仍需对方确认导入。
5. 通过 SVL 启动游戏后，退出时有新增或变化的农场会提示打开同步页。若启动器随游戏关闭，下次打开时检查。可在同步面板点「关闭提醒」，不会影响自动备份。提醒不会启动传输或合并存档。

#### 公网与内网穿透

两端都需主动勾选「公网 / 内网穿透」。推荐先在局域网建立信任。使用自己控制的 TCP 透传服务，外部端口可以与本地端口不同。例如将 `farm.example.com:45678` 转发到电脑的 `127.0.0.1:43871`，电脑监听选择 `127.0.0.1`。如果转发客户端运行在另一台设备，监听地址应选该设备能访问的电脑内网 IPv4。公网直连则选择本机对应网卡地址。

电脑填写对外 IPv4 或可解析为 IPv4 的域名，可加端口，默认 43871。手机扫描首次配对二维码或填写同一对外地址连接。不支持 HTTP 路径、终止 TLS 的反向代理或 IPv6。公网模式不发送发现广播，穿透服务只转发 TCP。SVL 不自动创建隧道、配置防火墙或长期监听。配对等待两分钟，连续四次失败后需重新开启。请保持两端页面打开，结束后按需关闭转发。

## 操作与调试

- 「键位」支持按键或摇杆方案、新建、复制、拖动、改键和 JSON 导入导出。角色创建页可用手机输入法编辑文本，「填写」只回填当前字段。
- 首页使用所选版本。加载遮罩在首帧后关闭；「设置 → 其他 → 启用调试模式」可显示启动阶段日志。「键位」中的调试入口始终启动 PC 原版。
- Android 通过 SteamKit2 下载，桌面端仍使用 SteamCMD。网络检测通过不等于 Steam 授权或下载成功。反馈问题时请说明机型、安装版本和失败阶段，勿附账号、密码、二维码、会话数据或存档。

## 2026-12-24 · ARM64 渲染、光影与性能监测进展

以下结果来自单台 ARM64（OpenGL ES 3.2）手机上的开发预览测试，使用 Steam PC 版 1.6.15.24356、PC SMAPI 4.5.2 与 DynamicShader 1.1.1。

- 游戏内悬浮菜单新增 50%–100% 渲染分辨率缩放（含 UI 缩放与低缩放最小视野补偿）、30/45/60/90/120/无上限帧率切换、VSync 开关、自动稳帧开关与实时 FPS/帧耗时浮窗。
- 完成 DynamicShader 1.1.1 在 OpenGL ES 3.2 下的兼容适配：构建期修补 MonoGame 临时纹理读取未恢复 FBO 导致的闪烁、补齐 ES 3.0 纹理通道映射与 FBO 反馈环防护，并落地 TBDR 硬件全清屏、`glInvalidateFramebuffer`、稳态 30 Hz 水面倒影复用、零分配分阶段耗时监测与透视模式钓鱼对齐修复。
- 上述结果为单机同机型实测，不代表全机型或全部光影/大型整合包均已兼容；当前阶段转向通用渲染引擎减负与大型整合包验证。原生 Android 游戏仍不通过 SVL 加载 Mod。

## 2026-12-19 · ARM64 真机进展

以下结果来自同一台手机上的多次开发版测试，使用 Steam PC 版 1.6.15.24356 与 PC SMAPI 4.5.2。

- 在独立 SMAPI 实例中新建测试农场，过夜后回到标题页，重新读档进入第二天。另一次 Release 构建也已验证过夜。当前以单机为主，不支持 Steam 联机或成就。
- 在 Generic Mod Config Menu 中修改一项开关，保存后重新打开能读到新值。滑块定位仍需调整。小规模 Mod 测试不能代表大型整合包的稳定性。
- 已用手机输入法填写角色名。双指缩放已接入，仍需在农场内验证与工具、菜单的交互。聊天输入和长时间游玩也待实测。
- 原生 Android 游戏仍由系统打开，不加载 SVL 暂存的 Mod。上述测试不代表原生 Android SMAPI 已可用。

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

### 原生 Android SMAPI：定位与独立预初始化（仅限显式开启的 Debug）

受 Google Play Licensing 跨应用 UID 边界（`ERROR_NON_MATCHING_UID`）约束，原生 Android 路线正式定位于官方正版启动、运行文件准备、只读契约审计与 Mod 暂存，不跨包代查许可，也不拉起原生 Mod 宿主。

「检查运行文件」会将已准备的三份游戏程序集分别与当前 ARM64 分包内的内容核对。即使版本号相同，更换过游戏文件也需要重新准备。此检查不代表许可验证或游戏可启动。

在具有已校验 A7 依赖的开发环境中，为隔离 Debug 预览包额外传入
`-p:SvlEnableA7HarmonyProbe=true -p:SvlA7DisableInterpreter=true -p:SvlA7HarmonyStack=v243 -p:SvlEnableA7NativeLoadProbe=true`。
选择 Android 原版 → 版本设置 → 自动安装 → A6 宿主诊断 → **SMAPI 预初始化**。
此按钮与「A7.6 加载」分开：仅对指定哈希的 Android SMAPI 4.3.2.1 在私有临时目录执行路径初始化，检查诊断 Activity 的绑定和释放，并复核活动运行目录。不会调用游戏入口、SMAPI 主程序或读取现有 Mod、存档。返回或重复测试时应检查同次 `SVL.NativeProbe` 的 A7.6d 结果，不能用 A6 合成画面判定游戏启动成功。

桌面可设置 `SVL_TEST_ANDROID_SMAPI_ZIP` 后运行 `dotnet test SVL.Migration.Tests --filter FullyQualifiedName~NativeSmapiBootstrapTests`。仅测试工程在 x64 上对已校验的纯 IL 临时副本调整架构标记；测试不验证 Android Activity 或原生游戏授权。

诊断副本在内存中载入。两个根目录都显式绑定到本次临时目录，不依赖程序集文件位置；四个路径值必须严格匹配。诊断包应包含 `lib/arm64-v8a/lib_dnlib.dll.so`，常规 Release 不引入这项诊断依赖。真机连续点两次「SMAPI 预初始化」，每次均需显示路径、绑定与释放通过。结束后恢复测试前选择的版本。

### ARM64 Release 的 PC SMAPI 验证

ARM64 Debug 与 Release 现均默认启用 PC SMAPI Harmony（可用 `-p:SvlEnablePcSmapiHarmony=false` 关闭）。准备 NDK 28.2.13676358，指定 Android SDK 根目录（或用 `-p:AndroidNdkDirectory=...` 指定 NDK）。以下命令生成隔离预览包，保留 SDK 的部分裁剪和启动配置文件 AOT，外部游戏与 Mod 仍由 Mono JIT 运行。

```powershell
dotnet publish SVL.Android/SVL.Android.csproj -c Release -f net10.0-android `
  -p:RuntimeIdentifier=android-arm64 `
  -p:ApplicationId=io.qzz.svl.steaminstallpreview `
  -p:AndroidManifest=Testing/AndroidManifest.SteamInstallPreview.xml `
  -p:AndroidPackageFormat=apk -m:1
$linked = 'SVL.Android/obj/Release/steaminstallpreview/net10.0-android/android-arm64/linked'
dotnet run --project tools/SvlPcEntryInspection -- --check-android-trim $linked
```

第一项检查不需要游戏文件。若要比对本机实际依赖，在 `$linked` 后追加对应 Android Mono 运行时目录（`packs/Microsoft.NETCore.App.Runtime.Mono.android-arm64/<版本>/runtimes/android-arm64`，包含 `native` 和 `lib/net10.0`）及一个或多个 DLL 路径，如游戏、SMAPI 入口、其依赖和 Mod。工具只读取元数据，报告原运行时可解析、裁剪后丢失的类型和成员，不检查运行时生成的代码、所有反射路径或 Mod 行为。

GitHub Actions 推送与手动构建默认均启用 `pc_smapi_harmony`（手动触发时可取消勾选关闭），使用的是 `io.qzz.svl.launcher` 和常规 `obj/Release/net10.0-android/android-arm64/linked`。安装前用 `aapt dump badging` 和 `apksigner verify --print-certs` 核对包名和签名。真机验收还要从首页启动独立 PC SMAPI 实例，确认 Harmony 已启用、Mod 已加载并成功绘制首帧。

隔离预览包已在 ARM64 真机从首页启动 PC SMAPI 4.5.2 实例并显示中文标题菜单。标题画面只能验证启动和渲染，不能证明每个 Mod 已加载。建议在点击「启动游戏」**之前**开始实时采集，避免启动日志被覆盖：

```powershell
adb -d logcat -v threadtime -T 1 'SVL.PcHost:I' '*:S'
```

在另一终端用 `adb -d shell pidof 'io.qzz.svl.steaminstallpreview:pcgame'` 核对本次进程。仅在该 PID 的日志中检查 `Host Harmony active` 和 `compiled=True`、`SMAPI 已加载 N 个 Mod`（与测试实例的预期数量一致）、`游戏首帧已绘制`，并检查有无错误。若未捕获这些记录，请将对应项目记为待验证，不要引用上一次启动的结果。

若设备的系统日志缺少游戏进程，**仅隔离预览包**可在标题菜单显示约 15 秒后按需查询最近一次绘制采样。先从当前前台记录中取得组件名，避免写死构建生成的类名前缀：

```powershell
$pkg = 'io.qzz.svl.steaminstallpreview'
$top = adb -d shell dumpsys activity activities | Select-String 'topResumedActivity='
$component = [regex]::Match("$top", [regex]::Escape($pkg) + '/[\w.]+\.PcGameHostProbeActivity\b').Value
if (!$component) { throw '请先确认隔离预览包的 PC 游戏在前台' }
adb -d shell dumpsys activity $component svl-pc-summary | Select-String 'ACTIVITY |PC run=|PC no draw sample'
```

将输出的 `pid` 与 `:pcgame` 对照。摘要来自该页面的本次运行，查询不会触发绘制或采样，不写入共享存储。隔离预览包运行 PC SMAPI 时，即使关闭调试，首帧后每约 30 秒也会在实际绘制时更新内存摘要，不额外输出日志。其他模式关闭调试后仍只采集启动阶段。连续读取相同的 `elapsedMs` 只代表同一份快照；`PC no draw sample`、缺行或进程不匹配都不能作为已通过的依据。

隔离预览包的 PC SMAPI 摘要还包含 `errorGroups=[来源/阶段/异常类型:次数,...]`。来源为日志报告方，阶段和异常类型按预设关键词归类，未知项为 `other`，不是根因结论。保留最先遇到的 12 组，未入组的错误次数计入 `overflow`。比较同一轮首帧与后续样本的差值，识别持续报错。SMAPI 错误只在加载界面提示一次，不影响原日志与计数。

`steamApiMissing` 仅统计游戏连接 Steam 时明确报告缺少 `steam_api64` 的错误，它是 `observedErrors` 的子集，不能重复相加。桌面 Steamworks 与启动器的下载登录是两条独立路径；当前 PC 宿主仅面向单机，不提供 Steam 联机和成就。单次报错后能到标题不代表 Steamworks 已就绪，也不能据此忽略后续错误。

本机执行 `dotnet run --project tools/SvlPcEntryInspection -- --inspect-native "<PC 游戏目录>"` 可只读检查游戏、MonoGame 与 Steamworks.NET 的原生导入，不执行游戏文件。没有引用 Steamworks.NET 的版本不要求安装该组件。依赖清单不代表真机兼容性。

PC SMAPI 4.5.2 读取 Mod 自带的 PNG 时会调用 SkiaSharp。启用 Harmony 的 Release 通过 `Build/PcSmapiImages.xml` 保留所需的解码和预乘颜色接口，`--check-android-trim` 会检查裁剪后的 9 个方法签名。使用 GMCM 1.16.0 验收时，检查标题菜单的配置按钮，并比较同轮采样中的错误增量。若 SMAPI 已注册加载器，随后读取资源失败，摘要优先按 `loading asset` 归类；后续尝试回退到原版资源也可能报找不到文件。仅通过静态检查不能证明真机解码和显示正常。

GMCM 1.16.0 标题页触控验收：在独立测试实例点齿轮，列表和单个 Mod 的设置页应隐藏虚拟按键，让出滚动条及按钮区域。返回标题时恢复虚拟按键。只有在单独允许改键测试的情况下再进入按键捕获，确认按键临时恢复。只读测试不点保存、不进存档；返回后等待下一次 `elapsedMs` 更新再比较错误计数。

### PC 版长程验证

`SVL.PcHost` 在首次绘制和短期帧间隔采样结束时输出 `PC run=...`。开启启动器调试模式后，继续绘制时约每 30 秒补一条。只比较同一 PID、同一 run 的记录：

- `runnerMs` 为主线程创建游戏入口的耗时；SMAPI 模式包含其初始化。`firstDrawMs` 从建立加载器起算，不包含此前的版本检查或 XNB 建索引。Base 只在后台预读构造方法和 XWB 音轨索引，不在后台执行游戏静态构造或创建音频设备。
- `mods`、`packs` 来自 SMAPI 实际报告的数量，-1 表示未观察到。`observedErrors` 是观察到的错误消息条数，不覆盖崩溃、警告和未上报的异常。摘要不包含 Mod 自定义文本或存档名。
- `xnbOpens` 是成功打开 XNB 流的总次数，不是纹理数。`xnbDetached` 统计提前释放文件的次数，`openDescriptors` 是进程全部文件描述符的抽样。`managedBytes` 与 `sampledPeakBytes` 仅反映托管内存采样，不代表 GPU 或整个进程的峰值。

先比较原版和独立 SMAPI 实例的标题页；重型包另用隔离环境和可丢弃的测试存档，记录进入农场、场景往返、过夜、重新读档及前后台切换的表现。不要使用日常存档。框架引用检查通过不能代替这一步。
