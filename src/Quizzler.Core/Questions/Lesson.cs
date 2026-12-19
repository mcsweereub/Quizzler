namespace Quizzler.Core.Questions;

/// <summary>
/// A lesson: the way into a topic before its quiz questions. A long read in <see cref="Sections"/>, a step-by-step
/// <see cref="Diagram"/> that demonstrates the principle, then <see cref="Checks"/>: scenario questions answered in
/// writing and graded by Claude. Finishing the read moves <see cref="Questions"/> (the quiz questions that reinforce
/// it) to the front of the new-question queue, and those questions link back to the lesson.
/// Authored in a topic file's "lessons" array, next to its questions.
/// </summary>
public sealed record Lesson
{
    /// <summary>Stable id, e.g. "design-microservices-l01". Never change it: progress is keyed on it.</summary>
    public string Id { get; init; } = "";

    /// <summary>Same as its file, e.g. "design/microservices".</summary>
    public string Topic { get; init; } = "";

    public string Title { get; init; } = "";

    /// <summary>One or two sentences: what you'll understand after reading.</summary>
    public string Summary { get; init; } = "";

    /// <summary>Rough reading time.</summary>
    public int Minutes { get; init; }

    public IReadOnlyList<LessonSection> Sections { get; init; } = [];

    public LessonDiagram? Diagram { get; init; }

    /// <summary>Scenario question ids answered at the end of the lesson.</summary>
    public IReadOnlyList<string> Checks { get; init; } = [];

    /// <summary>Quiz question ids that reinforce the lesson later.</summary>
    public IReadOnlyList<string> Questions { get; init; } = [];
}

/// <param name="Text">Markdown: paragraphs, `code`, **bold**, *italic*, ``` fences (```text for ASCII diagrams).</param>
public sealed record LessonSection(string Heading, string Text);

/// <summary>
/// Boxes and arrows on a small grid, shown one step at a time: each step highlights some nodes and edges and says
/// what's happening. Drawn by the hub page as SVG.
/// </summary>
/// <param name="After">Shown after this section (1-based); default after the first.</param>
public sealed record LessonDiagram(
    IReadOnlyList<DiagramNode> Nodes,
    IReadOnlyList<DiagramEdge> Edges,
    IReadOnlyList<DiagramStep> Steps,
    int? After = null)
{
    public const int MaxX = 5;
    public const int MaxY = 4;
}

/// <param name="X">Column 0-5.</param>
/// <param name="Y">Row 0-4.</param>
/// <param name="Kind">How it's drawn: "service" (default), "store" (a database), "queue", "client" or "note".</param>
public sealed record DiagramNode(string Id, string Label, int X, int Y, string? Kind = null);

/// <param name="Dashed">An asynchronous or optional flow.</param>
public sealed record DiagramEdge(string From, string To, string? Label = null, bool Dashed = false)
{
    /// <summary>How steps refer to it: "from>to".</summary>
    public string Key => $"{From}>{To}";
}

/// <param name="Highlight">Node ids and edge keys ("from>to") lit up in this step; the rest are dimmed.</param>
/// <param name="Bad">Highlight in the warning colour (a failure, a lost message).</param>
public sealed record DiagramStep(string Caption, IReadOnlyList<string> Highlight, bool Bad = false);
