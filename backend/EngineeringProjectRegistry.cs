using System.Globalization;
using System.Security;
using System.Text.RegularExpressions;

namespace VirtualOffice.Api;

/// <summary>A project explicitly authorized by the operator in service configuration.</summary>
public sealed record EngineeringProject(string Id, string Name, string RepositoryPath, string RemoteUrl, string BaseBranch);

/// <summary>
/// Immutable allowlist for the engineering gateway. This is not a filesystem sandbox;
/// paths are checked again when a particular project is retrieved, and the operating
/// system remains the authority on filesystem permissions. No repository is written here.
/// </summary>
public sealed class EngineeringProjectRegistry
{
    private static readonly Regex ProjectId = new(@"\A[a-z0-9][a-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex OwnerName = new(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant);
    private static readonly Regex RepositoryName = new(@"\A[A-Za-z0-9_.-]{1,100}\z", RegexOptions.CultureInvariant);
    private static readonly Regex BranchName = new(@"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase)
        { "Id", "Name", "RepositoryPath", "RemoteUrl", "BaseBranch" };

    private readonly IReadOnlyList<EngineeringProject> _projects = Array.Empty<EngineeringProject>();

    /// <summary>
    /// Redacted diagnostic for an invalid allowlist. An invalid entry disables the entire
    /// engineering registry, not the rest of the office. No raw paths or URLs are included.
    /// </summary>
    public string? ConfigurationError { get; }

    public EngineeringProjectRegistry(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        try
        {
            var section = configuration.GetSection("VirtualOffice:Engineering:Projects");
            if (section.Value is not null)
                throw new ConfigurationValidationException("Engineering projects must be configured as an array.");

            var projects = new List<EngineeringProject>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var paths = new HashSet<string>(PathComparer);
            foreach (var item in section.GetChildren())
            {
                var index = projects.Count;
                if (!string.Equals(item.Key, index.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    || item.Value is not null || item.GetChildren().Any(child => !Fields.Contains(child.Key) || child.GetChildren().Any()))
                    throw Invalid(index, "array entry");

                var id = item["Id"];
                if (id is null || id.Length > 64 || !ProjectId.IsMatch(id) || !ids.Add(id))
                    throw Invalid(index, "Id (invalid or duplicate)");

                var name = item["Name"]?.Trim();
                if (string.IsNullOrEmpty(name) || name.Length > 100 || name.Any(char.IsControl))
                    throw Invalid(index, "Name");

                if (!TryValidateRepositoryPath(item["RepositoryPath"], out var path) || !paths.Add(path))
                    throw Invalid(index, "RepositoryPath (invalid, inaccessible or duplicate)");
                if (projects.Any(project => Overlaps(path, project.RepositoryPath)))
                    throw Invalid(index, "RepositoryPath (overlaps another project)");

                if (!TryNormalizeRemote(item["RemoteUrl"], out var remote))
                    throw Invalid(index, "RemoteUrl");

                var branch = item["BaseBranch"];
                if (!IsValidBranchName(branch))
                    throw Invalid(index, "BaseBranch");

                projects.Add(new EngineeringProject(id, name, path, remote, branch!));
            }

            _projects = projects.AsReadOnly();
        }
        catch (ConfigurationValidationException error)
        {
            ConfigurationError = error.Message;
        }
    }

    public IReadOnlyList<EngineeringProject> List()
    {
        EnsureConfigured();
        return _projects;
    }

    public EngineeringProject Get(string id)
    {
        EnsureConfigured();
        var project = _projects.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (project is null)
            throw new OfficeApiException(404, "Engineering project is not registered.");

        // The configured directory or .git may have been replaced since startup.
        if (!TryValidateRepositoryPath(project.RepositoryPath, out var checkedPath) || !PathComparer.Equals(checkedPath, project.RepositoryPath))
            throw new OfficeApiException(503, "Engineering project directory is unavailable or no longer satisfies the configured path policy.");

        return project;
    }

    /// <summary>
    /// Accepts only the explicit SSH form git@github.com:owner/repo.git or an HTTPS
    /// GitHub URL without credentials, query strings, ports or fragments. HTTPS URLs
    /// without the .git suffix acquire it. Protocol is preserved; owner/repo casing
    /// is preserved (GitHub names can be compared OrdinalIgnoreCase by the gateway).
    /// </summary>
    public static bool TryNormalizeRemote(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(value) || value.Length > 256) return false;

        const string ssh = "git@github.com:";
        const string https = "https://github.com/";
        string prefix;
        if (value.StartsWith(ssh, StringComparison.Ordinal)) prefix = ssh;
        else if (value.StartsWith(https, StringComparison.Ordinal)) prefix = https;
        else return false;

        var path = value[prefix.Length..];
        if (path.EndsWith(".git", StringComparison.Ordinal)) path = path[..^4];
        else if (prefix == ssh) return false;

        var parts = path.Split('/');
        if (parts.Length != 2 || !OwnerName.IsMatch(parts[0]) || parts[0].Contains("--", StringComparison.Ordinal)
            || !RepositoryName.IsMatch(parts[1]) || parts[1] is "." or ".."
            || parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            return false;

        normalized = prefix + parts[0] + "/" + parts[1] + ".git";
        return true;
    }

    /// <summary>A conservative, unambiguous branch-name subset, not arbitrary refspecs.</summary>
    public static bool IsValidBranchName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128 || !BranchName.IsMatch(value)
            || value.Equals("HEAD", StringComparison.OrdinalIgnoreCase) || value.StartsWith("refs/", StringComparison.OrdinalIgnoreCase)
            || value.Contains("..", StringComparison.Ordinal) || value.EndsWith('.')) return false;

        return value.Split('/').All(segment => segment.Length > 0 && !segment.StartsWith('.')
            && !segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase));
    }

    private void EnsureConfigured()
    {
        if (ConfigurationError is not null) throw new OfficeApiException(503, ConfigurationError);
    }

    private static ConfigurationValidationException Invalid(int index, string field) =>
        new($"Engineering project configuration entry {index + 1}: {field} is not allowed.");

    private static bool Overlaps(string left, string right) =>
        left.StartsWith(right + Path.DirectorySeparatorChar, PathComparison)
        || right.StartsWith(left + Path.DirectorySeparatorChar, PathComparison);

    private static bool TryValidateRepositoryPath(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(value) || value.Length > 2048 || value != value.Trim() || value.Any(char.IsControl)) return false;

        try
        {
            if (!Path.IsPathFullyQualified(value)) return false;

            // No network/device paths on Windows, nor device aliases/ADS. A local disk
            // project may not traverse ambiguous trailing-dot/space or 8.3 aliases.
            if (OperatingSystem.IsWindows())
            {
                if (value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':'
                    || !Path.IsPathRooted(value) || (value[2] != '\\' && value[2] != '/') || value[2..].Contains(':'))
                    return false;
            }
            else if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal)) return false;

            var rawRoot = Path.GetPathRoot(value);
            if (string.IsNullOrEmpty(rawRoot)) return false;
            var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            foreach (var segment in value[rawRoot.Length..].Split(separators, StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment is "." or "..") return false;
                if (OperatingSystem.IsWindows() && (segment.EndsWith('.') || segment.EndsWith(' ') || segment.Contains('~')))
                    return false;
            }

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || PathComparer.Equals(full, root) || !IsOrdinaryDirectory(root)) return false;

            var current = root;
            foreach (var segment in full[root.Length..].Split(separators, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if (!IsOrdinaryDirectory(current)) return false;
            }

            // Worktree gitfiles and linked .git directories are unsupported by this slice.
            if (!IsOrdinaryDirectory(Path.Combine(full, ".git"))) return false;

            normalized = full;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            // Do not include user-controlled filesystem exception strings in API responses.
            return false;
        }
    }

    private static bool IsOrdinaryDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        return attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    private sealed class ConfigurationValidationException(string message) : Exception(message) { }
}
