namespace PAPERLEAP.Online;

public sealed record SourceImageQuota(int Limit, int Usage, int ResetInSeconds);

/// <summary>Optional first-party account login. Passwords are never persisted by the reader.</summary>
public interface IAccountComicSource : IConfigurableComicSource
{
    Task<SourceConnectionSettings> LoginAsync(string email, string password, CancellationToken token);
    Task<SourceImageQuota> GetQuotaAsync(SourceConnectionSettings settings, CancellationToken token);
}
