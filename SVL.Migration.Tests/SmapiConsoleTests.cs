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
    public async Task ManagedSmapiUsesLittleEndianUtf16AndDoesNotPrefixTheFirstCommand()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows Unicode console test");
        var root = Directory.CreateTempSubdirectory("SVL Unicode ");
        try
        {
            var host = Path.Combine(root.FullName, "StardewModdingAPI.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), host);
            File.WriteAllText(Path.ChangeExtension(host, ".dll"), "");
            var log = new ConcurrentQueue<string>();
            var service = new ExternalProcessService((line, _) => log.Enqueue(line));
            using var child = service.TryStartProcess(host, "/d /u /c echo 中文控制台", root.FullName);
            Assert.IsNotNull(child);
            Assert.AreEqual(1200, child.StartInfo.StandardInputEncoding.CodePage);
            Assert.AreEqual(0, child.StartInfo.StandardInputEncoding.GetPreamble().Length);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(log.Contains("中文控制台"));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task DebugConsoleSendsOnceRecallsDraftAndClearsHistoryAfterExit()
    {
        var root = Directory.CreateTempSubdirectory("SVL history ");
        try
        {
            var win = OperatingSystem.IsWindows();
            var host = Path.Combine(root.FullName, win ? "StardewModdingAPI.exe" : "StardewModdingAPI");
            File.Copy(win ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", host);
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
            await session.Dispatch<bool>(async () =>
            {
                var terminal = SmapiTerminal.Instance;
                var output = new ConcurrentQueue<string>();
                var service = new ExternalProcessService((line, _) => output.Enqueue(line), terminal.Attach);
                using var child = service.TryStartProcess(host, win ? "/d /q" : "-s", root.FullName);
                Assert.IsNotNull(child);
                using var vm = new DebugConsoleViewModel(DebugConsoleService.Instance);
                var window = new SVL.Avalonia.Views.DebugConsoleWindow { DataContext = vm };
                try
                {
                    window.Show();
                    Assert.IsTrue(vm.CanSend);
                    vm.Input = "echo command-ok";
                    await vm.SendSmapiCommand.ExecuteAsync(null);
                    Assert.AreEqual("", vm.Input);
                    vm.Input = "draft";
                    vm.Recall(-1);
                    Assert.AreEqual("echo command-ok", vm.Input);
                    vm.Recall(1);
                    Assert.AreEqual("draft", vm.Input);
                }
                finally
                {
                    child.StandardInput.Close();
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    window.Close();
                }
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, output.Count(line => line.TrimEnd().EndsWith("command-ok", StringComparison.Ordinal)), string.Join("|", output));
                Assert.IsFalse(vm.CanSend);
                vm.Recall(-1);
                Assert.AreEqual("", vm.Input);
                return true;
            }, CancellationToken.None);
        }
        finally { root.Delete(true); }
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
            var terminal = new SmapiTerminal();
            var service = new ExternalProcessService((line, error) => log.Enqueue((line, error)), terminal.Attach);
            using var child = service.TryStartProcess(host, win ? "/d /q" : "-s", root.FullName);
            Assert.IsNotNull(child);
            Assert.IsTrue(child.StartInfo.CreateNoWindow);
            Assert.IsFalse(child.StartInfo.UseShellExecute);
            Assert.AreSame(child, terminal.Current);
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => terminal.SendAsync(child, "help\nexit"));
            await terminal.SendAsync(child, "echo svl-ready");
            Assert.IsTrue(SpinWait.SpinUntil(() => log.Any(l => !l.Error && l.Text.EndsWith("svl-ready")), 5000));
            Assert.IsFalse(child.HasExited);
            await terminal.SendAsync(child, "echo svl-stderr 1>&2");
            await child.StandardInput.WriteLineAsync("exit 0");
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(SpinWait.SpinUntil(() => terminal.Current == null, 2000));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => terminal.SendAsync(child, "help"));
            Assert.IsTrue(log.Any(l => l.Error && l.Text.Contains("svl-stderr")));
        }
        finally { root.Delete(recursive: true); }
    }
}
