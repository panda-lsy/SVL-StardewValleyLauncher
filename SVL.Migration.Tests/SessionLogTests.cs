using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Diagnostics;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SessionLogTests
{
    [TestMethod]
    public void LogsHaveSeparateTimestampsAndRetainStackTracesWithoutCredentials()
    {
        var directory = Directory.CreateTempSubdirectory("svl-session-");
        try
        {
            using (var launcher = new SessionLog(directory.FullName, false))
            using (var game = new SessionLog(directory.FullName, true))
            {
                launcher.Write("导航", "启动实例");
                game.Write("SMAPI", new string('a', 2048) + "\n末尾堆栈");
                game.Write("Mod", "https://example.invalid/?token=sensitive");
                launcher.Write("SVL", "api key: sensitive");
            }
            var launcherFile = directory.GetFiles("????????-??????-???-launcher-*.log").Single();
            var gameFile = directory.GetFiles("????????-??????-???-game-*.log").Single();
            var first = File.ReadAllText(launcherFile.FullName);
            var second = File.ReadAllText(gameFile.FullName);
            StringAssert.Contains(first, "启动实例");
            StringAssert.Contains(second, "末尾堆栈");
            Assert.IsFalse(first.Contains("末尾堆栈") || second.Contains("启动实例"));
            Assert.IsFalse((first + second).Contains("sensitive"));
        }
        finally { directory.Delete(true); }
    }
}
