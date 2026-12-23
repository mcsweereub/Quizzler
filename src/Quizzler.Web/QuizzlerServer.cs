using System.Net;
using System.Reflection;
using System.Text;
using Quizzler.Ai;
using Quizzler.Data;

namespace Quizzler.Web;

/// <param name="Port">0 = any free port (tests).</param>
/// <param name="ContentDir">Bundled question bank to import when it changes; null = don't import.</param>
/// <param name="AppId">What /health reports as "app": MyHub checks it equals the manifest's id.</param>
public sealed record ServerOptions(int Port, string DbPath, string? ContentDir, string Token, IReadOnlyList<string> Origins, string AppId = HubContract.AppId);

/// <summary>Builds the backend: hub contract checks, the embedded page, and the JSON API the page uses.</summary>
public static class QuizzlerServer
{
    public static string Version { get; } =
        typeof(QuizzlerServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    public static WebApplication Build(ServerOptions options)
    {
        if (options.Token.Length < HubContract.MinTokenLength)
            throw new ArgumentException($"A session token of at least {HubContract.MinTokenLength} characters is required.", nameof(options));

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, options.Port);
            k.Limits.MaxRequestBodySize = 1024 * 1024;
            k.AddServerHeader = false;
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var db = QuizDatabase.Open(options.DbPath);
        if (options.ContentDir is { } dir) ImportBundled(db, dir);
        builder.Services.AddSingleton(new StudyHost(db));

        var app = builder.Build();
        app.UseHubContract(options.Token, options.Origins);

        // Errors the page shows as-is.
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (StudyError ex) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = ex.Status;
                await context.Response.WriteAsJsonAsync(new { ok = false, error = new { code = "study", message = ex.Message } });
            }
            catch (BadHttpRequestException) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { ok = false, error = new { code = "bad_request", message = "The request couldn't be read." } });
            }
        });

        app.MapGet("/health", () => Results.Json(new { status = "ok", app = options.AppId, version = Version }));

        MapUi(app);
        MapApi(app, options.AppId);
        return app;
    }

    private static void ImportBundled(QuizDatabase db, string dir)
    {
        var result = BundledContent.Sync(db, dir);
        if (result is null) return;
        if (result.Report is { } r)
            Console.WriteLine($"Imported bundled content: {r.Added.Count} added, {r.Updated.Count} updated, {r.Retired.Count} retired, {r.Restored.Count} restored, {r.Unchanged} unchanged.");
        else
            Console.Error.WriteLine("Bundled content has issues; not imported:\n" + string.Join("\n", result.Issues));
    }

    private static void MapUi(WebApplication app)
    {
        var files = new Dictionary<string, (byte[] Bytes, string Type)>
        {
            ["/index.html"] = (Embedded("index.html"), "text/html; charset=utf-8"),
            ["/app.js"] = (Embedded("app.js"), "text/javascript; charset=utf-8"),
            ["/hub-kit.css"] = (Embedded("hub-kit.css"), "text/css; charset=utf-8"),
            ["/app.css"] = (Embedded("app.css"), "text/css; charset=utf-8"),
            ["/favicon.svg"] = (Embedded("favicon.svg"), "image/svg+xml"),
        };
        files["/"] = files["/index.html"];

        foreach (var (path, file) in files)
        {
            app.MapGet(path, (HttpContext context) =>
            {
                // Always fresh: an updated install must never run an old script against a new API.
                context.Response.Headers.CacheControl = "no-cache";
                return Results.Bytes(file.Bytes, file.Type);
            });
        }
    }

    private static byte[] Embedded(string name)
    {
        using var stream = typeof(QuizzlerServer).Assembly.GetManifestResourceStream("ui." + name)
            ?? throw new InvalidOperationException($"The UI file {name} isn't embedded in the build.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void MapApi(WebApplication app, string appId)
    {
        var api = app.MapGroup("/api");

        // Token-checked liveness (MyHub's module test calls it to confirm the token is enforced).
        api.MapGet("/status", () => Results.Json(new { ok = true, app = appId, version = Version }));
        api.MapGet("/state", (StudyHost host) => host.GetState());
        api.MapPost("/plan", (StudyHost host, PlanRequest r) => host.Plan(r.Filter, r.Mode));
        api.MapGet("/stats", (StudyHost host) => host.GetStats());

        api.MapPost("/session/start", (StudyHost host, StartRequest request) => host.Start(request.Filter, request.MoreNew, request.Mode, request.Shuffle));
        api.MapPost("/session/end", (StudyHost host) => host.End());

        api.MapPost("/answer/choice", (StudyHost host, ChoiceRequest r) => host.Choose(r.QuestionId, r.Index));
        api.MapPost("/answer/typed", (StudyHost host, TypedRequest r) => host.SubmitTyped(r.QuestionId, r.Text ?? ""));
        api.MapPost("/answer/written", (StudyHost host, TypedRequest r) => host.SubmitWritten(r.QuestionId, r.Text ?? ""));
        api.MapPost("/assess/retry", (StudyHost host, QuestionRequest r) => host.RetryAssessment(r.QuestionId));
        api.MapGet("/lessons", (StudyHost host) => host.Lessons());
        api.MapGet("/lessons/{id}", (StudyHost host, string id) => host.Lesson(id));
        api.MapPost("/lessons/start", (StudyHost host, LessonStartRequest r) => host.StartLesson(r.LessonId ?? "", r.Part ?? ""));
        api.MapPost("/exercise/run", (StudyHost host, CodeRequest r) => host.RunExerciseAsync(r.QuestionId, r.Code ?? ""));
        api.MapPost("/exercise/draft", (StudyHost host, CodeRequest r) =>
        {
            host.SaveDraft(r.QuestionId, r.Code ?? "");
            return Results.Json(new { ok = true });
        });
        api.MapPost("/exercise/give-up", (StudyHost host, CodeRequest r) => host.GiveUp(r.QuestionId, r.Code ?? ""));
        api.MapPost("/complete", (StudyHost host, CompleteRequest r) => host.Complete(r.QuestionId, r.Outcome ?? ""));
        api.MapPost("/flag", (StudyHost host, FlagRequest r) => host.Flag(r.QuestionId, r.Note));

        // Claude's explanation (or a follow-up), streamed as plain text. A failure after streaming has started is sent as
        // a final line starting with the NUL marker (so it can't be confused with the explanation itself).
        // The reply is also kept in the host's thread and keeps going if the page reloads (the page then polls /state);
        // it's only stopped when the question changes.
        api.MapPost("/explain", async (StudyHost host, ExplainRequest r, HttpContext context) =>
        {
            var (request, explainer, turn) = host.PrepareExplain(r.QuestionId, r.Kind);
            var response = context.Response;
            response.ContentType = "text/plain; charset=utf-8";
            response.Headers.CacheControl = "no-store";
            var listening = true;

            async Task Send(string text)
            {
                if (!listening) return;
                try
                {
                    await response.WriteAsync(text, Encoding.UTF8, context.RequestAborted);
                    await response.Body.FlushAsync(context.RequestAborted);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    listening = false; // the page went away; the reply carries on into the thread
                }
            }

            string? error = null;
            try
            {
                await foreach (var chunk in explainer.ExplainAsync(request, turn.Cancel.Token))
                {
                    host.AppendExplain(turn, chunk);
                    await Send(chunk);
                }
            }
            catch (OperationCanceledException)
            {
                error = "Stopped: you moved on to another question.";
            }
            catch (ExplainException ex)
            {
                error = ex.Message;
                await Send("\0" + ex.Message);
            }
            host.FinishExplain(r.QuestionId, turn, error);
        });

        api.MapPost("/explain/forget", (StudyHost host, QuestionRequest r) => host.ForgetExplanations(r.QuestionId));
        api.MapPost("/demo/run", (StudyHost host, DemoRequest r) => host.RunDemoAsync(r.QuestionId, r.Language ?? "", r.Code ?? ""));

        // MyHub's theme (colours, radius, font), so the page matches the hub. Null when MyHub's config can't be read.
        api.MapGet("/theme", () => Results.Json(new { theme = HubTheme.Current() }));
    }
}
