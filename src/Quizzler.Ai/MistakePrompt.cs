using System.Text;
using Quizzler.Core.Questions;

namespace Quizzler.Ai;

/// <summary>What one reply in the explanation thread was asked for.</summary>
public enum ExplainKind
{
    /// <summary>The first, in-depth explanation of the answer.</summary>
    First,

    /// <summary>More demos in code, in other situations.</summary>
    MoreExamples,

    /// <summary>One level deeper: what happens underneath.</summary>
    Deeper,

    /// <summary>Deeper, then more examples.</summary>
    Both,
}

/// <summary>An earlier reply in the thread, sent back as context for a follow-up.</summary>
public sealed record ExplainTurn(ExplainKind Kind, string Text);

/// <summary>A card to explain, as sent to Claude. The explanation is about the card's concept, not the user's answer,
/// so it can be saved and shown again whenever the question comes back.</summary>
/// <param name="Kind">What this reply is: the first explanation or a follow-up.</param>
/// <param name="History">Earlier replies in this thread, oldest first (empty for the first explanation).</param>
public sealed record MistakeRequest(
    Question Question,
    ExplainKind Kind = ExplainKind.First,
    IReadOnlyList<ExplainTurn>? History = null);

/// <summary>Builds the explanation prompts (first reply and follow-ups). Pure, so it's unit-tested without calling Claude.</summary>
public static class MistakePrompt
{
    /// <summary>Follow-ups that can be asked in one thread before it's full (keeps the context small).</summary>
    public const int MaxTurns = 8;

    public const string System = """
        You write the extended explanation for a flashcard used by someone studying for software engineering work and
        interviews (C#, .NET, SQL, design, algorithms). The explanation is saved and shown under the card every time it
        comes up, to anyone, whatever they answered. So explain the concept itself. Never talk to or about the reader or
        their answer: no "You're right", "Good question", "Great", "Let's", greeting or sign-off. Start directly with
        the first section. The goal: understand how it works well enough to answer any variation of the card.

        The first explanation has exactly these four sections, each starting with its label in bold on its own line:

        **Context**
        What this is, when it's used, why it exists and why it matters: the problem it solves and what goes wrong
        without it. 2-4 sentences.

        **Explanation**
        How it's done and what it looks like: the mechanism (what the compiler, runtime, database or algorithm actually
        does, step by step), going deeper than the card's own explanation rather than repeating it. Then a demo in
        code that makes the behaviour visible, using a different example from the card's own code, so it shows the rule
        rather than the memorised answer. Put what each important line prints, returns or holds in a comment at its end
        (`// prints 3`, `// b now points at the same object`, `-- 2 rows: Ann, Bo`), so it reads like a trace without
        running it. When state changing over time is the point (references vs copies, iterator or async ordering,
        which rows a join produces, pointers moving through an array), add a small diagram or step table in a ```text
        block: plain ASCII boxes and arrows, at most 12 lines, under 70 characters wide. Skip it otherwise.

        **Common mistakes**
        The two or three misconceptions people most often have about this, each in a sentence or two: what people
        wrongly believe, why it's tempting, and what actually happens. The card's wrong options are usually built from
        these, so cover the ones behind them. Show a tiny wrong-vs-right snippet only if it makes one clearer.

        **Real-world impact**
        Where this shows up in production code or interviews: the bug, performance problem or design decision it
        drives. End with one line starting "Rule of thumb:".

        Follow-ups: afterwards more code examples, a deeper explanation, or both can be asked for. Continue from what
        you already wrote: don't repeat it or restate earlier examples. Use bold section labels the same way.
        - More code examples (label **More examples**): 2 or 3 new demos of the same idea in different situations: one
          from realistic everyday code (a LeetCode-style problem when the card is about algorithms or collections), one
          edge case or trap that catches people, and optionally a "what not to do" next to its fix. One sentence before
          each block saying what situation it is, one after saying what to notice.
        - Deeper (label **Under the hood**): one level down: what the compiler generates (show the lowered equivalent
          where it helps), what the runtime, memory or database engine does, the complexity and why, what changed
          between versions, and the follow-up questions an interviewer would ask, answered. Include at least one demo
          that exposes the behaviour underneath.
        - Both: **Under the hood** first, then **More examples**.

        Every demo can be run in the app with a Run button, so:
        - ```csharp blocks must be complete programs that compile on their own as top-level statements (usings like
          System, System.Collections.Generic and System.Linq are implicit; types go after the statements) and print
          what they show with Console.WriteLine. Keep them deterministic and quick.
        - ```sql blocks must be self-contained SQLite scripts: CREATE TABLE, INSERT, then one or more SELECTs.
        - Code that isn't a complete program (a sketch of what the compiler generates, a method on its own) goes in a
          ```csharp-fragment block. Diagrams go in ```text blocks.
        - Demos must be correct: if you aren't certain what something outputs, pick an example you are certain about.

        Coding exercises: explain the technique the exercise is about (the key idea, why it beats the naive approach,
        its complexity) and demo it on a smaller, different problem. Don't write out the exercise's own solution.

        Format: the bold section labels above, plain paragraphs, `backticks` for code in sentences, **bold** sparingly,
        and fenced code blocks tagged csharp, csharp-fragment, sql or text. No markdown headings, tables, links or
        bullet lists. Don't restate the question. The first explanation: at most 380 words of prose and 3 code blocks.
        A follow-up: at most 400 words of prose and 3 code blocks. Each code block at most 25 lines.
        """;

    /// <summary>The card: the first user message of every thread.</summary>
    public static string BuildUserMessage(MistakeRequest r) => BuildCard(r) + "\n" + FirstAsk;

    /// <summary>The conversation as alternating messages for the API: card, reply, follow-up, reply, ..., current ask.</summary>
    public static IReadOnlyList<(bool IsUser, string Text)> BuildConversation(MistakeRequest r)
    {
        var history = r.History ?? [];
        if (r.Kind == ExplainKind.First || history.Count == 0)
            return [(true, BuildUserMessage(r))];

        var messages = new List<(bool, string)> { (true, BuildUserMessage(r)) };
        for (var i = 0; i < history.Count; i++)
        {
            messages.Add((false, history[i].Text.Trim()));
            messages.Add((true, i + 1 < history.Count ? FollowUpAsk(history[i + 1].Kind) : FollowUpAsk(r.Kind)));
        }
        return messages;
    }

    /// <summary>The whole conversation as one prompt, for Claude Code's print mode (which takes a single message).</summary>
    public static string BuildTranscript(MistakeRequest r)
    {
        var history = r.History ?? [];
        if (r.Kind == ExplainKind.First || history.Count == 0) return BuildUserMessage(r);

        var sb = new StringBuilder(BuildCard(r));
        sb.Append("\n<conversation_so_far>\n");
        for (var i = 0; i < history.Count; i++)
        {
            sb.Append($"<your_reply n=\"{i + 1}\" asked_for=\"{Describe(history[i].Kind)}\">\n")
              .Append(history[i].Text.Trim())
              .Append("\n</your_reply>\n");
        }
        sb.Append("</conversation_so_far>\n\n").Append(FollowUpAsk(r.Kind));
        return sb.ToString();
    }

    public static string Describe(ExplainKind kind) => kind switch
    {
        ExplainKind.MoreExamples => "more code examples",
        ExplainKind.Deeper => "a deeper explanation",
        ExplainKind.Both => "a deeper explanation and more code examples",
        _ => "the first explanation",
    };

    private const string FirstAsk = "Write the extended explanation for this card.";

    private static string FollowUpAsk(ExplainKind kind) => kind switch
    {
        ExplainKind.MoreExamples => "Give me more code examples of this, in different situations from the ones above.",
        ExplainKind.Deeper => "Go deeper: explain what happens underneath, with a demo in code.",
        ExplainKind.Both => "Go deeper on what happens underneath, then give me more code examples in different situations.",
        _ => "Explain it in depth, with a demo in code.",
    };

    private static string BuildCard(MistakeRequest r)
    {
        var q = r.Question;
        var sb = new StringBuilder();
        sb.Append($"<card topic=\"{q.Topic}\" type=\"{KindName(q)}\" difficulty=\"{q.Difficulty}\">\n");
        if (!string.IsNullOrWhiteSpace(q.Passage)) Tag(sb, "passage_to_analyse", q.Passage);
        Tag(sb, "question", q.Prompt);
        if (!string.IsNullOrWhiteSpace(q.Setup)) Tag(sb, "sql_setup", q.Setup);
        if (!string.IsNullOrWhiteSpace(q.Code)) Tag(sb, q.Type == QuestionType.PredictResult ? "sql_query" : "code", q.Code);
        if (!string.IsNullOrWhiteSpace(q.Helpers)) Tag(sb, "provided_helpers", q.Helpers);
        if (q.Tests.Count > 0) Tag(sb, "tests", string.Join('\n', q.Tests.Select(t => $"{t.Call}  =>  {t.Expect}")));
        Tag(sb, q.IsExercise ? "reference_solution" : q.IsScenario ? "model_answer" : "correct_answer", q.Answer);
        if (q.Rubric.Count > 0) Tag(sb, "key_points", string.Join('\n', q.Rubric.Select(p => "- " + p)));
        if (!string.IsNullOrWhiteSpace(q.Explanation)) Tag(sb, "card_explanation", q.Explanation);
        if (q.Distractors.Count > 0) Tag(sb, "wrong_options_shown", string.Join('\n', q.Distractors));
        sb.Append("</card>\n");
        return sb.ToString();
    }

    private static string KindName(Question q) => QuestionKinds.Label(QuestionKinds.Of(q));

    private static void Tag(StringBuilder sb, string name, string content) =>
        sb.Append('<').Append(name).Append(">\n").Append(content.Trim()).Append("\n</").Append(name).Append(">\n");
}
