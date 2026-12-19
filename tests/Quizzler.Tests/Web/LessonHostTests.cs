using System.Runtime.CompilerServices;
using Quizzler.Ai;
using Quizzler.Core.Questions;
using Quizzler.Data;
using Quizzler.Tests.Study;
using Quizzler.Web;

namespace Quizzler.Tests.Web;

/// <summary>The hub's written answers (marked by a fake Claude) and lessons, against a scratch database.</summary>
public sealed class LessonHostTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"quizzler-lesson-test-{Guid.NewGuid():N}.db");
    private readonly QuizDatabase _db;

    public LessonHostTests() => _db = QuizDatabase.Open(_path);

    public void Dispose() => File.Delete(_path);

    private sealed class MarkingClaude(string reply) : IMistakeExplainer
    {
        public List<string> Asked { get; } = [];

        public async IAsyncEnumerable<string> ExplainAsync(MistakeRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return "explained";
        }

        public async IAsyncEnumerable<string> AskAsync(string system, string message, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Asked.Add(message);
            await Task.Yield();
            yield return reply;
        }
    }

    private static Question Concept(string id) => StudyHostTests.Concept(id) with { Topic = "design/test" };

    private StudyHost Host(IMistakeExplainer? claude, bool withLesson = false)
    {
        StudyHostTests.Import(_db, ScenarioTests.Scenario(), Concept("design-test-0002"), Concept("design-test-0003"));
        if (withLesson) _db.ImportLessons([new LoadedLesson(ScenarioTests.Lesson(), "design/test.json")], DateTimeOffset.Now);
        return new StudyHost(_db, new Random(1), _ => (claude, claude is null ? null : "Fake"));
    }

    private static StateDto StartScenario(StudyHost host) =>
        host.Start(new FilterDto("mixed", ["scenario"]), mode: "practice");

    [Fact]
    public async Task A_written_answer_is_marked_by_claude_and_its_verdict_is_the_default()
    {
        var claude = new MarkingClaude("{\"verdict\":\"partly\",\"points\":[true,false,true],\"feedback\":\"Missing **idempotency**.\"}");
        var host = Host(claude);

        var state = StartScenario(host);
        Assert.Equal("written", state.Question!.Mode);
        Assert.True(state.Question.Scenario!.ClaudeMarks);
        Assert.Equal(3, state.Question.Scenario.Points);

        var error = Assert.Throws<StudyError>(() => host.SubmitWritten("design-test-0001", "a saga"));
        Assert.Equal(400, error.Status); // too short to mark

        state = host.SubmitWritten("design-test-0001", "There's no transaction across services, so use a saga with a refund.");
        Assert.Equal("feedback", state.Phase);
        Assert.Equal(["No transaction spans the services.", "Use a saga with compensations.", "Make payment idempotent."], state.Feedback!.Rubric);

        await host.Assessment!.Task;
        state = host.GetState();
        var a = state.Feedback!.Assessment!;
        Assert.False(a.Running);
        Assert.Equal("partly", a.Verdict);
        Assert.Equal([true, false, true], a.Covered);
        Assert.Contains("idempotency", a.Feedback);
        Assert.Equal("correct", state.Feedback.State); // partly counts as correct for the review log
        Assert.Contains("<learner_answer>", Assert.Single(claude.Asked));

        host.Complete("design-test-0001", "next"); // partly = hard
        var review = Assert.Single(_db.GetReviewsSince(DateTimeOffset.Now.AddHours(-1)));
        Assert.Equal(Quizzler.Core.Scheduling.Rating.Hard, review.Rating);
        Assert.Contains(_db.GetEventsSince(DateTimeOffset.Now.AddHours(-1)), e => e.Kind == "answer_assessed" && e.Detail!.Contains("partly 2/3"));
    }

    [Fact]
    public async Task A_marking_failure_can_be_retried_and_the_user_can_always_mark_it_themselves()
    {
        var host = Host(new MarkingClaude("I'd say it's fine."));
        StartScenario(host);
        host.SubmitWritten("design-test-0001", "There's no transaction across services, so use a saga with a refund.");
        await host.Assessment!.Task;

        var a = host.GetState().Feedback!.Assessment!;
        Assert.NotNull(a.Error);
        Assert.Null(a.Verdict);
        Assert.Throws<StudyError>(() => host.Complete("design-test-0001", "next")); // no verdict to accept

        host.RetryAssessment("design-test-0001");
        await host.Assessment!.Task;
        var state = host.Complete("design-test-0001", "wrong");
        Assert.True(state.LastCompleted!.Requeued); // practice brings a miss back
        Assert.Equal("question", state.Phase);
    }

    [Fact]
    public void Without_claude_a_written_answer_is_self_graded_against_the_key_points()
    {
        var host = Host(null);
        var state = StartScenario(host);
        Assert.False(state.Question!.Scenario!.ClaudeMarks);

        state = host.SubmitWritten("design-test-0001", "There's no transaction across services, so use a saga with a refund.");
        Assert.Null(state.Feedback!.Assessment);
        Assert.Equal("self-grade", state.Feedback.State);
        Assert.Equal(3, state.Feedback.Rubric!.Count);
        Assert.Equal("finished", host.Complete("design-test-0001", "partly").Phase);
    }

    [Fact]
    public void Lessons_are_listed_opened_and_their_checks_started_as_a_lesson_session()
    {
        var host = Host(new MarkingClaude("{}"), withLesson: true);

        var list = host.Lessons();
        var summary = list.Categories.Single(c => c.Key == "design").Topics.Single().Lessons.Single();
        Assert.Equal("design-test-l01", summary.Id);
        Assert.False(summary.Opened);
        Assert.Equal(1, summary.Questions);

        var lesson = host.Lesson("design-test-l01");
        Assert.Equal(2, lesson.Sections.Count);
        Assert.Equal(2, lesson.Diagram!.Steps.Count);
        Assert.Equal("design-test-0001", Assert.Single(lesson.Checks).Id);
        Assert.False(lesson.Read);
        Assert.True(host.Lessons().Categories[0].Topics[0].Lessons[0].Opened);

        var state = host.StartLesson("design-test-l01", "check");
        Assert.Equal("lesson", state.Session!.Mode);
        Assert.Equal("design-test-0001", state.Question!.Id);
        Assert.Null(state.Question.Lesson); // already in it
        Assert.True(host.Lesson("design-test-l01").Read);
        // The practice choice isn't replaced by a lesson session.
        Assert.Null(_db.GetSetting(StudyHost.PracticeFilterKey));

        host.SubmitWritten("design-test-0001", "There's no transaction across services, so use a saga with a refund.");
        state = host.Complete("design-test-0001", "right");
        Assert.Equal("finished", state.Phase);
        Assert.Equal("lesson", state.Finished!.Mode);
        Assert.Equal("design-test-l01", state.Finished.Lesson!.Id);
        Assert.Null(state.Finished.Again);
    }

    [Fact]
    public void A_read_lessons_questions_come_first_and_link_back_to_it()
    {
        var host = Host(null, withLesson: true);
        _db.SetSetting("new_per_day", "1");

        host.StartLesson("design-test-l01", "check");
        host.End();

        Assert.Contains("design-test-0002", _db.GetReadLessonQuestionIds());
        var state = host.Start(new FilterDto("mixed", ["concept"]));
        Assert.Equal("design-test-0002", state.Question!.Id);
        Assert.Equal("design-test-l01", state.Question.Lesson!.Id);
        Assert.True(state.Question.Lesson.Read);
    }

    [Fact]
    public void Lessons_are_imported_updated_and_retired_like_questions()
    {
        var lesson = ScenarioTests.Lesson();
        Assert.Equal(1, _db.ImportLessons([new LoadedLesson(lesson, "design/test.json")], DateTimeOffset.Now));
        Assert.Equal(0, _db.ImportLessons([new LoadedLesson(lesson, "design/test.json")], DateTimeOffset.Now));
        Assert.Equal(1, _db.ImportLessons([new LoadedLesson(lesson with { Title = "Sagas, again" }, "design/test.json")], DateTimeOffset.Now));
        Assert.Equal("Sagas, again", _db.GetLesson(lesson.Id)!.Title);
        Assert.Equal("a>b", _db.GetLesson(lesson.Id)!.Diagram!.Edges[0].Key);

        _db.MarkLesson(lesson.Id, read: false, DateTimeOffset.Now);
        Assert.Null(_db.GetLessonProgress()[lesson.Id].ReadAt);
        _db.MarkLesson(lesson.Id, read: true, DateTimeOffset.Now);
        Assert.NotNull(_db.GetLessonProgress()[lesson.Id].ReadAt);

        _db.ImportLessons([], DateTimeOffset.Now);
        Assert.Empty(_db.GetLessons());
        Assert.Empty(_db.GetReadLessonQuestionIds());
    }
}
