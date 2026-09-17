using PAPERLEAP.Domain;

namespace PAPERLEAP.Tests;

public sealed class UserDataMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PAPERLEAP-Migration-" + Guid.NewGuid());

    [Fact]
    public void Migration_PreservesLegacyDataAndImportsSettingsWithoutCacheOrPlugins()
    {
        Write("ComicAgain/libraries.json", "library");
        Write("ComicAgain/reading-history.json", "history");
        Write("ComicAgain/online-shelf.json.bak", "backup");
        Write("ComicAgain/source-settings/token.settings", "encrypted");
        Write("ComicAgain/shelf-covers/cover.png", "cover");
        Write("ComicAgain/online-cache/page.png", "cache");
        Write("ComicAgain/plugins/old.Source.dll", "plugin");

        UserDataMigration.Migrate(_root);

        Assert.Equal("library", Read("PAPERLEAP/libraries.json"));
        Assert.Equal("history", Read("PAPERLEAP/reading-history.json"));
        Assert.Equal("backup", Read("PAPERLEAP/online-shelf.json.bak"));
        Assert.Equal("encrypted", Read("PAPERLEAP/source-settings/token.settings"));
        Assert.Equal("cover", Read("PAPERLEAP/shelf-covers/cover.png"));
        Assert.Equal("history", Read("ComicAgain/reading-history.json"));
        Assert.False(Directory.Exists(Path.Combine(_root, "PAPERLEAP/online-cache")));
        Assert.False(Directory.Exists(Path.Combine(_root, "PAPERLEAP/plugins")));
    }

    [Fact]
    public void Migration_DoesNotOverwriteNewDataOrReimportDeletedData()
    {
        Write("ComicAgain/libraries.json", "old");
        Write("ComicAgain/reading-history.json", "old-history");
        Write("PAPERLEAP/libraries.json", "new");
        UserDataMigration.Migrate(_root);
        File.Delete(Path.Combine(_root, "PAPERLEAP/reading-history.json"));

        UserDataMigration.Migrate(_root);

        Assert.Equal("new", Read("PAPERLEAP/libraries.json"));
        Assert.False(File.Exists(Path.Combine(_root, "PAPERLEAP/reading-history.json")));
    }

    [Fact]
    public void ValidCacheImportsEvenAfterEarlierMigrationWithoutOverwritingOrDeletingLegacyFiles()
    {
        var key = new string('A', 64) + ".image";
        var existing = new string('B', 64) + ".image";
        Write("PAPERLEAP/.legacy-import-complete", "done");
        Write("ComicAgain/online-cache/" + key, "image");
        Write("ComicAgain/online-cache/" + existing, "old");
        Write("PAPERLEAP/online-cache/" + existing, "new");
        UserDataMigration.Migrate(_root);
        Assert.Equal("image", Read("PAPERLEAP/online-cache/" + key));
        Assert.Equal("image", Read("ComicAgain/online-cache/" + key));
        Assert.Equal("new", Read("PAPERLEAP/online-cache/" + existing));
        File.Delete(Path.Combine(_root, "PAPERLEAP/online-cache/" + key));
        UserDataMigration.Migrate(_root);
        Assert.False(File.Exists(Path.Combine(_root, "PAPERLEAP/online-cache/" + key)));
    }

    [Fact]
    public void Migration_WithoutLegacyDirectoryDoesNotCreateData()
    {
        UserDataMigration.Migrate(_root);
        Assert.False(Directory.Exists(Path.Combine(_root, "PAPERLEAP")));
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(_root, relative));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
