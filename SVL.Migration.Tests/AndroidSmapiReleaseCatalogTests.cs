using System.Text.Json;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidSmapiReleaseCatalogTests
{
    [TestMethod]
    public void Github_OnlyListsActualBoundedZipAssetsFromAndroidRepository()
    {
        using var json = JsonDocument.Parse("""
            [
              {"tag_name":"4.3.2.5","assets":[]},
              {"tag_name":"test","prerelease":true,"assets":[{"name":"SMAPI-beta.zip","size":100,"browser_download_url":"https://github.com/NRTnarathip/SMAPI-Android-1.6/releases/download/beta/SMAPI-beta.zip"}]},
              {"tag_name":"4.3.2.1","assets":[
                {"name":"SMAPI-4.3.2.1.zip","size":1498987,"browser_download_url":"https://github.com/NRTnarathip/SMAPI-Android/releases/download/SMAPI-4.3.2.1-%281762834431%29/SMAPI-4.3.2.1-.1762834431.zip"},
                {"name":"SMAPI-pc.zip","size":100,"browser_download_url":"https://github.com/Pathoschild/SMAPI/releases/download/v4/SMAPI-pc.zip"},
                {"name":"SMAPI-invalid.zip","size":100,"browser_download_url":"https://github.com.example.org/NRTnarathip/SMAPI-Android-1.6/releases/download/v4/SMAPI-invalid.zip"},
                {"name":"SMAPI-large.zip","size":25165825,"browser_download_url":"https://github.com/NRTnarathip/SMAPI-Android-1.6/releases/download/v4/SMAPI-large.zip"},
                {"name":"SMAPI.apk","size":100,"browser_download_url":"https://github.com/NRTnarathip/SMAPI-Android-1.6/releases/download/v4/SMAPI.apk"}
              ]}
            ]
            """);
        var result = AndroidSmapiReleaseCatalog.ParseGithub(json.RootElement);
        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("4.3.2.1", result[0].Version);
        Assert.AreEqual("github", result[0].Source);
    }

    [TestMethod]
    public void Nexus_UsesFileIdentityAndDoesNotInventDownloadUrls()
    {
        var result = AndroidSmapiReleaseCatalog.ParseNexus([
            "File 163302: SMAPI-Android-4.3.2.5-(1775226918) ~~ Main",
            "File 123: SMAPI APK",
            "File 124: SMAPI source code",
            "请登录 Nexus",
            "File 125: unrelated"
        ]);
        Assert.AreEqual(1, result.Count);
        Assert.AreEqual(163302L, result[0].FileId);
        Assert.AreEqual("4.3.2.5", result[0].Version);
        Assert.IsNull(result[0].DownloadUrl);
    }

    [TestMethod]
    public void RestoredAndroidSmapiTask_DoesNotEnterPcInstallOrModQueue()
    {
        var task = new DownloadTaskItem
        {
            Name = "Android SMAPI",
            TaskKind = DownloadTaskKind.AndroidSmapi,
            TaskAction = DownloadTaskAction.InstallMod,
            CanRetry = true,
            CanCancel = true
        };
        task.SetState(DownloadTaskState.Downloading, "下载中");
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        typeof(DownloadPageViewModel).GetMethod("NormalizeRecoveredTaskState", flags)!.Invoke(null, [task]);
        Assert.AreEqual(DownloadTaskState.Failed, task.TaskState);
        Assert.AreEqual(DownloadTaskAction.SaveOnly, task.TaskAction);
        Assert.IsFalse(task.CanCancel);
        Assert.IsFalse(task.CanRetry);
        task.SetState(DownloadTaskState.Pending, "等待");
        Assert.IsFalse((bool)typeof(DownloadPageViewModel).GetMethod("IsPendingTask", flags)!.Invoke(null, [task])!);
    }
}
