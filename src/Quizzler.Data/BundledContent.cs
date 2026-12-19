using System.Security.Cryptography;
using System.Text;
using Quizzler.Core.Questions;

namespace Quizzler.Data;

/// <summary>What <see cref="BundledContent.Sync"/> did. <see cref="Report"/> is null when nothing was imported.</summary>
public sealed record BundledSyncResult(ImportReport? Report, IReadOnlyList<ContentIssue> Issues);

/// <summary>
/// Imports the question bank that ships next to an exe (content\**\*.json, copied at build time).
/// Only runs when the bundled files differ from the last bundle imported, so an older build never overwrites content
/// that `quizzler import` brought in from a newer checkout. The tray app and the MyHub backend share the fingerprint,
/// so whichever starts first imports and the other skips.
/// Snippet execution is skipped here: the test suite verifies content before it ships.
/// </summary>
public static class BundledContent
{
    public const string FingerprintKey = "app_content_fingerprint";

    /// <summary>Returns null when there's no bundle in <paramref name="dir"/> or it was already imported.</summary>
    public static BundledSyncResult? Sync(QuizDatabase db, string dir)
    {
        if (!Directory.Exists(dir)) return null;

        var fingerprint = Fingerprint(dir);
        if (db.GetSetting(FingerprintKey) == fingerprint) return null;

        var load = ContentLoader.LoadDirectory(dir);
        if (!load.IsValid) return new BundledSyncResult(null, load.Issues);

        var report = db.ImportQuestions(load.Questions, DateTimeOffset.Now);
        db.ImportLessons(load.Lessons, DateTimeOffset.Now);
        db.SetSetting(FingerprintKey, fingerprint);
        return new BundledSyncResult(report, []);
    }

    private static string Fingerprint(string dir)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            sha.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(dir, file).ToLowerInvariant()));
            sha.AppendData(File.ReadAllBytes(file));
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}
