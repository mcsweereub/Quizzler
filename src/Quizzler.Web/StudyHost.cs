using Quizzler.Ai;
using Quizzler.CodeRunner;
using Quizzler.Core.Questions;
using Quizzler.Core.Scheduling;
using Quizzler.Core.Study;
using Quizzler.Data;

namespace Quizzler.Web;

/// <summary>
/// The one study session the page drives, kept on the server so a reload (or MyHub reopening the module) picks up
/// exactly where it was: same question, same shuffled options. All the study rules live in Core's
/// <see cref="StudySession"/>; this adds what <c>QuizViewModel</c> adds in the tray app (SQL grids, exercise runs and
/// drafts, outcomes after an answer, flags) and turns it into DTOs.
/// Every call that acts on a question names its id, so a stale page can't answer the wrong one.
/// </summary>
public sealed class StudyHost
{
    /// <summary>Shared with the tray app: the last Today filter chosen in either.</summary>
    public const string SessionFilterKey = "session_filter";

    /// <summary>The last practice choice: a serialised <see cref="SessionFilter"/>, plus ";order=shuffle" when shuffled.</summary>
    public const string PracticeFilterKey = "practice_filter";

    private readonly object _gate = new();
    private readonly QuizDatabase _db;
    private readonly QuizService _service;
    private readonly Random _random;

    private StudySession? _session;
    private string _description = "";
    private bool _shuffle;
    private Lesson? _lesson; // the lesson whose checks or questions the session is
    private AssessState? _assess; // Claude marking the current written answer
    private string? _homeMessage;
    private CompletedDto? _lastCompleted;

    // The current question.
    private SqlRun? _sqlRun;
    private IReadOnlyList<SqlTable>? _exerciseTables;
    private string? _tablesError;
    private int? _chosenIndex;
    private int _failedRuns;
    private ExerciseResult? _lastRun;
    private bool _running;
    private bool _flagged;

    private readonly Func<string?, (IMistakeExplainer? Explainer, string? Via)> _chooseExplainer;

    /// <param name="chooseExplainer">
    /// Picks how to reach Claude given the saved API key (tests pass a fake). Default: the user's Claude Code, else the key.
    /// </param>
    public StudyHost(QuizDatabase db, Random? random = null, Func<string?, (IMistakeExplainer? Explainer, string? Via)>? chooseExplainer = null)
    {
        _chooseExplainer = chooseExplainer ?? (key => Explainers.Choose(key));
        _db = db;
        _service = new QuizService(db) { Client = "hub" };
        _random = random ?? new Random();
    }

    public QuizService Service => _service;

    // ------------------------------------------------------------------ reading

    public StateDto GetState()
    {
        lock (_gate) return State();
    }

    /// <summary>
    /// Counts for choosing what to study, in "daily" or "practice" mode: the session the filter gives, each kind's
    /// count, and every category and topic with its due / unseen / learned counts (in the chosen style and kinds).
    /// </summary>
    public PlanDto Plan(FilterDto filter, string? mode = null)
    {
        var chosen = ToFilter(filter);
        var practice = IsPractice(mode);
        var kinds = QuestionKinds.All;
        var filters = kinds.Select(k => chosen with { Kinds = new HashSet<QuestionKind> { k } }).Prepend(chosen).ToList();
        var plans = practice ? filters.Select(f => _service.PlanPractice(f)).ToList() : _service.PlanSessions(filters);
        var topics = _service.CountTopics(chosen).ToDictionary(t => t.Topic);
        var categories = TopicCatalog.Group(topics.Keys)
            .Select(g => new CategoryDto(g.Category.Key, g.Category.Name, g.Topics
                .Select(t => topics[t])
                .Select(t => new TopicCountDto(t.Topic, TopicCatalog.Name(t.Topic), t.Total, t.Due, t.Unseen, t.Learned))
                .ToList()))
            .ToList();
        return new PlanDto(plans[0].Items.Count, plans[0].DueReviews, plans[0].NewCards, plans[0].Learned,
            kinds.Select((k, i) => new KindCountDto(QuestionKinds.Key(k), QuestionKinds.Label(k), plans[i + 1].Items.Count, QuestionKinds.IsExercise(k))).ToList(),
            categories);
    }

    private static bool IsPractice(string? mode) => mode switch
    {
        null or "" or "daily" => false,
        "practice" => true,
        _ => throw new StudyError(400, $"\"{mode}\" isn't a study mode (daily or practice)."),
    };

    public StatsDto GetStats()
    {
        var r = _service.GetStats(_db.GetQuestionHashes());
        var recent = r.Days.TakeLast(30).ToList();
        return new StatsDto(
            r.CurrentStreak, r.LongestStreak, r.AnsweredToday, r.CorrectToday, r.RecentAccuracy, r.RecentAnswers,
            r.QuestionsTotal, r.Seen, r.Typed, r.Mature,
            r.Forecast.Select(f => new DayCountDto(f.Day.ToString("yyyy-MM-dd"), f.Due, 0)).ToList(),
            recent.Select(d => new DayCountDto(d.Day.ToString("yyyy-MM-dd"), d.Answers, d.Correct)).ToList(),
            r.Topics.Select(t => new TopicDto(t.Topic, t.Questions, t.Seen, t.Mature, t.RecentAccuracy)).ToList(),
            r.Leeches.Take(10).Select(l => new LeechDto(l.Question.Id, l.Question.Prompt, l.Wrong, l.Attempts)).ToList());
    }

    // ------------------------------------------------------------------ session

    /// <param name="filter">Null = everything (due, in daily mode). A filter is remembered for next time: the daily one
    /// is shared with the tray app, the practice one is kept separately.</param>
    /// <param name="moreNew">Daily: add a batch of new questions past today's limit ("learn more"). The filter isn't remembered.</param>
    /// <param name="mode">"daily" (default): spaced repetition. "practice": every question in the filter, as many as wanted.</param>
    /// <param name="shuffle">Practice: random order.</param>
    public StateDto Start(FilterDto? filter, bool moreNew = false, string? mode = null, bool shuffle = false)
    {
        lock (_gate)
        {
            if (_session is { IsFinished: false, Pending: not null })
                throw new StudyError(409, "Finish the current question first.");
            var practice = IsPractice(mode);
            EndCore();
            _lesson = null;

            var chosen = filter is null ? SessionFilter.Everything : ToFilter(filter);
            if (practice)
            {
                _db.SetSetting(PracticeFilterKey, chosen.Serialize() + (shuffle ? ";order=shuffle" : ""));
                var practicePlan = _service.PlanPractice(chosen, shuffle ? _random : null);
                if (practicePlan.IsEmpty)
                {
                    _homeMessage = "There are no questions in that choice. Pick some topics, or allow more question types.";
                    return State();
                }
                _session = new StudySession(_service, practicePlan, _random, chosen);
                _shuffle = shuffle;
                _description = chosen.Topics is { Count: > 0 } ? chosen.Describe() : "All topics";
                _homeMessage = null;
                _lastCompleted = null;
                Advance();
                return State();
            }

            if (filter is not null && !moreNew) _db.SetSetting(SessionFilterKey, chosen.Serialize());

            var plan = _service.PlanSession(chosen, moreNew);
            if (plan.IsEmpty)
            {
                var summary = _service.GetDueSummary();
                _homeMessage = !chosen.IsEverything && summary.Total > 0
                    ? $"Nothing is ready for {chosen.Describe()}, but {summary.Total} other question(s) are."
                    : "Nothing is due right now.";
                return State();
            }

            _session = new StudySession(_service, plan, _random, chosen);
            _description = $"{plan.DueReviews} to review · {plan.NewCards} new" + (chosen.IsEverything ? "" : $" · {chosen.Describe()}");
            _homeMessage = null;
            _lastCompleted = null;
            Advance();
            return State();
        }
    }

    /// <summary>Leaves the session. An answered-but-unconfirmed question still counts (as in the tray app).</summary>
    public StateDto End()
    {
        lock (_gate)
        {
            EndCore();
            return State();
        }
    }

    private void EndCore()
    {
        if (_session is null) return;
        if (_session is { Current: not null, Pending: { State: not AnswerState.NeedsSelfGrade } pending })
            _session.Complete(DefaultOutcome(_session.Current, pending));
        _session.End();
        _session = null;
        _lastCompleted = null;
        ResetQuestion();
    }

    // ------------------------------------------------------------------ answering

    public StateDto Choose(string questionId, int index)
    {
        lock (_gate)
        {
            var session = RequireQuestion(questionId);
            if (session.Choices is null) throw new StudyError(400, "This question isn't multiple choice.");
            if (index < 0 || index >= session.Choices.Options.Count) throw new StudyError(400, "There's no such option.");
            session.SubmitChoice(index);
            _chosenIndex = index;
            return State();
        }
    }

    // ------------------------------------------------------------------ written answers (scenarios), marked by Claude

    /// <summary>Claude marking one written answer. Runs in the background; the page polls /api/state meanwhile.</summary>
    public sealed class AssessState(string questionId, string answer, string? via)
    {
        public string QuestionId { get; } = questionId;
        public string Answer { get; } = answer;
        public string? Via { get; } = via;
        public bool Running { get; set; } = true;
        public Assessment? Result { get; set; }
        public string? Error { get; set; }
        public CancellationTokenSource Cancel { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
    }

    /// <summary>The marking in progress or just finished (tests wait on its Task).</summary>
    public AssessState? Assessment { get { lock (_gate) return _assess; } }

    public const int MinWrittenWords = 5;

    public StateDto SubmitWritten(string questionId, string text)
    {
        lock (_gate)
        {
            var session = RequireQuestion(questionId);
            if (!session.Current!.Question.IsScenario) throw new StudyError(400, "This question isn't a written one.");
            var words = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (words < MinWrittenWords) throw new StudyError(400, $"Write at least a sentence or two ({MinWrittenWords}+ words).");
            session.SubmitWritten(text!.Trim());
            StartAssessCore(session.Current, text.Trim());
            return State();
        }
    }

    /// <summary>Asks Claude to mark the pending written answer again (after an error).</summary>
    public StateDto RetryAssessment(string questionId)
    {
        lock (_gate)
        {
            var (_, item, pending) = RequirePending(questionId);
            if (!item.Question.IsScenario) throw new StudyError(400, "This question isn't a written one.");
            if (_assess is { Running: true }) throw new StudyError(409, "Claude is still marking it.");
            StartAssessCore(item, pending.Response);
            return State();
        }
    }

    private void StartAssessCore(SessionItem item, string answer)
    {
        _assess?.Cancel.Cancel();
        _assess = null;
        var (claude, via) = _chooseExplainer(Keys().GetKey());
        if (claude is null) return; // self-graded against the key points

        var state = new AssessState(item.Question.Id, answer, via);
        _assess = state;
        state.Task = Task.Run(async () =>
        {
            try
            {
                var result = await AnswerAssessor.AssessAsync(claude, item.Question, answer, state.Cancel.Token);
                lock (_gate)
                {
                    state.Running = false;
                    state.Result = result;
                    if (_assess != state) return;
                    if (_session is { Current: var current, Pending: not null } s && current == item) s.Assess(result.Verdict != Verdict.Wrong);
                    _service.LogEvent(StudyEvent.AnswerAssessed,
                        $"{item.Question.Id}: {Ai.Assessment.Key(result.Verdict)} {result.CoveredCount}/{result.Covered.Count}");
                }
            }
            catch (OperationCanceledException)
            {
                lock (_gate) state.Running = false;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    state.Running = false;
                    state.Error = ex is ExplainException ? ex.Message : $"Couldn't get Claude's marking: {ex.Message}";
                    if (_assess == state) _service.LogEvent(StudyEvent.AnswerAssessed, $"{item.Question.Id} failed: {state.Error}");
                }
            }
        });
    }

    public StateDto SubmitTyped(string questionId, string text)
    {
        lock (_gate)
        {
            var session = RequireQuestion(questionId);
            if (session.Current!.Question.IsWritten || session.Current.Stage != CardStage.Typed)
                throw new StudyError(400, "This question isn't typed.");
            if (string.IsNullOrWhiteSpace(text)) throw new StudyError(400, "Type an answer first.");
            session.SubmitTyped(text.TrimEnd());
            return State();
        }
    }

    public async Task<StateDto> RunExerciseAsync(string questionId, string code)
    {
        SessionItem item;
        lock (_gate)
        {
            var session = RequireQuestion(questionId);
            item = session.Current!;
            if (!item.Question.IsExercise) throw new StudyError(400, "This question isn't a coding exercise.");
            if (_running) throw new StudyError(409, "Already running.");
            var isSql = item.Question.Language == ExerciseLanguage.Sql;
            if (string.IsNullOrWhiteSpace(code) || isSql && code.Trim() == (item.Question.Starter ?? "").Trim())
                throw new StudyError(400, isSql ? "Write a query first." : "Write some code first.");
            SaveDraftCore(item.Question, code);
            _running = true;
        }

        ExerciseResult result;
        try
        {
            result = await ExerciseRunner.RunAsync(item.Question, code);
        }
        catch (Exception ex)
        {
            lock (_gate) _running = false;
            throw new StudyError(500, $"Couldn't run the code: {ex.Message}");
        }

        lock (_gate)
        {
            _running = false;
            if (_session?.Current != item || _session.Pending is not null) return State(); // moved on while it ran

            _lastRun = result;
            _service.LogEvent(StudyEvent.ExerciseRun, result.Status == ExerciseStatus.CompileError
                ? $"{item.Question.Id}: compile error"
                : $"{item.Question.Id}: {result.PassedCount}/{result.TotalCount} passed ({result.Status.ToString().ToLowerInvariant()})");

            if (result.AllPassed)
            {
                DeleteDraft(item.Question);
                _session.SubmitExercise(code, passed: true);
            }
            else if (result.Status != ExerciseStatus.CompileError)
            {
                _failedRuns++; // typos that don't compile aren't held against you
            }
            return State();
        }
    }

    public StateDto GiveUp(string questionId, string code)
    {
        lock (_gate)
        {
            var session = RequireQuestion(questionId);
            if (!session.Current!.Question.IsExercise) throw new StudyError(400, "This question isn't a coding exercise.");
            if (_running) throw new StudyError(409, "Wait for the run to finish.");
            DeleteDraft(session.Current.Question);
            session.SubmitExercise(code, passed: false);
            return State();
        }
    }

    /// <summary>Keeps unsubmitted code (shared with the tray app and the CLI), so closing the module loses nothing.</summary>
    public void SaveDraft(string questionId, string code)
    {
        lock (_gate)
        {
            var session = RequireQuestion(questionId);
            if (!session.Current!.Question.IsExercise) throw new StudyError(400, "This question isn't a coding exercise.");
            SaveDraftCore(session.Current.Question, code);
        }
    }

    /// <param name="outcome">
    /// "next" (the default: right, wrong, or "struggled" for an exercise passed after failed runs), "guessed", "easy",
    /// "override" (a typed answer the grader rejected was actually right), or "right"/"wrong" for a self-graded answer.
    /// </param>
    public StateDto Complete(string questionId, string outcome)
    {
        lock (_gate)
        {
            var (session, item, pending) = RequirePending(questionId);
            if (item.Question.IsScenario && _assess is { Running: true } && outcome == "next")
                throw new StudyError(409, "Claude is still marking it. Wait, or choose right / partly / wrong yourself.");
            var value = outcome switch
            {
                // Written answers: the user always has the last word (Claude's verdict is the suggestion).
                "right" when item.Question.IsScenario => AnswerOutcome.Right,
                "partly" when item.Question.IsScenario => AnswerOutcome.Guessed,
                "wrong" when item.Question.IsScenario => AnswerOutcome.Wrong,
                "next" when item.Question.IsScenario && _assess?.Result is { } marked => marked.Verdict switch
                {
                    Verdict.Right => AnswerOutcome.Right,
                    Verdict.Partly => AnswerOutcome.Guessed,
                    _ => AnswerOutcome.Wrong,
                },
                "next" when pending.State == AnswerState.NeedsSelfGrade => throw new StudyError(400, "Say whether you got it right."),
                "next" => DefaultOutcome(item, pending),
                "guessed" when pending.State == AnswerState.Correct => AnswerOutcome.Guessed,
                "easy" when pending.State == AnswerState.Correct => AnswerOutcome.Easy,
                "override" when pending.CanOverride => AnswerOutcome.Right,
                "right" when pending.State == AnswerState.NeedsSelfGrade => AnswerOutcome.Right,
                "wrong" when pending.State == AnswerState.NeedsSelfGrade => AnswerOutcome.Wrong,
                _ => throw new StudyError(400, $"\"{outcome}\" isn't possible for this answer."),
            };

            var early = ReviewEngine.IsEarly(item.Card, item.IsNew, _service.Now);
            var card = session.Complete(value);
            _lastCompleted = new CompletedDto(item.Question.Id, value != AnswerOutcome.Wrong,
                TimeText.Until(card.DueAt - _service.Now), card.Stage == CardStage.Typed ? "typed" : "multiple choice",
                Early: early && value != AnswerOutcome.Wrong, Requeued: session.LastRequeued);
            Advance();
            return State();
        }
    }

    public StateDto Flag(string questionId, string? note)
    {
        lock (_gate)
        {
            RequireCurrent(questionId);
            _service.Flag(questionId, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
            _flagged = true;
            return State();
        }
    }

    // ------------------------------------------------------------------ Claude's explanation thread

    /// <summary>One reply in the current question's thread. Finished replies are saved, so the question never needs asking again.</summary>
    public sealed class ExplainTurnState(ExplainKind kind, string? via)
    {
        public ExplainKind Kind { get; } = kind;
        public string? Via { get; } = via;
        public System.Text.StringBuilder Text { get; } = new();
        public string? Error { get; set; }
        public bool Running { get; set; } = true;

        /// <summary>Loaded from the database: written on an earlier visit to this question.</summary>
        public bool Saved { get; init; }

        /// <summary>Cancelled when the question changes, so Claude stops writing about a question that's gone.</summary>
        public CancellationTokenSource Cancel { get; } = new();
    }

    private readonly List<ExplainTurnState> _thread = [];
    private string? _threadFor;

    /// <summary>The current question's thread, loaded from its saved explanations the first time it's needed.</summary>
    private List<ExplainTurnState> Thread(string questionId)
    {
        if (_threadFor == questionId) return _thread;
        foreach (var t in _thread) t.Cancel.Cancel();
        _thread.Clear();
        foreach (var saved in _db.GetExplanations(questionId))
        {
            var turn = new ExplainTurnState(ParseKind(saved.Kind), saved.Via) { Running = false, Saved = true };
            turn.Text.Append(saved.Text);
            _thread.Add(turn);
        }
        _threadFor = questionId;
        return _thread;
    }

    /// <summary>
    /// Starts the next reply in the thread: the first explanation, or a follow-up ("more-examples", "deeper", "both")
    /// once there's an answer to follow up on. The caller streams it with the returned explainer, feeding chunks to
    /// <see cref="AppendExplain"/> and ending with <see cref="FinishExplain"/>.
    /// </summary>
    public (MistakeRequest Request, IMistakeExplainer Explainer, ExplainTurnState Turn) PrepareExplain(string questionId, string? kind = null)
    {
        lock (_gate)
        {
            var (_, item, _) = RequirePending(questionId);
            var explainKind = ParseKind(kind);
            var thread = Thread(questionId);
            if (thread.Any(t => t.Running)) throw new StudyError(409, "Claude is still writing the last answer.");

            thread.RemoveAll(t => t.Error is not null); // a failed reply can just be asked again
            var done = thread.Where(t => t.Text.Length > 0).ToList();
            if (explainKind == ExplainKind.First && done.Count > 0)
                throw new StudyError(409, "Claude has already explained this one: ask for more examples or a deeper explanation.");
            if (explainKind != ExplainKind.First && done.Count == 0)
                throw new StudyError(400, "Ask for the explanation first.");
            if (done.Count >= MistakePrompt.MaxTurns)
                throw new StudyError(400, "That's as far as this thread goes.");

            var (explainer, via) = _chooseExplainer(Keys().GetKey());
            if (explainer is null) throw new StudyError(400, Explainers.NotAvailable);

            var q = item.Question;
            var request = new MistakeRequest(q, explainKind, done.Select(t => new ExplainTurn(t.Kind, t.Text.ToString())).ToList());
            var turn = new ExplainTurnState(explainKind, via);
            thread.Add(turn);
            _service.LogEvent(StudyEvent.ExplanationRequested, $"{q.Id} ({KindKey(explainKind)}, {via})");
            return (request, explainer, turn);
        }
    }

    public void AppendExplain(ExplainTurnState turn, string chunk)
    {
        lock (_gate) turn.Text.Append(chunk);
    }

    /// <param name="error">Null when it finished (the reply is saved), else what went wrong (shown with the turn, which can be asked again).</param>
    public void FinishExplain(string questionId, ExplainTurnState turn, string? error)
    {
        lock (_gate)
        {
            turn.Running = false;
            if (error is null && turn.Text.Length > 0)
            {
                _db.SaveExplanation(questionId, KindKey(turn.Kind), turn.Text.ToString().Trim(), turn.Via, DateTimeOffset.Now);
                return;
            }
            turn.Error = error ?? "Claude returned an empty answer. Try again.";
            _service.LogEvent(StudyEvent.ExplanationRequested, $"{questionId} failed: {turn.Error}");
        }
    }

    /// <summary>Deletes the question's saved explanations, so the next ask writes them again.</summary>
    public StateDto ForgetExplanations(string questionId)
    {
        lock (_gate)
        {
            RequirePending(questionId);
            var thread = Thread(questionId);
            if (thread.Any(t => t.Running)) throw new StudyError(409, "Claude is still writing.");
            _db.DeleteExplanations(questionId);
            thread.Clear();
            _service.LogEvent(StudyEvent.ExplanationRequested, $"{questionId} forgotten");
        }
        return GetState();
    }

    private static ExplainKind ParseKind(string? kind) => kind switch
    {
        null or "" or "first" => ExplainKind.First,
        "more-examples" => ExplainKind.MoreExamples,
        "deeper" => ExplainKind.Deeper,
        "both" => ExplainKind.Both,
        _ => throw new StudyError(400, $"\"{kind}\" isn't a kind of explanation."),
    };

    private static string KindKey(ExplainKind kind) => kind switch
    {
        ExplainKind.MoreExamples => "more-examples",
        ExplainKind.Deeper => "deeper",
        ExplainKind.Both => "both",
        _ => "first",
    };

    private ExplainDto Explain(string questionId)
    {
        var (_, via) = _chooseExplainer(Keys().GetKey());
        var thread = Thread(questionId);
        var turns = thread.Select(t => new ExplainTurnDto(KindKey(t.Kind), t.Text.ToString(), t.Error, t.Running, t.Saved, t.Via)).ToList();
        var done = thread.Count(t => t.Error is null && !t.Running && t.Text.Length > 0);
        var running = thread.Any(t => t.Running);
        return new ExplainDto(via, turns,
            CanAsk: via is not null && !running && done == 0,
            CanFollowUp: via is not null && !running && done > 0 && done < MistakePrompt.MaxTurns);
    }

    // ------------------------------------------------------------------ running demos from the explanation

    private readonly SemaphoreSlim _demoGate = new(1, 1);

    /// <summary>
    /// Runs a code block from Claude's explanation for the current question: C# in the sandbox process, SQL in a fresh
    /// in-memory database. One at a time.
    /// </summary>
    public async Task<DemoDto> RunDemoAsync(string questionId, string language, string code)
    {
        lock (_gate) RequireCurrent(questionId);
        if (string.IsNullOrWhiteSpace(code)) throw new StudyError(400, "There's no code to run.");
        if (code.Length > DemoRunner.MaxCodeLength) throw new StudyError(400, "That's too much code to run.");
        if (language is not ("csharp" or "sql")) throw new StudyError(400, "Only C# and SQL demos can be run.");
        if (!await _demoGate.WaitAsync(0)) throw new StudyError(409, "Another demo is still running.");
        try
        {
            DemoDto result;
            if (language == "sql")
            {
                var run = await Task.Run(() => SqlSandbox.RunScript(code));
                result = new DemoDto(run.Error is null, null, [], run.Error,
                    run.Tables.Select(t => SqlTableDto.From(t)).ToList(), run.Results.Select(t => SqlTableDto.From(t)).ToList());
            }
            else
            {
                var run = await DemoRunner.RunCSharpAsync(code);
                result = new DemoDto(run.Succeeded, run.Output, run.Errors, run.Error, [], []);
            }
            _service.LogEvent(StudyEvent.DemoRun, $"{questionId}: {language} {(result.Ok ? "ok" : "error")}");
            return result;
        }
        finally
        {
            _demoGate.Release();
        }
    }

    // ------------------------------------------------------------------ internals

    /// <summary>Wrong if wrong; "struggled" (Hard) for an exercise passed after failed runs; otherwise right.</summary>
    private AnswerOutcome DefaultOutcome(SessionItem item, PendingAnswer pending) => pending.State switch
    {
        AnswerState.Incorrect => AnswerOutcome.Wrong,
        AnswerState.Correct when item.Question.IsExercise && _failedRuns > 0 => AnswerOutcome.Guessed,
        _ => AnswerOutcome.Right,
    };

    private void Advance()
    {
        ResetQuestion();
        if (_session is null || !_session.MoveNext()) return;

        var q = _session.Current!.Question;
        try
        {
            if (q.Type == QuestionType.PredictResult)
                _sqlRun = SqlSandbox.Run(q, analyseRows: true);
            else if (q is { IsExercise: true, Language: ExerciseLanguage.Sql })
                _exerciseTables = SqlSandbox.Run(q.Setup ?? "", q.Answer).Tables;
        }
        catch (SqlRunException ex)
        {
            _tablesError = ex.Message;
        }
        if (q is { IsExercise: true, Language: not ExerciseLanguage.Sql })
            _ = ExerciseRunner.WarmUpAsync(); // so the first run isn't slowed by the compiler starting up
    }

    private void ResetQuestion()
    {
        _sqlRun = null;
        _exerciseTables = null;
        _tablesError = null;
        _chosenIndex = null;
        _failedRuns = 0;
        _lastRun = null;
        _running = false;
        _flagged = false;
        _assess?.Cancel.Cancel();
        _assess = null;
        foreach (var t in _thread) t.Cancel.Cancel(); // stop Claude writing about the old question
        _thread.Clear();
        _threadFor = null;
    }

    private StudySession RequireCurrent(string questionId)
    {
        if (_session?.Current is not { } item) throw new StudyError(409, "There's no question open. Reload the page.");
        if (item.Question.Id != questionId) throw new StudyError(409, "That question isn't the current one any more. Reload the page.");
        return _session;
    }

    private StudySession RequireQuestion(string questionId)
    {
        var session = RequireCurrent(questionId);
        if (session.Pending is not null) throw new StudyError(409, "That question is already answered.");
        return session;
    }

    private (StudySession Session, SessionItem Item, PendingAnswer Pending) RequirePending(string questionId)
    {
        var session = RequireCurrent(questionId);
        return session.Pending is { } pending
            ? (session, session.Current!, pending)
            : throw new StudyError(409, "Answer the question first.");
    }

    private ApiKeyStore Keys() => new(_db.GetSetting, _db.SetOrDeleteSetting);

    private static string DraftKey(string questionId) => $"draft:{questionId}";

    private string? LoadDraft(Question q) => _db.GetSetting(DraftKey(q.Id));

    private void SaveDraftCore(Question q, string code) =>
        _db.SetOrDeleteSetting(DraftKey(q.Id), string.IsNullOrWhiteSpace(code) || code.Trim() == (q.Starter ?? "").Trim() ? null : code);

    private void DeleteDraft(Question q) => _db.SetOrDeleteSetting(DraftKey(q.Id), null);

    private static SessionFilter ToFilter(FilterDto dto) => new()
    {
        Style = SessionFilter.ParseStyle(dto.Style ?? "") ?? AnswerStyle.Mixed,
        Kinds = dto.Kinds is { Count: > 0 } ? SessionFilter.ParseKinds(string.Join(',', dto.Kinds)) : null,
        Topics = dto.Topics is { Count: > 0 } ? SessionFilter.ParseTopics(string.Join(',', dto.Topics)) : null,
    };

    private static FilterDto ToDto(SessionFilter f) => new(
        f.Style switch { AnswerStyle.MultipleChoiceOnly => "mc", AnswerStyle.TypedOnly => "typed", _ => "mixed" },
        f.Kinds is null ? [] : f.Kinds.Order().Select(QuestionKinds.Key).ToList(),
        f.Topics is null ? [] : f.Topics.Order(StringComparer.Ordinal).ToList());

    private StateDto State()
    {
        if (_session is null) return new StateDto("home", Home(), null, null, null, null, null);

        var practice = _session.Mode == SessionMode.Practice;
        var modeName = _lesson is not null ? "lesson" : practice ? "practice" : "daily";
        var progress = new SessionDto(_session.Position, _session.Total, _session.Answered, _session.CorrectCount, _description,
            modeName, _session.Remaining);
        if (_session.IsFinished || _session.Current is null)
        {
            var next = _service.GetDueSummary().NextDueAt is { } at ? TimeText.Until(at - _service.Now) : null;
            return new StateDto("finished", null, progress, null, null, _lastCompleted,
                new FinishedDto(_session.Answered, _session.CorrectCount, next, practice ? null : LearnMore(_session.Filter),
                    modeName, practice && _lesson is null ? ToDto(_session.Filter) : null, _shuffle,
                    _lesson is null ? null : new LessonRefDto(_lesson.Id, _lesson.Title, true)));
        }

        var item = _session.Current;
        var feedback = _session.Pending is { } pending ? Feedback(item, pending) : null;
        return new StateDto(feedback is null ? "question" : "feedback", null, progress, Question(item), feedback, _lastCompleted, null);
    }

    private HomeDto Home()
    {
        var summary = _service.GetDueSummary();
        var next = summary.NextDueAt is { } at ? TimeText.Until(at - _service.Now) : null;
        var saved = SessionFilter.Parse(_db.GetSetting(SessionFilterKey));
        var practiceText = _db.GetSetting(PracticeFilterKey);
        var practice = SessionFilter.Parse(practiceText);
        var shuffle = practiceText?.Split(';').Any(p => p.Trim() == "order=shuffle") == true;
        return new HomeDto(_db.GetActiveQuestions().Count > 0, summary.DueReviews, summary.NewAvailable, next, ToDto(saved), _homeMessage,
            LearnMore(SessionFilter.Everything, summary.MoreNew), ToDto(practice), shuffle);
    }

    /// <summary>
    /// "Learn N more new" past today's limit (as in the tray app): in the given filter's kinds if any unseen are left,
    /// else in any kind. Null when every question has been seen.
    /// </summary>
    private LearnMoreDto? LearnMore(SessionFilter filter, int? everythingMore = null)
    {
        var more = filter.IsEverything ? everythingMore ?? _service.GetDueSummary().MoreNew : _service.PlanSession(filter).MoreNew;
        if (more == 0 && !filter.IsEverything)
        {
            filter = SessionFilter.Everything;
            more = everythingMore ?? _service.GetDueSummary().MoreNew;
        }
        return more == 0 ? null
            : new LearnMoreDto(Math.Min(more, _service.MoreNewBatch), ToDto(filter), filter.IsEverything ? null : filter.Describe());
    }

    private QuestionDto Question(SessionItem item)
    {
        var q = item.Question;
        var mode = q.IsExercise ? "exercise" : q.IsScenario ? "written" : item.Stage == CardStage.MultipleChoice ? "choice" : "typed";
        var kind = QuestionKinds.Of(q);

        IReadOnlyList<SqlTableDto>? tables =
            _sqlRun is not null ? _sqlRun.Tables.Select(t => SqlTableDto.From(t)).ToList()
            : _exerciseTables?.Select(t => SqlTableDto.From(t)).ToList();

        var options = _session!.Choices?.Options;

        TypedDto? typed = null;
        if (mode == "typed")
        {
            var isRowCount = q is { Type: QuestionType.PredictResult, EffectiveExpect: ResultExpectation.RowCount };
            var isPlan = q is { Type: QuestionType.PredictResult, EffectiveExpect: ResultExpectation.TableAccess };
            var hint = q.Type switch
            {
                _ when isRowCount => "How many rows does it return?",
                _ when isPlan => "How is the table read? (Full table scan, Full index scan, Covering index scan, Index seek, Covering index seek, Primary key seek)",
                QuestionType.PredictOutput => "Type the exact output.",
                QuestionType.PredictResult => "Type the result rows: one per line, values separated by commas, NULL for nulls.",
                _ when q.EffectiveRecall == RecallGrading.Self => "Write your answer, then compare it with the real one.",
                _ => "Your answer",
            };
            var multiLine = !isRowCount && !isPlan && (q.Type != QuestionType.Concept || q.EffectiveRecall == RecallGrading.Self);
            typed = new TypedDto(multiLine, hint);
        }

        ExerciseDto? exercise = null;
        if (q.IsExercise)
        {
            var starter = q.Starter ?? "";
            exercise = new ExerciseDto(
                q.Language == ExerciseLanguage.Sql ? "sql" : "csharp",
                LoadDraft(q) ?? starter,
                starter,
                q.Helpers,
                q.Tests.Select(t => new TestDto(t.Call, t.Expect)).ToList(),
                _lastRun is null ? null : RunDto.From(_lastRun),
                _failedRuns,
                _running);
        }

        return new QuestionDto(
            q.Id, q.Topic, q.Difficulty, QuestionKinds.Key(kind), QuestionKinds.Label(kind), item.IsNew, mode,
            q.Prompt, string.IsNullOrWhiteSpace(q.Code) ? null : q.Code,
            q.Type == QuestionType.PredictResult ? "sql" : "csharp",
            tables, _tablesError,
            options, options is not null && (q.Type == QuestionType.PickTheCode || options.Any(o => o.Contains('\n'))),
            typed, exercise, TopicCatalog.Name(q.Topic),
            q.IsScenario ? new ScenarioDto(q.Passage ?? "", q.Rubric.Count, _chooseExplainer(Keys().GetKey()).Explainer is not null) : null,
            LessonOf(q.Id));
    }

    private LessonRefDto? LessonOf(string questionId)
    {
        if (_lesson is not null) return null; // already in it
        var lesson = _db.GetLessons().FirstOrDefault(l => l.Questions.Contains(questionId) || l.Checks.Contains(questionId));
        if (lesson is null) return null;
        var read = _db.GetLessonProgress().TryGetValue(lesson.Id, out var p) && p.ReadAt is not null;
        return new LessonRefDto(lesson.Id, lesson.Title, read);
    }

    private FeedbackDto Feedback(SessionItem item, PendingAnswer pending)
    {
        var q = item.Question;
        SqlFeedbackDto? sql = null;
        if (_sqlRun is { } run)
        {
            sql = q.EffectiveExpect == ResultExpectation.TableAccess
                ? new SqlFeedbackDto(null, run.Tables.Select(t => SqlTableDto.From(t)).ToList(),
                    run.Plan.Select(s => new string(' ', s.Depth * 3) + s.Detail).ToList())
                : new SqlFeedbackDto(SqlTableDto.From(run.Result, name: run.Result.Rows.Count == 1 ? "Result · 1 row" : $"Result · {run.Result.Rows.Count} rows"),
                    run.Tables.Select((t, i) => SqlTableDto.From(t, run.RowMatters?[i])).ToList(), null);
        }

        var correct = pending.State == AnswerState.Correct;
        return new FeedbackDto(
            pending.State switch { AnswerState.Correct => "correct", AnswerState.Incorrect => "incorrect", _ => "self-grade" },
            pending.Response,
            _chosenIndex,
            _session!.Choices?.CorrectIndex,
            pending.CanOverride,
            correct && !q.IsExercise,
            correct,
            q.Answer,
            q.Answer.Contains('\n') || q.Type is QuestionType.PredictOutput or QuestionType.PickTheCode or QuestionType.WriteCode,
            q.Explanation,
            sql,
            correct && q.IsExercise && _failedRuns > 0,
            _failedRuns,
            Explain(q.Id),
            _flagged,
            q.IsScenario && _assess is { } a && a.QuestionId == q.Id
                ? new AssessmentDto(a.Running, a.Result is { } r ? Ai.Assessment.Key(r.Verdict) : null, a.Result?.Feedback, a.Result?.Covered, a.Error, a.Via)
                : null,
            q.IsScenario ? q.Rubric : null);
    }

    // ------------------------------------------------------------------ lessons

    public LessonsDto Lessons()
    {
        lock (_gate)
        {
            var lessons = _db.GetLessons();
            var progress = _db.GetLessonProgress();
            var seen = _db.GetCards().Select(c => c.QuestionId).ToHashSet();
            var active = _db.GetActiveQuestions().Select(q => q.Id).ToHashSet();
            var byTopic = lessons.GroupBy(l => l.Topic).ToDictionary(g => g.Key, g => g.ToList());
            return new LessonsDto(TopicCatalog.Group(byTopic.Keys).Select(g => new LessonCategoryDto(g.Category.Key, g.Category.Name,
                g.Topics.Select(t => new LessonTopicDto(t, TopicCatalog.Name(t), byTopic[t].Select(l =>
                {
                    progress.TryGetValue(l.Id, out var p);
                    var questions = l.Questions.Where(active.Contains).ToList();
                    return new LessonSummaryDto(l.Id, l.Title, l.Summary, l.Minutes, p?.OpenedAt is not null, p?.ReadAt is not null,
                        l.Checks.Count, l.Checks.Count(seen.Contains), questions.Count, questions.Count(seen.Contains));
                }).ToList())).ToList())).ToList());
        }
    }

    public LessonDto Lesson(string id)
    {
        lock (_gate)
        {
            var l = _db.GetLesson(id) ?? throw new StudyError(404, "There's no such lesson.");
            var progress = _db.GetLessonProgress();
            if (!progress.ContainsKey(id))
            {
                _db.MarkLesson(id, read: false, _service.Now);
                _service.LogEvent(StudyEvent.LessonOpened, id);
            }
            var seen = _db.GetCards().Select(c => c.QuestionId).ToHashSet();
            var questions = _db.GetActiveQuestions().ToDictionary(q => q.Id);
            var lessonQuestions = l.Questions.Where(questions.ContainsKey).ToList();
            return new LessonDto(l.Id, l.Topic, TopicCatalog.Name(l.Topic), l.Title, l.Summary, l.Minutes, l.Sections, l.Diagram,
                l.Checks.Where(questions.ContainsKey).Select(c => new LessonCheckDto(c, questions[c].Prompt, seen.Contains(c))).ToList(),
                lessonQuestions.Count, lessonQuestions.Count(seen.Contains),
                progress.TryGetValue(id, out var p) && p.ReadAt is not null,
                _chooseExplainer(Keys().GetKey()).Explainer is not null);
        }
    }

    /// <summary>
    /// "check": the lesson's written questions (and the lesson counts as read, so its quiz questions come first among new
    /// ones from now on). "quiz": its quiz questions straight away. Both are practice-style sessions (no daily limit) that
    /// record real reviews, and neither replaces the saved practice choice.
    /// </summary>
    public StateDto StartLesson(string lessonId, string part)
    {
        lock (_gate)
        {
            if (_session is { IsFinished: false, Pending: not null })
                throw new StudyError(409, "Finish the current question first.");
            var lesson = _db.GetLesson(lessonId) ?? throw new StudyError(404, "There's no such lesson.");
            var ids = part switch
            {
                "check" => lesson.Checks,
                "quiz" => lesson.Questions,
                _ => throw new StudyError(400, "part must be \"check\" or \"quiz\"."),
            };
            EndCore();

            if (part == "check" || !_db.GetLessonProgress().TryGetValue(lessonId, out var p) || p.ReadAt is null)
            {
                _db.MarkLesson(lessonId, read: true, _service.Now);
                _service.LogEvent(StudyEvent.LessonRead, lessonId);
            }

            var filter = new SessionFilter { QuestionIds = ids.ToHashSet() };
            var plan = _service.PlanPractice(filter);
            if (plan.IsEmpty) throw new StudyError(400, "This lesson has no questions to answer yet.");
            // Keep the lesson's order (checks as authored; quiz questions as the planner orders them).
            if (part == "check")
                plan = plan with { Items = plan.Items.OrderBy(i => ids.ToList().IndexOf(i.Question.Id)).ToList() };
            _session = new StudySession(_service, plan, _random, filter);
            _lesson = lesson;
            _shuffle = false;
            _description = (part == "check" ? "Check: " : "Quiz: ") + lesson.Title;
            _homeMessage = null;
            _lastCompleted = null;
            Advance();
            return State();
        }
    }
}
