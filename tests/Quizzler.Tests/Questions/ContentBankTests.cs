using Quizzler.CodeRunner;
using Quizzler.Core.Questions;

namespace Quizzler.Tests.Questions;

/// <summary>
/// Validates the real question bank in content/. Run `dotnet test --filter ContentBankTests`
/// (or `quizzler validate`) after adding or generating questions.
/// </summary>
public class ContentBankTests
{
    private static readonly Lazy<ContentLoadResult> Bank = new(() =>
        ContentLoader.LoadDirectory(Path.Combine(AppContext.BaseDirectory, "content")));

    [Fact]
    public void Content_bank_is_not_empty()
    {
        Assert.NotEmpty(Bank.Value.Questions);
    }

    [Fact]
    public void Content_bank_passes_validation()
    {
        Assert.True(Bank.Value.IsValid, "Content issues:\n" + string.Join("\n", Bank.Value.Issues));
    }

    /// <summary>Every topic must sit in a category and have a display name (add both to TopicCatalog for a new file).</summary>
    [Fact]
    public void Every_topic_has_a_category_and_a_name()
    {
        var missing = Bank.Value.Questions.Select(q => q.Question.Topic).Distinct()
            .Where(t => !TopicCatalog.HasName(t) || TopicCatalog.CategoryOf(t) == TopicCatalog.OtherKey)
            .Order().ToList();
        Assert.True(missing.Count == 0, "Add these topics to TopicCatalog (category area + name):\n" + string.Join("\n", missing));
    }

    /// <summary>Compiles and runs every predict-output snippet and checks the answer key against real output.</summary>
    [Fact]
    public async Task Predict_output_answers_match_actual_output()
    {
        var issues = await ContentVerifier.VerifyAsync(Bank.Value.Questions);
        Assert.True(issues.Count == 0, "Verification failures:\n" + string.Join("\n", issues));
    }
}
