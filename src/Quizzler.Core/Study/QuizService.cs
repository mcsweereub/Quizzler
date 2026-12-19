using Quizzler.Core.Scheduling;

namespace Quizzler.Core.Study;

/// <summary>What the user did with a question, before it's turned into a scheduler rating.</summary>
public enum AnswerOutcome
{
    Wrong,

    /// <summary>Right, but the user says they guessed.</summary>
    Guessed,

    Right,

    /// <summary>Right, and too easy. Pushes the next review further out.</summary>
    Easy,
}

/// <summary>One topic's questions for choosing what to study: due now, never seen, and learned (seen, not due yet).</summary>
public sealed record TopicCounts(string Topic, int Total, int Due, int Unseen, int Learned);

/// <summary>Counts for the tray icon / notifications.</summary>
/// <param name="MoreNew">Unseen questions beyond today's new-question limit (only offered on request, never counted as due).</param>
public sealed record DueSummary(int DueReviews, int NewAvailable, DateTimeOffset? NextDueAt, int MoreNew = 0)
{
    public int Total => DueReviews + NewAvailable;
}

/// <summary>
/// The study loop shared by every front end (terminal quiz now, WPF app later):
/// plan what's due, record answers, report what's coming up.
/// </summary>
public sealed class QuizService(IQuizStore store, ReviewEngine engine, TimeProvider clock)
{
    public QuizService(IQuizStore store) : this(store, new ReviewEngine(new Sm2Scheduler()), TimeProvider.System) { }

    public DateTimeOffset Now => clock.GetLocalNow();

    /// <summary>Recorded with every answer and event: "app", "cli" or "hub" (MyHub module).</summary>
    public string Client { get; init; } = "unknown";

    public IQuizStore Store => store;

    public void LogEvent(string kind, string? detail = null)
    {
        try
        {
            store.LogEvent(kind, detail, Now);
        }
        catch (Exception)
        {
            // Usage events are nice-to-have; never let one break studying.
        }
    }

    /// <param name="moreNew">Go past today's new-question limit by one batch (<see cref="MoreNewBatch"/>).</param>
    public SessionPlan PlanSession(SessionFilter? filter = null, bool moreNew = false)
    {
        var settings = store.GetStudySettings();
        return SessionPlanner.Plan(store.GetActiveQuestions(), store.GetCards(), settings, Now, filter,
            moreNew ? SessionPlanner.MoreNewBatch(settings) : 0, store.GetReadLessonQuestionIds());
    }

    /// <summary>Practice: every question in the filter, as many as wanted. See <see cref="SessionPlanner.PlanPractice"/>.</summary>
    public SessionPlan PlanPractice(SessionFilter? filter = null, Random? shuffle = null) =>
        SessionPlanner.PlanPractice(store.GetActiveQuestions(), store.GetCards(), Now, filter, shuffle);

    /// <summary>
    /// Per topic: how many questions it has in the filter's kinds and answer style, how many are due, unseen and
    /// learned (seen, not due). The filter's own topics are ignored, so every topic can be shown with its counts.
    /// </summary>
    public IReadOnlyList<TopicCounts> CountTopics(SessionFilter? filter = null)
    {
        var f = (filter ?? SessionFilter.Everything) with { Topics = null };
        var now = Now;
        var cards = store.GetCards().ToDictionary(c => c.QuestionId);
        return store.GetActiveQuestions()
            .Where(f.Includes)
            .GroupBy(q => q.Topic)
            .Select(g =>
            {
                int due = 0, unseen = 0, learned = 0;
                foreach (var q in g)
                {
                    if (!cards.TryGetValue(q.Id, out var c))
                    {
                        if (f.AllowsStage(q, CardStage.MultipleChoice, isNew: true)) unseen++;
                    }
                    else if (f.AllowsStage(q, c.Stage, isNew: false))
                    {
                        if (c.DueAt <= now) due++; else learned++;
                    }
                }
                return new TopicCounts(g.Key, due + unseen + learned, due, unseen, learned);
            })
            .Where(t => t.Total > 0)
            .ToList();
    }

    /// <summary>How many new questions "learn more" adds at most.</summary>
    public int MoreNewBatch => SessionPlanner.MoreNewBatch(store.GetStudySettings());

    /// <summary>How many questions each filter would give right now (one database read for all of them).</summary>
    public IReadOnlyList<SessionPlan> PlanSessions(IEnumerable<SessionFilter> filters)
    {
        var questions = store.GetActiveQuestions();
        var cards = store.GetCards();
        var settings = store.GetStudySettings();
        var now = Now;
        var firstNew = store.GetReadLessonQuestionIds();
        return filters.Select(f => SessionPlanner.Plan(questions, cards, settings, now, f, firstNew: firstNew)).ToList();
    }

    public DueSummary GetDueSummary()
    {
        var now = Now;
        var questions = store.GetActiveQuestions();
        var cards = store.GetCards();
        var plan = SessionPlanner.Plan(questions, cards, store.GetStudySettings(), now);
        var activeIds = questions.Select(q => q.Id).ToHashSet();
        var next = cards
            .Where(c => c.DueAt > now && activeIds.Contains(c.QuestionId))
            .Select(c => (DateTimeOffset?)c.DueAt)
            .Min();
        return new DueSummary(plan.DueReviews, plan.NewCards, next, plan.MoreNew);
    }

    public static Rating ToRating(AnswerOutcome outcome) => outcome switch
    {
        AnswerOutcome.Wrong => Rating.Again,
        AnswerOutcome.Guessed => Rating.Hard,
        AnswerOutcome.Right => Rating.Good,
        AnswerOutcome.Easy => Rating.Easy,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };

    /// <summary>
    /// Applies the answer to the card, persists it, and returns the updated card. A question answered before it's due
    /// (practice) keeps its schedule unless the answer was wrong: see <see cref="ReviewEngine.ApplyEarly"/>.
    /// </summary>
    public CardState RecordAnswer(SessionItem item, AnswerOutcome outcome, string? response, TimeSpan elapsed, ReviewGrade? grade = null)
    {
        var now = Now;
        var rating = ToRating(outcome);
        var updated = ReviewEngine.IsEarly(item.Card, item.IsNew, now)
            ? engine.ApplyEarly(item.Card, rating, now)
            : engine.Apply(item.Card, rating, now);
        store.SaveReview(updated, new ReviewLog(item.Question.Id, now, item.Stage, rating, response, elapsed)
        {
            Grade = grade,
            IntervalBeforeDays = item.IsNew ? 0 : item.Card.IntervalDays,
            DueBefore = item.IsNew ? null : item.Card.DueAt,
            IntervalAfterDays = updated.IntervalDays,
            Client = Client,
        });
        return updated;
    }

    public void Flag(string questionId, string? note) => store.FlagQuestion(questionId, note, Now);

    /// <param name="currentHashes">Each question's current content hash, so leeches ignore answers to an older wording.</param>
    public StatsReport GetStats(IReadOnlyDictionary<string, string>? currentHashes = null)
    {
        var now = Now;
        return StatsCalculator.Compute(
            store.GetActiveQuestions(),
            store.GetCards(),
            store.GetReviewsSince(DateTimeOffset.UnixEpoch),
            store.GetEventsSince(now.AddDays(-StatsCalculator.RecentDays)),
            store.GetStudySettings(),
            now,
            clock.LocalTimeZone,
            currentHashes);
    }
}
