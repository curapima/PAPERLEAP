namespace PAPERLEAP.Domain;

public static class UserDataMigration
{
    public static void Migrate(string localApplicationData)
    {
        // The former name is retained only to import existing user data.
        var legacy = Path.Combine(localApplicationData, "ComicAgain");
        var current = Path.Combine(localApplicationData, "PAPERLEAP");
        var marker = Path.Combine(current, ".legacy-import-complete");
        if (File.Exists(marker) || !Directory.Exists(legacy)) return;

        Directory.CreateDirectory(current);
        foreach (var name in new[] { "libraries.json", "reading-history.json", "online-shelf.json", "online-shelf.json.bak" })
        {
            CopyIfMissing(Path.Combine(legacy, name), Path.Combine(current, name));
        }
        // Cache is disposable; legacy plugins must be rebuilt against the renamed contracts.
        foreach (var name in new[] { "source-settings", "shelf-covers" })
        {
            var source = Path.Combine(legacy, name);
            if (!Directory.Exists(source)) continue;
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                CopyIfMissing(file, Path.Combine(current, name, Path.GetRelativePath(source, file)));
            }
        }
        File.WriteAllText(marker, "PAPERLEAP user data import completed.");
    }

    private static void CopyIfMissing(string source, string destination)
    {
        if (!File.Exists(source) || File.Exists(destination)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temporary);
            File.Move(temporary, destination, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
