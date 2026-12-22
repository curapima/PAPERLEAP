using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using PAPERLEAP.Online;
using CipherMode = Javax.Crypto.CipherMode;

namespace Paperleap.Mobile;

internal sealed class AccountVault(Context context)
{
    private const string StoreName = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private static readonly object Gate = new();
    private readonly Context _context = context.ApplicationContext ?? context;

    // The source is authenticated independently of the filename. Each source has
    // its own key so that resetting one account never invalidates another.
    private (string Alias, string FileName, byte[] Aad) Location(string sourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        var aad = Encoding.UTF8.GetBytes("PAPERLEAP/account/v1/" + sourceId);
        var alias = "paperleap.account." + Convert.ToHexString(SHA256.HashData(aad));
        var directory = _context.NoBackupFilesDir?.AbsolutePath ?? throw new IOException("无法访问应用的私有存储。");
        return (alias, Path.Combine(directory, alias + ".bin"), aad);
    }

    public SourceConnectionSettings? Load(string sourceId)
    {
        lock (Gate)
        {
            var (alias, path, aad) = Location(sourceId);
            byte[] data;
            try { data = File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return null; }

            try
            {
                if (data.Length <= NonceBytes + TagBytes) throw new InvalidDataException();
                using var key = GetKey(alias, create: false);
                using var cipher = Cipher.GetInstance(Transformation)!;
                using var parameters = new GCMParameterSpec(TagBytes * 8, data, 0, NonceBytes);
                cipher.Init(CipherMode.DecryptMode, key, parameters);
                cipher.UpdateAAD(aad);
                var plaintext = cipher.DoFinal(data, NonceBytes, data.Length - NonceBytes)
                    ?? throw new InvalidDataException();
                try
                {
                    var settings = JsonSerializer.Deserialize<SourceConnectionSettings>(plaintext);
                    return settings?.Validate() ?? throw new InvalidDataException();
                }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }
            catch (Exception ex)
            {
                throw new IOException("无法解密此图源的设置，请清除该图源的设置后重新登录。", ex);
            }
        }
    }

    public void Save(string sourceId, SourceConnectionSettings settings)
    {
        var validated = settings.Validate();
        lock (Gate)
        {
            var (alias, path, aad) = Location(sourceId);
            try
            {
                using var key = GetKey(alias, create: true);
                using var cipher = Cipher.GetInstance(Transformation)!;
                // Let Android Keystore generate a fresh random nonce for each save.
                cipher.Init(CipherMode.EncryptMode, key);
                cipher.UpdateAAD(aad);
                var nonce = cipher.GetIV();
                if (nonce?.Length != NonceBytes) throw new CryptographicException();
                var plaintext = JsonSerializer.SerializeToUtf8Bytes(validated);
                byte[] encrypted;
                try { encrypted = cipher.DoFinal(plaintext) ?? throw new CryptographicException(); }
                finally { CryptographicOperations.ZeroMemory(plaintext); }

                string pending = path + ".tmp";
                try
                {
                    using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(nonce);
                        stream.Write(encrypted);
                        stream.Flush(flushToDisk: true);
                    }
                    File.Move(pending, path, overwrite: true);
                }
                finally { File.Delete(pending); }
            }
            catch (Exception ex)
            {
                throw new IOException("无法安全保存图源设置，请检查设备存储和系统密钥库。", ex);
            }
        }
    }

    public void Delete(string sourceId)
    {
        lock (Gate)
        {
            var (alias, path, _) = Location(sourceId);
            try
            {
                // This must also work with a damaged file or an invalidated key.
                File.Delete(path);
                File.Delete(path + ".tmp");
                using var store = KeyStore.GetInstance(StoreName)!;
                store.Load(null);
                if (store.ContainsAlias(alias)) store.DeleteEntry(alias);
            }
            catch (Exception ex)
            {
                throw new IOException("未能完全清除图源设置，请重试。", ex);
            }
        }
    }

    private static IKey GetKey(string alias, bool create)
    {
        using var store = KeyStore.GetInstance(StoreName)!;
        store.Load(null);
        if (store.GetKey(alias, null) is { } key) return key;
        if (!create) throw new CryptographicException("图源密钥不存在。");

        using var builder = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        builder.SetKeySize(256);
        builder.SetBlockModes([KeyProperties.BlockModeGcm]);
        builder.SetEncryptionPaddings([KeyProperties.EncryptionPaddingNone]);
        using var spec = builder.Build();
        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, StoreName)!;
        generator.Init(spec);
        return generator.GenerateKey() ?? throw new CryptographicException("无法创建图源密钥。");
    }
}
