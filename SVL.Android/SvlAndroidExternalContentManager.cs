using System.Threading;
using Microsoft.Xna.Framework.Content;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>
/// SVL 自有 Android 外部 PC XNB 内容提供器。完整正版文件须先由用户导入
/// SVL 私有 game-* 目录；绝不从第三方宿主或 APK 私有资产读取商业游戏资源。
/// Android MonoGame 的 ContentManager 默认使用 APK Assets，故须重定向其
/// OpenStream 才能加载真正的 PC Stardew 游戏 XNB。
/// </summary>
public class SvlAndroidExternalContentManager : ContentManager
{
    private static SvlPcGameContentSource? _currentGameSource;
    private static int _openedAssets;
    internal static int OpenedAssets => Volatile.Read(ref _openedAssets);
    internal static int DetachedAssets => Volatile.Read(ref _currentGameSource)?.DetachedStreams ?? 0;
    private readonly SvlPcGameContentSource _source;

    /// <summary>
    /// PC 游戏运行时在单实例 Android GameHost 进程内注册用户自有内容源。
    /// 不跨应用共享，不允许同时绑定两种不同版本目录。
    /// </summary>
    private static PcSessionMetrics? _startup;
    internal static void FinishStartup() => Volatile.Write(ref _startup, null);

    internal static void Activate(SvlPcGameContentSource source, PcSessionMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var existing = Interlocked.CompareExchange(ref _currentGameSource, source, null);
        if (existing is null)
        {
            Interlocked.Exchange(ref _openedAssets, 0);
            Volatile.Write(ref _startup, metrics);
        }
        if (existing is not null && !ReferenceEquals(existing, source))
            throw new InvalidOperationException("已有另一套 PC 版游戏资源挂载；请先结束当前宿主。");
    }

    internal static void Deactivate(SvlPcGameContentSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (ReferenceEquals(Interlocked.CompareExchange(ref _currentGameSource, null, source), source))
            FinishStartup();
    }

    private static SvlPcGameContentSource Current =>
        Volatile.Read(ref _currentGameSource) ??
        throw new InvalidOperationException("尚未绑定 SVL 私有 PC 游戏 Content 源。");

    /// <summary>
    /// 供通过 Mono.Cecil 将 LocalizedContentManager 基类安全重定向后调用，
    /// 与 PC 原 ContentManager(IServiceProvider,string) 构造签名兼容。
    /// </summary>
    public SvlAndroidExternalContentManager(IServiceProvider services, string rootDirectory)
        : this(services, Current)
    {
        // 忽略 PC 游戏原来的相对 Content 路径，但保留真实绝对文件位置，
        // 让 XACT FarmerSounds.xgs/WaveBank.xwb 等非 XNB 文件能够按路径访问。
    }

    public SvlAndroidExternalContentManager(IServiceProvider services, SvlPcGameContentSource source)
        : base(services, source?.ContentDirectory ??
            throw new ArgumentNullException(nameof(source)))
    {
        _source = source;
    }

    protected override Stream OpenStream(string assetName)
    {
        Stream input;
        try
        {
            var startup = Volatile.Read(ref _startup);
            var started = startup is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            input = _source.OpenXnb(assetName);
            startup?.RecordXnbOpen(started);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ContentLoadException("The content file was not found: " + assetName, ex);
        }
        var opened = Interlocked.Increment(ref _openedAssets);
        if (opened <= 8)
            global::Android.Util.Log.Info("SVL.PcContent",
                $"Android 外部资源解码流 #{opened}: {assetName}");
        return input;
    }
}
