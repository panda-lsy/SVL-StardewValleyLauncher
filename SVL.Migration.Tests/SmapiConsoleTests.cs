using Avalonia.Headless;
using Avalonia.Threading;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;
using System.Collections.Concurrent;

namespace SVL.Migration.Tests;

[TestClass]
[DoNotParallelize]
public sealed class SmapiConsoleTests
{
    [TestMethod]
    public async Task ConsoleReopenDuringBurstKeepsOneFilteredCopyOfTheLatestLines()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
        await session.Dispatch(() =>
        {
            var logs = DebugConsoleService.Instance;
            logs.Clear();
            try
            {
                using (var previous = new DebugConsoleViewModel(logs))
                    logs.AppendSmapi("\x1b[32mready\x1b[0m", false);
                using var view = new DebugConsoleViewModel(logs);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, view.AllLogEntries.Count);
                StringAssert.EndsWith(view.LogsText, "[SMAPI] ready");
                view.ShowInfo = false;
                for (var i = 0; i < 810; i++) logs.AppendSmapi("same", i % 2 == 0);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(800, view.AllLogEntries.Count);
                Assert.AreEqual(400, view.FilteredLogEntries.Count);
                logs.AppendSmapi("last", false);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(399, view.FilteredLogEntries.Count);
                logs.Clear();
                logs.AppendSmapi("final", true);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, view.AllLogEntries.Count);
                StringAssert.EndsWith(view.LogsText, "[SMAPI] final");
            }
            finally { logs.Clear(); }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task LauncherRedirectsBothStreamsUntilExitWithoutOpeningConsole()
    {
        var root = Directory.CreateTempSubdirectory("SVL console ");
        try
        {
            var win = OperatingSystem.IsWindows();
            var host = Path.Combine(root.FullName, win ? "StardewModdingAPI.exe" : "StardewModdingAPI");
            File.Copy(win ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", host);
            var log = new ConcurrentQueue<(string Text, bool Error)>();
            var service = new ExternalProcessService((line, error) => log.Enqueue((line, error)));
            using var child = service.TryStartProcess(host, win ? "/d /q" : "-s", root.FullName);
            Assert.IsNotNull(child);
            Assert.IsTrue(child.StartInfo.CreateNoWindow);
            Assert.IsFalse(child.StartInfo.UseShellExecute);
            await child.StandardInput.WriteLineAsync("echo svl-ready");
            await child.StandardInput.FlushAsync();
            Assert.IsTrue(SpinWait.SpinUntil(() => log.Any(l => !l.Error && l.Text.EndsWith("svl-ready")), 5000));
            Assert.IsFalse(child.HasExited);
            await child.StandardInput.WriteLineAsync("echo svl-stderr 1>&2");
            await child.StandardInput.WriteLineAsync("exit 0");
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(log.Any(l => l.Error && l.Text.Contains("svl-stderr")));
        }
        finally { root.Delete(recursive: true); }
    }
}
