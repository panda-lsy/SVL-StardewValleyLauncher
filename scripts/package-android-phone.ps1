<#
.SYNOPSIS
生成和验证 Android ARM64 手机侧载 Debug APK（不包含商业游戏数据）。
.DESCRIPTION
默认只打包 arm64-v8a。正式 Release 签名、Steam 账号登录和 PC GameHost 全流程仍须单独验收。
使用 -SkipBuild 可直接验证并导出现有 ARM64 构建产物。
#>
param(
    [string]$AndroidSdkDirectory = "D:\Applications\AndroidStudioSDK",
    [string]$JavaSdkDirectory = "D:\Applications\Java\Zulu17",
    [string]$OutputDirectory = "",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$project = Join-Path $root "SVL.Android\SVL.Android.csproj"

if (-not $SkipBuild) {
    $args = @(
        "build", $project, "-t:Rebuild", "-c", "Debug", "-f", "net10.0-android",
        "-p:RuntimeIdentifier=android-arm64",
        "-p:ApplicationId=io.qzz.svl.launcher",
        "-p:AndroidManifest=Properties/AndroidManifest.xml",
        "-p:EmbedAssembliesIntoApk=true", "-p:AndroidPackageFormat=apk",
        "-p:AndroidSdkDirectory=$AndroidSdkDirectory",
        "-p:JavaSdkDirectory=$JavaSdkDirectory",
        "-p:JavaMaximumHeapSize=1536M", "-m:1"
    )
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "ARM64 Android 构建失败（exit $LASTEXITCODE）。" }
}

$source = Join-Path $root "SVL.Android\bin\Debug\net10.0-android\android-arm64\io.qzz.svl.launcher-Signed.apk"
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
    throw "ARM64 已签名 APK 不存在：$source"
}

$toolsRoot = Join-Path $AndroidSdkDirectory "build-tools"
$toolsDir = Get-ChildItem -LiteralPath $toolsRoot -Directory |
    Where-Object { (Test-Path (Join-Path $_.FullName "aapt.exe")) -and
                    (Test-Path (Join-Path $_.FullName "apksigner.bat")) } |
    Sort-Object { [Version]($_.Name -replace '-.*$', '') } -Descending | Select-Object -First 1
if (-not $toolsDir) { throw "缺少 Android SDK build-tools 的 aapt/apksigner。" }
$aapt = Join-Path $toolsDir.FullName "aapt.exe"
$apksigner = Join-Path $toolsDir.FullName "apksigner.bat"
$badging = (& $aapt dump badging $source) -join "`n"
if ($LASTEXITCODE -ne 0) { throw "无法读取 APK Manifest。" }
if ($badging -notmatch "package: name='io\.qzz\.svl\.launcher'") {
    throw "APK 内部包名不是正式 io.qzz.svl.launcher，拒绝交付。"
}
if ($badging -notmatch "native-code: 'arm64-v8a'") {
    throw "APK 未包含 ARM64 原生库，拒绝交付。"
}
if ($badging -match "native-code:.*(x86_64|armeabi|x86')") {
    throw "检测到不是预期的独立 ARM64 包，请检查构建输出。"
}
if ($badging -notmatch "sdkVersion:'26'") {
    throw "APK 最低 Android 系统版本与本次验证值不一致。"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($source)
try {
    $entries = @($archive.Entries | ForEach-Object { $_.FullName })
    foreach ($name in @("SVL.Android", "SVL.Avalonia", "SteamKit2")) {
        $required = "lib/arm64-v8a/lib_$name.dll.so"
        if ($entries -notcontains $required) {
            throw "APK 缺少重要托管程序集：$required"
        }
    }
    if ($entries -notcontains "lib/arm64-v8a/libmonodroid.so") {
        throw "APK 缺少 Android ARM64 Mono 运行库。"
    }
    if (@($entries | Where-Object {
        $_ -match '(?i)(^|/)(Stardew Valley\.dll|StardewValley\.GameData\.dll)$' -or
        $_ -match '(?i)\.xnb$'
    }).Count -ne 0) {
        throw "发现不应随 APK 分发的商业游戏内容。"
    }
}
finally { $archive.Dispose() }

$manifest = (& $aapt dump xmltree $source "AndroidManifest.xml") -join "`n"
if ($LASTEXITCODE -ne 0) { throw "无法检查 Android Manifest 导出权限。" }
if ($manifest -notmatch 'PcGameHostProbeActivity') { throw "缺少自有 GameHost Activity。" }
$probeSection = $manifest -split 'PcGameHostProbeActivity', 2
if ($probeSection.Length -lt 2 -or $probeSection[1] -notmatch 'android:exported\(0x01010010\)=\(type 0x12\)0x0') {
    throw "GameHost Activity 未明确 exported=false，拒绝交付。"
}

& $apksigner verify --verbose $source
if ($LASTEXITCODE -ne 0) { throw "APK 签名无效，拒绝交付。" }

if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $root "artifacts\android-preview"
}
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$destination = Join-Path $OutputDirectory "SVL-Android-ARM64-phone-debug.apk"
if (Test-Path -LiteralPath $destination -PathType Leaf) {
    # 同包名但签名不同的 APK 无法覆盖安装。不要静默替换已有测试包，
    # 否则容易让使用者误以为新包能够升级并保留原有数据。
    function Get-ApkSignerFingerprints([string]$ApkPath) {
        $verification = & $apksigner verify --print-certs $ApkPath
        if ($LASTEXITCODE -ne 0) { throw "无法校验已有或新 APK 的签名：$ApkPath" }
        $matches = [regex]::Matches(($verification -join "`n"),
            '(?im)^.*?certificate SHA-256 digest:\s*([0-9a-f]{64})\s*$')
        $fingerprints = @($matches | ForEach-Object { $_.Groups[1].Value.ToLowerInvariant() } | Sort-Object -Unique)
        if ($fingerprints.Count -eq 0) { throw "无法读取 APK 签名证书：$ApkPath" }
        return ($fingerprints -join ';')
    }

    if ((Get-ApkSignerFingerprints $destination) -ne (Get-ApkSignerFingerprints $source)) {
        throw "新 APK 与现有安装包的签名不同，无法覆盖升级；原文件未更改。请使用原签名密钥，或通过 -OutputDirectory 输出到其他目录。"
    }
}
Copy-Item -LiteralPath $source -Destination $destination -Force

Write-Host "Android ARM64 手机 QA 包：$destination"
Write-Host "目标架构 arm64-v8a；最低 Android 8.0；内置 Mono/Avalonia/SteamKit2；v2/v3 签名验证通过。"
Get-FileHash -LiteralPath $destination -Algorithm SHA256 | Format-List
