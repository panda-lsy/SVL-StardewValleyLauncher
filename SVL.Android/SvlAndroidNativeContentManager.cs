using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>Native APK Content manager, usable as the base of the game's
/// LocalizedContentManager after a separately verified private IL adaptation.
/// Only direct Texture2D loads of the known packed format are normalized.</summary>
public class SvlAndroidNativeContentManager : ContentManager
{
    private static AndroidGameContentSource? _active;
    private readonly AndroidGameContentSource _source;
    private readonly object _loadGate = new();
    private string? _textureAsset;
    private AndroidPackedTextureInfo? _decoded;

    internal static void Activate(AndroidGameContentSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (Interlocked.CompareExchange(ref _active, source, null) is not null)
            throw new InvalidOperationException("Native Content is already active.");
    }

    internal static void Deactivate(AndroidGameContentSource source) =>
        Interlocked.CompareExchange(ref _active, null, source);

    public SvlAndroidNativeContentManager(IServiceProvider services, string rootDirectory)
        : this(services, Volatile.Read(ref _active) ??
            throw new InvalidOperationException("Native Content not mounted."))
    {
        if (!string.Equals(rootDirectory.Replace('\\', '/').TrimEnd('/'), "Content",
                StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Unsupported native Content root.");
    }

    internal SvlAndroidNativeContentManager(IServiceProvider services, AndroidGameContentSource source)
        : base(services, "Content") => _source = source;

    public override T Load<T>(string assetName)
    {
        lock (_loadGate)
        {
            if (typeof(T) != typeof(Texture2D))
                return base.Load<T>(assetName);
            var normalized = assetName.Replace('\\', '/');
            if (LoadedAssets.TryGetValue(normalized, out var cached) && cached is T)
                return base.Load<T>(assetName);
            if (_textureAsset is not null) throw new InvalidOperationException("Nested texture decode.");
            _textureAsset = normalized;
            _decoded = null;
            try
            {
                var result = base.Load<T>(assetName);
                if (result is not Texture2D texture || _decoded is not { } info ||
                    texture.ActualWidth != info.Width || texture.ActualHeight != info.Height ||
                    !info.HasContainedLogicalBounds)
                    throw new InvalidDataException("Native texture decode or allocation mismatch.");
                texture.SetImageSize(info.LogicalWidth, info.LogicalHeight);
                return result;
            }
            catch
            {
                // Never leave a rejected texture in the cache as a successful load.
                if (LoadedAssets.TryGetValue(normalized, out var failed) && failed is Texture2D texture)
                    texture.Dispose();
                LoadedAssets.Remove(normalized);
                throw;
            }
            finally { _textureAsset = null; _decoded = null; }
        }
    }

    public bool ContainsNativeAsset(string? assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName)) return false;
        try
        {
            var normalized = assetName.Replace('\\', '/');
            var path = normalized.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase) ? normalized : normalized + ".xnb";
            return _source.ContainsRawAsset(path);
        }
        catch (ArgumentException) { return false; }
    }

    protected override Stream OpenStream(string assetName)
    {
        if (_textureAsset is null)
        {
            try
            {
                return _source.OpenXnb(assetName);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new ContentLoadException("The content file was not found: " + assetName, ex);
            }
        }
        if (!string.Equals(assetName.Replace('\\', '/'), _textureAsset, StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected texture resource.");
        Stream original;
        try
        {
            original = _source.OpenXnb(assetName);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ContentLoadException("The content file was not found: " + assetName, ex);
        }
        using (original)
        {
            var (stream, info) = AndroidPackedTextureProbe.Normalize(original);
            _decoded = info;
            return stream;
        }
    }

    internal bool ProbeFarmMap()
    {
        using var stream = OpenStream("Maps/Farm");
        return stream.CanSeek && stream.ReadByte() == (byte)'X' && stream.ReadByte() == (byte)'N' &&
            stream.ReadByte() == (byte)'B';
    }
}
