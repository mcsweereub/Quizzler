# Question and lesson authoring guide

Read this before adding or editing anything in `content/`, fixing flagged questions or improving weak ones.

## Fixing flagged questions

When asked to fix flags: run `quizzler flags`, find each id in content/, fix it, run `quizzler validate`,
then `quizzler import`, then `quizzler flags --resolve <id>` for each fixed question.

## Learning model (important context when writing questions)

- Every question is first asked as **multiple choice** (answer + 3 random distractors, shuffled).
- Once answered correctly, it's asked as **typed recall** next time (no options shown).
- A wrong answer in either mode drops it back to multiple choice; SM-2 sets the intervals.
- So every question must work in BOTH modes: the distractors must be plausible, AND the answer must be
  something a person could reasonably type (or the question is marked `"recall": "self"`).
- Exceptions: `write-code` exercises are always written and graded by running them, and `scenario` questions are
  always written and marked against a rubric, by Claude (the tray app has the user self-grade; see below). Both only
  come with the Mixed style.
- Lessons give a topic depth before the quiz: a long read with a stepped diagram, then a written scenario check, then
  the quiz questions that reinforce it.
- The user can study a subset (e.g. only multiple choice, only SQL, only coding exercises), so every question must
  stand on its own.

## Improving weak questions

When asked to improve weak questions: `quizzler stats` lists "questions you keep missing" with ids and the last
wrong answer. Reword or split them (new id if the meaning changes), or add `accepted` forms if the grader was
overridden.

## Question rules

Follow this exactly when generating questions. After writing, ALWAYS run
`dotnet test --filter ContentBankTests` and fix every failure before finishing.

### File format

One file per topic: `content/<area>/<topic>.json`, e.g. `content/csharp/linq.json`. Add to an existing
file if the topic exists. A new file needs a display name in `src/Quizzler.Core/Questions/TopicCatalog.cs` (and a new
area needs adding to a category there), or ContentBankTests fails. New files start with:

```json
{
  "$schema": "../../schema/questions.schema.json",
  "questions": [ ... ]
}
```

### Fields

| Field | Required | Notes |
|---|---|---|
| `id` | yes | `<area>-<topic>-NNNN`, e.g. `cs-linq-0007`. Continue numbering from the highest existing id in that topic. **Never change or reuse an id**: the user's progress is keyed on it. |
| `type` | yes | `concept`, `predict-output`, `pick-the-code`, `predict-result`, `write-code` or `scenario` (see below). |
| `topic` | yes | Matches the file path: `csharp/linq`. |
| `difficulty` | yes | 1-5, see scale below. |
| `tags` | recommended | Lowercase, hyphenated: `["linq", "deferred-execution"]`. |
| `prompt` | yes | The question. Markdown inline code with backticks is fine. |
| `code` | predict-output, predict-result (optional otherwise) | C# shown with the prompt, or the SQL query for predict-result. |
| `setup` | predict-result only | SQL that creates and fills the tables. Shown to the user as grids. |
| `expect` | predict-result only, optional | `"row-count"` when the answer is just the number of rows; `"table-access"` for how the query plan reads a table; default is the rows. |
| `planTable` | table-access only, optional | Which table the plan question is about, as named in the plan (its alias). Needed for multi-table queries. |
| `answer` | yes | The single canonical correct answer. |
| `accepted` | optional | Other typed forms that should count as correct: abbreviations, synonyms. Case, whitespace, surrounding backticks/quotes, trailing `.` and trailing `()` are already ignored, so don't list those variants. |
| `distractors` | yes (not write-code/scenario) | 3 is ideal (2-5 allowed). Up to 3 are shown at random. write-code and scenario have none. |
| `passage` | scenario only | The situation to analyse (≥ 150 chars; plain paragraphs, `- ` lists allowed). |
| `rubric` | scenario only | 2-6 key points a good answer makes (each ≤ 200 chars). |
| `language` | write-code only | `csharp` or `sql`. |
| `starter` | write-code, optional | What the editor starts with (C#: the method signature, empty body). Must not already pass. |
| `tests` | write-code C# only | `[{ "call": "TwoSum(new[] { 2, 7 }, 9)", "expect": "new[] { 0, 1 }", "unordered": false }]` |
| `helpers` | write-code C#, optional | Types/methods both the user's code and the tests can use (e.g. `ListNode`, `FromArray`). |
| `explanation` | yes | 1-3 sentences: why the answer is right, and why the most tempting wrong answer is wrong. |
| `recall` | optional | `"self"` when the answer can't be graded by text match (see below). |

Area prefixes for ids: `cs` = csharp, `dotnet` = runtime/BCL/tooling, `design` = SOLID/patterns,
`dsa` = data structures & algorithms, `sql`, `web`, `git`. Add new ones as needed and list them here.

### Question types

#### `concept`
A factual question with a **short** answer. Exact-graded answers must be ≤ 60 characters. Aim for a term,
keyword, type name, or Big-O, e.g. `sealed`, `Boxing`, `O(log n)`, `Liskov Substitution Principle`.
- If the natural answer is a sentence (an "explain the difference" question), set `"recall": "self"`.
  In typed mode the user writes their attempt, sees the answer, and grades themselves.
- Prefer phrasing that has one defensible answer. "Which keyword..." beats "What's a good way to...".

#### `predict-output`
`code` is a complete C# program written as **top-level statements**: what does it print?
- These usings are implicit; don't write them: `System`, `System.Collections.Generic`, `System.IO`,
  `System.Linq`, `System.Text`, `System.Threading`, `System.Threading.Tasks`.
- Types (classes, records, structs) and local functions go AFTER the top-level statements.
- `answer` is the exact output, lines separated by `\n`. Comparison is case-sensitive (C# prints `True`/`False`);
  trailing whitespace and trailing newlines are ignored.
- The program must finish normally. If the point is an exception, catch it and print something
  (e.g. `catch (InvalidOperationException) { Console.WriteLine("Exception"); }`). Unhandled exceptions fail verification.
- Output must be **deterministic**: no `Random` without a seed, no timing races, no `DateTime.Now`, no
  `GetHashCode()` values, no unordered `HashSet`/`Dictionary` enumeration you're relying on, no thread-ordering
  races. Culture is invariant (`1.5`, not `1,5`).
- Keep snippets short (≤ 20 lines). One concept per snippet.
- Distractors are outputs from a plausible *misconception* (e.g. thinking structs are copied by reference).
  `"Compile error"` or `"Throws InvalidOperationException"` are fine as distractors when plausible.
- **The test suite compiles and runs every snippet and fails if the output doesn't match `answer`, or if a
  distractor matches.** If you're unsure what something prints, the test is the source of truth: fix the
  answer, not the test.

#### `pick-the-code`
"Which code correctly does X?" The `answer` and `distractors` are code snippets.
- Snippets need not be complete programs; they are not executed.
- Distractors should be *subtly* wrong (sequential instead of concurrent, off-by-one, wrong overload,
  O(n²) when asked for efficient), not obviously broken syntax.
- Typed recall defaults to self-graded, so no need to set `recall`.

#### `predict-result` (SQL)
`setup` creates and fills small tables; `code` is a query; what does it return? The app shows the tables as
grids, and after answering shows the real result and highlights which rows affected it.
- **Dialect is SQLite** (in-memory). Joins, CTEs, window functions, GROUP BY/HAVING, UNION/INTERSECT/EXCEPT,
  NULL semantics and subqueries all behave like SQL Server/PostgreSQL. Don't use `TOP`, `ISNULL`, `GETDATE()`,
  `NOLOCK` or other engine-specific syntax: write those as `concept` questions instead.
- Keep tables tiny (2-6 rows, 2-4 columns) and reuse a familiar shape (Customers/Orders, Employees with ManagerId)
  so the user reads the data, not the schema. Use `INTEGER PRIMARY KEY` ids so rows are easy to refer to.
- `answer`: one row per line, values separated by `, `, `NULL` for nulls, `(no rows)` for an empty result.
  No header row. Reals print shortest form (`4`, `2.5`). Grading ignores case, spacing, quotes and blank lines,
  but not row order.
- **Multi-row answers need `ORDER BY`** (the verifier enforces it), because SQL doesn't guarantee row order.
- For "how many rows?" questions set `"expect": "row-count"` and make `answer` the number; no ORDER BY needed.
- **Index / query-plan questions**: set `"expect": "table-access"`. `setup` adds `CREATE INDEX` statements (the app
  lists each table's primary key and indexes under its grid). The answer and distractors must come from this
  vocabulary, which the verifier checks against SQLite's `EXPLAIN QUERY PLAN`: `Full table scan`, `Full index scan`,
  `Covering index scan`, `Index seek`, `Covering index seek`, `Primary key seek`. After answering, the app shows the plan.
  - If the query reads more than one table, set `"planTable"` to the name the plan uses: **the alias** if the
    query has one (`"o"` for `Orders o`).
  - Don't guess plans: the optimiser can surprise you (e.g. join order flips depending on the WHERE clause, or
    `SELECT *` on a table whose columns are all in an index is "covering"). Write the question, run validate, and
    rewrite the question if the real plan isn't the one you meant to teach.
  - SQLite has no statistics here, so it uses an index whenever it can. Don't write questions about selectivity,
    parameter sniffing, key lookups vs scans by cost, or `LIKE 'abc%'` seeks (SQLite's case-insensitive LIKE won't
    seek a normal index). Those stay as `concept` questions.
  - Good topics: functions on columns (sargability), leading wildcards, composite index column order, covering
    vs non-covering, expression indexes, indexing foreign keys for joins, primary-key lookups.
- The best questions are the classic traps where seeing the rows helps: LEFT JOIN + WHERE on the right table,
  `NOT IN` with a NULL, `COUNT(*)` vs `COUNT(col)`, join fan-out inflating SUM, `<>` excluding NULLs.
- Distractors are results from a specific misconception (inner instead of left join, filtering before grouping).
- **The test suite runs every query and fails if `answer` doesn't match, a distractor matches, or the SQL errors.**

#### `write-code` (coding exercises, LeetCode-style)
The user writes code in an editor and runs it as often as they like; it's graded by running it. Never multiple choice,
so no `distractors`/`accepted`/`recall`. `answer` is the reference solution, shown after passing or giving up.
Files: `dsa/exercises.json` (algorithms, `dsa-exercises-NNNN`), `csharp/exercises.json` (language features),
`sql/exercises.json`.
- **C#** (`"language": "csharp"`): the user writes methods (or LeetCode's `public class Solution { ... }`); their code
  is placed inside `partial class Solution`, so tests can call private and instance methods. `starter` is the
  signature with an empty body. Each test's `call` is a C# expression (or statements ending in `return x;`), `expect`
  an expression; both are compared by printed form: collections as `[1, 2]` (nested too), dictionaries sorted by key,
  strings quoted, bools lowercase. `"unordered": true` sorts the top level of a collection result. To make inner
  order irrelevant too, normalise in the call (`.Select(g => g.Order().ToArray())`).
  - Put the tricky edge cases in the tests (empty input, all negative, duplicates, the case that breaks the naive
    approach) and say in the prompt when efficiency matters; a big input (e.g. `ClimbStairs(45)`) makes an
    exponential solution time out after 10 s.
  - Test exceptions with a block: `"try { F(null); return \"none\"; } catch (ArgumentNullException) { return \"ArgumentNullException\"; }"`.
  - Use `helpers` for shared types (`ListNode` + `FromArray`/`ToArray`), not the starter.
  - Usings from the predict-output list are implicit. Avoid floating-point results (print form must match exactly).
- **SQL** (`"language": "sql"`): `setup` builds the tables (shown as grids); `answer` is the reference query. The
  user's query must return the same values in the same number of columns (names don't matter). Row order only
  matters when the reference query has a top-level ORDER BY, so say "ordered by X" in the prompt when it does.
  Put the trap in the data (a NULL in a NOT IN subquery, a tie for top salary, a customer with no orders).
- The verifier runs every reference solution against its tests and fails if one doesn't pass, if a SQL reference
  returns no rows, or if the starter already passes.
- Prompts: **bold** the problem name, then say exactly what to return. Explanation: the key idea plus the bug most
  people hit (which a test should catch).

#### `scenario` (written analysis, marked by Claude)
"Read this situation and answer in writing." Files: any topic file (so far `design/architecture.json`,
`design/microservices.json`). No `distractors`/`accepted`/`recall`.
- `passage`: a concrete, realistic situation (a team, a system, an incident) with enough detail to reason about, not a
  textbook definition. 120-250 words is the sweet spot.
- `prompt`: one clear question about the passage ("What's going wrong, and what would you change?").
- `rubric`: the 2-6 points a good answer must make, each independently checkable ("Names the outbox pattern to publish
  reliably after the local commit"). Claude marks right (all/nearly all), partly (some), wrong (misses the core).
- `answer`: a model answer of a few sentences, shown after marking. It must differ from the passage.
- `explanation`: the principle the scenario tests, in 1-3 sentences.

### Lessons (`lessons` array in a topic file)

A lesson is the deep read that a topic starts with. Shape:
`{ id: "<area>-<topic>-lNN", topic, title, summary, minutes, sections: [{heading, text}], diagram, checks: [ids],
questions: [ids] }`.
- `sections`: ≥ 2; `text` is paragraphs separated by blank lines, `- ` / `1. ` lists, inline `code`/**bold**. Explain the
  process and *why*, with a running example, not a list of definitions.
- `diagram`: `nodes [{id, label, x 0-5, y 0-4, kind service|store|queue|client|note}]` (no two in the same cell),
  `edges [{from, to, label?, dashed?}]`, `steps [{caption, highlight: [node ids or "from>to" edge keys], bad?}]` (≥ 2;
  each step's caption narrates one moment of the process; `bad: true` shows a failure in red), optional `after` (the
  section number, from 1, that the diagram is shown after; default 1). Keep labels short (≤ ~22 chars) and leave a column between busy nodes.
- `checks`: `scenario` question ids in the same topic, answered right after reading.
- `questions`: existing quiz question ids (any topic) that reinforce the lesson; reading it puts them first among new
  questions.
- The validator checks ids, topic, references, diagram ranges/overlaps and step highlights. Look at the diagram in the
  hub (headless Edge screenshot) before finishing: labels collide easily.

### Difficulty scale

1. Junior fundamentals anyone using C# daily knows (value vs reference, `string` immutability).
2. Solid working knowledge (LINQ basics, `out` vs `ref`, common collections and their Big-O).
3. Mid-level / interview staples (deferred execution, async ordering, `new` vs `override`, deadlocks).
4. Senior: subtle runtime behaviour (initialisation order, `ConfigureAwait`, GC generations, `Span<T>`).
5. Expert / obscure edge cases. Use sparingly.

Aim for a spread weighted to 2-3 in every batch.

### Quality rules

- **Correctness over volume.** Don't invent APIs. Target modern C# (.NET 8+, C# 12) and say so in the
  explanation if behaviour changed between versions (e.g. default interface methods in C# 8).
- Distractors must be plausible to someone with a specific misconception, never joke answers.
  Distractors must not be correct under any reasonable reading.
- The prompt must make sense *without* the options (typed mode hides them). Avoid "Which of these...".
- Don't duplicate an existing question's core idea. Check the topic file first; a different angle on the
  same concept (concept vs predict-output) is fine and encouraged.
- Use British/Australian or US spelling consistently within a question; no need to be strict across questions.

### Workflow for generating a batch

1. Read the existing topic file(s) to find the next id and avoid duplicates.
2. Write the questions.
3. Run `dotnet run --project src/Quizzler.Cli -- validate` (or `dotnet test --filter ContentBankTests`).
4. Fix failures. For predict-output mismatches, the message shows what the code actually printed.
   Decide whether the answer key or the snippet is wrong, and re-check the explanation still matches.
5. Report how many questions were added per topic and difficulty, and remind the user to run
   `quizzler import` (don't import into their real database yourself unless asked).
