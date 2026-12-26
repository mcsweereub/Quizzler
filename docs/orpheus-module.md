# Orpheus module (src/Quizzler.Web)

Read this before changing the web module, either manifest, or study behaviour (which the module mirrors).
"MyHub" is Orpheus's old name; code and comments still use it.

Orpheus (formerly MyHub; C:\Code\Orpheus, the user's app launcher) hosts "modules": programs with a web UI, shown in an embedded WebView2.
Its contract v1 (same as TheInformantGUI's `hub/contract.py`) is implemented in `HubContract.cs`, and must keep holding:
- Listens on 127.0.0.1 only, on `--port`. `GET /health` → `{"status":"ok","app":<id>,"version":...}`, no token.
  **`app` must equal the manifest's id** (MyHub refuses otherwise), hence `--app-id quizzler-dev` in the dev manifest.
- Every other request needs `X-Hub-Token` = env `HUB_TOKEN` (≥ 16 chars), never accepted in a URL. Only the page shell
  (`/`, `/index.html`, `/app.js`, `/hub-kit.css`, `/app.css`, `/favicon.svg`) is open. The page reads the token from `#token=` once,
  keeps it in sessionStorage, clears the fragment. Non-loopback Host → 421. CORS only for `HUB_ORIGIN` origins.
  CSP self-only (no inline scripts, no external anything), nosniff, no-referrer, `no-store` on /api. `GET /api/status`
  is the token-checked ping MyHub's module test uses.
- Manifests: `src/Quizzler.Web/hub/manifest.json` (kind exe, copied by install.ps1 to `...\Programs\Quizzler\hub`) and
  the repo-root `manifest.json` (kind dotnet). MyHub pins a hash of the approved manifest: any edit makes the user
  re-approve it, so don't touch them casually. The token must never appear in `command` (MyHub rejects it).

Structure: `QuizzlerServer.Build` (pipeline + endpoints), `StudyHost` (the one session, server-side, so a reload or a
reopened module resumes on the same question with the same options; every mutating call names the question id and
gets 409 if it's stale), `Dtos.cs`, `ui/` (embedded resources: index.html, app.js, app.css, and hub-kit.css, a copy of Orpheus's `hub-kit/hub-kit.css` (change it there and copy it again); plain script, no build;
markdown is HTML-escaped before the `code`/**bold**/*italic*/fence subset is applied). StudyHost mirrors
`QuizViewModel`'s rules (default outcome, exercise "struggled" after failed runs, drafts in `draft:<id>`, the
`session_filter` / `practice_filter` settings). If you change study behaviour in the app, change it here too.
The page has Today / Practice / Stats tabs. `POST /api/plan {mode: daily|practice, filter: {style, kinds, topics}}` gives
the counts and the category → topic tree with per-topic counts; `POST /api/session/start {filter, mode, shuffle,
moreNew}` starts either kind. The other mode's tab is disabled while a session runs.

Learn tab (lessons): `GET /api/lessons` (category → topic → lesson summaries with opened/read state), `GET
/api/lessons/{id}` (the full lesson; marks it opened), `POST /api/lessons/start {id, part: check|quiz}` (marks it read,
then runs a practice-style session over just the lesson's check scenarios or its reinforcing questions via
`SessionFilter.QuestionIds`; doesn't save `practice_filter`; mode "lesson"). The page draws the diagram as SVG on a
grid (x 0-5, y 0-4) and steps through it (Back/Play/Next, ←/→): each step highlights nodes and `from>to` edges, `bad`
steps are red, nodes/edges before `after` are faded. A lesson that's been read puts its questions first among new
questions in daily sessions (`IQuizStore.GetReadLessonQuestionIds` → `SessionPlanner.Plan(firstNew)`).
Scenarios in the hub: `POST /api/answer/written {questionId, text}` (≥ 5 words) starts Claude marking in the background
(`StudyHost.StartAssessCore`, cancelled when the question changes); the page polls `/api/state` and shows the verdict,
feedback, rubric ✔/✘ and model answer; `POST /api/assess/retry` re-asks after a failure. Claude's verdict becomes the
review's `grade` (right → Right, partly → Hard, wrong → Again) and the user can override it (1/2/3). Without Claude the
user self-grades against the rubric.

Claude in the hub: StudyHost keeps the current question's explanation thread (first reply, then follow-ups; max
`MistakePrompt.MaxTurns`; a failed turn can be re-asked; cleared and cancelled when the question changes). The thread
is loaded from the saved explanations when the question is shown, and each finished reply is saved
(`QuizDatabase.SaveExplanation`); `POST /api/explain/forget` deletes them (the page's Regenerate). The page shows it as an
"Extended explanation" drop-down inside the answer card: saved replies start closed, new ones open. `POST
/api/explain {questionId, kind: first|more-examples|deeper|both}` streams text and keeps writing into the thread if the page
goes away; the page polls `/api/state` while a turn is running. `POST /api/demo/run` runs a code block from a reply: C# via
`DemoRunner` (the Sandbox process, 10 s), SQL via `SqlSandbox.RunScript` (in-memory, interrupt timer), one at a time.
Look: inside Orpheus the hub hands the page its theme; opened on its own, `GET /api/theme` returns MyHub's theme, read-only from MyHub's config.json (`HubTheme`, validated, Midnight
fallback); app.css uses it as `--hub-*` variables and reloads it when the page becomes visible.

Testing: `tests/Quizzler.Tests/Web` (StudyHost rules, contract helpers, a real loopback server on a free port).
Headless checks are safe here: run `quizzler-web.exe --port <p> --db <scratch>` with `HUB_TOKEN` set and curl it;
render the page with headless Edge (`msedge --headless=new --user-data-dir=<scratch> --screenshot=...
"http://127.0.0.1:<p>/#token=..."`), no window appears. MyHub's own check (Debug build, windowless):
`ORPHEUS_DATA=<scratch> QUIZZLER_DB=<scratch.db> Orpheus.exe --moduletest <module folder> <out dir>`. Always set both
variables so neither Orpheus's config nor the user's Quizzler database is touched. Quizzler itself still reads
`MYHUB_DATA` (not `ORPHEUS_DATA`) to find the hub's config for the theme and Claude path (`HubPaths`).
