using Quizzler.Core.Questions;
using Quizzler.Core.Scheduling;
using Quizzler.Data;
using Quizzler.Web;

namespace Quizzler.Tests.Web;

/// <summary>The MyHub backend's session rules, against a scratch database (never the user's).</summary>
public sealed class StudyHostTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"quizzler-web-test-{Guid.NewGuid():N}.db");
    private readonly QuizDatabase _db;

    public StudyHostTests() => _db = QuizDatabase.Open(_path);

    public void Dispose() => File.Delete(_path);

    internal static Question Concept(string id) => new()
    {
        Id = id,
        Type = QuestionType.Concept,
        Topic = "csharp/test",
        Difficulty = 2,
        Prompt = "Which keyword stops a class being inherited?",
        Answer = "sealed",
        Distractors = ["static", "abstract", "readonly"],
        Explanation = "sealed prevents inheritance.",
    };

    internal static Question SqlExercise(string id) => new()
    {
        Id = id,
        Type = QuestionType.WriteCode,
        Language = ExerciseLanguage.Sql,
        Topic = "sql/exercises",
        Difficulty = 2,
        Prompt = "**All N** ordered by Id.",
        Setup = "CREATE TABLE T (Id INTEGER PRIMARY KEY, N INT); INSERT INTO T VALUES (1, 5), (2, 7);",
        Answer = "SELECT N FROM T ORDER BY Id",
        Explanation = "Order by Id.",
    };

    internal static void Import(QuizDatabase db, params Question[] questions) =>
        db.ImportQuestions(questions.Select(q => new LoadedQuestion(q, "test.json")), DateTimeOffset.Now);

    private StudyHost Host(params Question[] questions)
    {
        Import(_db, questions);
        return new StudyHost(_db, new Random(1));
    }

    [Fact]
    public void Home_shows_counts_and_a_session_walks_choice_then_complete_then_finished()
    {
        var host = Host(Concept("t-0001"));

        var home = host.GetState();
        Assert.Equal("home", home.Phase);
        Assert.True(home.Home!.HasQuestions);
        Assert.Equal(1, home.Home.NewAvailable);

        var question = host.Start(null);
        Assert.Equal("question", question.Phase);
        Assert.Equal("choice", question.Question!.Mode);
        Assert.Equal(4, question.Question.Options!.Count);

        var correct = question.Question.Options!.ToList().IndexOf("sealed");
        var feedback = host.Choose("t-0001", correct);
        Assert.Equal("feedback", feedback.Phase);
        Assert.Equal("correct", feedback.Feedback!.State);
        Assert.Equal(correct, feedback.Feedback.CorrectIndex);
        Assert.True(feedback.Feedback.CanExplain); // Claude explains right answers too

        var finished = host.Complete("t-0001", "next");
        Assert.Equal("finished", finished.Phase);
        Assert.Equal(1, finished.Finished!.Correct);
        Assert.Equal("typed", finished.LastCompleted!.NextMode);

        var review = Assert.Single(_db.GetReviewsSince(DateTimeOffset.UnixEpoch));
        Assert.Equal(Rating.Good, review.Rating);
        Assert.Equal("hub", review.Client);

        Assert.Equal("home", host.End().Phase);
    }

    [Fact]
    public void A_reload_gets_the_same_question_and_options()
    {
        var host = Host(Concept("t-0001"));
        var first = host.Start(null);
        var again = host.GetState();
        Assert.Equal(first.Question!.Options, again.Question!.Options);
    }

    [Fact]
    public void Calls_for_a_question_that_isnt_current_are_refused()
    {
        var host = Host(Concept("t-0001"));
        host.Start(null);

        var stale = Assert.Throws<StudyError>(() => host.Choose("t-9999", 0));
        Assert.Equal(409, stale.Status);

        host.Choose("t-0001", 0);
        Assert.Equal(409, Assert.Throws<StudyError>(() => host.Choose("t-0001", 1)).Status);
    }

    [Fact]
    public void A_wrong_choice_cant_be_marked_right()
    {
        var host = Host(Concept("t-0001"));
        var state = host.Start(null);
        var wrong = state.Question!.Options!.ToList().FindIndex(o => o != "sealed");
        var feedback = host.Choose("t-0001", wrong).Feedback!;

        Assert.Equal("incorrect", feedback.State);
        Assert.False(feedback.CanOverride);
        Assert.Throws<StudyError>(() => host.Complete("t-0001", "override"));
        Assert.Throws<StudyError>(() => host.Complete("t-0001", "easy"));
        host.Complete("t-0001", "next");
        Assert.Equal(Rating.Again, _db.GetReviewsSince(DateTimeOffset.UnixEpoch).Single().Rating);
    }

    [Fact]
    public void A_typed_answer_the_grader_rejects_can_be_overridden()
    {
        var host = Host(Concept("t-0001"));
        _db.SaveReview(
            new CardState { QuestionId = "t-0001", Stage = CardStage.Typed, IntervalDays = 1, DueAt = DateTimeOffset.Now.AddHours(-1), Repetitions = 1 },
            new ReviewLog("t-0001", DateTimeOffset.Now.AddDays(-1), CardStage.MultipleChoice, Rating.Good, "sealed", TimeSpan.FromSeconds(2)));

        var state = host.Start(null);
        Assert.Equal("typed", state.Question!.Mode);
        Assert.False(state.Question.Typed!.MultiLine);
        Assert.Equal(400, Assert.Throws<StudyError>(() => host.SubmitTyped("t-0001", "  ")).Status);

        var feedback = host.SubmitTyped("t-0001", "seeled").Feedback!;
        Assert.Equal("incorrect", feedback.State);
        Assert.True(feedback.CanOverride);
        host.Complete("t-0001", "override");

        var review = _db.GetReviewsSince(DateTimeOffset.UnixEpoch).Last();
        Assert.Equal(Rating.Good, review.Rating);
        Assert.True(review.WasOverridden);
    }

    [Fact]
    public async Task An_exercise_passed_after_a_failed_run_defaults_to_struggled_and_drafts_are_kept_until_then()
    {
        var host = Host(SqlExercise("t-0001"));
        var state = host.Start(null);
        Assert.Equal("exercise", state.Question!.Mode);
        Assert.Equal("sql", state.Question.Exercise!.Language);
        Assert.Single(state.Question.Tables!);

        host.SaveDraft("t-0001", "SELECT 1");
        Assert.Equal("SELECT 1", host.GetState().Question!.Exercise!.Code);

        var failed = await host.RunExerciseAsync("t-0001", "SELECT N FROM T WHERE N > 6");
        Assert.Equal("question", failed.Phase);
        Assert.Equal(1, failed.Question!.Exercise!.FailedRuns);
        Assert.False(failed.Question.Exercise.LastRun!.AllPassed);
        Assert.NotNull(failed.Question.Exercise.LastRun.SqlExpected);

        var passed = await host.RunExerciseAsync("t-0001", "SELECT N FROM T ORDER BY Id");
        Assert.Equal("feedback", passed.Phase);
        Assert.True(passed.Feedback!.PassedAfterRetries);
        Assert.False(passed.Feedback.CanGuess);
        Assert.Null(_db.GetSetting("draft:t-0001"));

        host.Complete("t-0001", "next");
        Assert.Equal(Rating.Hard, _db.GetReviewsSince(DateTimeOffset.UnixEpoch).Single().Rating);
    }

    [Fact]
    public async Task An_empty_query_isnt_run()
    {
        var host = Host(SqlExercise("t-0001"));
        host.Start(null);
        var error = await Assert.ThrowsAsync<StudyError>(() => host.RunExerciseAsync("t-0001", "  "));
        Assert.Equal(400, error.Status);
    }

    [Fact]
    public void Ending_with_an_unconfirmed_answer_still_records_it()
    {
        var host = Host(Concept("t-0001"));
        var state = host.Start(null);
        host.Choose("t-0001", state.Question!.Options!.ToList().IndexOf("sealed"));

        Assert.Equal("home", host.End().Phase);
        Assert.Equal(Rating.Good, _db.GetReviewsSince(DateTimeOffset.UnixEpoch).Single().Rating);
    }

    [Fact]
    public void A_filter_is_remembered_and_an_empty_one_explains_why()
    {
        var host = Host(Concept("t-0001"));

        var state = host.Start(new FilterDto("mixed", ["sql-exercise"]));
        Assert.Equal("home", state.Phase);
        Assert.Contains("1 other question", state.Home!.Message);
        Assert.Equal(["sql-exercise"], state.Home.SavedFilter.Kinds);
        Assert.Equal("style=mixed;kinds=sql-exercise", _db.GetSetting(StudyHost.SessionFilterKey));
    }

    [Fact]
    public void Plan_counts_each_kind_in_the_chosen_style()
    {
        var host = Host(Concept("t-0001"), SqlExercise("t-0002"));

        var mixed = host.Plan(new FilterDto("mixed", []));
        Assert.Equal(2, mixed.Total);
        Assert.Equal(1, mixed.Kinds.Single(k => k.Key == "sql-exercise").Count);

        // Exercises only come with the mixed style.
        var mc = host.Plan(new FilterDto("mc", []));
        Assert.Equal(1, mc.Total);
        Assert.Equal(0, mc.Kinds.Single(k => k.Key == "sql-exercise").Count);
    }

    [Fact]
    public void Learn_more_goes_past_the_daily_new_limit_as_often_as_wanted()
    {
        _db.SaveStudySettings(new StudySettings { NewPerDay = 1 });
        var host = Host(Concept("t-0001"), Concept("t-0002"), Concept("t-0003"));

        AnswerAll(host, host.Start(null));
        var home = host.End().Home!;
        Assert.Equal(0, home.NewAvailable);
        Assert.Equal(1, home.LearnMore!.Count); // a batch is a day's worth
        Assert.Null(home.LearnMore.Label);

        var finished = AnswerAll(host, host.Start(home.LearnMore.Filter, moreNew: true));
        Assert.Equal(1, finished.Finished!.Answered);
        Assert.NotNull(finished.Finished.LearnMore);

        finished = AnswerAll(host, host.Start(finished.Finished.LearnMore!.Filter, moreNew: true));
        Assert.Null(finished.Finished!.LearnMore); // everything's been seen
        Assert.Equal(3, _db.GetReviewsSince(DateTimeOffset.UnixEpoch).Count);
        Assert.Null(_db.GetSetting(StudyHost.SessionFilterKey)); // "learn more" doesn't replace the saved choice
    }

    [Fact]
    public void Claude_can_be_asked_about_a_right_answer()
    {
        var host = Host(Concept("t-0001"));
        var state = host.Start(null);
        host.Choose("t-0001", state.Question!.Options!.ToList().IndexOf("sealed"));

        // No key here, so it stops at the key check: past the old "That answer was right" refusal.
        var error = Assert.Throws<StudyError>(() => host.PrepareExplain("t-0001"));
        Assert.Contains("API key", error.Message);
    }

    private static StateDto AnswerAll(StudyHost host, StateDto state)
    {
        while (state.Phase == "question")
        {
            var q = state.Question!;
            host.Choose(q.Id, q.Options!.ToList().IndexOf("sealed"));
            state = host.Complete(q.Id, "next");
        }
        return state;
    }

    [Fact]
    public void Flagging_records_the_note()
    {
        var host = Host(Concept("t-0001"));
        host.Start(null);
        Assert.True(host.Flag("t-0001", " unclear ").Question is not null);
        var flag = Assert.Single(_db.GetFlags());
        Assert.Equal("unclear", flag.Note);
    }
}
