using Android.Content;
using Android.OS;
using Android.Provider;
using Document = Android.Provider.DocumentsContract.Document;
using Uri = Android.Net.Uri;

namespace Paperleap.Mobile;

internal static class Documents
{
    public static LibraryLocation Root(ContentResolver resolver, Uri tree, CancellationToken token)
    {
        using var signal = new CancellationSignal();
        using var registration = token.Register(signal.Cancel);
        using var root = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree))!;
        var name = LocalBook.DisplayName(resolver, root, signal);
        return new LibraryLocation(tree.ToString()!, [new FolderLink(root.ToString()!, name)]);
    }

    public static LibraryIndex List(ContentResolver resolver, LibraryLocation route, CancellationToken token)
    {
        using var here = Uri.Parse(route.Path[^1].Address)!;
        return LibraryIndex.Create(Children(resolver, here, token));
    }

    public static IEnumerable<DirectoryItem> Children(ContentResolver resolver, Uri folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var signal = new CancellationSignal();
        using var registration = token.Register(signal.Cancel);
        var parent = DocumentsContract.GetDocumentId(folder);
        using var children = DocumentsContract.BuildChildDocumentsUriUsingTree(folder, parent);
        using var cursor = resolver.Query(children!,
            [Document.ColumnDocumentId, Document.ColumnDisplayName, Document.ColumnMimeType],
            null, null, null, signal) ?? throw new IOException("无法打开目录。");
        try
        {
            int idColumn = cursor.GetColumnIndexOrThrow(Document.ColumnDocumentId);
            int nameColumn = cursor.GetColumnIndexOrThrow(Document.ColumnDisplayName);
            int typeColumn = cursor.GetColumnIndexOrThrow(Document.ColumnMimeType);
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested();
                var id = cursor.GetString(idColumn);
                var name = cursor.GetString(nameColumn);
                if (string.IsNullOrEmpty(id) || id == parent || string.IsNullOrEmpty(name) ||
                    name.StartsWith('.') || name == "__MACOSX") continue;
                using var uri = DocumentsContract.BuildDocumentUriUsingTree(folder, id)!;
                yield return new DirectoryItem(uri.ToString()!, name, cursor.GetString(typeColumn) == Document.MimeTypeDir);
            }
        }
        finally { cursor.Close(); }
    }
}
