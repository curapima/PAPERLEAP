using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PAPERLEAP.Online;

/// <summary>Connection settings and tokens are encrypted for the current Windows user.</summary>
public sealed class SourceSettingsStore(string directory)
{
    private string FilePath(string sourceId) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId))) + ".settings");

    public SourceConnectionSettings? Load(string sourceId)
    {
        var path = FilePath(sourceId);
        if (!File.Exists(path)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Encoding.UTF8.GetBytes(sourceId), DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<SourceConnectionSettings>(plain)?.Validate(); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or ArgumentException)
        { throw new InvalidDataException("源设置无法读取，请重新填写。", exception); }
    }

    public void Save(string sourceId, SourceConnectionSettings settings)
    {
        settings = settings.Validate();
        Directory.CreateDirectory(directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(settings);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, Encoding.UTF8.GetBytes(sourceId), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var path = FilePath(sourceId);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, encrypted);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
