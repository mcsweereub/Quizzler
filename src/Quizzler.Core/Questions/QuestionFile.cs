using System.Text.Json.Serialization;

namespace Quizzler.Core.Questions;

/// <summary>Shape of a single JSON file in the content/ folder.</summary>
public sealed record QuestionFile
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; init; }

    public IReadOnlyList<Question> Questions { get; init; } = [];

    /// <summary>Lessons for this topic: a long read with a diagram, then written checks. See <see cref="Lesson"/>.</summary>
    public IReadOnlyList<Lesson> Lessons { get; init; } = [];
}
