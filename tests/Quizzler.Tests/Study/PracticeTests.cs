using Quizzler.Core.Questions;
using Quizzler.Core.Scheduling;
using Quizzler.Core.Study;

namespace Quizzler.Tests.Study;

/// <summary>Practice mode (study as much as wanted), topic filters and the early-review rule.</summary>
public class PracticeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 9, 0, 0, TimeSpan.FromHours(11));

    private sealed class InMemoryStore(params Question[] questions) : IQuizStore
    {
        public Dictionary<string, CardState> Cards { get; } = [];
        public List<ReviewLog> Logs { get; } = [];
        public IReadOnlyList<Question> GetActiveQuestions() => questions;
        public IReadOnlyList<CardState> GetCards() => Cards.Values.ToList();
        public void SaveReview(CardState card, ReviewLog log) { Cards[card.QuestionId] = card; Logs.Add(log); }
        public StudySettings GetStudySettings() => new() { NewPerDay = 1 };
        public void FlagQuestion(string questionId, string? note, DateTimeOffset now) { }
        public IReadOnlyList<ReviewLog> GetReviewsSince(DateTimeOffset since) => Logs.Where(l => l.ReviewedAt >= since).ToList();
        public void LogEvent(string kind, string? detail, DateTimeOffset at) { }
        public IReadOnlyList<StudyEventLog> GetEventsSince(DateTimeOffset since) => [];
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("Test", now.Offset, "Test", "Test");
    }

    private static Question Concept(string id, string topic = "csharp/basics", int difficulty = 1) => new()
    {
        Id = id, Type = QuestionType.Concept, Topic = topic, Difficulty = difficulty,
        Prompt = "?", Answer = "sealed", Distractors = ["static", "abstract", "readonly"], Explanation = "e",
    };

    private static CardState Card(string id, DateTimeOffset due, CardStage stage = CardStage.MultipleChoice, double interval = 6) => new()
    {
        QuestionId = id, Stage = stage, DueAt = due, IntervalDays = interval, Repetitions = 2, ReviewCount = 2,
        FirstReviewedAt = Now.AddDays(-20), LastReviewedAt = Now.AddDays(-6),
    };

    private static QuizService Service(InMemoryStore store) => new(store, new ReviewEngine(new Sm2Scheduler()), new FixedClock(Now));

    // ------------------------------------------------------------------ planning

    [Fact]
    public void Practice_plans_every_question_due_then_new_easiest_first_then_learned_soonest_due()
    {
        var questions = new[]
        {
            Concept("a-learned-late"), Concept("a-learned-soon"), Concept("a-new-hard", difficulty: 3),
            Concept("a-new-easy"), Concept("a-due"),
        };
        var cards = new[]
        {
            Card("a-learned-late", Now.AddDays(9)), Card("a-learned-soon", Now.AddDays(2)), Card("a-due", Now.AddHours(-1)),
        };

        var plan = SessionPlanner.PlanPractice(questions, cards, Now);

        Assert.Equal(["a-due", "a-new-easy", "a-new-hard", "a-learned-soon", "a-learned-late"], plan.Items.Select(i => i.Question.Id));
        Assert.Equal(SessionMode.Practice, plan.Mode);
        Assert.Equal(1, plan.DueReviews);
        Assert.Equal(2, plan.NewCards);   // no daily limit
        Assert.Equal(2, plan.Learned);
    }

    [Fact]
    public void Practice_respects_topics_and_the_answer_style()
    {
        var questions = new[] { Concept("a-1", "csharp/linq"), Concept("a-2", "sql/joins"), Concept("a-3", "csharp/linq") };
        var cards = new[] { Card("a-3", Now.AddDays(3), CardStage.Typed) };

        var linq = SessionPlanner.PlanPractice(questions, cards, Now, new SessionFilter { Topics = SessionFilter.ParseTopics("csharp/linq") });
        Assert.Equal(["a-1", "a-3"], linq.Items.Select(i => i.Question.Id).Order());

        var typed = SessionPlanner.PlanPractice(questions, cards, Now, new SessionFilter { Style = AnswerStyle.TypedOnly });
        Assert.Equal("a-3", Assert.Single(typed.Items).Question.Id);
    }

    [Fact]
    public void Shuffled_practice_has_the_same_questions_in_a_repeatable_order_for_a_seed()
    {
        var questions = Enumerable.Range(1, 12).Select(i => Concept($"a-{i:00}")).ToArray();

        var a = SessionPlanner.PlanPractice(questions, [], Now, shuffle: new Random(7)).Items.Select(i => i.Question.Id).ToList();
        var b = SessionPlanner.PlanPractice(questions, [], Now, shuffle: new Random(7)).Items.Select(i => i.Question.Id).ToList();

        Assert.Equal(a, b);
        Assert.Equal(questions.Select(q => q.Id), a.Order());
        Assert.NotEqual(questions.Select(q => q.Id), a);
    }

    [Fact]
    public void Daily_study_also_filters_by_topic()
    {
        var questions = new[] { Concept("a-1", "csharp/linq"), Concept("a-2", "sql/joins") };
        var cards = new[] { Card("a-1", Now.AddHours(-1)), Card("a-2", Now.AddHours(-1)) };

        var plan = SessionPlanner.Plan(questions, cards, new StudySettings(), Now, new SessionFilter { Topics = new HashSet<string> { "sql/joins" } });

        Assert.Equal("a-2", Assert.Single(plan.Items).Question.Id);
    }

    // ------------------------------------------------------------------ filter text

    [Fact]
    public void Topics_round_trip_through_the_saved_setting()
    {
        var filter = new SessionFilter { Style = AnswerStyle.MultipleChoiceOnly, Topics = new HashSet<string> { "sql/joins", "csharp/linq" } };

        var text = filter.Serialize();
        var back = SessionFilter.Parse(text);

        Assert.Contains("topics=", text);
        Assert.Equal(AnswerStyle.MultipleChoiceOnly, back.Style);
        Assert.Equal(["csharp/linq", "sql/joins"], back.Topics!.Order());
        Assert.False(back.IsEverything);
        Assert.True(back.IncludesTopic("csharp/linq"));
        Assert.False(back.IncludesTopic("git/basics"));
        // Unknown parts (like the hub's ";order=shuffle") are ignored.
        Assert.Equal(["csharp/linq", "sql/joins"], SessionFilter.Parse(text + ";order=shuffle").Topics!.Order());
    }

    [Fact]
    public void Topic_catalog_groups_topics_under_their_category_with_readable_names()
    {
        var groups = TopicCatalog.Group(["sql/joins", "csharp/linq", "dotnet/modern", "zzz/odd-thing"]);

        Assert.Equal(["dotnet", "data", TopicCatalog.OtherKey], groups.Select(g => g.Category.Key));
        Assert.Equal(["csharp/linq", "dotnet/modern"], groups[0].Topics);
        Assert.Equal(".NET 8 & 9", TopicCatalog.Name("dotnet/modern"));
        Assert.Equal("Odd thing", TopicCatalog.Name("zzz/odd-thing"));
    }

    // ------------------------------------------------------------------ early reviews

    [Fact]
    public void A_right_answer_before_its_due_keeps_the_schedule_but_moves_to_typed()
    {
        var store = new InMemoryStore(Concept("a-1"));
        var card = Card("a-1", Now.AddDays(4));
        store.Cards["a-1"] = card;
        var service = Service(store);

        var after = service.RecordAnswer(new SessionItem(Concept("a-1"), card, IsNew: false), AnswerOutcome.Right, "sealed", TimeSpan.FromSeconds(3), ReviewGrade.Correct);

        Assert.Equal(card.DueAt, after.DueAt);
        Assert.Equal(card.IntervalDays, after.IntervalDays);
        Assert.Equal(card.Repetitions, after.Repetitions);
        Assert.Equal(CardStage.Typed, after.Stage);
        Assert.Single(store.Logs); // still recorded in the review history
    }

    [Fact]
    public void A_wrong_answer_before_its_due_lapses_as_normal()
    {
        var store = new InMemoryStore(Concept("a-1"));
        var card = Card("a-1", Now.AddDays(4), CardStage.Typed);
        store.Cards["a-1"] = card;

        var after = Service(store).RecordAnswer(new SessionItem(Concept("a-1"), card, IsNew: false), AnswerOutcome.Wrong, "static", TimeSpan.FromSeconds(3), ReviewGrade.Incorrect);

        Assert.True(after.DueAt < card.DueAt);
        Assert.Equal(CardStage.MultipleChoice, after.Stage);
        Assert.Equal(card.Lapses + 1, after.Lapses);
    }

    // ------------------------------------------------------------------ re-asking misses

    [Fact]
    public void Practice_brings_a_miss_back_a_few_questions_later_up_to_the_cap()
    {
        var questions = Enumerable.Range(1, 6).Select(i => Concept($"a-{i}")).ToArray();
        var store = new InMemoryStore(questions);
        var service = Service(store);
        var session = new StudySession(service, service.PlanPractice(), new Random(1));
        Assert.Equal(SessionMode.Practice, session.Mode);

        var asked = new List<string>();
        while (session.MoveNext())
        {
            var id = session.Current!.Question.Id;
            asked.Add(id);
            var wrong = id == "a-1";
            var index = wrong ? (session.Choices!.CorrectIndex + 1) % session.Choices.Options.Count : session.Choices!.CorrectIndex;
            session.SubmitChoice(index);
            session.Complete(wrong ? AnswerOutcome.Wrong : AnswerOutcome.Right);
            Assert.Equal(wrong && asked.Count(a => a == "a-1") <= StudySession.MaxRetries, session.LastRequeued);
        }

        Assert.Equal(1 + StudySession.MaxRetries, asked.Count(a => a == "a-1"));
        Assert.Equal(6 + StudySession.MaxRetries, asked.Count);
        // The first retry comes RetryGap questions later.
        Assert.Equal(StudySession.RetryGap + 1, asked.IndexOf("a-1", 1) - asked.IndexOf("a-1"));
    }

    [Fact]
    public void Daily_study_doesnt_re_ask_misses()
    {
        var store = new InMemoryStore(Concept("a-1"));
        var service = Service(store);
        var session = new StudySession(service, service.PlanSession(), new Random(1));

        Assert.True(session.MoveNext());
        session.SubmitChoice((session.Choices!.CorrectIndex + 1) % session.Choices.Options.Count);
        session.Complete(AnswerOutcome.Wrong);

        Assert.False(session.LastRequeued);
        Assert.False(session.MoveNext());
    }

    [Fact]
    public void A_typed_only_practice_doesnt_re_ask_a_miss_that_dropped_back_to_multiple_choice()
    {
        var store = new InMemoryStore(Concept("a-1"), Concept("a-2"));
        store.Cards["a-1"] = Card("a-1", Now.AddDays(3), CardStage.Typed);
        store.Cards["a-2"] = Card("a-2", Now.AddDays(5), CardStage.Typed);
        var service = Service(store);
        var filter = new SessionFilter { Style = AnswerStyle.TypedOnly };
        var session = new StudySession(service, service.PlanPractice(filter), new Random(1), filter);

        Assert.True(session.MoveNext());
        session.SubmitTyped("nope");
        session.Complete(AnswerOutcome.Wrong);

        Assert.False(session.LastRequeued);
        Assert.Equal(1, session.Remaining);
    }

    [Fact]
    public void Topic_counts_split_each_topic_into_due_unseen_and_learned()
    {
        var store = new InMemoryStore(Concept("a-1", "csharp/linq"), Concept("a-2", "csharp/linq"), Concept("a-3", "csharp/linq"), Concept("b-1", "sql/joins"));
        store.Cards["a-1"] = Card("a-1", Now.AddHours(-2));
        store.Cards["a-2"] = Card("a-2", Now.AddDays(2));

        var counts = Service(store).CountTopics(new SessionFilter { Topics = new HashSet<string> { "sql/joins" } }).ToDictionary(c => c.Topic);

        Assert.Equal(new TopicCounts("csharp/linq", 3, 1, 1, 1), counts["csharp/linq"]); // the filter's own topics are ignored
        Assert.Equal(new TopicCounts("sql/joins", 1, 0, 1, 0), counts["sql/joins"]);
    }
}
