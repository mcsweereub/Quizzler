using System.Text.Json;
using Quizzler.Ai;
using Quizzler.CodeRunner;
using Quizzler.Core.Questions;
using Quizzler.Data;
using Quizzler.Web;

namespace Quizzler.Tests.Ai;

/// <summary>The hub's Claude Code explainer (stream parsing, follow-up prompts), its theme reader, and demo running.</summary>
public class ClaudeCodeExplainerTests
{
    private static readonly Question Q = new()
    {
        Id = "cs-types-0001", Type = QuestionType.Concept, Topic = "csharp/types", Difficulty = 2,
        Prompt = "Which keyword stops a class being inherited?", Answer = "sealed",
        Distractors = ["static", "abstract"], Explanation = "sealed prevents inheritance.",
    };

    private static string Delta(string text) => JsonSerializer.Serialize(new
    {
        type = "stream_event",
        @event = new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } },
    });

    [Fact]
    public void Stream_parser_returns_only_text_deltas()
    {
        var parser = new ClaudeCodeExplainer.StreamParser();
        string?[] lines =
        [
            """{"type":"system","subtype":"init","session_id":"x"}""",
            Delta("Hello "),
            """{"type":"stream_event","event":{"type":"content_block_start","index":0}}""",
            Delta("world"),
            "not json",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Hello world"}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"Hello world"}""",
        ];
        Assert.Equal("Hello world", string.Concat(lines.Select(l => parser.Feed(l!))));
        Assert.Null(parser.Error(0, ""));
    }

    [Fact]
    public void Stream_parser_reports_failures_with_a_sign_in_hint()
    {
        var failed = new ClaudeCodeExplainer.StreamParser();
        failed.Feed("""{"type":"result","subtype":"error","is_error":true,"result":"Invalid API key · Please run /login"}""");
        var error = failed.Error(1, "");
        Assert.StartsWith("Claude Code failed: Invalid API key", error);
        Assert.Contains("sign in", error);

        Assert.Equal("Claude Code stopped without answering.", new ClaudeCodeExplainer.StreamParser().Error(0, ""));
        Assert.Contains("boom", new ClaudeCodeExplainer.StreamParser().Error(2, "boom\n"));
    }

    [Fact]
    public void Follow_ups_carry_the_earlier_replies()
    {
        var request = new MistakeRequest(Q, ExplainKind.Deeper,
            History: [new ExplainTurn(ExplainKind.First, "First reply."), new ExplainTurn(ExplainKind.MoreExamples, "Second reply.")]);

        var conversation = MistakePrompt.BuildConversation(request);
        Assert.Equal([true, false, true, false, true], conversation.Select(m => m.IsUser));
        Assert.Equal("First reply.", conversation[1].Text);
        Assert.Equal("Second reply.", conversation[3].Text);

        var transcript = MistakePrompt.BuildTranscript(request);
        Assert.Contains("<your_reply n=\"1\"", transcript);
        Assert.Contains("Second reply.", transcript);
        Assert.Contains("sealed", transcript);

        var first = request with { Kind = ExplainKind.First, History = null };
        Assert.Equal(MistakePrompt.BuildUserMessage(first), MistakePrompt.BuildTranscript(first));
        Assert.Single(MistakePrompt.BuildConversation(first));
    }

    [Fact]
    public void Hub_theme_keeps_valid_values_and_replaces_bad_ones()
    {
        using var doc = JsonDocument.Parse("""
            {"Background":"#F5F6F8","Surface":"FFFFFF","Accent":"red","CornerRadius":99,"SurfaceOpacity":0.01,
             "FontFamily":"Inter; } body { display:none","Text":"#111111"}
            """);
        var theme = HubTheme.FromJson(doc.RootElement);
        Assert.Equal("light", theme.Mode);
        Assert.Equal("#FFFFFF", theme.Surface);
        Assert.Equal("#7C8CFF", theme.Accent); // not a hex colour: the Midnight default
        Assert.Equal(30, theme.Radius);
        Assert.Equal(0.2, theme.SurfaceOpacity);
        Assert.Equal("Segoe UI", theme.Font);

        var path = Path.Combine(Path.GetTempPath(), $"quizzler-theme-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"Theme":{"Background":"#0E1014","FontFamily":"Cascadia Code"}}""");
            var read = HubTheme.Read(path)!;
            Assert.Equal("dark", read.Mode);
            Assert.Equal("Cascadia Code", read.Font);
            File.WriteAllText(path, "{ broken");
            Assert.Null(HubTheme.Read(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Sql_demo_scripts_return_each_result_and_the_tables()
    {
        var run = SqlSandbox.RunScript("""
            CREATE TABLE T (Id INTEGER PRIMARY KEY, N INT);
            CREATE INDEX IX_T_N ON T (N);
            INSERT INTO T VALUES (1, 5), (2, NULL);
            SELECT COUNT(*), COUNT(N) FROM T;
            SELECT Id FROM T ORDER BY Id;
            """);
        Assert.Null(run.Error);
        Assert.Equal(2, run.Results.Count);
        Assert.Equal(["2", "1"], run.Results[0].Rows[0]);
        var table = Assert.Single(run.Tables);
        Assert.Equal("T", table.Name);
        Assert.Contains(table.IndexList, i => i.Contains("IX_T_N"));

        Assert.NotNull(SqlSandbox.RunScript("SELECT * FROM Missing;").Error);
        var endless = SqlSandbox.RunScript("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT COUNT(*) FROM c;",
            TimeSpan.FromMilliseconds(300));
        Assert.NotNull(endless.Error);
    }

    [Fact]
    public async Task Csharp_demos_run_in_the_sandbox()
    {
        var ok = await DemoRunner.RunCSharpAsync("""
            var xs = new List<int> { 3, 1, 2 };
            xs.Sort();
            Console.WriteLine(string.Join(",", xs));
            """);
        Assert.True(ok.Succeeded, ok.Error ?? string.Join("\n", ok.Errors));
        Assert.Equal("1,2,3", ok.Output.Trim());

        var broken = await DemoRunner.RunCSharpAsync("Console.WriteLine(undefinedThing);");
        Assert.False(broken.Compiled);
        Assert.NotEmpty(broken.Errors);

        var throws = await DemoRunner.RunCSharpAsync("throw new InvalidOperationException(\"nope\");");
        Assert.True(throws.Compiled);
        Assert.Contains("InvalidOperationException", throws.Error);
    }
}
