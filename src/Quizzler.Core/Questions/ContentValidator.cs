using System.Text.RegularExpressions;
using Quizzler.Core.Grading;

namespace Quizzler.Core.Questions;

/// <summary>
/// Structural and quality rules for authored questions. These are the rules the authoring guide
/// (CLAUDE.md) describes; keep the two in sync.
/// </summary>
public static partial class ContentValidator
{
    public const int MinDistractors = 2;
    public const int MaxDistractors = 5;
    public const int MaxExactConceptAnswerLength = 60;

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*-\d{4}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[a-z0-9-]+(/[a-z0-9-]+)*$")]
    private static partial Regex TopicPattern();

    [GeneratedRegex(@"^[a-z0-9#.+-]+$")]
    private static partial Regex TagPattern();

    public static IReadOnlyList<ContentIssue> Validate(IReadOnlyList<LoadedQuestion> questions)
    {
        var issues = new List<ContentIssue>();

        foreach (var group in questions.GroupBy(q => q.Question.Id).Where(g => g.Count() > 1))
        {
            var files = string.Join(", ", group.Select(g => g.SourceFile).Distinct());
            issues.Add(new(group.First().SourceFile, group.Key, $"Duplicate id (appears {group.Count()} times in: {files})."));
        }

        foreach (var (q, file) in questions)
        {
            void Issue(string message) => issues.Add(new(file, q.Id, message));

            if (!IdPattern().IsMatch(q.Id))
                Issue($"Id '{q.Id}' must look like 'cs-async-0007' (lowercase words, dash, 4-digit number).");

            if (!TopicPattern().IsMatch(q.Topic))
                Issue($"Topic '{q.Topic}' must be a lowercase slash path, e.g. 'csharp/async'.");

            if (q.Difficulty is < 1 or > 5)
                Issue($"Difficulty must be 1-5 (was {q.Difficulty}).");

            foreach (var tag in q.Tags.Where(t => !TagPattern().IsMatch(t)))
                Issue($"Tag '{tag}' must be lowercase with no spaces.");

            if (string.IsNullOrWhiteSpace(q.Prompt)) Issue("Prompt is required.");
            if (string.IsNullOrWhiteSpace(q.Answer)) Issue("Answer is required.");
            if (string.IsNullOrWhiteSpace(q.Explanation)) Issue("Explanation is required.");

            if (q.Type == QuestionType.PredictOutput && string.IsNullOrWhiteSpace(q.Code))
                Issue("predict-output questions require 'code'.");

            if (q.Type == QuestionType.PredictResult)
            {
                if (string.IsNullOrWhiteSpace(q.Code)) Issue("predict-result questions require 'code' (the SQL query).");
                if (string.IsNullOrWhiteSpace(q.Setup)) Issue("predict-result questions require 'setup' (SQL that creates the tables).");

                if (q.EffectiveExpect == ResultExpectation.TableAccess)
                {
                    var vocabulary = TableAccessNames.All;
                    if (!vocabulary.Any(v => AnswerChecker.Matches(q.Type, v, q.Answer)))
                        Issue($"table-access answers must be one of: {string.Join(", ", vocabulary)}.");
                    foreach (var d in q.Distractors.Where(d => !vocabulary.Any(v => AnswerChecker.Matches(q.Type, v, d))))
                        Issue($"table-access distractor '{d}' must be one of: {string.Join(", ", vocabulary)}.");
                }
                else if (q.PlanTable is not null)
                {
                    Issue("'planTable' is only for \"expect\": \"table-access\" questions.");
                }
            }
            else if (q.Expect is not null || q.PlanTable is not null)
            {
                Issue("'expect' and 'planTable' are only for predict-result questions.");
            }
            else if (q.Setup is not null && !(q.IsExercise && q.Language == ExerciseLanguage.Sql))
            {
                Issue("'setup' is only for predict-result questions and SQL write-code exercises.");
            }

            if (q.IsExercise)
            {
                ValidateExercise(q, Issue);
            }
            else if (q.IsScenario)
            {
                ValidateScenario(q, Issue);
            }
            else
            {
                if (q.Language is not null || q.Starter is not null || q.Tests.Count > 0 || q.Helpers is not null)
                    Issue("'language', 'starter', 'helpers' and 'tests' are only for write-code exercises.");
                if (q.Distractors.Count is < MinDistractors or > MaxDistractors)
                    Issue($"Needs {MinDistractors}-{MaxDistractors} distractors (has {q.Distractors.Count}).");
            }

            if (q.Distractors.Any(string.IsNullOrWhiteSpace) || q.Accepted.Any(string.IsNullOrWhiteSpace))
                Issue("Distractors and accepted answers must not be blank.");

            // A distractor that the grader would accept as correct makes the question unanswerable.
            var correctForms = q.Accepted.Prepend(q.Answer).ToList();
            foreach (var d in q.Distractors)
            {
                if (correctForms.Any(c => AnswerChecker.Matches(q.Type, c, d)))
                    Issue($"Distractor '{Shorten(d)}' matches a correct answer.");
            }

            if (q.Distractors.Count != q.Distractors.Distinct().Count())
                Issue("Distractors must be unique.");

            if (!q.IsScenario && (q.Passage is not null || q.Rubric.Count > 0))
                Issue("'passage' and 'rubric' are only for scenario questions.");

            if (q.Type == QuestionType.Concept
                && q.EffectiveRecall == RecallGrading.Exact
                && q.Answer.Length > MaxExactConceptAnswerLength)
            {
                Issue($"Concept answer is {q.Answer.Length} chars; exact-graded answers must be <= {MaxExactConceptAnswerLength}. " +
                      "Shorten it or set \"recall\": \"self\".");
            }
        }

        return issues;
    }

    public const int MinRubric = 2;
    public const int MaxRubric = 6;
    public const int MinPassageLength = 150;
    public const int MaxRubricPoint = 200;

    private static void ValidateScenario(Question q, Action<string> issue)
    {
        if (q.Distractors.Count > 0) issue("scenario questions have no distractors (they're answered in writing).");
        if (q.Accepted.Count > 0) issue("scenario questions don't use 'accepted': they're graded against the rubric.");
        if (q.Recall is not null) issue("scenario questions don't use 'recall'.");
        if (q.Language is not null || q.Starter is not null || q.Tests.Count > 0 || q.Helpers is not null)
            issue("'language', 'starter', 'helpers' and 'tests' are only for write-code exercises.");
        if (string.IsNullOrWhiteSpace(q.Passage) || q.Passage.Trim().Length < MinPassageLength)
            issue($"scenario questions need a 'passage' to analyse (at least {MinPassageLength} characters).");
        if (q.Rubric.Count is < MinRubric or > MaxRubric)
            issue($"scenario questions need {MinRubric}-{MaxRubric} 'rubric' points (has {q.Rubric.Count}).");
        if (q.Rubric.Any(string.IsNullOrWhiteSpace)) issue("Rubric points must not be blank.");
        foreach (var point in q.Rubric.Where(p => p.Length > MaxRubricPoint))
            issue($"Rubric point '{Shorten(point)}' is too long (keep each under {MaxRubricPoint} characters).");
    }

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*-l\d{2}$")]
    private static partial Regex LessonIdPattern();

    [GeneratedRegex(@"^[a-z0-9-]+$")]
    private static partial Regex NodeIdPattern();

    /// <summary>Lessons: ids, topics, sections, the diagram (nodes, edges, steps) and the questions they point to.</summary>
    public static IReadOnlyList<ContentIssue> ValidateLessons(IReadOnlyList<LoadedLesson> lessons, IReadOnlyList<LoadedQuestion> questions)
    {
        var issues = new List<ContentIssue>();
        var byId = questions.GroupBy(q => q.Question.Id).ToDictionary(g => g.Key, g => g.First().Question);

        foreach (var group in lessons.GroupBy(l => l.Lesson.Id).Where(g => g.Count() > 1))
            issues.Add(new(group.First().SourceFile, group.Key, $"Duplicate lesson id (appears {group.Count()} times)."));

        foreach (var (l, file) in lessons)
        {
            void Issue(string message) => issues.Add(new(file, l.Id, message));

            if (!LessonIdPattern().IsMatch(l.Id))
                Issue($"Lesson id '{l.Id}' must look like 'design-microservices-l01' (lowercase words, dash, 'l' + 2 digits).");
            if (!TopicPattern().IsMatch(l.Topic)) Issue($"Topic '{l.Topic}' must be a lowercase slash path.");
            var expectedTopic = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? file[..^5] : file;
            if (l.Topic != expectedTopic) Issue($"Lesson topic '{l.Topic}' must match its file ('{expectedTopic}').");
            if (string.IsNullOrWhiteSpace(l.Title)) Issue("Title is required.");
            if (string.IsNullOrWhiteSpace(l.Summary)) Issue("Summary is required.");
            if (l.Sections.Count < 2) Issue("A lesson needs at least 2 sections.");
            foreach (var s in l.Sections.Where(s => string.IsNullOrWhiteSpace(s.Heading) || string.IsNullOrWhiteSpace(s.Text)))
                Issue($"Every section needs a heading and text (bad section: '{Shorten(s.Heading)}').");

            if (l.Diagram is { } d) ValidateDiagram(d, l.Sections.Count, Issue);
            else Issue("A lesson needs a 'diagram' (the visual demonstration).");

            if (l.Checks.Count == 0) Issue("A lesson needs at least one 'checks' question (a scenario question answered after reading).");
            foreach (var id in l.Checks)
            {
                if (!byId.TryGetValue(id, out var q)) Issue($"Check '{id}' isn't a question in the content.");
                else if (!q.IsScenario) Issue($"Check '{id}' must be a scenario question (written, graded by Claude).");
                else if (q.Topic != l.Topic) Issue($"Check '{id}' is in topic '{q.Topic}', not the lesson's '{l.Topic}'.");
            }
            foreach (var id in l.Questions)
            {
                if (!byId.ContainsKey(id)) Issue($"Question '{id}' isn't in the content.");
                if (l.Checks.Contains(id)) Issue($"'{id}' is a check; don't list it in 'questions' too.");
            }
            if (l.Questions.Count != l.Questions.Distinct().Count()) Issue("'questions' has duplicates.");
        }
        return issues;
    }

    private static void ValidateDiagram(LessonDiagram d, int sections, Action<string> issue)
    {
        if (d.Nodes.Count < 2) issue("The diagram needs at least 2 nodes.");
        var ids = new HashSet<string>();
        foreach (var n in d.Nodes)
        {
            if (!NodeIdPattern().IsMatch(n.Id)) issue($"Node id '{n.Id}' must be lowercase letters, digits and dashes.");
            if (!ids.Add(n.Id)) issue($"Duplicate node id '{n.Id}'.");
            if (string.IsNullOrWhiteSpace(n.Label)) issue($"Node '{n.Id}' needs a label.");
            if (n.X is < 0 or > LessonDiagram.MaxX || n.Y is < 0 or > LessonDiagram.MaxY)
                issue($"Node '{n.Id}' is at ({n.X}, {n.Y}); x must be 0-{LessonDiagram.MaxX} and y 0-{LessonDiagram.MaxY}.");
        }
        foreach (var group in d.Nodes.GroupBy(n => (n.X, n.Y)).Where(g => g.Count() > 1))
            issue($"Nodes {string.Join(", ", group.Select(n => n.Id))} are in the same place ({group.Key.X}, {group.Key.Y}).");

        var edges = new HashSet<string>();
        foreach (var e in d.Edges)
        {
            if (!ids.Contains(e.From) || !ids.Contains(e.To)) issue($"Edge {e.From} → {e.To} uses a node that doesn't exist.");
            if (e.From == e.To) issue($"Edge {e.From} → {e.To} goes nowhere.");
            if (!edges.Add(e.Key)) issue($"Duplicate edge {e.Key}.");
        }

        if (d.Steps.Count < 2) issue("The diagram needs at least 2 steps (it's shown as a step-by-step demonstration).");
        foreach (var (s, i) in d.Steps.Select((s, i) => (s, i + 1)))
        {
            if (string.IsNullOrWhiteSpace(s.Caption)) issue($"Diagram step {i} needs a caption.");
            foreach (var h in s.Highlight.Where(h => !ids.Contains(h) && !edges.Contains(h)))
                issue($"Diagram step {i} highlights '{h}', which isn't a node id or an edge ('from>to').");
        }
        if (d.After is { } after && (after < 1 || after > sections))
            issue($"Diagram 'after' must be a section number from 1 to {sections}.");
    }

    private static void ValidateExercise(Question q, Action<string> issue)
    {
        if (q.Distractors.Count > 0) issue("write-code exercises have no distractors (they're never multiple choice).");
        if (q.Accepted.Count > 0) issue("write-code exercises don't use 'accepted': they're graded by running the code.");
        if (q.Recall is not null) issue("write-code exercises don't use 'recall'.");

        switch (q.Language)
        {
            case null:
                issue("write-code exercises require 'language': \"csharp\" or \"sql\".");
                break;
            case ExerciseLanguage.CSharp:
                if (q.Tests.Count == 0) issue("C# exercises need at least one entry in 'tests'.");
                foreach (var t in q.Tests.Where(t => string.IsNullOrWhiteSpace(t.Call) || string.IsNullOrWhiteSpace(t.Expect)))
                    issue($"Every test needs 'call' and 'expect' (bad test: '{Shorten(t.Call)}').");
                break;
            case ExerciseLanguage.Sql:
                if (string.IsNullOrWhiteSpace(q.Setup)) issue("SQL exercises require 'setup' (SQL that creates the tables).");
                if (q.Tests.Count > 0) issue("SQL exercises don't use 'tests': the answer query's result is the test.");
                if (q.Helpers is not null) issue("SQL exercises don't use 'helpers'.");
                break;
        }
    }

    private static string Shorten(string s) => s.Length <= 40 ? s : s[..37] + "...";
}
