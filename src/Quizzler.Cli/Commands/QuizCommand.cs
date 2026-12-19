using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Quizzler.Ai;
using Quizzler.CodeRunner;
using Quizzler.Core.Grading;
using Quizzler.Core.Questions;
using Quizzler.Core.Scheduling;
using Quizzler.Core.Study;
using Quizzler.Data;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Quizzler.Cli.Commands;

/// <summary>
/// Terminal study session. Uses plain Console.ReadLine for input (not Spectre prompts) so it also
/// works with redirected stdin, which keeps it scriptable for smoke tests.
/// </summary>
public sealed partial class QuizCommand : Command<QuizCommand.Settings>
{
    public sealed class Settings : DbSettings
    {
        [CommandOption("--limit <N>")]
        [Description("Stop after this many questions.")]
        public int? Limit { get; set; }

        [CommandOption("--types <LIST>")]
        [Description("Only these kinds, comma-separated: concept, predict-output, pick-the-code, sql-result, query-plan, csharp-exercise, sql-exercise.")]
        public string? Types { get; set; }

        [CommandOption("--style <STYLE>")]
        [Description("mixed (default), mc (only questions at the multiple-choice stage, incl. new) or typed (only learned ones). Coding exercises only come with mixed.")]
        public string? Style { get; set; }

        [CommandOption("--more-new")]
        [Description("Also learn a batch of new questions past today's new-per-day limit.")]
        public bool MoreNew { get; set; }

        [CommandOption("--topics <LIST>")]
        [Description("Only these topics, comma-separated: a topic (csharp/linq), an area (csharp, sql) or a category (cs, dotnet, design, data, web).")]
        public string? Topics { get; set; }

        [CommandOption("--practice")]
        [Description("Practice: every question in the choice, as many as you like (no daily limit). Right answers to questions that aren't due don't move their schedule.")]
        public bool Practice { get; set; }

        [CommandOption("--shuffle")]
        [Description("With --practice: random order (otherwise due first, then new, then learned).")]
        public bool Shuffle { get; set; }

        public override ValidationResult Validate()
        {
            if (Style is not null && SessionFilter.ParseStyle(Style) is null)
                return ValidationResult.Error("--style must be mixed, mc or typed.");
            if (Types is not null)
            {
                var bad = Types.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(t => QuestionKinds.Parse(t) is null).ToList();
                if (bad.Count > 0)
                    return ValidationResult.Error($"Unknown type(s): {string.Join(", ", bad)}. Use: {string.Join(", ", QuestionKinds.All.Select(QuestionKinds.Key))}.");
            }
            if (MoreNew && Practice) return ValidationResult.Error("--more-new is for daily study; --practice has no new-question limit.");
            if (Shuffle && !Practice) return ValidationResult.Error("--shuffle only goes with --practice.");
            return ValidationResult.Success();
        }

        /// <summary>The filter, with --topics names (topics, areas or category keys) expanded to the bank's topics.</summary>
        public SessionFilter FilterFor(IEnumerable<string> bankTopics) => new()
        {
            Style = Style is null ? AnswerStyle.Mixed : SessionFilter.ParseStyle(Style)!.Value,
            Kinds = Types is null ? null : SessionFilter.ParseKinds(Types),
            Topics = Topics is null ? null : ExpandTopics(Topics, bankTopics),
        };
    }

    /// <summary>"csharp/linq" stays, "csharp" (an area) and "dotnet" (a category) become all their topics.</summary>
    public static HashSet<string> ExpandTopics(string list, IEnumerable<string> bankTopics)
    {
        var all = bankTopics.Distinct().ToList();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in SessionFilter.ParseTopics(list))
        {
            var matches = all.Where(t => t.Equals(name, StringComparison.OrdinalIgnoreCase)
                                         || TopicCatalog.AreaOf(t).Equals(name, StringComparison.OrdinalIgnoreCase)
                                         || TopicCatalog.CategoryOf(t).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0) result.Add(name); // unknown: matches nothing, reported by the caller
            result.UnionWith(matches);
        }
        return result;
    }

    private enum Next { Continue, Quit }

    private QuizDatabase _db = null!;

    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var db = _db = QuizDatabase.Open(settings.ResolveDb());
        var service = new QuizService(db) { Client = "cli" };
        var questions = db.GetActiveQuestions();
        if (questions.Count == 0)
        {
            AnsiConsole.MarkupLine("No questions yet. Run [yellow]quizzler import[/] first.");
            return 0;
        }

        var bankTopics = questions.Select(q => q.Topic).Distinct().ToList();
        var filter = settings.FilterFor(bankTopics);
        if (filter.Topics is { } picked && picked.Where(t => !bankTopics.Contains(t)).ToList() is { Count: > 0 } unknown)
        {
            AnsiConsole.MarkupLine($"[red]Unknown topic(s):[/] {Markup.Escape(string.Join(", ", unknown))}");
            foreach (var (category, topics) in TopicCatalog.Group(bankTopics))
                AnsiConsole.MarkupLine($"  [bold]{category.Key}[/] {Markup.Escape(category.Name)}: {Markup.Escape(string.Join(", ", topics))}");
            return 1;
        }

        if (settings.Practice) return Practise(service, filter, settings);
        var plan = service.PlanSession(filter, settings.MoreNew);

        if (plan.IsEmpty)
        {
            var summary = service.GetDueSummary();
            if (!filter.IsEverything && summary.Total > 0)
            {
                AnsiConsole.MarkupLine($"Nothing ready for [bold]{Markup.Escape(filter.Describe())}[/], but {summary.Total} other question(s) are. Run [yellow]quizzler quiz[/] without filters.");
                return 0;
            }
            var next = summary.NextDueAt is { } at ? TimeText.Until(at - service.Now) : "when you add more questions";
            AnsiConsole.MarkupLine($"[green]All caught up![/] Next review {next}.");
            if (summary.MoreNew > 0)
                AnsiConsole.MarkupLine($"[grey]{summary.MoreNew} question(s) not started yet. Run [yellow]quizzler quiz --more-new[/] to learn {Math.Min(summary.MoreNew, service.MoreNewBatch)} more now.[/]");
            return 0;
        }

        var items = plan.Items.Take(settings.Limit ?? int.MaxValue).ToList();
        var filterText = filter.IsEverything ? "" : $" [grey]({Markup.Escape(filter.Describe())})[/]";
        AnsiConsole.MarkupLine($"[bold]{plan.DueReviews}[/] reviews and [bold]{plan.NewCards}[/] new questions{filterText}. " +
                               "[grey]Type q at any answer prompt to stop.[/]");

        int answered = 0, correct = 0;
        var random = new Random();
        var detail = $"{plan.DueReviews} reviews, {plan.NewCards} new" + (filter.IsEverything ? "" : $"; filter {filter.Serialize()}");
        service.LogEvent(StudyEvent.SessionStarted, detail);

        for (var i = 0; i < items.Count; i++)
        {
            AnsiConsole.WriteLine();
            var (next, wasCorrect) = items[i].Question.IsExercise
                ? AskExercise(items[i], i + 1, items.Count, service)
                : items[i].Question.IsScenario ? AskScenario(items[i], i + 1, items.Count, service)
                : Ask(items[i], i + 1, items.Count, service, random);
            if (next == Next.Quit) break;
            answered++;
            if (wasCorrect) correct++;
        }
        service.LogEvent(StudyEvent.SessionEnded, $"{answered}/{items.Count} answered, {correct} correct");

        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Rule("[bold]Session done[/]").LeftJustified());
        if (answered > 0)
            AnsiConsole.MarkupLine($"Answered {answered}, correct {correct} ({100 * correct / answered}%).");

        var after = service.GetDueSummary();
        if (after.NextDueAt is { } nextDue)
            AnsiConsole.MarkupLine($"Next review {TimeText.Until(nextDue - service.Now)}.");
        return 0;
    }

    /// <summary>
    /// Practice: every question in the filter, no daily limit. A miss comes back a few questions later (like the app and
    /// the hub: <see cref="StudySession.RetryGap"/>, at most <see cref="StudySession.MaxRetries"/> times).
    /// </summary>
    private int Practise(QuizService service, SessionFilter filter, Settings settings)
    {
        var random = new Random();
        var plan = service.PlanPractice(filter, settings.Shuffle ? random : null);
        if (plan.IsEmpty)
        {
            AnsiConsole.MarkupLine("There are no questions in that choice.");
            return 0;
        }

        var items = plan.Items.Take(settings.Limit ?? int.MaxValue).ToList();
        var what = filter.Topics is { Count: > 0 } ? filter.Describe() : filter.IsEverything ? "all topics" : filter.Describe();
        AnsiConsole.MarkupLine($"[bold]Practice[/] [grey]({Markup.Escape(what)})[/]: {items.Count} questions, " +
                               $"{plan.DueReviews} due, {plan.NewCards} new. [grey]Type q at any answer prompt to stop.[/]");
        service.LogEvent(StudyEvent.SessionStarted, $"practice: {plan.DueReviews} due, {plan.NewCards} new, {plan.Learned} learned; filter {filter.Serialize()}");

        var retries = new Dictionary<string, int>();
        int answered = 0, correct = 0;
        for (var i = 0; i < items.Count; i++)
        {
            AnsiConsole.WriteLine();
            var item = items[i];
            var (next, wasCorrect) = item.Question.IsExercise
                ? AskExercise(item, i + 1, items.Count, service)
                : item.Question.IsScenario ? AskScenario(item, i + 1, items.Count, service)
                : Ask(item, i + 1, items.Count, service, random);
            if (next == Next.Quit) break;
            answered++;
            if (wasCorrect)
            {
                correct++;
                continue;
            }

            var tries = retries.GetValueOrDefault(item.Question.Id);
            var card = _db.GetCards().FirstOrDefault(c => c.QuestionId == item.Question.Id);
            if (card is not null && tries < StudySession.MaxRetries && filter.AllowsStage(item.Question, card.Stage, isNew: false))
            {
                retries[item.Question.Id] = tries + 1;
                items.Insert(Math.Min(i + 1 + StudySession.RetryGap, items.Count), new SessionItem(item.Question, card, IsNew: false));
                AnsiConsole.MarkupLine("[grey]It'll come back in a few questions.[/]");
            }
        }
        service.LogEvent(StudyEvent.SessionEnded, $"practice: {answered} answered, {correct} correct");

        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Rule("[bold]Practice done[/]").LeftJustified());
        if (answered > 0)
            AnsiConsole.MarkupLine($"Answered {answered}, correct {correct} ({100 * correct / answered}%).");
        return 0;
    }

    private (Next Next, bool Correct) Ask(SessionItem item, int index, int total, QuizService service, Random random)
    {
        var q = item.Question;
        var mode = item.Stage == CardStage.MultipleChoice ? "multiple choice" : "type your answer";
        var badge = item.IsNew ? " [aqua]NEW[/]" : "";
        AnsiConsole.Write(new Rule($"[grey]{index}/{total} · {Markup.Escape(TopicCatalog.Name(q.Topic))} · difficulty {q.Difficulty} · {mode}[/]{badge}").LeftJustified());

        AnsiConsole.MarkupLine(Format(q.Prompt));

        SqlRun? sql = null;
        if (q.Type == QuestionType.PredictResult)
        {
            try
            {
                sql = SqlSandbox.Run(q, analyseRows: true);
                foreach (var table in sql.Tables) AnsiConsole.Write(SqlGrid(table, null, table.Name));
            }
            catch (SqlRunException ex)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            }
        }

        if (!string.IsNullOrWhiteSpace(q.Code))
            AnsiConsole.Write(CodePanel(q.Code));

        var stopwatch = Stopwatch.StartNew();
        bool isCorrect;
        ReviewGrade grade;
        string? response;
        bool canOverride = false;

        if (item.Stage == CardStage.MultipleChoice)
        {
            var mc = MultipleChoice.Build(q, random);
            for (var o = 0; o < mc.Options.Count; o++)
            {
                var option = mc.Options[o];
                if (q.Type == QuestionType.PickTheCode || option.Contains('\n'))
                    AnsiConsole.Write(CodePanel(option, $"{o + 1}"));
                else
                    AnsiConsole.MarkupLine($"  [bold]{o + 1})[/] {Format(option)}");
            }

            int choice;
            while (true)
            {
                var input = ReadLine($"Your answer (1-{mc.Options.Count}): ");
                if (IsQuit(input)) return (Next.Quit, false);
                if (int.TryParse(input, out choice) && choice >= 1 && choice <= mc.Options.Count) break;
            }

            response = mc.Options[choice - 1];
            isCorrect = mc.IsCorrect(choice - 1);
            grade = isCorrect ? ReviewGrade.Correct : ReviewGrade.Incorrect;
            AnsiConsole.MarkupLine(isCorrect ? "[green]✔ Correct[/]" : $"[red]✘ Incorrect.[/] The answer was [bold]{mc.CorrectIndex + 1}[/].");
        }
        else
        {
            var isRowCount = q.Type == QuestionType.PredictResult && q.EffectiveExpect == ResultExpectation.RowCount;
            var isPlan = q.Type == QuestionType.PredictResult && q.EffectiveExpect == ResultExpectation.TableAccess;
            var multiLine = q.Type != QuestionType.Concept && !isRowCount && !isPlan;
            response = multiLine
                ? ReadMultiLine(q.Type switch
                {
                    QuestionType.PredictOutput => "Type the exact output",
                    QuestionType.PredictResult => "Type the result rows, values separated by commas, NULL for nulls",
                    _ => "Write your answer",
                })
                : ReadLine(isRowCount ? "Number of rows: " : isPlan ? "How is the table read (e.g. Full table scan, Index seek)? " : "Your answer: ");
            if (response is null || IsQuit(response)) return (Next.Quit, false);

            var result = AnswerChecker.Check(q, response);
            grade = result switch
            {
                CheckResult.Correct => ReviewGrade.Correct,
                CheckResult.Incorrect => ReviewGrade.Incorrect,
                _ => ReviewGrade.SelfGraded,
            };
            if (result == CheckResult.NeedsSelfGrade)
            {
                AnsiConsole.MarkupLine("[bold]Answer:[/]");
                ShowAnswer(q);
                isCorrect = AskYesNo("Did you get it right?");
            }
            else
            {
                isCorrect = result == CheckResult.Correct;
                canOverride = !isCorrect;
                if (isCorrect)
                {
                    AnsiConsole.MarkupLine("[green]✔ Correct[/]");
                }
                else
                {
                    AnsiConsole.MarkupLine("[red]✘ Incorrect.[/] The answer is:");
                    ShowAnswer(q);
                }
            }
        }

        stopwatch.Stop();

        if (sql is not null && q.EffectiveExpect == ResultExpectation.TableAccess)
        {
            var plan = string.Join('\n', sql.Plan.Select(s => new string(' ', s.Depth * 3) + s.Detail));
            AnsiConsole.Write(CodePanel(plan, "Query plan (SQLite)"));
            AnsiConsole.MarkupLine("[grey]SCAN reads every row; SEARCH jumps to matching rows via the index; COVERING means no trip back to the table.[/]");
        }
        else if (sql is not null)
        {
            var count = sql.Result.Rows.Count == 1 ? "1 row" : $"{sql.Result.Rows.Count} rows";
            AnsiConsole.Write(SqlGrid(sql.Result, null, $"Result · {count}"));
            AnsiConsole.MarkupLine("[grey]Rows that affect the result (deleting one would change it) are bold; the rest are dimmed:[/]");
            for (var t = 0; t < sql.Tables.Count; t++)
                AnsiConsole.Write(SqlGrid(sql.Tables[t], sql.RowMatters?[t], sql.Tables[t].Name));
        }

        AnsiConsole.MarkupLine($"[grey]{Format(q.Explanation)}[/]");

        var outcome = FollowUp(q, service, isCorrect, canOverride, explain: new MistakeRequest(q));
        if (outcome == AnswerOutcome.Right && !isCorrect) isCorrect = true; // overridden
        var updated = service.RecordAnswer(item, outcome, response, stopwatch.Elapsed, grade);
        var nextIn = TimeText.Until(updated.DueAt - service.Now);
        var nextMode = updated.Stage == CardStage.Typed ? "typed" : "multiple choice";
        AnsiConsole.MarkupLine($"[grey]Next time: {nextMode}, {nextIn}.[/]");

        return (Next.Continue, isCorrect);
    }

    /// <summary>
    /// A scenario: read the passage, write an analysis, and Claude marks it against the key points (or, without Claude,
    /// the user marks it against them). The user has the last word: right, partly (= hard) or wrong.
    /// </summary>
    private (Next Next, bool Correct) AskScenario(SessionItem item, int index, int total, QuizService service)
    {
        var q = item.Question;
        var badge = item.IsNew ? " [aqua]NEW[/]" : "";
        AnsiConsole.Write(new Rule($"[grey]{index}/{total} · {Markup.Escape(TopicCatalog.Name(q.Topic))} · difficulty {q.Difficulty} · written[/]{badge}").LeftJustified());
        AnsiConsole.Write(new Panel(new Markup(Format(q.Passage ?? ""))) { Header = new PanelHeader(" Read this "), Border = BoxBorder.Rounded });
        AnsiConsole.MarkupLine(Format(q.Prompt));

        var stopwatch = Stopwatch.StartNew();
        var response = ReadMultiLine("Write your analysis (one paragraph)");
        if (response is null || IsQuit(response)) return (Next.Quit, false);
        stopwatch.Stop();

        var (claude, via) = Explainers.Choose(new ApiKeyStore(_db.GetSetting, _db.SetOrDeleteSetting).GetKey());
        Assessment? marked = null;
        if (claude is not null && response.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length >= 5)
        {
            try
            {
                marked = AnsiConsole.Status().Start($"Claude is marking your answer ({via})…",
                    _ => AnswerAssessor.AssessAsync(claude, q, response).GetAwaiter().GetResult());
                service.LogEvent(StudyEvent.AnswerAssessed, $"{q.Id}: {Assessment.Key(marked.Verdict)} {marked.CoveredCount}/{marked.Covered.Count}");
            }
            catch (ExplainException ex)
            {
                service.LogEvent(StudyEvent.AnswerAssessed, $"{q.Id} failed: {ex.Message}");
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(ex.Message)}[/] [grey]Mark it yourself.[/]");
            }
        }

        if (marked is not null)
        {
            AnsiConsole.MarkupLine(marked.Verdict switch
            {
                Verdict.Right => "[green]✔ Right[/]",
                Verdict.Partly => "[yellow]◐ Partly right[/]",
                _ => "[red]✘ Not quite[/]",
            });
            AnsiConsole.MarkupLine(Format(marked.Feedback));
        }
        AnsiConsole.MarkupLine(marked is null ? "[bold]A good answer makes these points:[/]" : "[bold]Key points:[/]");
        for (var p = 0; p < q.Rubric.Count; p++)
        {
            var mark = marked is null ? "•" : marked.Covered[p] ? "[green]✔[/]" : "[red]✘[/]";
            AnsiConsole.MarkupLine($"  {mark} {Format(q.Rubric[p])}");
        }
        AnsiConsole.MarkupLine("[bold]A model answer:[/]");
        AnsiConsole.MarkupLine(Format(q.Answer));
        AnsiConsole.MarkupLine($"[grey]{Format(q.Explanation)}[/]");

        var suggested = marked?.Verdict switch
        {
            Verdict.Right => AnswerOutcome.Right,
            Verdict.Partly => AnswerOutcome.Guessed,
            Verdict.Wrong => AnswerOutcome.Wrong,
            _ => (AnswerOutcome?)null,
        };
        AnsiConsole.MarkupLine("[grey][[1]] right · [[2]] partly · [[3]] wrong" + (suggested is null ? "" : " · [[Enter]] agree with Claude") +
                               " · [[x]] extended explanation · [[f]] flag question[/]");
        AnswerOutcome outcome;
        while (true)
        {
            var key = (ReadLine("> ") ?? "3").Trim().ToLowerInvariant();
            if (key == "" && suggested is { } s) { outcome = s; break; }
            if (key == "1") { outcome = AnswerOutcome.Right; break; }
            if (key == "2") { outcome = AnswerOutcome.Guessed; break; }
            if (key == "3" || IsQuit(key)) { outcome = AnswerOutcome.Wrong; break; }
            if (key == "x") { Explain(service, new MistakeRequest(q)); continue; }
            if (key == "f")
            {
                var note = ReadLine("What's wrong with it? (optional): ");
                service.Flag(q.Id, note);
                AnsiConsole.MarkupLine("[yellow]Flagged.[/]");
            }
        }

        var grade = marked is null ? ReviewGrade.SelfGraded : marked.Verdict == Verdict.Wrong ? ReviewGrade.Incorrect : ReviewGrade.Correct;
        var updated = service.RecordAnswer(item, outcome, response, stopwatch.Elapsed, grade);
        AnsiConsole.MarkupLine($"[grey]Next time: {TimeText.Until(updated.DueAt - service.Now)}.[/]");
        return (Next.Continue, outcome != AnswerOutcome.Wrong);
    }

    /// <summary>After an answer: refine the rating, override a too-strict grader, ask Claude why, or flag a bad question.</summary>
    private AnswerOutcome FollowUp(Question q, QuizService service, bool isCorrect, bool canOverride, MistakeRequest? explain, bool struggled = false)
    {
        var parts = new List<string> { "[[Enter]] next" };
        if (isCorrect && !q.IsExercise) parts.Add("[[g]] I guessed");
        if (isCorrect) parts.Add("[[e]] too easy");
        if (canOverride) parts.Add("[[o]] I was actually right");
        if (explain is not null) parts.Add("[[x]] extended explanation (Claude, saved after the first time)");
        parts.Add("[[f]] flag question");
        AnsiConsole.MarkupLine($"[grey]{string.Join(" · ", parts)}[/]");

        var outcome = !isCorrect ? AnswerOutcome.Wrong : struggled ? AnswerOutcome.Guessed : AnswerOutcome.Right;
        while (true)
        {
            var key = (ReadLine("> ") ?? "").Trim().ToLowerInvariant();
            if (key == "") break;
            if (key == "f")
            {
                var note = ReadLine("What's wrong with it? (optional): ");
                service.Flag(q.Id, note);
                AnsiConsole.MarkupLine("[yellow]Flagged.[/] [grey]Press Enter to continue.[/]");
                continue;
            }
            if (key == "x" && explain is not null)
            {
                Explain(service, explain);
                continue;
            }
            if (isCorrect && key == "g") { outcome = AnswerOutcome.Guessed; break; }
            if (isCorrect && key == "e") { outcome = AnswerOutcome.Easy; break; }
            if (canOverride && key == "o") { outcome = AnswerOutcome.Right; break; }
            if (IsQuit(key)) break; // still record this answer, then stop
        }
        return outcome;
    }

    /// <summary>
    /// Prints Claude's extended explanation: the saved one if the question has been explained before (shared with the
    /// app and the hub), else streams a new one and saves it.
    /// </summary>
    private void Explain(QuizService service, MistakeRequest request)
    {
        var saved = _db.GetExplanations(request.Question.Id);
        if (saved.Count > 0)
        {
            AnsiConsole.MarkupLine("[bold]Extended explanation[/] [grey](saved)[/]:");
            Console.WriteLine(string.Join("\n\n", saved.Select(e => e.Text)));
            return;
        }

        var (explainer, via) = Explainers.Choose(new ApiKeyStore(_db.GetSetting, _db.SetOrDeleteSetting).GetKey());
        if (explainer is null)
        {
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(Explainers.NotAvailable)}[/]");
            return;
        }

        service.LogEvent(StudyEvent.ExplanationRequested, $"{request.Question.Id} (first, {via})");
        AnsiConsole.MarkupLine($"[bold]Extended explanation[/] [grey](via {Markup.Escape(via!)})[/]:");
        var text = new System.Text.StringBuilder();
        try
        {
            var stream = explainer.ExplainAsync(request).GetAsyncEnumerator();
            try
            {
                while (stream.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                {
                    Console.Write(stream.Current);
                    text.Append(stream.Current);
                }
            }
            finally
            {
                stream.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            Console.WriteLine();
            if (text.ToString().Trim() is { Length: > 0 } reply)
                _db.SaveExplanation(request.Question.Id, "first", reply, via, DateTimeOffset.Now);
        }
        catch (ExplainException ex)
        {
            AnsiConsole.MarkupLine($"\n[red]{Markup.Escape(ex.Message)}[/]");
            service.LogEvent(StudyEvent.ExplanationRequested, $"{request.Question.Id} failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ coding exercises

    /// <summary>
    /// Coding exercise in the terminal: the code lives in a file you edit with any editor; Enter runs the tests.
    /// The file is kept as a draft (also shared with the app) until you pass or give up.
    /// </summary>
    private (Next Next, bool Correct) AskExercise(SessionItem item, int index, int total, QuizService service)
    {
        var q = item.Question;
        var isSql = q.Language == ExerciseLanguage.Sql;
        var badge = item.IsNew ? " [aqua]NEW[/]" : "";
        AnsiConsole.Write(new Rule($"[grey]{index}/{total} · {Markup.Escape(TopicCatalog.Name(q.Topic))} · difficulty {q.Difficulty} · coding exercise[/]{badge}").LeftJustified());
        AnsiConsole.MarkupLine(Format(q.Prompt));

        if (isSql)
        {
            try
            {
                foreach (var table in SqlSandbox.Run(q.Setup ?? "", q.Answer).Tables) AnsiConsole.Write(SqlGrid(table, null, table.Name));
            }
            catch (SqlRunException ex)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            }
        }
        if (!string.IsNullOrWhiteSpace(q.Helpers)) AnsiConsole.Write(CodePanel(q.Helpers, "Provided"));
        foreach (var (t, i) in q.Tests.Select((t, i) => (t, i)))
            AnsiConsole.MarkupLine($"  [grey]{i + 1}.[/] [aqua]{Markup.Escape(t.Call)}[/] [grey]→ {Markup.Escape(t.Expect)}[/]");

        var dir = Path.Combine(Path.GetTempPath(), "Quizzler", "exercises");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, q.Id + (isSql ? ".sql" : ".cs"));
        File.WriteAllText(file, _db.GetSetting($"draft:{q.Id}") ?? q.Starter ?? "");
        AnsiConsole.MarkupLine($"Write your {(isSql ? "query" : "code")} in [link]{Markup.Escape(file)}[/]");
        AnsiConsole.MarkupLine("[grey][[Enter]] run · [[e]] open in editor (QUIZZLER_EDITOR, EDITOR or Notepad) · [[s]] give up and see a solution · [[q]] stop (code is kept)[/]");

        var stopwatch = Stopwatch.StartNew();
        var failedRuns = 0;
        ExerciseResult? last = null;
        bool passed;
        while (true)
        {
            var key = (ReadLine("> ") ?? "q").Trim().ToLowerInvariant();
            if (IsQuit(key))
            {
                SaveDraft(q, File.ReadAllText(file));
                return (Next.Quit, false);
            }
            if (key == "e")
            {
                OpenEditor(file);
                continue;
            }
            if (key == "s")
            {
                passed = false;
                break;
            }

            var code = File.ReadAllText(file);
            last = ExerciseRunner.RunAsync(q, code).GetAwaiter().GetResult();
            PrintRun(last);
            service.LogEvent(StudyEvent.ExerciseRun, last.Status == ExerciseStatus.CompileError
                ? $"{q.Id}: compile error"
                : $"{q.Id}: {last.PassedCount}/{last.TotalCount} passed ({last.Status.ToString().ToLowerInvariant()})");
            if (last.AllPassed)
            {
                passed = true;
                break;
            }
            if (last.Status != ExerciseStatus.CompileError) failedRuns++;
        }
        stopwatch.Stop();

        var response = File.ReadAllText(file);
        _db.DeleteSetting($"draft:{q.Id}");
        AnsiConsole.MarkupLine(passed
            ? failedRuns == 0 ? "[green]✔ All tests pass, first time.[/]" : $"[green]✔ All tests pass[/] [grey](after {failedRuns} failed run(s), so it comes back a little sooner).[/]"
            : "[yellow]A reference solution:[/]");
        if (!passed) AnsiConsole.Write(CodePanel(q.Answer).BorderColor(Color.Green));
        AnsiConsole.MarkupLine($"[grey]{Format(q.Explanation)}[/]");

        var request = new MistakeRequest(q);
        var outcome = FollowUp(q, service, passed, canOverride: false, request, struggled: failedRuns > 0);
        var updated = service.RecordAnswer(item, outcome, response, stopwatch.Elapsed, passed ? ReviewGrade.Correct : ReviewGrade.Incorrect);
        AnsiConsole.MarkupLine($"[grey]Next time: {TimeText.Until(updated.DueAt - service.Now)}.[/]");
        return (Next.Continue, passed);
    }

    private void SaveDraft(Question q, string code) =>
        _db.SetOrDeleteSetting($"draft:{q.Id}", string.IsNullOrWhiteSpace(code) || code.Trim() == (q.Starter ?? "").Trim() ? null : code);

    private static void PrintRun(ExerciseResult result)
    {
        var colour = result.AllPassed ? "green" : "red";
        AnsiConsole.MarkupLine($"[{colour}]{Markup.Escape(result.Summary)}[/]");
        foreach (var e in result.CompileErrors) AnsiConsole.MarkupLine($"  [red]{Markup.Escape(e.ToString())}[/]");
        foreach (var t in result.Tests.Where(t => t.Ran || t.Error is "timed out" or "crashed"))
        {
            var detail = t.Passed ? $"→ {t.Actual}" : t.Actual is not null ? $"expected {t.Expected}, got {t.Actual}" : $"expected {t.Expected}: {t.Error}";
            AnsiConsole.MarkupLine($"  {(t.Passed ? "[green]✔[/]" : "[red]✘[/]")} [aqua]{Markup.Escape(t.Call)}[/] [grey]{Markup.Escape(detail)}[/]");
        }
        // The expected rows only after a real attempt (a query that ran), never for an empty or broken one.
        if (result.Sql is { Actual: { } actual } sql)
        {
            AnsiConsole.Write(SqlGrid(actual, null, "Your result"));
            if (!sql.Passed) AnsiConsole.Write(SqlGrid(sql.Expected, null, "Expected"));
        }
        if (!string.IsNullOrWhiteSpace(result.Output)) AnsiConsole.Write(CodePanel(result.Output.TrimEnd(), "Your code printed"));
    }

    private static void OpenEditor(string file)
    {
        var editor = Environment.GetEnvironmentVariable("QUIZZLER_EDITOR") ?? Environment.GetEnvironmentVariable("EDITOR") ?? "notepad";
        try
        {
            // "code --wait" style values: first word is the program, the rest are arguments.
            var parts = editor.Split(' ', 2);
            var start = new ProcessStartInfo(parts[0]) { UseShellExecute = parts[0].EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) };
            if (parts.Length > 1) foreach (var arg in parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)) start.ArgumentList.Add(arg);
            start.ArgumentList.Add(file);
            AnsiConsole.MarkupLine("[grey]Waiting for the editor to close…[/]");
            Process.Start(start)?.WaitForExit();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AnsiConsole.MarkupLine($"[red]Couldn't start '{Markup.Escape(editor)}': {Markup.Escape(ex.Message)}[/] Edit the file yourself, then press Enter.");
        }
    }

    private static void ShowAnswer(Question q)
    {
        if (q.Type == QuestionType.Concept && !q.Answer.Contains('\n'))
            AnsiConsole.MarkupLine($"  [bold green]{Format(q.Answer)}[/]");
        else
            AnsiConsole.Write(CodePanel(q.Answer).BorderColor(Color.Green));
    }

    private static Table SqlGrid(SqlTable table, IReadOnlyList<bool>? rowMatters, string title)
    {
        var grid = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey).Title($"[grey]{Markup.Escape(title)}[/]");
        foreach (var column in table.Columns) grid.AddColumn($"[bold]{Markup.Escape(column)}[/]");
        if (table.Rows.Count == 0) grid.AddRow(table.Columns.Select((_, i) => i == 0 ? "[grey italic](no rows)[/]" : "").ToArray());
        for (var r = 0; r < table.Rows.Count; r++)
        {
            var style = rowMatters is null ? "" : rowMatters[r] ? "bold" : "grey";
            grid.AddRow(table.Rows[r].Select(value =>
            {
                var cell = value == SqlSandbox.Null ? "[italic]NULL[/]" : Markup.Escape(value);
                return style == "" ? cell : $"[{style}]{cell}[/]";
            }).ToArray());
        }
        if (table.IndexList.Count > 0)
            grid.Caption($"[grey]{Markup.Escape(string.Join("\n", table.IndexList))}[/]");
        return grid;
    }

    private static Panel CodePanel(string code, string? header = null)
    {
        var panel = new Panel(new Text(code)).Border(BoxBorder.Rounded).BorderColor(Color.Grey).Padding(1, 0);
        return header is null ? panel : panel.Header($" {header} ");
    }

    /// <summary>Escapes Spectre markup, highlights `inline code` and renders **bold**.</summary>
    private static string Format(string text) =>
        Bold().Replace(InlineCode().Replace(Markup.Escape(text), "[aqua]$1[/]"), "[bold]$1[/]");

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"\*\*(?=\S)([^*\n]+?)(?<=\S)\*\*")]
    private static partial Regex Bold();

    private static bool IsQuit(string? input) => input?.Trim().ToLowerInvariant() is "q" or "quit";

    private static string? ReadLine(string prompt)
    {
        AnsiConsole.Markup($"[bold]{Markup.Escape(prompt)}[/]");
        return ReadRawLine();
    }

    /// <summary>Console.ReadLine, minus the byte-order mark some shells prepend to piped input.</summary>
    private static string? ReadRawLine() => Console.ReadLine()?.TrimStart('﻿');

    private static string? ReadMultiLine(string prompt)
    {
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(prompt)}[/] [grey](finish with an empty line)[/]");
        var lines = new List<string>();
        while (true)
        {
            var line = ReadRawLine();
            if (line is null) return lines.Count == 0 ? null : string.Join('\n', lines); // end of input
            if (line.Length == 0) return string.Join('\n', lines);
            lines.Add(line);
        }
    }

    private static bool AskYesNo(string question)
    {
        while (true)
        {
            var input = (ReadLine($"{question} (y/n): ") ?? "n").Trim().ToLowerInvariant();
            if (input is "y" or "yes") return true;
            if (input is "n" or "no") return false;
        }
    }
}
