using System.Text.Json;
using System.Text.Json.Serialization;

namespace PAPERLEAP.Domain;

public sealed record UserPreferences
{
    public ReaderMode ReaderMode { get; init; } = ReaderMode.DoublePage;
    public FitMode FitMode { get; init; } = FitMode.FitPage;
    public bool RightToLeft { get; init; } = true;
    public bool KeepCoverSingle { get; init; } = true;
    public bool EnhanceMonochrome { get; init; }
    public bool AiDenoise { get; init; }
    public bool ComicHd { get; init; }
    public ReaderTheme ReaderTheme { get; init; } = ReaderTheme.Light;
    public double FullScreenMarginPercent { get; init; }

    // Older releases stored fixed insets of 12 and 28 DIPs.
    [JsonPropertyName("FullScreenMargin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyFullScreenMargin { get; init; }

    public bool ChapterDescending { get; init; }
    public double? WindowWidth { get; init; }
    public double? WindowHeight { get; init; }
    public double? WindowLeft { get; init; }
    public double? WindowTop { get; init; }
    public bool IsMaximized { get; init; }

    public UserPreferences Sanitize()
    {
        var readerMode = Enum.IsDefined(ReaderMode) ? ReaderMode : ReaderMode.DoublePage;
        var fitMode = Enum.IsDefined(FitMode) ? FitMode : FitMode.FitPage;
        var theme = Enum.IsDefined(ReaderTheme) ? ReaderTheme : ReaderTheme.Light;
        var width = WindowWidth is { } w && double.IsFinite(w) && w >= 960 && w <= 7680 ? w : (double?)null;
        var height = WindowHeight is { } h && double.IsFinite(h) && h >= 600 && h <= 4320 ? h : (double?)null;
        var left = WindowLeft is { } l && double.IsFinite(l) ? l : (double?)null;
        var top = WindowTop is { } t && double.IsFinite(t) ? t : (double?)null;

        return this with
        {
            ReaderMode = readerMode,
            FitMode = fitMode,
            ReaderTheme = theme,
            FullScreenMarginPercent = LegacyFullScreenMargin switch
            {
                "Small" => 1.5,
                "Standard" => 3,
                _ => double.IsFinite(FullScreenMarginPercent)
                    ? Math.Round(Math.Clamp(FullScreenMarginPercent, 0, 15) * 2) / 2 : 0
            },
            LegacyFullScreenMargin = null,
            WindowWidth = width,
            WindowHeight = height,
            WindowLeft = left,
            WindowTop = top
        };
    }
}

public sealed class UserPreferencesStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _gate = new();
    private UserPreferences _current;

    public UserPreferencesStore(string path)
    {
        _path = path;
        _current = LoadInitial(path);
    }

    public UserPreferences Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public UserPreferences Update(Func<UserPreferences, UserPreferences> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        lock (_gate)
        {
            _current = updater(_current).Sanitize();
            return _current;
        }
    }

    public void Save()
    {
        var snapshot = Current;
        _writeGate.Wait();
        try
        {
            WriteSnapshot(snapshot);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SaveAsync()
    {
        var snapshot = Current;
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => WriteSnapshot(snapshot)).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static UserPreferences LoadInitial(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new UserPreferences { ComicHd = true };
            }

            var loaded = JsonSerializer.Deserialize<UserPreferences>(File.ReadAllText(path), SerializerOptions);
            return (loaded ?? new UserPreferences()).Sanitize();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return new UserPreferences();
        }
    }

    private void WriteSnapshot(UserPreferences snapshot)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(snapshot, SerializerOptions));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch (IOException) { }
            }
        }
    }
}
