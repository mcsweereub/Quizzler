using System.IO;
using Quizzler.Data;

namespace Quizzler.App.Services;

/// <summary>
/// Imports the question bank that ships next to the exe when it changes (see <see cref="Data.BundledContent"/>,
/// shared with the MyHub backend) and logs what happened.
/// </summary>
internal static class BundledContent
{
    public static string? Sync(QuizDatabase db)
    {
        if (Data.BundledContent.Sync(db, Path.Combine(AppContext.BaseDirectory, "content")) is not { } result) return null;

        if (result.Report is not { } report)
        {
            Log.Error("Bundled content has issues; not imported:\n" + string.Join("\n", result.Issues));
            return $"The bundled questions have {result.Issues.Count} problem(s) and weren't imported. See {Log.FilePath}.";
        }

        Log.Info($"Imported bundled content: {report.Added.Count} added, {report.Updated.Count} updated, " +
                 $"{report.Retired.Count} retired, {report.Restored.Count} restored, {report.Unchanged} unchanged.");
        return report.Added.Count > 0 ? $"{report.Added.Count} new question(s) added." : null;
    }
}
