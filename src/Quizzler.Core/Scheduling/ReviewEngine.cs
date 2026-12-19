namespace Quizzler.Core.Scheduling;

/// <summary>
/// Applies a review to a card: interval scheduling via <see cref="IScheduler"/>, plus the stage rule:
/// <list type="bullet">
/// <item>New questions are asked as multiple choice.</item>
/// <item>A correct multiple-choice answer promotes the card to typed recall for next time.</item>
/// <item>A wrong answer (in either stage) drops it back to multiple choice.</item>
/// </list>
/// </summary>
public sealed class ReviewEngine(IScheduler scheduler)
{
    public static CardState NewCard(string questionId) => new() { QuestionId = questionId };

    public CardState Apply(CardState card, Rating rating, DateTimeOffset now)
    {
        var scheduled = scheduler.Schedule(card, rating, now);
        var stage = rating == Rating.Again ? CardStage.MultipleChoice : CardStage.Typed;
        return scheduled with { Stage = stage };
    }

    /// <summary>
    /// A review before the card is due (practice). Getting it right says little about long-term memory, so the
    /// schedule (interval, ease, due date) is kept and only the stage moves on to typed. Getting it wrong is real
    /// evidence of forgetting, so it lapses exactly as in <see cref="Apply"/>.
    /// </summary>
    public CardState ApplyEarly(CardState card, Rating rating, DateTimeOffset now)
    {
        if (rating == Rating.Again) return Apply(card, rating, now);
        return card with
        {
            Stage = CardStage.Typed,
            ReviewCount = card.ReviewCount + 1,
            LastReviewedAt = now,
        };
    }

    /// <summary>Not new and not yet due: answering it now is an early review.</summary>
    public static bool IsEarly(CardState card, bool isNew, DateTimeOffset now) => !isNew && card.DueAt > now;
}
