using global::Android.Provider;

namespace SVL.Android;

internal static class AndroidSteamInstallDocuments
{
    internal static bool DeleteCreatedDocument(Uri documentUri)
    {
        var context = global::Android.App.Application.Context;
        using var uri = global::Android.Net.Uri.Parse(documentUri.AbsoluteUri);
        return uri is not null && context.ContentResolver is { } resolver &&
            DocumentsContract.IsDocumentUri(context, uri) && DocumentsContract.DeleteDocument(resolver, uri);
    }
}
