using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Quizzler.CodeRunner;

/// <param name="Compiled">False: <see cref="Errors"/> are the compile errors.</param>
/// <param name="Error">A runtime problem: the unhandled exception, a timeout, or the runner not starting.</param>
public sealed record DemoResult(bool Compiled, string Output, IReadOnlyList<string> Errors, string? Error, bool OutputTruncated = false)
{
    public bool Succeeded => Compiled && Error is null;
}

/// <summary>
/// Runs a C# demo program from Claude's explanation (top-level statements, the usual implicit usings) in the separate
/// Quizzler.Sandbox process with a time limit, like a coding exercise: an endless loop or Environment.Exit can't hurt the
/// app. Never in-process (<see cref="CSharpRunner"/> is only for trusted question content).
/// </summary>
public static class DemoRunner
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public const int MaxCodeLength = 20_000;
    private const int MaxOutputChars = 8_000;

    public static async Task<DemoResult> RunCSharpAsync(string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code)) return new DemoResult(false, "", ["There's no code to run."], null);
        if (code.Length > MaxCodeLength) return new DemoResult(false, "", ["That's too much code to run."], null);

        var (image, diagnostics) = await Task.Run(() => CSharpRunner.Emit([CSharpSyntaxTree.ParseText(code, CSharpRunner.ParseOptions)]), cancellationToken);
        if (image is null)
        {
            var errors = diagnostics.Take(8).Select(d =>
            {
                var line = d.Location.IsInSource ? d.Location.GetLineSpan().StartLinePosition.Line + 1 : (int?)null;
                return line is null ? d.GetMessage() : $"Line {line}: {d.GetMessage()}";
            }).ToList();
            return new DemoResult(false, "", errors, null);
        }

        ProcessRun run;
        try
        {
            run = await SandboxProcess.RunAsync(image, Timeout, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return new DemoResult(true, "", [], $"Couldn't start the code runner: {ex.Message}");
        }

        var output = run.Output.Length > MaxOutputChars ? run.Output[..MaxOutputChars] + "\n…" : run.Output;
        var error = run.TimedOut ? $"Stopped after {Timeout.TotalSeconds:0} seconds (an endless loop?)."
            : run.ExitCode == 3 ? $"Unhandled {run.Error.Trim()}"
            : run.ExitCode != 0 ? $"Exited with code {run.ExitCode}. {run.Error.Trim()}".Trim()
            : null;
        return new DemoResult(true, output.TrimEnd(), [], error, run.OutputTruncated || output.Length < run.Output.Length);
    }
}
