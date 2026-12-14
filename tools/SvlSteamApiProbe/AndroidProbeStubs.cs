// 此文件仅用于桌面无账号探针，Android 真机构建不会包含这些模拟类型。
namespace Android.App
{
    internal static class Application { public static Android.Content.Context Context { get; } = new(); }
}
namespace Android.Content
{
    internal sealed class Context
    {
        public Android.Content.PM.PackageManager? PackageManager => null;
        public ProbeFile? FilesDir => null;
        public void StartActivity(Intent intent) { }
    }
    internal sealed class ProbeFile { public string CanonicalPath => string.Empty; }
    internal sealed class Intent : IDisposable
    {
        public void AddFlags(ActivityFlags flags) { }
        public void Dispose() { }
    }
    internal enum ActivityFlags { NewTask }
    internal class ActivityNotFoundException : Exception { }
}
namespace Android.Content.PM
{
    internal sealed class PackageManager
    {
        public Android.Content.Intent? GetLaunchIntentForPackage(string package) => null;
    }
}
namespace Android.OS
{
    internal class RemoteException : Exception { }
    internal sealed class StatFs : IDisposable
    {
        public StatFs(string path) { }
        public long AvailableBytes => 0;
        public void Dispose() { }
    }
}
namespace Android.Util
{
    internal static class Log { public static int Info(string tag, string message) => 0; }
}
namespace Java.Lang
{
    internal class Exception : System.Exception { }
    internal class SecurityException : Exception { }
}
namespace SVL.Android
{
    internal static class AndroidSteamMobileSessionStore
    {
        public static ISteamMobileSessionStore Create() => new EmptySessionStore();

        private sealed class EmptySessionStore : ISteamMobileSessionStore
        {
            public SteamMobileRefreshSession? Read() => null;
            public void Write(SteamMobileRefreshSession session) { }
            public void Clear() { }
        }
    }

    internal static class SvlAndroidSteamNetworkDiagnostics
    {
        public static Task<SVL.Avalonia.Services.SteamMobileNetworkCheckResult> CheckAsync(CancellationToken token) =>
            throw new PlatformNotSupportedException("桌面探针不调用 Android 网络诊断。");
    }
}
