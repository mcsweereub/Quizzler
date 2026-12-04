using System.Text;
using Quizzler.Core.Questions;
using Quizzler.Core.Study;

namespace Quizzler.Ai;

/// <summary>A card the user just answered, as sent to Claude for an in-depth explanation (right or wrong).</summary>
/// <param name="UserAnswer">Their answer: the option they picked, what they typed, or their code.</param>
/// <param name="WasMultipleChoice">They picked from options (so a wrong answer is a distractor, often a known misconception).</param>
/// <param name="RunReport">Exercises: the test/result report from running their code.</param>
/// <param name="Verdict">How their answer was graded. <see cref="AnswerState.NeedsSelfGrade"/>: they haven't graded it yet.</param>
public sealed record MistakeRequest(
    Question Question,
    string UserAnswer,
    bool WasMultipleChoice,
    string? RunReport = null,
    AnswerState Verdict = AnswerState.Incorrect);

/// <summary>Builds the "explain it in depth" prompt. Pure, so it's unit-tested without calling the API.</summary>
public static class MistakePrompt
{
    public const string System = """
        You are a patient senior engineer tutoring someone who studies for software engineering work and interviews
        (C#, .NET, SQL, design, algorithms) with spaced-repetition flashcards. They just answered a card and asked you
        to explain it in depth. The card says whether they got it right. The goal: they understand how it actually
        works, well enough to answer any variation of the card, not just this one.

        Write it in this order:
        1. One or two sentences about *their* answer, addressed to them. Wrong: name the specific misconception that most
           likely produced it ("You're treating ... as ..."). Right: confirm it, then say what the card is really testing.
           Not graded yet: compare it honestly with the correct answer: what it gets right, what's missing or off.
           If an answer marked wrong is actually correct or equivalent (the text grader can be strict), say that first.
        2. The mechanism: what the compiler, runtime, database or algorithm actually does, step by step. Go deeper than
           the card's own explanation; don't just repeat it.
        3. A demo in code that makes the behaviour visible: one short, complete example in a fenced block (```csharp as
           top-level statements, usings like System and System.Linq implicit, types after the statements; or ```sql
           with a tiny CREATE TABLE/INSERT setup). Use a different example from the card's own code, so it shows the
           rule rather than the memorised answer. Put what each important line prints, returns or holds in a comment
           at its end (`// prints 3`, `// b now points at the same object`, `-- 2 rows: Ann, Bo`), so it reads like a
           trace without running it. It must be correct: if you aren't certain what something outputs, pick an example
           you are certain about.
        4. When state changing over time is the point (references vs copies, stack vs heap, iterator or async ordering,
           which rows a join produces, pointers moving through an array), add a small diagram or step table in a
           ```text block: plain ASCII boxes and arrows, at most 12 lines, under 70 characters wide. Skip it otherwise.
        5. Finish with one line starting "Rule of thumb:" that they can remember.

        Coding exercises: if they failed or gave up, point at the bug or the failing case and the idea that fixes it,
        and demo that idea on a smaller problem; don't write their whole solution. If they passed, review their code:
        complexity, the edge cases it handles or misses, and a cleaner or more idiomatic version if there is one.

        Format: plain paragraphs, `backticks` for code in sentences, **bold** sparingly, and fenced code blocks tagged
        csharp, sql or text. No headings, tables, bullet lists, links or greeting, and don't restate the question.
        At most 250 words of prose; each code block at most 25 lines.
        """;

    public static string BuildUserMessage(MistakeRequest r)
    {
        var q = r.Question;
        var sb = new StringBuilder();
        sb.Append($"<card topic=\"{q.Topic}\" type=\"{KindName(q)}\" difficulty=\"{q.Difficulty}\">\n");
        Tag(sb, "question", q.Prompt);
        if (!string.IsNullOrWhiteSpace(q.Setup)) Tag(sb, "sql_setup", q.Setup);
        if (!string.IsNullOrWhiteSpace(q.Code)) Tag(sb, q.Type == QuestionType.PredictResult ? "sql_query" : "code", q.Code);
        if (!string.IsNullOrWhiteSpace(q.Helpers)) Tag(sb, "provided_helpers", q.Helpers);
        if (q.Tests.Count > 0) Tag(sb, "tests", string.Join('\n', q.Tests.Select(t => $"{t.Call}  =>  {t.Expect}")));
        Tag(sb, q.IsExercise ? "reference_solution" : "correct_answer", q.Answer);
        if (!string.IsNullOrWhiteSpace(q.Explanation)) Tag(sb, "card_explanation", q.Explanation);
        sb.Append("</card>\n\n");

        var how = q.IsExercise ? "Their code" : r.WasMultipleChoice ? "They picked this option" : "They typed";
        var graded = r.Verdict switch
        {
            AnswerState.Correct => "right",
            AnswerState.Incorrect => "wrong",
            _ => "not graded yet",
        };
        sb.Append($"<their_answer how=\"{how}\" graded=\"{graded}\">\n{r.UserAnswer.Trim()}\n</their_answer>\n");
        if (!string.IsNullOrWhiteSpace(r.RunReport)) Tag(sb, "run_result", r.RunReport);
        sb.Append(r.Verdict switch
        {
            AnswerState.Correct => "\nThey got it right. Explain it in depth, with a demo in code.",
            AnswerState.Incorrect => "\nExplain their mistake in depth, with a demo in code.",
            _ => "\nCompare their answer with the correct one, then explain it in depth, with a demo in code.",
        });
        return sb.ToString();
    }

    private static string KindName(Question q) => QuestionKinds.Label(QuestionKinds.Of(q));

    private static void Tag(StringBuilder sb, string name, string content) =>
        sb.Append('<').Append(name).Append(">\n").Append(content.Trim()).Append("\n</").Append(name).Append(">\n");
}
