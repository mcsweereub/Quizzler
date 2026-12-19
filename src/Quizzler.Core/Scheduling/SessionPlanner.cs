using Quizzler.Core.Questions;

namespace Quizzler.Core.Scheduling;

public sealed record StudySettings
{
    /// <summary>Maximum brand-new questions introduced per study day.</summary>
    public int NewPerDay { get; init; } = 10;

    /// <summary>Local hour at which a new study day starts (so a late-night session counts as "today").</summary>
    public int DayRolloverHour { get; init; } = 4;
}

public sealed record SessionItem(Question Question, CardState Card, bool IsNew)
{
    public CardStage Stage => Card.Stage;
}

/// <summary>What a session is for.</summary>
public enum SessionMode
{
    /// <summary>Everyday spaced repetition: what's due, plus today's new questions.</summary>
    Daily,

    /// <summary>
    /// As many questions as the user wants from the chosen topics, due or not, with no new-question limit. Answering
    /// before a question is due never pushes its schedule out (see <see cref="ReviewEngine.ApplyEarly"/>), and missed
    /// questions come back later in the session.
    /// </summary>
    Practice,
}

/// <param name="MoreNew">Unseen questions (matching the filter) left out because of the new-per-day limit: what
/// "learn more new questions" can add.</param>
/// <param name="Learned">Practice only: questions included that are already learned and not yet due.</param>
public sealed record SessionPlan(IReadOnlyList<SessionItem> Items, int DueReviews, int NewCards, int MoreNew = 0, int Learned = 0)
{
    public SessionMode Mode { get; init; } = SessionMode.Daily;

    public bool IsEmpty => Items.Count == 0;
}

/// <summary>
/// Decides what to ask right now: every due review, plus new questions up to today's limit. The limit only paces
/// studying: <c>extraNew</c> goes past it (the "learn more new questions" button), as often as the user wants.
/// </summary>
public static class SessionPlanner
{
    /// <param name="filter">Limits the session to some kinds of question / one answer style. The new-per-day allowance
    /// is shared: new questions introduced in any session count against it.</param>
    /// <param name="firstNew">New questions to introduce before any others: those of lessons the user has read.</param>
    public static SessionPlan Plan(
        IReadOnlyCollection<Question> questions,
        IReadOnlyCollection<CardState> cards,
        StudySettings settings,
        DateTimeOffset now,
        SessionFilter? filter = null,
        int extraNew = 0,
        IReadOnlySet<string>? firstNew = null)
    {
        filter ??= SessionFilter.Everything;
        var questionsById = questions.ToDictionary(q => q.Id);
        var dayStart = StartOfStudyDay(now, settings.DayRolloverHour);

        // Cards whose question has since been removed from content are ignored.
        var due = cards
            .Where(c => c.DueAt <= now && questionsById.TryGetValue(c.QuestionId, out var q)
                        && filter.Includes(q) && filter.AllowsStage(q, c.Stage, isNew: false))
            .OrderBy(c => c.DueAt)
            .Select(c => new SessionItem(questionsById[c.QuestionId], c, IsNew: false))
            .ToList();

        var introducedToday = cards.Count(c => c.FirstReviewedAt >= dayStart);
        var newAllowance = Math.Max(0, settings.NewPerDay - introducedToday) + Math.Max(0, extraNew);

        var seen = cards.Select(c => c.QuestionId).ToHashSet();
        var unseen = questions
            .Where(q => !seen.Contains(q.Id) && filter.Includes(q) && filter.AllowsStage(q, CardStage.MultipleChoice, isNew: true))
            .OrderBy(q => firstNew?.Contains(q.Id) == true ? 0 : 1)
            .ThenBy(q => q.Difficulty)
            .ThenBy(q => q.Id, StringComparer.Ordinal)
            .ToList();
        var fresh = unseen
            .Take(newAllowance)
            .Select(q => new SessionItem(q, ReviewEngine.NewCard(q.Id), IsNew: true))
            .ToList();

        return new SessionPlan([.. due, .. fresh], due.Count, fresh.Count, unseen.Count - fresh.Count);
    }

    /// <summary>
    /// Practice: every question matching the filter (topics, kinds, answer style), due or not and with no new-question
    /// limit. Default order: due reviews first (most overdue first), then new questions (easiest first), then learned
    /// ones, soonest due first (closest to being forgotten). <paramref name="shuffle"/> mixes them instead.
    /// </summary>
    public static SessionPlan PlanPractice(
        IReadOnlyCollection<Question> questions,
        IReadOnlyCollection<CardState> cards,
        DateTimeOffset now,
        SessionFilter? filter = null,
        Random? shuffle = null)
    {
        filter ??= SessionFilter.Everything;
        var cardsById = cards.ToDictionary(c => c.QuestionId);
        var items = new List<(SessionItem Item, int Group, DateTimeOffset Due)>();
        foreach (var q in questions)
        {
            if (!filter.Includes(q)) continue;
            if (cardsById.TryGetValue(q.Id, out var card))
            {
                if (!filter.AllowsStage(q, card.Stage, isNew: false)) continue;
                items.Add((new SessionItem(q, card, IsNew: false), card.DueAt <= now ? 0 : 2, card.DueAt));
            }
            else if (filter.AllowsStage(q, CardStage.MultipleChoice, isNew: true))
            {
                items.Add((new SessionItem(q, ReviewEngine.NewCard(q.Id), IsNew: true), 1, DateTimeOffset.MaxValue));
            }
        }

        IEnumerable<SessionItem> ordered = shuffle is null
            ? items.OrderBy(x => x.Group)
                .ThenBy(x => x.Group == 1 ? x.Item.Question.Difficulty : 0)
                .ThenBy(x => x.Due)
                .ThenBy(x => x.Item.Question.Id, StringComparer.Ordinal)
                .Select(x => x.Item)
            : items.Select(x => x.Item).OrderBy(x => x.Question.Id, StringComparer.Ordinal).OrderBy(_ => shuffle.Next());

        return new SessionPlan(ordered.ToList(), items.Count(x => x.Group == 0), items.Count(x => x.Group == 1),
            Learned: items.Count(x => x.Group == 2)) { Mode = SessionMode.Practice };
    }

    /// <summary>How many new questions one "learn more" adds: a day's worth (10 if the daily limit is 0).</summary>
    public static int MoreNewBatch(StudySettings settings) => settings.NewPerDay > 0 ? settings.NewPerDay : 10;

    public static DateTimeOffset StartOfStudyDay(DateTimeOffset now, int rolloverHour)
    {
        var start = new DateTimeOffset(now.Year, now.Month, now.Day, rolloverHour, 0, 0, now.Offset);
        return now >= start ? start : start.AddDays(-1);
    }
}
