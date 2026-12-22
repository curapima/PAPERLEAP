using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.OS;
using Uri = Android.Net.Uri;

namespace Paperleap.Mobile;

// Grant the installer read access to exactly one verified file, never to the cache directory.
[ContentProvider(["com.paperleap.android.updates"], Exported = false, GrantUriPermissions = true)]
public sealed class UpdateProvider : ContentProvider
{
    internal const string Address = "content://com.paperleap.android.updates/PAPERLEAP.apk";
    internal const string Mime = "application/vnd.android.package-archive";
    internal static string Apk(Context context) => Path.Combine(context.CacheDir!.AbsolutePath, "PAPERLEAP.apk");

    internal static void VerifyPackage(Context context, string path, Version expected)
    {
        var manager = context.PackageManager!;
#pragma warning disable CS0618 // Android 8 uses the legacy signature API.
        var flags = OperatingSystem.IsAndroidVersionAtLeast(28)
            ? PackageInfoFlags.SigningCertificates : PackageInfoFlags.Signatures;
        using var installed = manager.GetPackageInfo(context.PackageName!, flags);
        using var update = manager.GetPackageArchiveInfo(path, flags);
        if (installed == null || update == null || update.PackageName != context.PackageName ||
            update.VersionName != expected.ToString() || Code(update) < Code(installed) ||
            Signers(installed) is not { Count: 1 } current || Signers(update) is not { Count: 1 } incoming ||
            current[0].ToByteArray() is not { Length: > 0 } certificate ||
            !certificate.AsSpan().SequenceEqual(incoming[0].ToByteArray()))
            throw new InvalidDataException();

        static long Code(PackageInfo info) => OperatingSystem.IsAndroidVersionAtLeast(28)
            ? info.LongVersionCode : info.VersionCode;
        static IList<Signature>? Signers(PackageInfo info) => OperatingSystem.IsAndroidVersionAtLeast(28)
            ? info.SigningInfo?.GetApkContentsSigners() : info.Signatures;
#pragma warning restore CS0618
    }

    public override bool OnCreate() => true;
    public override string? GetType(Uri uri) => uri.ToString() == Address ? Mime : null;

    public override ParcelFileDescriptor? OpenFile(Uri uri, string mode)
    {
        if (uri.ToString() != Address || mode != "r") throw new Java.IO.FileNotFoundException();
        using var file = new Java.IO.File(Apk(Context!));
        return ParcelFileDescriptor.Open(file, ParcelFileMode.ReadOnly);
    }

    public override ICursor? Query(Uri uri, string[]? projection, string? selection, string[]? args, string? sortOrder)
    {
        if (uri.ToString() != Address || !File.Exists(Apk(Context!))) return null;
        string[] columns = (projection ?? ["_display_name", "_size"]).Where(c => c is "_display_name" or "_size").ToArray();
        var cursor = new MatrixCursor(columns);
        var row = cursor.NewRow()!;
        foreach (string column in columns)
            row.Add(column == "_display_name" ? new Java.Lang.String("PAPERLEAP.apk") :
                Java.Lang.Long.ValueOf(new FileInfo(Apk(Context!)).Length));
        return cursor;
    }

    public override Uri? Insert(Uri uri, ContentValues? values) => throw new Java.Lang.UnsupportedOperationException();
    public override int Delete(Uri uri, string? selection, string[]? args) => throw new Java.Lang.UnsupportedOperationException();
    public override int Update(Uri uri, ContentValues? values, string? selection, string[]? args) =>
        throw new Java.Lang.UnsupportedOperationException();
}
