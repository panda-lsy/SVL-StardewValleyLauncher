<#!
.SYNOPSIS
构建 Android 开发预览 APK，直接复用 SVL.Android 和桌面共享 Avalonia 类库。
.DESCRIPTION
只生成不含游戏资源的开发测试包。默认 Debug；发布签名与真机兼容性需另外验证。
#>
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [string]$AndroidSdkDirectory = "",
    [string]$JavaSdkDirectory = "",
    [string]$OutputDirectory = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

if (-not $AndroidSdkDirectory) {
    if ($env:ANDROID_HOME) {
        $AndroidSdkDirectory = $env:ANDROID_HOME
    } elseif ($env:ANDROID_SDK_ROOT) {
        $AndroidSdkDirectory = $env:ANDROID_SDK_ROOT
    } else {
        $AndroidSdkDirectory = "D:\Applications\AndroidStudioSDK"
    }
}
if (-not $JavaSdkDirectory) {
    if ($env:JAVA_HOME) {
        $JavaSdkDirectory = $env:JAVA_HOME
    } else {
        $JavaSdkDirectory = "D:\Applications\Java\Zulu17"
    }
}

if (-not (Test-Path -LiteralPath (Join-Path $AndroidSdkDirectory "platforms") -PathType Container)) {
    throw "Android SDK 不存在或缺少 platforms：$AndroidSdkDirectory"
}
if (-not (Test-Path -LiteralPath (Join-Path $JavaSdkDirectory "bin\javac.exe") -PathType Leaf)) {
    throw "没有找到 Java JDK：$JavaSdkDirectory"
}

$project = Join-Path $root "SVL.Android\SVL.Android.csproj"
$arguments = @(
    "build", $project, "-t:Rebuild", "-c", $Configuration, "-f", "net10.0-android",
    "-p:AndroidSdkDirectory=$AndroidSdkDirectory",
    "-p:JavaSdkDirectory=$JavaSdkDirectory",
    "-p:AndroidPackageFormat=apk",
    "-p:EmbedAssembliesIntoApk=true",
    # 隔离调试包也使用同一项目构建。发布包必须显式固定正式 ID / Manifest，
    # 避免增量缓存沿用 Testing/AndroidManifest.MonoGameProbe.xml。
    "-p:ApplicationId=io.qzz.svl.launcher",
    "-p:AndroidManifest=Properties/AndroidManifest.xml",
    "-m:1"
)
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$buildOutput = Join-Path $root "SVL.Android\bin\$Configuration\net10.0-android"
$apkPath = Join-Path $buildOutput "io.qzz.svl.launcher-Signed.apk"
if (-not (Test-Path -LiteralPath $apkPath -PathType Leaf)) {
    throw "构建成功但找不到 SVL 原包名的已签名 APK：$apkPath"
}
# 一台机器可能同时构建多个不同 ApplicationId 的测试包；
# 必须核对 APK 内部 manifest 的包名，而不只是文件名，避免交付错误测试包。
$buildTools = Join-Path $AndroidSdkDirectory "build-tools"
$aaptDir = Get-ChildItem -LiteralPath $buildTools -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName "aapt.exe") -PathType Leaf } |
    Sort-Object Name -Descending | Select-Object -First 1
if (-not $aaptDir) { throw "Android build-tools 中找不到 aapt.exe，无法验证 APK 包名。" }
$aapt = Join-Path $aaptDir.FullName "aapt.exe"
$badgeOutput = & $aapt dump badging $apkPath
if ($LASTEXITCODE -ne 0 -or -not ($badgeOutput -match "package: name='io.qzz.svl.launcher'")) {
    throw "APK 实际包名不是 io.qzz.svl.launcher；为避免覆盖其他会话的数据，拒绝交付。"
}
# Android Debug 的 Fast Deployment 不能用于独立侧载；检查两份核心托管程序集确实进入包内。
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($apkPath)
try {
    $entries = @($archive.Entries | ForEach-Object { $_.FullName })
    foreach ($assembly in @("SVL.Android", "SVL.Avalonia")) {
        $pattern = "^lib/[^/]+/lib_$([regex]::Escape($assembly))\.dll\.so$"
        if (-not @($entries | Where-Object { $_ -match $pattern }).Count) {
            throw "APK 未包含 $assembly 托管程序集，禁止交付可能在启动时崩溃的 Fast Deployment 包。"
        }
    }
}
finally {
    $archive.Dispose()
}
$apk = Get-Item -LiteralPath $apkPath
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $root "artifacts\android-preview"
}
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$destination = Join-Path $OutputDirectory "SVL-Android-$($Configuration.ToLowerInvariant())-preview.apk"
Copy-Item -LiteralPath $apk.FullName -Destination $destination -Force
Write-Host "Android 测试 APK：$destination"
Get-FileHash -LiteralPath $destination -Algorithm SHA256 | Format-List
