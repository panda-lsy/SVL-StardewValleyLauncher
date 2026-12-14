# Android Steam WebSocket 回归测试

独立测试应用 `io.qzz.svl.steamtransportqa` 只连接本机测试服务；不访问 Steam、不含游戏文件、不读取用户账号。它直接引用生产的 `SvlAndroidSteamTransport.cs`，用于验证 Android 上 SteamKit 使用的 HTTP 处理器能完成 WebSocket 握手。

1. 确认已连接模拟器、端口 18765 未被占用，另开终端运行 `python tools/SvlAndroidSteamTransportProbe/ws_server.py`。
2. 执行 `adb reverse tcp:18765 tcp:18765`，然后用 Android SDK/JDK 构建该项目，如 `dotnet build tools/SvlAndroidSteamTransportProbe -c Debug -p:RuntimeIdentifier=android-x64`。
3. 使用 `aapt dump badging` 确认生成包名，再安装该独立测试 APK；启动应用并查看 `adb logcat -d -s SVL.TRANSPORTQA:I *:S`。`implicit: Open`、`svl-steam-config: Open` 和 `RESULT: PASS` 为通过；`default-httpclient` 在部分 Android 版本失败是已知对照现象。
4. 测试后可卸载 `io.qzz.svl.steamtransportqa`、执行 `adb reverse --remove tcp:18765`，并停止自己启动的本地服务。

这只验证本地握手处理器，不代表 Steam TLS、Steam Guard 授权或游戏 Depot 下载通过。
