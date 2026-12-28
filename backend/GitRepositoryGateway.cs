using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace VirtualOffice.Api;

public sealed record GitRepositoryPreflight(string ProjectId, string State, bool Available,
    bool? RepositoryRootMatches, bool? RemoteMatches, string? Branch, string? Head,
    bool? IsClean, string Message);

/// <summary>
/// Local read-only repository diagnostics for explicitly registered engineering projects.
/// This is not a shell, a Git write permission, or a proof of remote authentication.
/// </summary>
public sealed partial class GitRepositoryGateway(IConfiguration configuration)
{
    private readonly string? _configuredExecutable = configuration["VirtualOffice:Engineering:GitExecutable"];
    private readonly string _nullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private const int ConfigLimit = 128 * 1024;
    private const int ResultLimit = 4096;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public async Task<GitRepositoryPreflight> PreflightAsync(EngineeringProject project, CancellationToken ct)
    {
        bool? rootMatches = null, remoteMatches = null, isClean = null;
        string? branch = null, head = null;
        GitRepositoryPreflight Finish(string state, string message) => new(project.Id, state,
            state is "ready" or "unborn", rootMatches, remoteMatches, branch, head, isClean, message);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        var token = timeout.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!OrdinaryDirectory(project.RepositoryPath) ||
                !OrdinaryDirectory(Path.Combine(project.RepositoryPath, ".git")))
                return Finish("blocked", "Рабочая копия или её Git-каталог недоступны или не являются обычными каталогами.");
            var repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.RepositoryPath));
            var gitDir = Path.Combine(repository, ".git");
            var configPath = Path.Combine(gitDir, "config");
            if (!OrdinaryFile(configPath) || Exists(Path.Combine(gitDir, "commondir")) ||
                Exists(Path.Combine(gitDir, "config.worktree")) ||
                Exists(Path.Combine(gitDir, "objects", "info", "alternates")) ||
                Exists(Path.Combine(gitDir, "objects", "info", "http-alternates")))
                return Finish("blocked", "Поддерживается только самостоятельная локальная рабочая копия без внешней Git-конфигурации и хранилищ объектов.");
            if (!EngineeringProjectRegistry.TryNormalizeRemote(project.RemoteUrl, out var expectedRemote))
                return Finish("blocked", "Удалённый репозиторий не разрешён конфигурацией проекта.");
            var executable = ResolveExecutable(repository);
            if (executable is null)
                return Finish("unavailable", "Не найден разрешённый локальный Git CLI. Проверьте установку Git или конфигурацию GitExecutable.");

            // Read the explicit .git/config without following includes and without selecting a repo.
            // In particular, a clean/process filter or fsmonitor configured locally may otherwise
            // launch an external program during an apparently read-only `git status`.
            var config = await RunAsync(executable, null, ConfigLimit, token,
                "config", "--file", configPath, "--no-includes", "--null", "--list");
            if (!Succeeded(config) || !SafeLocalConfig(config.Output))
                return Finish("blocked", "Локальная конфигурация Git содержит неподдерживаемые настройки или не может быть безопасно прочитана.");

            var root = await RunAsync(executable, repository, ResultLimit, token, "rev-parse", "--show-toplevel");
            rootMatches = Succeeded(root) && TrySingleLine(root.Output, out var rootPath) && SamePath(rootPath, repository);
            if (rootMatches != true)
                return Finish("blocked", "Не удалось подтвердить, что Git CLI работает именно в зарегистрированной рабочей копии.");

            var branchResult = await RunAsync(executable, repository, ResultLimit, token, "symbolic-ref", "--quiet", "--short", "HEAD");
            if (Succeeded(branchResult) && TrySingleLine(branchResult.Output, out var branchText) && branchText.Length <= 512)
                branch = branchText;
            else if (branchResult.ExitCode != 1 || branchResult.Truncated)
                return Finish("blocked", "Не удалось определить текущую ветку Git.");

            var headResult = await RunAsync(executable, repository, ResultLimit, token, "rev-parse", "--verify", "--quiet", "HEAD");
            if (Succeeded(headResult) && TrySingleLine(headResult.Output, out var headText) && IsObjectId(headText))
                head = headText;
            else if (headResult.ExitCode != 1 || headResult.Truncated || branch is null)
                return Finish("blocked", "Не удалось подтвердить корректное состояние HEAD.");

            // Get effective fetch and push URLs; neither command connects to the remote.
            // Never include discovered raw URLs in the API response (they may contain credentials).
            var fetch = await RunAsync(executable, repository, ResultLimit, token, "remote", "get-url", "--all", "origin");
            var push = await RunAsync(executable, repository, ResultLimit, token, "remote", "get-url", "--push", "--all", "origin");
            remoteMatches = MatchesRemote(fetch, expectedRemote) && MatchesRemote(push, expectedRemote);
            if (remoteMatches != true)
                return Finish("blocked", "Fetch и push URL origin должны однозначно совпадать с разрешённым репозиторием проекта.");
            if (branch is null)
                return Finish("blocked", "HEAD отсоединён; для инженерной работы требуется явная рабочая ветка.");

            // Re-read the configuration before the operation that inspects working-tree contents.
            // These checks are defence in depth, not a sandbox for an actively hostile OS user.
            if (!OrdinaryFile(configPath)) return Finish("blocked", "Конфигурация Git изменилась во время проверки.");
            var configAgain = await RunAsync(executable, null, ConfigLimit, token,
                "config", "--file", configPath, "--no-includes", "--null", "--list");
            if (!Succeeded(configAgain) || !string.Equals(config.Output, configAgain.Output, StringComparison.Ordinal))
                return Finish("blocked", "Конфигурация Git изменилась во время проверки.");
            // --no-optional-locks and GIT_OPTIONAL_LOCKS=0 prevent status index refresh writes.
            // Ignore submodule internals (not part of the registered project's working tree).
            var status = await RunAsync(executable, repository, 1, token,
                "status", "--porcelain=v1", "-z", "--ignore-submodules=all", "--untracked-files=normal");
            if (status.ExitCode != 0)
                return Finish("blocked", "Не удалось проверить состояние рабочей копии в режиме только чтения.");
            isClean = status.Output.Length == 0 && !status.Truncated;
            return head is null
                ? Finish("unborn", "Локальная рабочая копия и origin проверены. Первый коммит ещё не создан. Удалённое подключение и права записи не проверялись.")
                : Finish("ready", "Локальная рабочая копия и origin проверены. Удалённое подключение и права записи не проверялись.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Finish("timeout", "Истекло время локальной проверки Git CLI."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ArgumentException)
        { return Finish("unavailable", "Не удалось выполнить локальную проверку Git CLI. Проверьте установку и права чтения."); }
    }

    private static bool Succeeded(CommandResult result) => result.ExitCode == 0 && !result.Truncated;

    private static bool IsObjectId(string value) => value.Length is 40 or 64 &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static bool TrySingleLine(string output, out string value)
    {
        // Strip one line terminator only. Multiple URLs (even an empty second URL)
        // must not be mistaken for one authorized remote destination.
        value = output.EndsWith("\r\n", StringComparison.Ordinal) ? output[..^2]
            : output.EndsWith('\n') ? output[..^1] : output;
        return value.Length > 0 && !value.Any(char.IsControl);
    }

    private static bool MatchesRemote(CommandResult result, string expected)
        => Succeeded(result) && TrySingleLine(result.Output, out var actual) &&
           EngineeringProjectRegistry.TryNormalizeRemote(actual, out var normalized) &&
           string.Equals(expected, normalized, StringComparison.OrdinalIgnoreCase);

    private static bool SafeLocalConfig(string output)
    {
        if (!output.EndsWith('\0') && output.Length != 0) return false;
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var newline = entry.IndexOf('\n');
            var key = (newline < 0 ? entry : entry[..newline]).ToLowerInvariant();
            if (key.Length == 0 || key.Any(char.IsControl)) return false;
            // No recursive config reads, custom worktrees/partial clones, URL rewriting,
            // arbitrary status filters or external diff drivers. Config values are not exposed.
            if (key.StartsWith("include.", StringComparison.Ordinal) || key.StartsWith("includeif.", StringComparison.Ordinal) ||
                key.StartsWith("filter.", StringComparison.Ordinal) || key.StartsWith("url.", StringComparison.Ordinal) ||
                key.StartsWith("extensions.", StringComparison.Ordinal) && key != "extensions.objectformat" ||
                key is "core.worktree" or "core.fsmonitor" or "core.attributesfile" or "core.excludesfile" or "diff.external" ||
                key.StartsWith("diff.", StringComparison.Ordinal) && (key.EndsWith(".command", StringComparison.Ordinal) || key.EndsWith(".textconv", StringComparison.Ordinal)) ||
                key.StartsWith("remote.", StringComparison.Ordinal) && (key.EndsWith(".promisor", StringComparison.Ordinal) || key.EndsWith(".partialclonefilter", StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    private string? ResolveExecutable(string repository)
    {
        var executableName = OperatingSystem.IsWindows() ? "git.exe" : "git";
        IEnumerable<string?> candidates = !string.IsNullOrWhiteSpace(_configuredExecutable)
            ? [_configuredExecutable]
            : OperatingSystem.IsWindows()
                ? new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
                    .Where(path => !string.IsNullOrEmpty(path)).Select(path => Path.Combine(path, "Git", "cmd", executableName))
                : ["/usr/bin/git", "/usr/local/bin/git"];
        foreach (var candidate in candidates)
        {
            if (candidate is null || !OrdinaryFile(candidate)) continue;
            var path = Path.GetFullPath(candidate);
            if (!string.Equals(Path.GetFileName(path), executableName, PathComparison) || IsInside(path, repository)) continue;
            return path;
        }
        return null;
    }

    private static bool OrdinaryDirectory(string path) => OrdinaryPath(path, true);
    private static bool OrdinaryFile(string path) => OrdinaryPath(path, false);
    private static bool OrdinaryPath(string path, bool directory)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || OperatingSystem.IsWindows() && path.StartsWith("\\\\", StringComparison.Ordinal)) return false;
            var current = Path.GetFullPath(path);
            if (directory ? !Directory.Exists(current) : !File.Exists(current)) return false;
            // Reject reparse points for every component, not just the leaf.
            while (true)
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || current.Equals(parent, PathComparison)) break;
                current = parent;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static bool SamePath(string a, string b)
        => Path.IsPathFullyQualified(a) && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), b, PathComparison);

    private static bool IsInside(string candidate, string directory)
        => candidate.Equals(directory, PathComparison) || candidate.StartsWith(directory + Path.DirectorySeparatorChar, PathComparison);

    private Task<CommandResult> RunAsync(string executable, string? repository, int outputLimit, CancellationToken token, params string[] command)
        => RunCoreAsync(executable, repository, outputLimit, token, false, command);

    private Task<CommandResult> RunCoreAsync(string executable, string? repository, int outputLimit, CancellationToken token,
        bool allowLocalFile, params string[] command)
        => RunCoreAsync(executable, repository, outputLimit, token, allowLocalFile, null, null, command);

    private async Task<CommandResult> RunCoreAsync(string executable, string? repository, int outputLimit, CancellationToken token,
        bool allowLocalFile, string? publicationSshCommand, byte[]? input, string[] command, byte[]? expectedOutput = null)
    {
        var executableDirectory = Path.GetDirectoryName(executable)!;
        var start = new ProcessStartInfo(executable)
        {
            // The OS process itself starts in a trusted installation folder; Git is pointed
            // at the validated workspace by a fixed -C argument, never by shell interpolation.
            WorkingDirectory = executableDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in start.Environment.Keys.ToArray())
            if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("GCM_", StringComparison.OrdinalIgnoreCase))
                start.Environment.Remove(key);
        start.Environment["PATH"] = OperatingSystem.IsWindows()
            ? executableDirectory + Path.PathSeparator + Environment.SystemDirectory
            : executableDirectory + Path.PathSeparator + "/usr/bin:/bin";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = _nullDevice;
        start.Environment["GIT_ATTR_NOSYSTEM"] = "1";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "Never";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        // Only the fixed local clone and the separately authorized document publication
        // gateway ever enable transport. No model/HTTP argument can choose a protocol.
        if (allowLocalFile && publicationSshCommand is not null) throw new InvalidOperationException("Conflicting Git protocols.");
        start.Environment["GIT_ALLOW_PROTOCOL"] = publicationSshCommand is not null ? "ssh" : allowLocalFile ? "file" : "";
        if (publicationSshCommand is not null)
        {
            start.Environment["GIT_SSH_VARIANT"] = "ssh";
            start.Environment["GIT_SSH_COMMAND"] = publicationSshCommand;
            start.Environment.Remove("SSH_ASKPASS");
            start.Environment["SSH_ASKPASS_REQUIRE"] = "never";
        }
        start.Environment["GIT_PROTOCOL_FROM_USER"] = "0";
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        foreach (var argument in new[] { "--no-pager", "--no-optional-locks", "-c", "core.fsmonitor=false",
                     "-c", "core.hooksPath=" + _nullDevice, "-c", "core.attributesFile=" + _nullDevice,
                     "-c", "core.excludesFile=" + _nullDevice, "-c", "core.untrackedCache=false",
                     "-c", "submodule.recurse=false", "-c", "status.submoduleSummary=false",
                     "-c", "core.protectNTFS=true", "-c", "core.protectHFS=true" }) start.ArgumentList.Add(argument);
        if (repository is not null) { start.ArgumentList.Add("-C"); start.ArgumentList.Add(repository); }
        foreach (var argument in command) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        var started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new InvalidOperationException("Git CLI start failed.");
            var stdout = expectedOutput is null ? ReadBoundedAsync(process.StandardOutput, outputLimit, token) :
                MatchExpectedOutputAsync(process.StandardOutput.BaseStream, expectedOutput, token);
            var stderr = ReadBoundedAsync(process.StandardError, 0, token);
            // Optional stdin is used only for the validated exact Markdown blob.
            // Send raw bytes without newline/encoding conversion.
            if (input is not null) await process.StandardInput.BaseStream.WriteAsync(input.AsMemory(), token);
            process.StandardInput.Close();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(token));
            var (output, truncated) = await stdout;
            return new(process.ExitCode, output, truncated);
        }
        finally
        {
            if (started) try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                }
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException) { }
        }
    }

    // Exact byte comparison for the single approved blob; read and discard even
    // on mismatch and never return its content (or a decoded/replaced version).
    private static async Task<(string Output, bool Truncated)> MatchExpectedOutputAsync(Stream stream, byte[] expected, CancellationToken token)
    {
        var offset = 0;
        var matched = true;
        var buffer = new byte[2048];
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(), token);
            if (count == 0) return ("", !matched || offset != expected.Length);
            var compare = Math.Min(count, expected.Length - offset);
            if (compare != count || !buffer.AsSpan(0, compare).SequenceEqual(expected.AsSpan(offset, compare))) matched = false;
            offset += compare;
        }
    }

    private static async Task<(string Output, bool Truncated)> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var output = new StringBuilder(Math.Min(limit, 4096));
        var buffer = new char[2048];
        var truncated = false;
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), token);
            if (count == 0) return (output.ToString(), truncated);
            var retain = Math.Min(count, Math.Max(0, limit - output.Length));
            if (retain > 0) output.Append(buffer, 0, retain);
            if (retain < count) truncated = true;
        }
    }

    private sealed record CommandResult(int ExitCode, string Output, bool Truncated);
}
