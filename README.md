# Quizzler

A Windows tray app that quizzes you on software engineering (C# first) using spaced repetition.
It sits next to the clock, shows how many questions are due, and reminds you when it's time to study.

## How it works

- **Spaced repetition (SM-2).** Questions you get right come back after longer and longer gaps (1 day,
  6 days, then growing). Questions you miss come back in 10 minutes.
- **Multiple choice first, then typed.** A new question is multiple choice. Once you get it right, next time
  you have to type the answer. Get it wrong and it drops back to multiple choice.
- **Five question types:**
  - *Concept*: short factual answers (`sealed`, `O(log n)`, `Liskov Substitution Principle`).
  - *Predict the output*: read a C# snippet and say what it prints.
  - *Pick the code*: choose the snippet that correctly does something.
  - *Predict the result*: small tables are shown as grids next to a SQL query; say what it returns. After
    answering you see the real result, with the rows that affected it highlighted and the rest dimmed.
    Index questions ask how the database will read a table (full scan, index seek, covering index...) and
    show the real query plan afterwards.
  - *Coding exercises*: LeetCode-style problems in C# (Two Sum, merge intervals, number of islands...) and SQL
    (second-highest salary, latest order per customer...). Write the code in an editor and run the tests as often
    as you like; passing first time counts more than passing after failed runs. Your code runs in a separate
    process, so an endless loop or a stack overflow just fails the test.
- **Choose what to study.** Tray menu → *Choose what to study…*: only multiple choice, only typed, only coding
  exercises, only SQL, or any mix of question types. Questions you leave out stay due for later.
- **Ask Claude what you got wrong.** After a wrong answer, one click (or `X`) sends the question, the right answer
  and your answer (or your code and failing tests) to Claude, which explains the specific misconception. Optional:
  needs an Anthropic API key (Settings → Claude, or `ANTHROPIC_API_KEY`), and costs a cent or two per explanation.
- **Every answer key is checked by running it.** C# snippets are compiled and run with Roslyn, SQL queries
  run in an in-memory SQLite database, and every coding exercise's reference solution must pass its own tests,
  so a wrong answer key fails the build.
- **New-per-day cap** (default 10) so a big batch of new questions doesn't swamp you.

## Requirements

- Windows 10 (1809) or later.
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build.

## Install

```powershell
powershell -ExecutionPolicy Bypass -File tools/install.ps1
```

This publishes the app to `%LOCALAPPDATA%\Programs\Quizzler`, adds a Start Menu shortcut, turns on
"Start with Windows" and launches it. No admin rights needed. Look for the **Q** icon in the tray (it may
be under the `^` overflow arrow). Re-run the script any time to update; your progress is kept.

To give it to someone who doesn't have .NET installed, add `-SelfContained`.

To remove it: `tools/uninstall.ps1` (add `-RemoveData` to delete your progress too).

## In MyHub

Quizzler also runs as a MyHub module: the same quiz (multiple choice, typed recall, SQL grids,
coding exercises, Ask Claude, flags, stats) as a page inside MyHub, sharing the tray app's database and progress.

1. Run `tools/install.ps1`. It also publishes the module to `%LOCALAPPDATA%\Programs\Quizzler\hub`.
2. In MyHub: **Add module** → pick that `hub` folder → approve the command it shows.

Opening it starts `quizzler-web.exe` on a loopback port; MyHub stops it when it closes. Re-running the installer
updates it (reopen the module afterwards). Or add the repo folder itself, as Orpheus Setup suggests:
Orpheus builds it when the source has changed, and otherwise starts the built program straight away.

The page uses the same keys as the quiz window (`1`–`9`, `Enter`, `G`, `E`, `O`, `Y`/`N`, `X`, `F`, `Ctrl+Enter`).
A session survives closing the module: reopen it and you're on the same question, and exercise code is kept as a
draft. "Ask Claude" uses `ANTHROPIC_API_KEY` or the key saved in the tray app's Settings.

## Using the app

- **Tray icon**: the red badge shows how many questions are due. Left-click to start a quiz; right-click
  for Choose what to study, Snooze (1 hour / until tomorrow), Stats, Settings and Exit.
- **Stats**: streak, a calendar of days studied, reviews coming up over the next two weeks, how well you
  remember after each gap (1 day, a week, a month...), progress and accuracy per topic, and the questions you
  keep missing.
- **Reminders**: a notification with **Start quiz** and **Snooze 1 hour** buttons, at most once per
  reminder interval and never during quiet hours (default 22:00–08:00).
- **Settings**: theme (Match Windows / Light / Dark), new questions per day, when a new day starts,
  reminder interval, quiet hours, start with Windows.

### Keyboard shortcuts in the quiz window

| Key | Action |
|---|---|
| `1`–`9` | Pick a multiple-choice option |
| `Enter` | Submit / next question (`Ctrl+Enter` in a multi-line answer) |
| `G` | I guessed (counts as right, but comes back sooner) |
| `E` | Too easy (pushes it further out) |
| `O` | Override: my typed answer was actually right |
| `Y` / `N` | Self-graded questions: I got it / I didn't |
| `X` | Ask Claude what I got wrong |
| `F` | Flag the question as wrong or unclear |
| `Ctrl+Enter` | Coding exercises: run the tests |
| `Esc` | Close (ignored while you're writing code, so a stray press can't lose it) |

## Command line

The installer also puts a `quizzler` CLI in `%LOCALAPPDATA%\Programs\Quizzler\cli`. From the repo:

```powershell
dotnet run --project src/Quizzler.Cli -- quiz       # study in the terminal
dotnet run --project src/Quizzler.Cli -- quiz --types csharp-exercise,sql-exercise   # only coding exercises
dotnet run --project src/Quizzler.Cli -- quiz --style mc                              # only multiple choice
dotnet run --project src/Quizzler.Cli -- stats      # streak, accuracy, forecast, topics, questions you keep missing
dotnet run --project src/Quizzler.Cli -- validate   # check the question bank and run every snippet
dotnet run --project src/Quizzler.Cli -- import     # import content/ into your database
dotnet run --project src/Quizzler.Cli -- flags      # questions you flagged
dotnet run --project src/Quizzler.Cli -- settings   # view or change settings
```

Every database command takes `--db <path>`.

## Your data

Everything is in one SQLite file: `%LOCALAPPDATA%\Quizzler\quizzler.db` (or `$QUIZZLER_DB`). To move your
progress to another PC, close the app and copy that file. The log is `%LOCALAPPDATA%\Quizzler\quizzler.log`.

## Adding questions

Questions live in `content/<area>/<topic>.json` and follow `schema/questions.schema.json` (VS Code gives
autocomplete and validation). Most are generated with Claude: the authoring rules are in
[docs/question-authoring.md](docs/question-authoring.md), so asking Claude Code to "add 10 questions on C# generics" follows them.

```json
{
  "id": "cs-linq-0007",
  "type": "predict-output",
  "topic": "csharp/linq",
  "difficulty": 3,
  "tags": ["linq", "deferred-execution"],
  "prompt": "What does this print?",
  "code": "var list = new List<int> { 1, 2 };\nvar q = list.Select(x => x * 10);\nlist.Add(3);\nConsole.WriteLine(q.Count());",
  "answer": "3",
  "distractors": ["2", "0", "Throws InvalidOperationException"],
  "explanation": "Select is deferred, so the query runs when Count() is called, after 3 was added."
}
```

After adding questions:

```powershell
dotnet test --filter ContentBankTests              # validates and runs every snippet
powershell -ExecutionPolicy Bypass -File tools/install.ps1   # the installed app imports new content on launch
```

Never change an existing question's `id`: your progress is stored against it.

## Project layout

```
src/Quizzler.Core        Models, grading, SM-2 scheduler, session planning, notification policy
src/Quizzler.CodeRunner  Roslyn snippet runner, coding-exercise runner, answer-key verifier
src/Quizzler.Sandbox     Runs exercise code in its own process
src/Quizzler.Ai          "Ask Claude what I got wrong" (Anthropic C# SDK)
src/Quizzler.Data        SQLite store and migrations
src/Quizzler.Cli         The quizzler command
src/Quizzler.App         WPF tray app (net10.0-windows)
src/Quizzler.Web         MyHub module: loopback web backend + the quiz page (hub contract v1)
manifest.json            MyHub manifest for running the module from this checkout
tests/Quizzler.Tests     Unit, integration and question-bank tests
content/                 The question bank
schema/                  JSON Schema for question files
tools/                   install / uninstall / icon scripts
```

```powershell
dotnet build
dotnet test
```

## Roadmap

- More questions and coding exercises (questions are cheap to add and the tests check every one).
- Hidden test cases for exercises, and timing/complexity checks.
- Use the review history for a smarter scheduler (FSRS).
