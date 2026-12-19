using Quizzler.Ai;
using Quizzler.Core.Questions;
using Quizzler.Core.Scheduling;
using Quizzler.Core.Study;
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
        return new StudyHost(_db, new Random(1), _ => (_explainer, _explainer is null ? null : "Fake"));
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
        Assert.True(feedback.Feedback.Explain.CanAsk); // Claude explains right answers too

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
    public void Practice_asks_every_question_in_the_chosen_topics_and_offers_to_go_again()
    {
        var host = Host(Concept("t-0001"), Concept("t-0002"), Concept("t-0003") with { Topic = "sql/joins" });
        var linq = new FilterDto("mixed", [], ["csharp/test"]);

        var plan = host.Plan(linq, "practice");
        Assert.Equal(2, plan.Total);
        Assert.Equal(2, plan.New); // no daily limit in practice
        var category = Assert.Single(plan.Categories, c => c.Key == "dotnet");
        Assert.Equal(2, Assert.Single(category.Topics).Total);
        Assert.Contains(plan.Categories, c => c.Key == "data"); // every topic is listed, whatever's picked

        var state = host.Start(linq, mode: "practice", shuffle: true);
        Assert.Equal("practice", state.Session!.Mode);
        Assert.Equal(1, state.Session.Remaining);
        Assert.StartsWith("style=mixed", _db.GetSetting(StudyHost.PracticeFilterKey));
        Assert.EndsWith(";order=shuffle", _db.GetSetting(StudyHost.PracticeFilterKey));

        for (var i = 0; i < 2; i++)
        {
            var q = state.Question!;
            Assert.Equal("csharp/test", q.Topic);
            host.Choose(q.Id, q.Options!.ToList().IndexOf("sealed"));
            state = host.Complete(q.Id, "next");
        }

        Assert.Equal("finished", state.Phase);
        Assert.Equal("practice", state.Finished!.Mode);
        Assert.Equal(["csharp/test"], state.Finished.Again!.Topics);
        Assert.True(state.Finished.Shuffle);

        host.End();
        var home = host.GetState().Home!;
        Assert.Equal(["csharp/test"], home.SavedPractice!.Topics);
        Assert.True(home.PracticeShuffle);
    }

    [Fact]
    public void A_practice_miss_comes_back_and_an_early_right_answer_keeps_its_schedule()
    {
        var host = Host(Concept("t-0001"), Concept("t-0002"));
        var everything = new FilterDto("mixed", []);

        // Learn t-0001 today so it's not due: practising it again is early.
        var state = host.Start(everything, mode: "practice");
        var first = state.Question!;
        host.Choose(first.Id, (first.Options!.ToList().IndexOf("sealed") + 1) % 4);
        state = host.Complete(first.Id, "next");
        Assert.True(state.LastCompleted!.Requeued);
        Assert.Equal(1, state.Session!.Remaining); // the other question, then the miss again

        var second = state.Question!;
        host.Choose(second.Id, second.Options!.ToList().IndexOf("sealed"));
        state = host.Complete(second.Id, "next");
        Assert.False(state.LastCompleted!.Early); // it was new

        host.End();
        state = host.Start(everything, mode: "practice");
        var learned = state.Question!;
        while (learned.Id != second.Id)
        {
            host.Choose(learned.Id, learned.Options?.ToList().IndexOf("sealed") ?? 0);
            state = host.Complete(learned.Id, "next");
            learned = state.Question!;
        }
        Assert.Equal("typed", learned.Mode);
        host.SubmitTyped(learned.Id, "sealed");
        state = host.Complete(learned.Id, "next");
        Assert.True(state.LastCompleted!.Early);
    }

    [Fact]
    public void An_empty_practice_choice_stays_home_and_says_why()
    {
        var host = Host(Concept("t-0001"));

        var state = host.Start(new FilterDto("mixed", [], ["git/basics"]), mode: "practice");

        Assert.Equal("home", state.Phase);
        Assert.Contains("no questions", state.Home!.Message);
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

    private IMistakeExplainer? _explainer = new FakeExplainer();

    private sealed class FakeExplainer : IMistakeExplainer
    {
        public List<MistakeRequest> Requests { get; } = [];

        public async IAsyncEnumerable<string> ExplainAsync(MistakeRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            await Task.Yield();
            yield return $"reply {Requests.Count}";
        }
    }

    private static void Answer(StudyHost host, StudyHost.ExplainTurnState turn, string text, string? error = null)
    {
        if (text.Length > 0) host.AppendExplain(turn, text);
        host.FinishExplain("t-0001", turn, error);
    }

    private StudyHost AnsweredRight()
    {
        var host = Host(Concept("t-0001"));
        var state = host.Start(null);
        host.Choose("t-0001", state.Question!.Options!.ToList().IndexOf("sealed"));
        return host;
    }

    [Fact]
    public void Claude_can_be_asked_about_a_right_answer()
    {
        var host = AnsweredRight();
        var (request, _, _) = host.PrepareExplain("t-0001");
        Assert.Equal(ExplainKind.First, request.Kind);
        Assert.Empty(request.History!);
    }

    [Fact]
    public void Finished_replies_are_saved_and_shown_next_time_without_asking_again()
    {
        var host = AnsweredRight();
        var (_, _, first) = host.PrepareExplain("t-0001");
        Answer(host, first, "**Context** Sealed classes.");
        var (_, _, deeper) = host.PrepareExplain("t-0001", "deeper");
        Answer(host, deeper, "**Under the hood** Devirtualisation.");
        var (_, _, failed) = host.PrepareExplain("t-0001", "both");
        Answer(host, failed, "", error: "Claude Code stopped without answering."); // failures aren't saved

        var saved = _db.GetExplanations("t-0001");
        Assert.Equal(["first", "deeper"], saved.Select(e => e.Kind));
        Assert.Equal("Fake", saved[0].Via);

        // The question comes back in a later session (a new host, as after a restart).
        _explainer = null; // even with Claude unavailable, the saved thread shows
        var later = new StudyHost(_db, new Random(1), _ => (_explainer, null));
        var state = later.Start(null);
        later.Choose("t-0001", state.Question!.Options!.ToList().IndexOf("sealed"));
        var explain = later.GetState().Feedback!.Explain;
        Assert.Equal(["first", "deeper"], explain.Turns.Select(t => t.Kind));
        Assert.All(explain.Turns, t => Assert.True(t.Saved));
        Assert.Equal("**Context** Sealed classes.", explain.Turns[0].Text);
        Assert.False(explain.CanAsk);
    }

    [Fact]
    public void Follow_ups_build_on_a_saved_thread_and_it_can_be_forgotten()
    {
        _db.ImportQuestions([new LoadedQuestion(Concept("t-0001"), "test.json")], DateTimeOffset.Now);
        _db.SaveExplanation("t-0001", "first", "Saved reply.", "Claude Code", DateTimeOffset.Now);
        var host = new StudyHost(_db, new Random(1), _ => (_explainer, "Fake"));
        var state = host.Start(null);
        host.Choose("t-0001", state.Question!.Options!.ToList().IndexOf("sealed"));

        Assert.True(host.GetState().Feedback!.Explain.CanFollowUp);
        var (request, _, _) = host.PrepareExplain("t-0001", "more-examples");
        Assert.Equal("Saved reply.", Assert.Single(request.History!).Text);
        Assert.Equal(409, Assert.Throws<StudyError>(() => host.ForgetExplanations("t-0001")).Status); // still writing
    }

    [Fact]
    public void Forgetting_lets_claude_write_it_again_and_a_reworded_question_starts_fresh()
    {
        var host = AnsweredRight();
        var (_, _, first) = host.PrepareExplain("t-0001");
        Answer(host, first, "Old.");

        var forgotten = host.ForgetExplanations("t-0001").Feedback!.Explain;
        Assert.Empty(forgotten.Turns);
        Assert.True(forgotten.CanAsk);
        Assert.Empty(_db.GetExplanations("t-0001"));

        _db.SaveExplanation("t-0001", "first", "About the old wording.", "Fake", DateTimeOffset.Now);
        var reworded = Concept("t-0001") with { Prompt = "Which modifier prevents inheritance?" };
        _db.ImportQuestions([new LoadedQuestion(reworded, "test.json")], DateTimeOffset.Now);
        Assert.Empty(_db.GetExplanations("t-0001"));
    }

    [Fact]
    public void Without_claude_code_or_a_key_explaining_is_refused_and_not_offered()
    {
        _explainer = null;
        var host = AnsweredRight();
        var explain = host.GetState().Feedback!.Explain;
        Assert.Null(explain.Via);
        Assert.False(explain.CanAsk);
        var error = Assert.Throws<StudyError>(() => host.PrepareExplain("t-0001"));
        Assert.Equal(Explainers.NotAvailable, error.Message);
    }

    [Fact]
    public void A_thread_starts_with_the_explanation_then_takes_follow_ups_with_the_history()
    {
        var host = AnsweredRight();
        Assert.Throws<StudyError>(() => host.PrepareExplain("t-0001", "deeper")); // nothing to follow up yet

        var (_, _, first) = host.PrepareExplain("t-0001");
        Assert.Equal(409, Assert.Throws<StudyError>(() => host.PrepareExplain("t-0001", "deeper")).Status); // still writing
        Answer(host, first, "Sealed stops inheritance.");

        var explain = host.GetState().Feedback!.Explain;
        Assert.False(explain.CanAsk);
        Assert.True(explain.CanFollowUp);
        Assert.Equal("Fake", explain.Via);
        Assert.Throws<StudyError>(() => host.PrepareExplain("t-0001")); // the first one only once

        var (request, _, both) = host.PrepareExplain("t-0001", "both");
        Assert.Equal(ExplainKind.Both, request.Kind);
        var turn = Assert.Single(request.History!);
        Assert.Equal("Sealed stops inheritance.", turn.Text);
        Answer(host, both, "More.");

        Assert.Equal(["first", "both"], host.GetState().Feedback!.Explain.Turns.Select(t => t.Kind));
        Assert.Throws<StudyError>(() => host.PrepareExplain("t-0001", "sideways"));
    }

    [Fact]
    public void A_failed_reply_can_be_asked_again()
    {
        var host = AnsweredRight();
        var (_, _, first) = host.PrepareExplain("t-0001");
        Answer(host, first, "", error: "Claude Code isn't signed in.");

        var failed = Assert.Single(host.GetState().Feedback!.Explain.Turns);
        Assert.Equal("Claude Code isn't signed in.", failed.Error);
        Assert.True(host.GetState().Feedback!.Explain.CanAsk);

        var (_, _, retry) = host.PrepareExplain("t-0001");
        Answer(host, retry, "Works now.");
        Assert.Equal("Works now.", Assert.Single(host.GetState().Feedback!.Explain.Turns).Text);
    }

    [Fact]
    public void A_thread_is_capped_and_cleared_on_the_next_question()
    {
        var host = Host(Concept("t-0001"), Concept("t-0002"));
        var state = host.Start(null);
        var id = state.Question!.Id;
        host.Choose(id, state.Question.Options!.ToList().IndexOf("sealed"));

        for (var i = 0; i < MistakePrompt.MaxTurns; i++)
        {
            var (_, _, turn) = host.PrepareExplain(id, i == 0 ? "first" : "more-examples");
            host.AppendExplain(turn, $"reply {i}");
            host.FinishExplain(id, turn, null);
        }
        Assert.False(host.GetState().Feedback!.Explain.CanFollowUp);
        Assert.Throws<StudyError>(() => host.PrepareExplain(id, "deeper"));

        var next = host.Complete(id, "next");
        var nextId = next.Question!.Id;
        host.Choose(nextId, next.Question.Options!.ToList().IndexOf("sealed"));
        var explain = host.GetState().Feedback!.Explain;
        Assert.Empty(explain.Turns);
        Assert.True(explain.CanAsk);
    }

    [Fact]
    public void Moving_on_cancels_a_reply_still_being_written()
    {
        var host = Host(Concept("t-0001"), Concept("t-0002"));
        var state = host.Start(null);
        var id = state.Question!.Id;
        host.Choose(id, state.Question.Options!.ToList().IndexOf("sealed"));
        var (_, _, turn) = host.PrepareExplain(id);
        host.Complete(id, "next");
        Assert.True(turn.Cancel.IsCancellationRequested);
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
