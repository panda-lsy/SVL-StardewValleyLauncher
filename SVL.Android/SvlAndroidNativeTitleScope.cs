using Microsoft.Xna.Framework;
using MonoGame.Framework.Content;
using SVL.Core.Platform.Services;

namespace SVL.Android;

/// <summary>Mount installed game's Content namespace only in the native host.
/// Large XWB data continues to use the separately validated sequential reader.</summary>
internal sealed class SvlAndroidNativeTitleScope : IDisposable, IContentProvider
{
    private readonly AndroidGameContentSource _source;
    private readonly IContentProvider? _previous;
    private bool _disposed;

    internal SvlAndroidNativeTitleScope(AndroidGameContentSource source)
    {
        _source = source;
        _previous = TitleContainer.ContentProvider;
        if (_previous is SvlAndroidNativeTitleScope)
            throw new InvalidOperationException("Native Content is already mounted.");
        TitleContainer.ContentProvider = this;
    }

    public Task<bool> FetchContent(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (AndroidGameContentSource.TryGetTitleContentPath(name, out var path))
            return Task.FromResult(_source.ContainsRawAsset(path));
        return _previous?.FetchContent(name) ?? Task.FromResult(true);
    }

    public Stream OpenReadStream(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (AndroidGameContentSource.TryGetTitleContentPath(name, out var path))
            return _source.OpenAsset(path);
        // Only names outside the mounted namespace may fall back to host assets.
        return _previous?.OpenReadStream(name)!;
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (!ReferenceEquals(TitleContainer.ContentProvider, this))
            throw new InvalidOperationException("Native Content provider ownership changed.");
        TitleContainer.ContentProvider = _previous;
        _disposed = true;
    }
}
