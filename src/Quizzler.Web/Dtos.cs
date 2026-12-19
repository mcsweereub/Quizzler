using Quizzler.CodeRunner;
using Quizzler.Data;

namespace Quizzler.Web;

// What the page receives. Serialized as camelCase JSON (ASP.NET Core's web defaults).

/// <summary>An error the page shows as-is (bad request, stale question, missing API key...).</summary>
public sealed class StudyError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <param name="Phase">"home" (no session), "question", "feedback" or "finished".</param>
public sealed record StateDto(
    string Phase,
    HomeDto? Home,
    SessionDto? Session,
    QuestionDto? Question,
    FeedbackDto? Feedback,
    CompletedDto? LastCompleted,
    FinishedDto? Finished);

/// <param name="SavedFilter">The last Today filter chosen (in the app or here), to preselect in the picker.</param>
/// <param name="LearnMore">Offer to go past today's new-question limit; null when no unseen questions are left.</param>
/// <param name="SavedPractice">The last practice choice (topics, kinds, style), to preselect.</param>
/// <param name="PracticeShuffle">The last practice order: shuffled (true) or due → new → learned.</param>
public sealed record HomeDto(
    bool HasQuestions,
    int DueReviews,
    int NewAvailable,
    string? NextReview,
    FilterDto SavedFilter,
    string? Message,
    LearnMoreDto? LearnMore,
    FilterDto SavedPractice,
    bool PracticeShuffle);

/// <summary>"Learn N more new": start with this filter and moreNew = true. Label describes the filter (null = everything).</summary>
public sealed record LearnMoreDto(int Count, FilterDto Filter, string? Label);

/// <param name="Mode">"daily", "practice" or "lesson" (a lesson's checks or questions).</param>
/// <param name="Remaining">Questions still to come after the current one (practice: grows when a miss is re-queued).</param>
public sealed record SessionDto(int Position, int Total, int Answered, int Correct, string Description, string Mode, int Remaining);

/// <param name="Style">"mixed", "mc" or "typed".</param>
/// <param name="Kinds">Kind keys (e.g. "csharp-exercise"); empty = all.</param>
/// <param name="Topics">Topics ("design/microservices"); empty or null = all.</param>
public sealed record FilterDto(string Style, IReadOnlyList<string> Kinds, IReadOnlyList<string>? Topics = null);

/// <param name="Mode">"daily" (due + today's new) or "practice" (everything in the filter).</param>
public sealed record PlanRequest(string? Mode, FilterDto Filter);

/// <param name="Total">Questions the session would have.</param>
/// <param name="Learned">Practice: already learned and not due (daily sessions never include these).</param>
/// <param name="Kinds">Each kind's count in this mode, style and topics.</param>
/// <param name="Categories">Every category and topic with its counts in the chosen style and kinds (whatever topics are picked).</param>
public sealed record PlanDto(int Total, int Reviews, int New, int Learned, IReadOnlyList<KindCountDto> Kinds, IReadOnlyList<CategoryDto> Categories);

public sealed record CategoryDto(string Key, string Name, IReadOnlyList<TopicCountDto> Topics);

/// <param name="Unseen">Never answered. Daily sessions take at most today's allowance of these; practice takes them all.</param>
/// <param name="Learned">Answered before and not due yet.</param>
public sealed record TopicCountDto(string Topic, string Name, int Total, int Due, int Unseen, int Learned);

public sealed record KindCountDto(string Key, string Label, int Count, bool Exercise);

/// <param name="Mode">"choice", "typed" or "exercise".</param>
/// <param name="CodeLanguage">Language of <see cref="Code"/>: "csharp" or "sql".</param>
public sealed record QuestionDto(
    string Id,
    string Topic,
    int Difficulty,
    string Kind,
    string KindLabel,
    bool IsNew,
    string Mode,
    string Prompt,
    string? Code,
    string CodeLanguage,
    IReadOnlyList<SqlTableDto>? Tables,
    string? TablesError,
    IReadOnlyList<string>? Options,
    bool OptionsAreCode,
    TypedDto? Typed,
    ExerciseDto? Exercise,
    string TopicName,
    ScenarioDto? Scenario = null,
    LessonRefDto? Lesson = null);

/// <param name="Passage">The text to analyse (markdown).</param>
/// <param name="ClaudeMarks">Claude will mark the answer; otherwise the user grades it against the key points.</param>
public sealed record ScenarioDto(string Passage, int Points, bool ClaudeMarks);

/// <summary>The lesson a question belongs to, so the page can link back to it.</summary>
public sealed record LessonRefDto(string Id, string Title, bool Read);

public sealed record TypedDto(bool MultiLine, string Hint);

/// <param name="Code">The saved draft, else the starter.</param>
public sealed record ExerciseDto(
    string Language,
    string Code,
    string Starter,
    string? Helpers,
    IReadOnlyList<TestDto> Tests,
    RunDto? LastRun,
    int FailedRuns,
    bool Running);

public sealed record TestDto(string Call, string Expect);

/// <param name="State">"correct", "incorrect" or "self-grade".</param>
public sealed record FeedbackDto(
    string State,
    string Response,
    int? ChosenIndex,
    int? CorrectIndex,
    bool CanOverride,
    bool CanGuess,
    bool CanEasy,
    string Answer,
    bool AnswerIsCode,
    string Explanation,
    SqlFeedbackDto? Sql,
    bool PassedAfterRetries,
    int FailedRuns,
    ExplainDto Explain,
    bool Flagged,
    AssessmentDto? Assessment = null,
    IReadOnlyList<string>? Rubric = null);

/// <summary>Claude's marking of a written scenario answer.</summary>
/// <param name="Verdict">"right", "partly" or "wrong"; null while running or after an error.</param>
/// <param name="Covered">Per rubric point: whether the answer made it.</param>
public sealed record AssessmentDto(bool Running, string? Verdict, string? Feedback, IReadOnlyList<bool>? Covered, string? Error, string? Via);

/// <param name="Result">The query's real result (rows questions).</param>
/// <param name="Tables">The setup tables, with which rows affect the result.</param>
/// <param name="Plan">The query plan, one step per line (table-access questions).</param>
public sealed record SqlFeedbackDto(SqlTableDto? Result, IReadOnlyList<SqlTableDto> Tables, IReadOnlyList<string>? Plan);

/// <param name="RowMatters">Per row: deleting it would change the result. Null when not analysed.</param>
public sealed record SqlTableDto(string Name, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows, IReadOnlyList<string> Indexes, IReadOnlyList<bool>? RowMatters)
{
    public static SqlTableDto From(SqlTable t, IReadOnlyList<bool>? rowMatters = null, string? name = null) =>
        new(name ?? t.Name, t.Columns, t.Rows, t.IndexList, rowMatters);
}

/// <param name="State">Per test: "passed", "failed" or "pending".</param>
public sealed record RunTestDto(int Number, string Call, string Expected, string? Actual, string? Error, string State);

/// <param name="Status">"passed", "failed", "compile-error", "timed-out" or "crashed".</param>
public sealed record RunDto(
    string Status,
    string Summary,
    bool AllPassed,
    IReadOnlyList<string> CompileErrors,
    IReadOnlyList<RunTestDto> Tests,
    string Output,
    SqlTableDto? SqlActual,
    SqlTableDto? SqlExpected)
{
    private const int MaxOutput = 4000;

    public static RunDto From(ExerciseResult r) => new(
        r.Status switch
        {
            ExerciseStatus.Passed => "passed",
            ExerciseStatus.CompileError => "compile-error",
            ExerciseStatus.TimedOut => "timed-out",
            ExerciseStatus.Crashed => "crashed",
            _ => "failed",
        },
        r.Summary,
        r.AllPassed,
        r.CompileErrors.Select(e => e.ToString()).ToList(),
        r.Status == ExerciseStatus.CompileError ? [] : r.Tests.Select(t => new RunTestDto(
            t.Index + 1, t.Call, t.Expected, t.Actual, t.Error,
            t.Passed ? "passed" : t.Ran || t.Error is not null and not "didn't run" ? "failed" : "pending")).ToList(),
        r.Output.Length > MaxOutput ? r.Output[..MaxOutput] + "\n…" : r.Output,
        r.Sql?.Actual is { } actual ? SqlTableDto.From(actual, name: "Your result") : null,
        // The expected rows only after a real attempt (a query that ran), never for an empty or broken one.
        r.Sql is { Passed: false, Actual: not null } sql ? SqlTableDto.From(sql.Expected, name: "Expected") : null);
}

/// <summary>The question just answered: when it comes back.</summary>
/// <param name="Early">Answered before it was due (practice): a right answer left the schedule as it was.</param>
/// <param name="Requeued">Missed in practice: it comes back later in this session.</param>
public sealed record CompletedDto(string QuestionId, bool Correct, string NextReview, string NextMode, bool Early = false, bool Requeued = false);

/// <param name="Mode">"daily" or "practice".</param>
/// <param name="Again">Practice: the same choice, to go round again.</param>
/// <param name="Lesson">A lesson session: the lesson to go back to.</param>
public sealed record FinishedDto(int Answered, int Correct, string? NextReview, LearnMoreDto? LearnMore, string Mode, FilterDto? Again, bool Shuffle,
    LessonRefDto? Lesson = null);

// ---------------------------------------------------------------- lessons

public sealed record LessonsDto(IReadOnlyList<LessonCategoryDto> Categories);

public sealed record LessonCategoryDto(string Key, string Name, IReadOnlyList<LessonTopicDto> Topics);

public sealed record LessonTopicDto(string Topic, string Name, IReadOnlyList<LessonSummaryDto> Lessons);

/// <param name="ChecksDone">Checks answered at least once.</param>
/// <param name="QuestionsSeen">Of the lesson's quiz questions, how many have been answered at least once.</param>
public sealed record LessonSummaryDto(
    string Id, string Title, string Summary, int Minutes, bool Opened, bool Read,
    int Checks, int ChecksDone, int Questions, int QuestionsSeen);

/// <param name="Diagram">Nodes, edges and steps, as authored (see Quizzler.Core's Lesson).</param>
public sealed record LessonDto(
    string Id, string Topic, string TopicName, string Title, string Summary, int Minutes,
    IReadOnlyList<Quizzler.Core.Questions.LessonSection> Sections,
    Quizzler.Core.Questions.LessonDiagram? Diagram,
    IReadOnlyList<LessonCheckDto> Checks,
    int Questions, int QuestionsSeen, bool Read, bool ClaudeMarks);

public sealed record LessonCheckDto(string Id, string Prompt, bool Answered);

/// <param name="Part">"check" (the written questions; marks the lesson read) or "quiz" (its quiz questions, now).</param>
public sealed record LessonStartRequest(string LessonId, string Part);

public sealed record StatsDto(
    int CurrentStreak,
    int LongestStreak,
    int AnsweredToday,
    int CorrectToday,
    double? RecentAccuracy,
    int RecentAnswers,
    int QuestionsTotal,
    int Seen,
    int Typed,
    int Mature,
    IReadOnlyList<DayCountDto> Forecast,
    IReadOnlyList<DayCountDto> Activity,
    IReadOnlyList<TopicDto> Topics,
    IReadOnlyList<LeechDto> Leeches);

public sealed record DayCountDto(string Day, int Count, int Correct);

public sealed record TopicDto(string Topic, int Questions, int Seen, int Mature, double? RecentAccuracy);

public sealed record LeechDto(string Id, string Prompt, int Wrong, int Attempts);

// Request bodies.
/// <param name="MoreNew">Go past today's new-question limit by one batch.</param>
/// <param name="Mode">"daily" (default) or "practice".</param>
/// <param name="Shuffle">Practice: random order instead of due → new → learned.</param>
public sealed record StartRequest(FilterDto? Filter, bool MoreNew = false, string? Mode = null, bool Shuffle = false);
public sealed record ChoiceRequest(string QuestionId, int Index);
public sealed record TypedRequest(string QuestionId, string Text);
public sealed record CodeRequest(string QuestionId, string Code);
public sealed record CompleteRequest(string QuestionId, string Outcome);
public sealed record FlagRequest(string QuestionId, string? Note);
public sealed record QuestionRequest(string QuestionId);

/// <summary>Claude's explanation thread for the current question (right or wrong answers alike).</summary>
/// <param name="Via">How Claude is reached: "Claude Code" (the user's own, as in MyHub) or "Anthropic API"; null = not set up.</param>
/// <param name="CanAsk">The first explanation can be asked for now.</param>
/// <param name="CanFollowUp">"More code examples", "Go deeper" and "Both" can be asked for now.</param>
public sealed record ExplainDto(string? Via, IReadOnlyList<ExplainTurnDto> Turns, bool CanAsk, bool CanFollowUp);

/// <param name="Kind">"first", "more-examples", "deeper" or "both".</param>
/// <param name="Text">Markdown: prose plus fenced csharp / csharp-fragment / sql / text blocks.</param>
/// <param name="Running">Still being written (a reload mid-answer shows the text so far).</param>
/// <param name="Saved">Written on an earlier visit and loaded from the database (no new Claude call).</param>
/// <param name="Via">Who wrote it: "Claude Code" or "Anthropic API".</param>
public sealed record ExplainTurnDto(string Kind, string Text, string? Error, bool Running, bool Saved, string? Via);

/// <param name="Kind">Null or "first", "more-examples", "deeper", "both".</param>
public sealed record ExplainRequest(string QuestionId, string? Kind);

/// <param name="Language">"csharp" or "sql".</param>
public sealed record DemoRequest(string QuestionId, string Language, string Code);

/// <summary>A demo's run. C#: <see cref="Output"/> and compile <see cref="Errors"/>. SQL: each SELECT's <see cref="Results"/> and the final <see cref="Tables"/>.</summary>
public sealed record DemoDto(
    bool Ok,
    string? Output,
    IReadOnlyList<string> Errors,
    string? Error,
    IReadOnlyList<SqlTableDto> Tables,
    IReadOnlyList<SqlTableDto> Results);
