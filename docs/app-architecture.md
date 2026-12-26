# Project details and app architecture

Read this before changing code under `src/` (apart from the web module's own details, in
`docs/orpheus-module.md`). The short rules are in `CLAUDE.md`.

## Projects

```
src/Quizzler.Core        Models, grading, SM-2 scheduler, session planning, QuizService (the study loop
                         every front end shares). TopicCatalog: categories → areas → topics, with display names.
                         No UI, no database.
src/Quizzler.CodeRunner  Roslyn: compiles + runs C# snippets; ContentVerifier checks predict-output and
                         predict-result answer keys and write-code reference solutions. ExerciseRunner grades
                         write-code exercises: user code goes inside `partial class Solution`, generated test calls
                         go in another part, and it runs in a separate Quizzler.Sandbox process (SandboxProcess) with
                         a 10 s limit, so endless loops / stack overflows / Environment.Exit can't hurt the app.
src/Quizzler.Sandbox     Tiny exe (no deps) that loads one compiled exercise and runs it. Referenced by CodeRunner
                         so it's copied next to the app, the CLI and the tests. Not a security boundary.
src/Quizzler.Ai          Optional Claude features: an "extended explanation" of any question's concept (never of the user's
                         answer, so it can be saved and reused) in four bold-labelled sections: Context, Explanation (with a
                         code demo), Common mistakes, Real-world impact. Follow-ups (ExplainKind: more examples / deeper /
                         both, with the earlier replies as history). MistakePrompt builds the prompt (pure; asks for runnable
                         ```csharp / ```sql demos, ```text diagrams). Explainers.Choose picks **Claude Code first** (ClaudeCodeExplainer: the user's local
                         `claude -p` on their subscription, as MyHub does: no tools, no MCP, no session, in
                         %LOCALAPPDATA%\Quizzler\claude-sandbox; ClaudeCodeLocator finds claude.exe like MyHub, incl. its
                         Settings → Claude path; model from HUB_CLAUDE_MODEL), else the API (ClaudeMistakeExplainer, Anthropic
                         C# SDK, claude-opus-5-5, medium effort). ApiKeyStore: ANTHROPIC_API_KEY env var, else a key saved in
                         Settings, DPAPI-encrypted per Windows user in the settings table.
                         AnswerAssessor marks a written `scenario` answer against its rubric: a one-shot
                         `IMistakeExplainer.AskAsync(system, message)` call that must reply with JSON {verdict right|partly|wrong,
                         points[] (one bool per rubric point), feedback}; `Parse` is tolerant (padding, verdict aliases) and
                         throws ExplainException on garbage.
src/Quizzler.Data        SQLite store (QuizDatabase implements Core's IQuizStore). Imported questions,
                         cards (progress), review log, flags, settings. Migrations via PRAGMA user_version.
                         SqlSandbox: runs a predict-result question's setup + query in in-memory SQLite, and works
                         out which setup rows affect the result (delete each in a savepoint, re-run, compare).
                         Used by the verifier, the CLI quiz and the app (SqlTableView draws the grids).
src/Quizzler.Cli         `quizzler` command: quiz, stats, validate, import, flags, settings.
src/Quizzler.App         WPF tray app (net10.0-windows): tray icon with due-count badge, reminder
                         notifications, quiz window, start with Windows. Ships content/ and auto-imports it.
src/Quizzler.Web         MyHub module (`quizzler-web.exe`): ASP.NET Core loopback backend + a no-build vanilla JS page.
                         Same database as the app (client "hub"). See `docs/orpheus-module.md`.
tests/Quizzler.Tests     Unit + integration tests, and ContentBankTests (validates and executes content/).
manifest.json            Orpheus manifest for this folder (built from the checkout when it changes; id quizzler-dev).
content/<area>/<topic>.json   The question bank (source of truth for questions).
schema/questions.schema.json  JSON Schema for content files (editor validation/autocomplete).
tools/                   install.ps1 / uninstall.ps1 (per-user install), package.ps1 (portable zip in dist/), make-icon.ps1 (regenerates the .ico).
```

## App architecture

- `App.xaml.cs`: lifetime. Single instance per database (`SingleInstance`); a second launch signals the
  first to open its window. A 1-minute `DispatcherTimer` calls `Refresh()`: due counts → tray badge/tooltip,
  and `NotificationPolicy.ShouldNotify` (Core, unit-tested) decides on reminders.
- `--background` = tray only (used by the Run-key startup entry). `--db <path>` = alternate database.
- `QuizViewModel` wraps Core's `StudySession` (which holds all the session logic and is unit-tested);
  `QuizWindow` is XAML + keyboard shortcuts only. Options come in a `QuizOptions` record (filter, API key, drafts...).
- Choosing what to study: tray "Choose what to study…" or the end screen opens `SessionPickerViewModel`: Today or
  Practice, topics (categories that open into topics), answer style + question kinds, live counts. Core's
  `SessionFilter` (style, kinds, topics) does the filtering in `SessionPlanner`; questions are never asked in a style
  other than their scheduled stage, and exercises only come with the Mixed style. The last daily choice is saved in
  settings (`session_filter`), the last practice choice in `practice_filter` (plus `;order=shuffle`; shared with the
  hub). A plain tray click is always "everything due".
- Two ways to study (`SessionMode`), same rules in app, hub and CLI:
  - **Daily** (`SessionPlanner.Plan`): due reviews + today's new questions (new-per-day limit, "learn more" past it).
  - **Practice** (`SessionPlanner.PlanPractice`, `quizzler quiz --practice`): every question in the filter, no limit,
    ordered due → new (easiest first) → learned (soonest due), or shuffled. A miss comes back `StudySession.RetryGap`
    (4) questions later, at most `MaxRetries` (3) times, unless the style filter rules out its new stage. New questions
    answered in practice are learned for real (they count toward the day's new allowance).
  - **Early reviews** (`ReviewEngine.IsEarly`: not new, not yet due), which practice produces: a right answer keeps the
    schedule (only moves the stage to Typed, `ApplyEarly`), a wrong one lapses as normal. Still logged as a review.
- Topics: `TopicCatalog` puts each area (`csharp`, `sql`...) in a category (Computer science, C# & .NET, Architecture &
  design, Databases, Web & tools) and names each topic. **A new content file or area needs an entry there**
  (ContentBankTests fails otherwise).
- Coding exercises: `CodeEditor` (editable AvalonEdit) → Run (Ctrl+Enter) → `ExerciseRunner`. Unlimited runs; passing
  first time = Right, after failed runs = Hard (compile errors don't count). Unsubmitted code is kept as a draft in
  settings (`draft:<question id>`, shared with the CLI). Events: `exercise_run`, `explanation_requested`.
- Extended explanation (Claude): button / X after any answer (right or wrong), shown in an Expander under the card's
  explanation. The reply is markdown with fenced code blocks (a demo and maybe an ASCII diagram); `Views/MarkdownView`
  renders them as highlighted CodeViewers. Uses Claude Code if installed, else the API key (Settings → Claude).
  **Replies are saved** (`explanations` table, schema v3, keyed on question id + content hash, shared by app, CLI and
  hub): a question that's been explained shows the saved text collapsed and never calls Claude again (X toggles it).
  Follow-up buttons, Regenerate and running demos are hub-only so far.
- Scenario questions (`scenario`, written analysis of a passage): the app shows them as a multi-line typed question
  (passage, then the prompt) and the user **self-grades** against the key points and model answer. The hub and CLI have Claude mark them
  (`AnswerAssessor`), else self-grade. Lessons are hub-only so far.
- New-per-day only paces studying: the finished/empty screen offers "Learn N more new" (`QuizService.PlanSession(filter,
  moreNew: true)`, a day's batch past the limit, as often as wanted). Same in the hub and `quizzler quiz --more-new`.
- `StartupRegistration`: HKCU Run key. **Dev builds (running from bin\Debug|Release) never touch it
  automatically**; only an installed copy enables it on first run.
- `BundledContent` (in Quizzler.Data; the app's `Services/BundledContent` just logs): imports content shipped next to
  the exe when its fingerprint changes. The fingerprint setting is shared with the MyHub backend.
- Notifications (`Services/Notifiers.cs`): `ToastNotifier` uses the Windows App SDK (`Microsoft.WindowsAppSDK.Foundation`,
  bundled self-contained, so no runtime install) for toasts with "Start quiz" / "Snooze 1 hour" buttons.
  Falls back to `BalloonNotifier` (H.NotifyIcon tray balloons) if the SDK can't initialise. Button clicks
  arrive on a background thread → marshalled to the dispatcher. A click while the app isn't running launches
  it; `ToastNotifier.GetLaunchAction()` reads which button. `--unregister-notifications` removes the registration.
- Theming (`Services/ThemeService.cs`): System/Light/Dark. Sets `Application.ThemeMode` (Fluent) and swaps
  `Themes/Light.xaml` ↔ `Themes/Dark.xaml`. **App colours must be referenced with `DynamicResource`**, and every
  key must exist in both files. Code blocks recolour via `CodeHighlighting` (a dark copy of AvalonEdit's C# scheme).
- Pack URIs must be assembly-qualified (`pack://application:,,,/Quizzler.App;component/...`).
- Settings window (`SettingsWindow` + `SettingsViewModel`): theme (live preview, Cancel reverts), study and
  notification settings, start with Windows. Theme is stored in the `settings` table under key `theme`.
- Stats window (`StatsWindow` + `StatsViewModel`, charts in `Views/StatsCharts.cs`): tray menu "Stats…" and the
  end-of-session screen. All numbers come from Core's `StatsCalculator` (pure, unit-tested); `quizzler stats` prints
  the same report. Heatmap colours are `HeatLevel0..4Brush` (single hue; brighter = more in dark mode).
- Log: `%LOCALAPPDATA%\Quizzler\quizzler.log`.

### Testing the app yourself

**Never launch the app's windows on the user's desktop.** A process started from the foreground app gets
keyboard focus even with `ShowActivated=false`, so the user's typing lands in the quiz (this happened: it
recorded their keystrokes as answers and triggered shortcuts). Safe options:
- Logic: unit-test `StudySession`, `NotificationPolicy`, etc. in Core.
- Visuals: render off-screen. Build a scratch harness that references Quizzler.App, does `new App()` +
  `InitializeComponent()`, applies a theme, builds the window with a scratch-DB view model, detaches
  `window.Content`, measures/arranges and renders it with `RenderTargetBitmap`. **Never pump the dispatcher
  in the harness**: `Application`'s constructor queues `OnStartup`, which would start the real app against the
  user's real database (also happened).
- Background-only checks (`--background --db <scratch>`) show no window; read the log for notifications.
- If a visible run is unavoidable, ask the user first. Use `--db <scratch>` and `--no-activate`.
Don't capture the whole screen; it may contain the user's private windows.
