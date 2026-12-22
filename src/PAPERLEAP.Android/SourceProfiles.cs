using System.Collections.Concurrent;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

internal static class SourceProfiles
{
    private static readonly AccountVault Vault = new(Application.Context);
    private static readonly ConcurrentDictionary<string, bool> Failed = new();
    private static readonly SemaphoreSlim Writes = new(1);
    public static Task Ready { get; } = Task.Run(Load);

    public static bool NeedsReset(IComicSource source) => Failed.ContainsKey(source.Id);

    private static void Load()
    {
        foreach (var source in OnlineBook.Sources.OfType<IConfigurableComicSource>())
        {
            try
            {
                if (Vault.Load(source.Id) is { } saved)
                    source.Configure(AccountSettings.Prepare(source, saved.ApiBaseUrl, saved.Authorization));
            }
            catch (Exception)
            {
                // A key invalidated on one route must not disable the other sources.
                Failed[source.Id] = true;
            }
        }
    }

    public static async Task SaveAsync(IConfigurableComicSource source, SourceConnectionSettings settings)
    {
        await Ready.ConfigureAwait(false);
        await Writes.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                if (settings == source.DefaultSettings) Vault.Delete(source.Id);
                else Vault.Save(source.Id, settings);
                source.Configure(settings);
                Failed.TryRemove(source.Id, out _);
            }).ConfigureAwait(false);
        }
        finally { Writes.Release(); }
    }
}
