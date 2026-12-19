using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Quizzler.Ai;

/// <summary>
/// Explanations from the user's own Claude Code (the CLI MyHub runs in its Claude page), signed in with their Claude
/// account: no API key. Print mode with every tool switched off, MCP servers and customisations skipped, in an empty
/// folder, so it can only read the prompt and answer. Streams the reply as it's written (stream-json events).
/// </summary>
/// <param name="exePath">claude.exe (see <see cref="ClaudeCodeLocator"/>).</param>
/// <param name="model">A model id or alias; null = HUB_CLAUDE_MODEL (the model MyHub gives this module), else Claude Code's default.</param>
public sealed partial class ClaudeCodeExplainer(string exePath, string? model = null, TimeSpan? timeout = null) : IMistakeExplainer
{
    public const string ModelEnvVar = "HUB_CLAUDE_MODEL";

    public string ExePath => exePath;

    /// <summary>The model passed with --model, or null for Claude Code's default.</summary>
    public string? Model { get; } = Valid(model) ?? Valid(Environment.GetEnvironmentVariable(ModelEnvVar));

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(5);

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._\[\]-]{0,63}$")]
    private static partial Regex ModelPattern();

    private static string? Valid(string? model) => model is { Length: > 0 } && ModelPattern().IsMatch(model) ? model : null;

    /// <summary>The command-line arguments (the prompt itself goes to stdin).</summary>
    public IReadOnlyList<string> Arguments(string? system = null)
    {
        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--include-partial-messages", "--verbose",
            "--tools", "", "--strict-mcp-config", "--no-session-persistence", "--safe-mode",
            "--effort", "medium",
        };
        if (Model is { } m) args.AddRange(["--model", m]);
        args.AddRange(["--system-prompt", system ?? MistakePrompt.System]);
        return args;
    }

    public IAsyncEnumerable<string> ExplainAsync(MistakeRequest request, CancellationToken cancellationToken = default) =>
        RunAsync(MistakePrompt.System, MistakePrompt.BuildTranscript(request), cancellationToken);

    public IAsyncEnumerable<string> AskAsync(string system, string message, CancellationToken cancellationToken = default) =>
        RunAsync(system, message, cancellationToken);

    private async IAsyncEnumerable<string> RunAsync(string system, string input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = SandboxFolder(),
        };
        foreach (var a in Arguments(system)) start.ArgumentList.Add(a);
        // Use the Claude login (subscription), never an API key that happens to be in the environment.
        start.Environment.Remove("ANTHROPIC_API_KEY");
        start.Environment.Remove("ANTHROPIC_AUTH_TOKEN");

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new ExplainException($"Couldn't start Claude Code ({ex.Message}).", ex);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        using var kill = limit.Token.Register(() => Kill(process));
        try
        {
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
            }
            catch (IOException ex)
            {
                throw new ExplainException($"Claude Code exited before reading the question: {(await stderr).Trim()}", ex);
            }

            var parser = new StreamParser();
            while (true)
            {
                string? line;
                try
                {
                    line = await process.StandardOutput.ReadLineAsync(limit.Token);
                }
                catch (OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new ExplainException($"Claude Code didn't finish within {_timeout.TotalMinutes:0} minutes.");
                }
                if (line is null) break;
                if (parser.Feed(line) is { } text) yield return text;
            }

            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            var error = parser.Error(process.ExitCode, await stderr);
            if (error is not null) throw new ExplainException(error);
        }
        finally
        {
            Kill(process); // the caller stopped reading (moved on): don't leave Claude Code running
        }
    }

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }

    /// <summary>An empty folder to run in, so Claude Code picks up no project files or CLAUDE.md.</summary>
    private static string SandboxFolder()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Quizzler", "claude-sandbox");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Reads Claude Code's stream-json output line by line. Pure, so it's unit-tested on canned output.</summary>
    public sealed class StreamParser
    {
        private bool _any;
        private bool _gotResult;
        private string? _resultError;

        /// <summary>The text a line adds to the reply, or null (status events, the final result...).</summary>
        public string? Feed(string line)
        {
            if (line.Length == 0 || line[0] != '{') return null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                switch (Str(root, "type"))
                {
                    case "stream_event" when root.TryGetProperty("event", out var e)
                                             && Str(e, "type") == "content_block_delta"
                                             && e.TryGetProperty("delta", out var d)
                                             && Str(d, "type") == "text_delta":
                        var text = Str(d, "text");
                        if (string.IsNullOrEmpty(text)) return null;
                        _any = true;
                        return text;
                    case "result":
                        _gotResult = true;
                        if (root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
                            _resultError = Str(root, "result") ?? Str(root, "subtype") ?? "unknown error";
                        return null;
                    default:
                        return null;
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>A message for the user if the run failed, else null.</summary>
        public string? Error(int exitCode, string stderr)
        {
            var detail = _resultError
                ?? (exitCode != 0 ? (stderr.Trim() is { Length: > 0 } s ? s[..Math.Min(s.Length, 300)] : $"exit code {exitCode}") : null);
            if (detail is null)
                return _any ? null : _gotResult ? "Claude Code returned an empty answer. Try again." : "Claude Code stopped without answering.";
            if (Regex.IsMatch(detail, @"log(?:ged)? ?in|auth|sign(?:ed)? ?in|credential", RegexOptions.IgnoreCase))
                detail += " Open MyHub's Claude page (or run claude once) and sign in with your Claude account.";
            return $"Claude Code failed: {detail}";
        }

        private static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}

/// <summary>
/// Finds claude.exe the way MyHub does: CLAUDE_CLI, then the program set in MyHub's Settings → Claude, then PATH, the
/// native installer (~\.local\bin), and the newest VS Code extension. Only .exe files: a .cmd would re-parse the
/// arguments through cmd.exe.
/// </summary>
public static class ClaudeCodeLocator
{
    private static (string? Path, DateTime At) _cache;
    private static readonly object Gate = new();

    /// <summary>The path, or null when Claude Code isn't installed. Cached for a minute (it's called on every state read).</summary>
    public static string? Find()
    {
        lock (Gate)
        {
            if (DateTime.UtcNow - _cache.At < TimeSpan.FromMinutes(1)) return _cache.Path;
            _cache = (Search(), DateTime.UtcNow);
            return _cache.Path;
        }
    }

    public static string? Search(string? myHubConfigPath = null)
    {
        foreach (var candidate in Candidates(myHubConfigPath))
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(candidate) && candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && !candidate.StartsWith(@"\\", StringComparison.Ordinal) && File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // A malformed path in a setting: try the next one.
            }
        }
        return null;
    }

    private static IEnumerable<string?> Candidates(string? myHubConfigPath)
    {
        yield return Environment.GetEnvironmentVariable("CLAUDE_CLI");
        yield return MyHubConfiguredExe(myHubConfigPath ?? HubPaths.ConfigFile);

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            yield return SafeCombine(dir.Trim(), "claude.exe");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, ".local", "bin", "claude.exe");

        var ext = Path.Combine(home, ".vscode", "extensions");
        string[] dirs;
        try { dirs = Directory.Exists(ext) ? Directory.GetDirectories(ext, "anthropic.claude-code-*") : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { dirs = []; }
        foreach (var d in dirs.OrderByDescending(d => VersionOf(Path.GetFileName(d))))
            yield return Path.Combine(d, "resources", "native-binary", "claude.exe");
    }

    private static string? SafeCombine(string dir, string file)
    {
        try { return Path.Combine(dir, file); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Settings → Claude → program in MyHub's config.json (empty = MyHub searches too).</summary>
    public static string? MyHubConfiguredExe(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            return doc.RootElement.TryGetProperty("Claude", out var c) && c.TryGetProperty("ExePath", out var p)
                   && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Version VersionOf(string folderName)
    {
        // anthropic.claude-code-2.1.336-win32-x64
        foreach (var part in folderName.Split('-'))
            if (Version.TryParse(part, out var v)) return v;
        return new Version(0, 0);
    }
}

/// <summary>
/// Where the hub keeps its data, as its ConfigService has it: MYHUB_DATA in a Debug build, else %APPDATA%\Orpheus.
/// The hub used to be called MyHub, so %APPDATA%\MyHub is used if Orpheus hasn't moved it yet.
/// </summary>
public static class HubPaths
{
    public static string DataDir
    {
        get
        {
            if (Environment.GetEnvironmentVariable("MYHUB_DATA") is { Length: > 0 } custom) return custom;
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var current = Path.Combine(appData, "Orpheus");
            var old = Path.Combine(appData, "MyHub");
            return !Directory.Exists(current) && Directory.Exists(old) ? old : current;
        }
    }

    public static string ConfigFile => Path.Combine(DataDir, "config.json");
}

/// <summary>Picks how to reach Claude: the user's Claude Code if installed (no key needed), else the Anthropic API key.</summary>
public static class Explainers
{
    public const string ClaudeCodeLabel = "Claude Code";
    public const string ApiLabel = "Anthropic API";

    /// <returns>The explainer and a short label for the UI, or nulls when neither is available.</returns>
    public static (IMistakeExplainer? Explainer, string? Via) Choose(string? apiKey, string? claudeExe = null)
    {
        var exe = claudeExe ?? ClaudeCodeLocator.Find();
        if (exe is not null) return (new ClaudeCodeExplainer(exe), ClaudeCodeLabel);
        if (!string.IsNullOrWhiteSpace(apiKey)) return (new ClaudeMistakeExplainer(apiKey), ApiLabel);
        return (null, null);
    }

    public const string NotAvailable =
        "Claude isn't set up: install Claude Code and sign in (MyHub's Claude page uses the same one), " +
        "or set ANTHROPIC_API_KEY / add a key in the Quizzler tray app's Settings → Claude.";
}
