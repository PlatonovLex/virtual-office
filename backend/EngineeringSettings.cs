namespace VirtualOffice.Api;

/// <summary>Local, explicitly configured engineering inventory. The optional file is scoped
/// to this module; it cannot override the backend database, runtime or listening address.</summary>
internal sealed class EngineeringSettings : IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly IConfigurationRoot? _owned;
    private readonly bool _invalid;

    public EngineeringSettings(IConfiguration config, string backendPath)
    {
        _configuration = config;
        // An explicit startup section takes precedence as a whole, never merging project arrays.
        // Enabled=false is an explicit opt-out, not an empty array that could trigger fallback.
        if (config.GetSection("VirtualOffice:Engineering").Exists())
        {
            var enabled = config["VirtualOffice:Engineering:Enabled"];
            if (enabled is not null)
            {
                if (!bool.TryParse(enabled, out var active)) _invalid = true;
                else if (!active) _configuration = _owned = new ConfigurationBuilder().Build();
            }
            return;
        }
        var dbPath = Path.GetFullPath(config["VirtualOffice:DbPath"]
            ?? Path.Combine(backendPath, "data", "virtual-office.db"));
        var path = Path.Combine(Path.GetDirectoryName(dbPath)!, "engineering-projects.json");
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                _invalid = true;
                return;
            }
            for (var parent = new FileInfo(path).Directory; parent is not null; parent = parent.Parent)
            {
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    _invalid = true;
                    return;
                }
            }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 64 * 1024)
            {
                _invalid = true;
                return;
            }
            _owned = new ConfigurationBuilder().AddJsonStream(stream).Build();
            _configuration = _owned;
            var fileEnabled = _configuration["VirtualOffice:Engineering:Enabled"];
            if (fileEnabled is not null)
            {
                if (!bool.TryParse(fileEnabled, out var active)) _invalid = true;
                else if (!active)
                {
                    (_owned as IDisposable)?.Dispose();
                    _configuration = _owned = new ConfigurationBuilder().Build();
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // No raw parser text or file contents in HTTP responses or logs.
            _invalid = true;
        }
    }

    public IConfiguration RequireConfiguration()
    {
        if (_invalid) throw new OfficeApiException(503, "Не удалось прочитать локальную конфигурацию инженерных проектов.");
        return _configuration;
    }

    public void Dispose() => (_owned as IDisposable)?.Dispose();
}
