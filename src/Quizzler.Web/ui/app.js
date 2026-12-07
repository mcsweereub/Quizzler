// Quizzler as a MyHub module. Plain script, no build step, no dependencies.
//
// Security: MyHub opens  /#token=<session token>. The token is read from the fragment once (never sent in a URL),
// kept in sessionStorage so a reload works, and sent only in the X-Hub-Token header. All text from the server is
// inserted as text, except prompts/explanations, which are HTML-escaped before the small markdown subset is applied.
'use strict';

const TOKEN_KEY = 'quizzler.token';
const TOKEN_RE = /^[A-Za-z0-9_-]{16,128}$/;
const token = readToken();
const root = document.getElementById('app');

let state = null;          // the last StateDto from the server
let view = 'study';        // 'study' | 'stats'
let stats = null;
let busy = false;
let notice = null;         // { kind: 'error' | 'info', text }
let picker = null;         // { style, kinds: Set, plan }
let live = null;           // the Claude reply this page is streaming: { questionId, kind, text, error, controller }
const demoRuns = new Map(); // "<question id>:<turn>:<block>" -> { running, result, error }
let pollTimer = 0;         // while a reply started elsewhere (before a reload) is still being written
let flagging = false;
let runError = null;       // message under the editor ("Write some code first.")
let editor = null;         // { questionId, code, scroll }
let typed = null;          // { questionId, text }
let focusedFor = '';       // phase + question id that has had its initial focus
let draftTimer = 0;

function readToken() {
  const hash = new URLSearchParams(location.hash.slice(1));
  const fromHash = hash.get('token');
  if (fromHash && TOKEN_RE.test(fromHash)) {
    try { sessionStorage.setItem(TOKEN_KEY, fromHash); } catch { /* storage off: this page load still works */ }
    history.replaceState(null, '', location.pathname + location.search);
    return fromHash;
  }
  try {
    const saved = sessionStorage.getItem(TOKEN_KEY);
    return saved && TOKEN_RE.test(saved) ? saved : null;
  } catch {
    return null;
  }
}

// ------------------------------------------------------------------ server

class ApiError extends Error {
  constructor(message, status) { super(message); this.status = status; }
}

async function api(path, body) {
  const headers = { 'X-Hub-Token': token };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  let res;
  try {
    res = await fetch(path, { method: body === undefined ? 'GET' : 'POST', headers, body: body === undefined ? undefined : JSON.stringify(body) });
  } catch {
    throw new ApiError("Can't reach Quizzler's backend. If MyHub stopped it, restart the module.", 0);
  }
  const data = await res.json().catch(() => null);
  if (res.status === 401) throw new ApiError('This page has an old session token. Reload the module from MyHub.', 401);
  if (!res.ok) throw new ApiError(data?.error?.message || `Request failed (${res.status}).`, res.status);
  return data;
}

async function refresh() {
  try {
    state = await api('/api/state');
    if (state.phase === 'home') await loadPlan();
  } catch (e) {
    notice = { kind: 'error', text: e.message };
  }
  render();
}

/** Runs a state-changing call; the answer is the new state. */
async function act(path, body, onError) {
  if (busy) return;
  busy = true;
  notice = null;
  render();
  try {
    state = await api(path, body);
    if (state.phase === 'home') await loadPlan();
  } catch (e) {
    if (onError) onError(e); else notice = { kind: 'error', text: e.message };
    if (e.status === 409) {
      try { state = await api('/api/state'); } catch { /* keep the old state */ }
    }
  } finally {
    busy = false;
    render();
  }
}

const qid = () => state?.question?.id;

const start = filter => act('/api/session/start', { filter });
// Past today's new-question limit: one more batch, as often as wanted.
const learnMore = more => act('/api/session/start', { filter: more.filter, moreNew: true });
const learnMoreButton = (more, primary) => more
  ? button(`Learn ${more.count} more new${more.label ? ` (${more.label})` : ''}`, () => learnMore(more), { primary, id: 'learn-more' })
  : null;
const endSession = () => act('/api/session/end', {});
const choose = index => act('/api/answer/choice', { questionId: qid(), index });
const complete = outcome => act('/api/complete', { questionId: qid(), outcome });

function submitTyped() {
  const text = typed?.text ?? '';
  if (!text.trim()) return;
  act('/api/answer/typed', { questionId: qid(), text });
}

function runCode() {
  runError = null;
  clearTimeout(draftTimer);
  act('/api/exercise/run', { questionId: qid(), code: editor?.code ?? '' }, e => { runError = e.message; });
}

function giveUp() {
  clearTimeout(draftTimer);
  act('/api/exercise/give-up', { questionId: qid(), code: editor?.code ?? '' });
}

function saveDraftSoon() {
  clearTimeout(draftTimer);
  const id = qid();
  const code = editor?.code ?? '';
  draftTimer = setTimeout(() => api('/api/exercise/draft', { questionId: id, code }).catch(() => { /* next save retries */ }), 700);
}

function saveFlag(note) {
  flagging = false;
  act('/api/flag', { questionId: qid(), note });
}

// ------------------------------------------------------------------ Claude (explanations and follow-ups)

const KIND_LABEL = {
  first: 'Explanation',
  'more-examples': 'More code examples',
  deeper: 'Deeper',
  both: 'Deeper, with more examples',
};

/**
 * Asks Claude for the next reply in this question's thread: kind 'first', 'more-examples', 'deeper' or 'both'.
 * The reply streams in as plain text (a trailing NUL + message means it failed part-way). The server keeps the thread,
 * so afterwards the state is re-read and the server's copy is shown.
 */
async function askClaude(kind) {
  const id = qid();
  const ex = state?.feedback?.explain;
  if (!id || live || !ex || (kind === 'first' ? !ex.canAsk : !ex.canFollowUp)) return;
  const controller = new AbortController();
  live = { questionId: id, kind, text: '', error: null, controller };
  notice = null;
  render();
  try {
    const res = await fetch('/api/explain', {
      method: 'POST',
      headers: { 'X-Hub-Token': token, 'Content-Type': 'application/json' },
      body: JSON.stringify({ questionId: id, kind }),
      signal: controller.signal,
    });
    if (!res.ok) {
      const data = await res.json().catch(() => null);
      throw new Error(data?.error?.message || `Request failed (${res.status}).`);
    }
    const reader = res.body.getReader();
    const decoder = new TextDecoder();
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      live.text += decoder.decode(value, { stream: true });
      renderClaude();
    }
  } catch (e) {
    if (e.name !== 'AbortError' && live?.controller === controller) live.error = e.message;
  }
  if (live?.controller !== controller) return; // moved on to another question meanwhile
  const failed = live.error;
  try { state = await api('/api/state'); } catch { /* keep the old state */ }
  live = null;
  if (failed && !state?.feedback?.explain?.turns?.some(t => t.error)) notice = { kind: 'error', text: failed };
  render();
}

/** Runs one code block from Claude's reply: C# in Quizzler's sandbox process, SQL in an in-memory database. */
async function runDemo(runKey, language, codeText) {
  const id = qid();
  if (!id || demoRuns.get(runKey)?.running) return;
  demoRuns.set(runKey, { running: true });
  renderClaude();
  try {
    demoRuns.set(runKey, { result: await api('/api/demo/run', { questionId: id, language, code: codeText }) });
  } catch (e) {
    demoRuns.set(runKey, { error: e.message });
  }
  renderClaude();
}

/** A reply started before this page loaded (reload mid-answer) is still being written: keep re-reading the state. */
function pollWhileWriting() {
  clearTimeout(pollTimer);
  const writing = !live && state?.phase === 'feedback' && state.feedback.explain.turns.some(t => t.running);
  if (!writing) return;
  pollTimer = setTimeout(async () => {
    try { state = await api('/api/state'); } catch { return; }
    if (state.phase === 'feedback') renderClaude(); else render();
    pollWhileWriting();
  }, 1500);
}

// ------------------------------------------------------------------ MyHub's theme

/** Applies the theme chosen in MyHub (colours, radius, card opacity, font) as CSS variables; null keeps the defaults. */
async function loadTheme() {
  let theme = null;
  try { theme = (await api('/api/theme')).theme; } catch { return; }
  const el = document.documentElement;
  if (!theme) { delete el.dataset.hub; delete el.dataset.mode; return; }
  const vars = {
    '--hub-bg': theme.background, '--hub-surface': theme.surface, '--hub-surface-alt': theme.surfaceAlt,
    '--hub-line': theme.line, '--hub-text': theme.text, '--hub-sub': theme.subText,
    '--hub-accent': theme.accent, '--hub-on-accent': theme.onAccent,
    '--hub-surface-opacity': String(theme.surfaceOpacity),
    '--hub-radius': `${theme.radius}px`, '--hub-radius-sm': `${theme.radiusSmall}px`,
    '--hub-font': `"${theme.font}"`,
  };
  for (const [k, v] of Object.entries(vars)) el.style.setProperty(k, v);
  el.style.colorScheme = theme.mode;
  el.dataset.hub = '1';
  el.dataset.mode = theme.mode;
}

async function loadPlan() {
  if (!picker) {
    const saved = state?.home?.savedFilter ?? { style: 'mixed', kinds: [] };
    picker = { style: saved.style, kinds: new Set(saved.kinds), plan: null };
  }
  try {
    picker.plan = await api('/api/plan', { style: picker.style, kinds: [...picker.kinds] });
  } catch (e) {
    notice = { kind: 'error', text: e.message };
  }
}

async function showStats() {
  view = 'stats';
  stats = null;
  render();
  try { stats = await api('/api/stats'); } catch (e) { notice = { kind: 'error', text: e.message }; }
  render();
}

// ------------------------------------------------------------------ DOM helpers

function h(tag, props, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props ?? {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'html') el.innerHTML = v; // only ever escaped markdown (see md)
    else if (k === 'value') el.value = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat(Infinity)) {
    if (c !== null && c !== undefined && c !== false) el.append(c instanceof Node ? c : String(c));
  }
  return el;
}

function esc(s) {
  return s.replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
}

/** The markdown the question bank uses: ``` fences, `code`, **bold**, *italic* and line breaks. Escaped first. */
function md(text) {
  return (text ?? '').split(/```[a-zA-Z]*\n?/).map((part, i) => i % 2
    ? `<pre class="code">${esc(part.replace(/\n$/, ''))}</pre>`
    // Odd pieces are inside backticks: emphasis only applies outside them (so `int* p` stays as written).
    : part.split(/`([^`]+)`/).map((piece, j) => j % 2
      ? `<code>${esc(piece)}</code>`
      : esc(piece)
        .replace(/\*\*(?=\S)([^*\n]+?)(?<=\S)\*\*/g, '<strong>$1</strong>')
        .replace(/(^|[^*\w])\*(?=\S)([^*\n]+?)(?<=\S)\*(?![*\w])/g, '$1<em>$2</em>')
        .replace(/\n/g, '<br>')).join('')).join('');
}

const mdBlock = (text, cls) => h('div', { class: cls, html: md(text) });
const code = text => h('pre', { class: 'code' }, text);
const key = (k, label) => [h('kbd', null, k), label];

function button(label, onclick, { primary, disabled, cls, id, title } = {}) {
  return h('button', { type: 'button', class: [primary && 'primary', cls].filter(Boolean).join(' ') || null, disabled: disabled || busy, onclick, id, title }, label);
}

function sqlTable(t) {
  const body = t.rows.length
    ? t.rows.map((row, i) => h('tr', { class: t.rowMatters ? (t.rowMatters[i] ? 'matters' : 'dim') : null },
      row.map(v => v === 'NULL' ? h('td', { class: 'null' }, 'NULL') : h('td', null, v))))
    : h('tr', null, h('td', { class: 'empty', colspan: Math.max(1, t.columns.length) }, '(no rows)'));
  return h('figure', { class: 'sql' },
    h('figcaption', null, t.name),
    h('table', null, h('thead', null, h('tr', null, t.columns.map(c => h('th', null, c)))), h('tbody', null, body)),
    t.indexes.length ? h('div', { class: 'indexes' }, t.indexes.join('\n')) : null);
}

const tables = list => list?.length ? h('div', { class: 'tables' }, list.map(sqlTable)) : null;

// ------------------------------------------------------------------ rendering

function render() {
  const body = !token ? noToken()
    : !state ? h('p', { class: 'loading' }, notice ? '' : 'Loading…')
    : view === 'stats' ? statsView()
    : state.phase === 'home' ? homeView()
    : state.phase === 'finished' ? finishedView()
    : questionView();
  // Re-rendering replaces the DOM: keep the focused field (and its caret) focused.
  const active = document.activeElement;
  const activeId = active?.id;
  let selection = null;
  try { if (active?.setSelectionRange) selection = [active.selectionStart, active.selectionEnd]; } catch { /* not a text field */ }

  root.replaceChildren(...[header(), notice && h('div', { class: `notice ${notice.kind}`, role: 'alert' }, notice.text), body].flat(Infinity).filter(Boolean));

  const again = activeId && document.getElementById(activeId);
  if (again && !again.disabled) {
    again.focus({ preventScroll: true });
    if (selection?.[0] != null) try { again.setSelectionRange(selection[0], selection[1]); } catch { /* not a text field */ }
  }
  afterRender();
  pollWhileWriting();
}

function header() {
  const s = state?.session;
  const inSession = state && state.phase !== 'home';
  // MyHub's own header already shows the module's name, so this bar is just progress and navigation.
  const meter = s && h('span', { class: 'meter' }, h('span'));
  if (meter) meter.firstChild.style.width = `${Math.round(100 * Math.max(0, s.position - 1) / Math.max(1, s.total))}%`;
  return h('div', { class: 'bar' },
    token && h('div', { class: 'tabs' },
      h('button', { type: 'button', class: `tab ${view === 'study' ? 'active' : ''}`, onclick: () => { view = 'study'; notice = null; refresh(); } }, 'Study'),
      h('button', { type: 'button', class: `tab ${view === 'stats' ? 'active' : ''}`, onclick: () => { notice = null; showStats(); } }, 'Stats')),
    s && view === 'study' && state.phase !== 'finished'
      ? h('span', { class: 'progress' }, meter, `${s.position} of ${s.total} · ${s.correct}/${s.answered} right · ${s.description}`)
      : null,
    h('span', { class: 'spacer' }),
    inSession && view === 'study' && state.phase !== 'finished' ? button('End session', endSession, { cls: 'ghost' }) : null);
}

function noToken() {
  return h('div', { class: 'card' },
    h('h1', null, 'Open Quizzler from MyHub'),
    h('p', { class: 'sub' }, 'This page needs the session token MyHub gives it. Open the Quizzler module in MyHub, ' +
      'or run quizzler-web yourself and use the link it prints.'));
}

// ---------- home & picker

function homeView() {
  const home = state.home;
  if (!home.hasQuestions) {
    return h('div', { class: 'card' },
      h('h1', null, 'No questions yet'),
      h('p', { class: 'sub' }, 'Install Quizzler with tools/install.ps1 (the question bank is imported on start), or run quizzler import.'));
  }
  const due = home.dueReviews + home.newAvailable;
  return [
    h('div', { class: 'card' },
      h('h1', null, due > 0 ? 'Ready to study' : 'All caught up'),
      h('div', { class: 'counts' },
        h('div', { class: 'count' }, h('div', { class: 'n' }, home.dueReviews), h('div', { class: 'l' }, 'to review')),
        h('div', { class: 'count' }, h('div', { class: 'n' }, home.newAvailable), h('div', { class: 'l' }, 'new today'))),
      home.message ? h('p', { class: 'sub' }, home.message) : null,
      due === 0 && home.nextReview ? h('p', { class: 'sub' }, `Next review ${home.nextReview}.`) : null,
      due === 0 && home.learnMore ? h('p', { class: 'sub' }, 'That\'s today\'s new questions done, but you can keep going.') : null,
      h('div', { class: 'actions' },
        due > 0 || !home.learnMore ? button(`Study everything due (${due})`, () => start(null), { primary: true, disabled: due === 0, id: 'start-all' }) : null,
        learnMoreButton(home.learnMore, due === 0))),
    pickerCard(),
  ];
}

function pickerCard() {
  if (!picker) return null;
  const plan = picker.plan;
  const styles = [['mixed', 'As scheduled'], ['mc', 'Multiple choice only'], ['typed', 'Typed only']];
  const change = async fn => { fn(); render(); await loadPlan(); render(); };
  return h('div', { class: 'card' },
    h('h2', null, 'Choose what to study'),
    h('div', { class: 'choices' }, styles.map(([value, label]) =>
      h('label', { class: `choice ${picker.style === value ? 'on' : ''}` },
        h('input', { type: 'radio', name: 'style', checked: picker.style === value, onchange: () => change(() => { picker.style = value; }) }),
        label))),
    h('p', { class: 'hint' }, picker.style === 'mixed'
      ? 'Questions come as they\'re scheduled: multiple choice until you know them, then typed. Coding exercises only come here.'
      : picker.style === 'mc' ? 'Only questions at the multiple-choice stage, including new ones.'
      : 'Only questions you already know, to type from memory. No new ones.'),
    h('div', { class: 'kinds' }, (plan?.kinds ?? []).map(k =>
      h('label', { class: `choice ${picker.kinds.has(k.key) ? 'on' : ''}` },
        h('input', { type: 'checkbox', checked: picker.kinds.has(k.key), onchange: e => change(() => { e.target.checked ? picker.kinds.add(k.key) : picker.kinds.delete(k.key); }) }),
        k.label, h('span', { class: 'c' }, `(${k.count})`)))),
    h('p', { class: 'hint' }, picker.kinds.size === 0 ? 'No types ticked = every type.' : ''),
    h('div', { class: 'actions' },
      button(plan ? `Start (${plan.total})` : 'Start', () => start({ style: picker.style, kinds: [...picker.kinds] }), { primary: true, disabled: !plan || plan.total === 0 }),
      plan ? h('span', { class: 'sub small' }, `${plan.reviews} to review · ${plan.new} new`) : null));
}

function finishedView() {
  const f = state.finished;
  const pct = f.answered ? Math.round(100 * f.correct / f.answered) : 0;
  return [
    lastCompleted(),
    h('div', { class: 'card' },
      h('h1', null, 'Session done'),
      f.answered ? h('p', null, `Answered ${f.answered}, right ${f.correct} (${pct}%).`) : null,
      f.nextReview ? h('p', { class: 'sub' }, `Next review ${f.nextReview}.`) : null,
      h('div', { class: 'actions' },
        button('Done', endSession, { primary: true, id: 'done' }),
        learnMoreButton(f.learnMore, false),
        button('Stats', showStats)))];
}

// ---------- question & feedback

function lastCompleted() {
  const c = state.lastCompleted;
  if (!c) return null;
  return h('div', { class: 'toast' },
    h('span', { class: c.correct ? 'ok' : 'no' }, c.correct ? '✔ ' : '✘ '),
    `Last question: next time ${c.nextMode}, ${c.nextReview}.`);
}

function questionView() {
  const q = state.question;
  const f = state.feedback;

  syncDrafts(q);

  const card = h('div', { class: 'card' },
    h('div', { class: 'meta' },
      h('span', { class: 'pill' }, q.kindLabel), h('span', { class: 'pill' }, q.topic),
      h('span', { class: 'pill' }, `difficulty ${q.difficulty}`),
      q.isNew ? h('span', { class: 'badge' }, 'NEW') : null),
    mdBlock(q.prompt, 'prompt'),
    q.tablesError ? h('div', { class: 'notice error' }, q.tablesError) : null,
    // After a SQL answer the tables are shown again with the rows that matter, so don't show them twice.
    f?.sql ? null : tables(q.tables),
    q.code ? code(q.code) : null,
    q.mode === 'choice' ? choiceBlock(q, f)
      : q.mode === 'typed' ? typedBlock(q, f)
      : exerciseBlock(q, f));

  return [lastCompleted(), card, f ? feedbackCard(q, f) : null];
}

function syncDrafts(q) {
  if (editor?.questionId !== q.id) {
    editor = q.exercise ? { questionId: q.id, code: q.exercise.code, scroll: 0 } : null;
    runError = null;
  }
  if (typed?.questionId !== q.id) typed = { questionId: q.id, text: '' };
  if (live && live.questionId !== q.id) {
    live.controller?.abort();
    live = null;
  }
  for (const k of demoRuns.keys()) if (!k.startsWith(q.id + ':')) demoRuns.delete(k);
  if (state.phase === 'question') flagging = false;
}

function choiceBlock(q, f) {
  return h('div', { class: 'options' }, q.options.map((option, i) => {
    const cls = !f ? '' : i === f.correctIndex ? 'correct' : i === f.chosenIndex ? 'wrong' : 'dimmed';
    return h('button', { type: 'button', class: `option ${cls}`, disabled: !!f || busy, onclick: () => choose(i) },
      h('span', { class: 'num' }, i + 1),
      h('span', { class: 'body' }, q.optionsAreCode ? code(option) : h('span', { html: md(option) })));
  }));
}

function typedBlock(q, f) {
  const t = q.typed;
  if (f) return [h('div', { class: 'label' }, 'Your answer'), t.multiLine ? code(f.response) : h('p', null, f.response)];
  const field = t.multiLine
    ? h('textarea', { id: 'typed', rows: 5, spellcheck: 'false', value: typed.text })
    : h('input', { id: 'typed', type: 'text', autocomplete: 'off', spellcheck: 'false', value: typed.text });
  field.addEventListener('input', () => { typed.text = field.value; });
  field.addEventListener('keydown', e => {
    if (e.key === 'Enter' && (!t.multiLine || e.ctrlKey)) { e.preventDefault(); submitTyped(); }
  });
  return [
    h('div', { class: 'hint' }, t.hint),
    field,
    h('div', { class: 'actions' },
      button(t.multiLine ? 'Check (Ctrl+Enter)' : 'Check (Enter)', submitTyped, { primary: true }),
      h('span', { class: 'sub small' }, 'Type it from memory: no options this time.'))];
}

function exerciseBlock(q, f) {
  const x = q.exercise;
  const run = x.lastRun;
  const isSql = x.language === 'sql';

  const testRows = run?.tests?.length ? run.tests : x.tests.map((t, i) => ({ number: i + 1, call: t.call, expected: t.expect, state: 'pending' }));
  const testsList = isSql ? null : h('ul', { class: 'tests' }, testRows.map(t => {
    const detail = t.state === 'passed' ? `→ ${t.actual}`
      : t.actual != null ? `expected ${t.expected}, got ${t.actual}`
      : t.error ? `expected ${t.expected}: ${t.error}`
      : `→ ${t.expected}`;
    return h('li', { class: t.state },
      h('span', { class: 'mark' }, t.state === 'passed' ? '✔' : t.state === 'failed' ? '✘' : '·'),
      h('span', null, t.call), h('span', { class: 'detail' }, detail));
  }));

  const area = h('textarea', { id: 'editor', class: 'editor', spellcheck: 'false', readonly: !!f, value: editor.code, 'aria-label': 'Your code' });
  if (!f) wireEditor(area);

  const running = busy && !f;
  return [
    x.helpers ? h('details', null, h('summary', null, 'Provided code (you can use it)'), code(x.helpers)) : null,
    testsList,
    area,
    f ? null : h('div', { class: 'actions' },
      button(running ? 'Running…' : isSql ? 'Run query (Ctrl+Enter)' : 'Run tests (Ctrl+Enter)', runCode, { primary: true }),
      button('Give up and see a solution', giveUp),
      x.failedRuns ? h('span', { class: 'sub small' }, `${x.failedRuns} failed run${x.failedRuns === 1 ? '' : 's'}`) : null),
    runError ? h('div', { class: 'run fail' }, runError) : null,
    running ? h('div', { class: 'run busy' }, 'Running…') : run ? runResult(run) : null];
}

function runResult(run) {
  return [
    h('div', { class: `run ${run.allPassed ? 'pass' : 'fail'}` }, run.summary),
    run.compileErrors.length ? h('div', { class: 'errors' }, run.compileErrors.join('\n')) : null,
    tables([run.sqlActual, run.sqlExpected].filter(Boolean)),
    run.output?.trim() ? [h('div', { class: 'label' }, 'Your code printed'), h('pre', { class: 'out' }, run.output.trimEnd())] : null];
}

/** A plain textarea that behaves enough like a code editor: Tab indents, Enter keeps the indent, Ctrl+Enter runs. */
function wireEditor(area) {
  const remember = () => { editor.scroll = area.scrollTop; };
  const replace = (from, to, text, caret) => {
    area.setRangeText(text, from, to, 'end');
    if (caret !== undefined) area.setSelectionRange(caret, caret);
    editor.code = area.value;
    remember();
    saveDraftSoon();
  };
  area.addEventListener('input', () => { editor.code = area.value; remember(); saveDraftSoon(); });
  area.addEventListener('scroll', remember);
  area.addEventListener('keydown', e => {
    const v = area.value, s = area.selectionStart, end = area.selectionEnd;
    if (e.key === 'Enter' && e.ctrlKey) {
      e.preventDefault();
      runCode();
    } else if (e.key === 'Tab' && !e.ctrlKey && !e.altKey) {
      e.preventDefault();
      const lineStart = v.lastIndexOf('\n', s - 1) + 1;
      if (e.shiftKey) {
        const remove = v.slice(lineStart, lineStart + 4).match(/^ {0,4}/)[0].length;
        if (remove) replace(lineStart, lineStart + remove, '', Math.max(lineStart, s - remove));
      } else if (s !== end && v.slice(s, end).includes('\n')) {
        const block = v.slice(lineStart, end).replace(/^/gm, '    ');
        replace(lineStart, end, block);
      } else {
        replace(s, end, '    ');
      }
    } else if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      const lineStart = v.lastIndexOf('\n', s - 1) + 1;
      let indent = v.slice(lineStart, s).match(/^[ \t]*/)[0];
      if (/[{(\[]\s*$/.test(v.slice(lineStart, s))) indent += '    ';
      replace(s, end, '\n' + indent);
    } else if (e.key === 'Escape') {
      area.blur(); // so Tab can leave the editor
    }
  });
}

function feedbackCard(q, f) {
  const verdict = f.state === 'correct'
    ? (q.mode === 'exercise' ? (f.passedAfterRetries ? `✔ All tests pass, after ${f.failedRuns} failed run${f.failedRuns === 1 ? '' : 's'}` : '✔ All tests pass, first time') : '✔ Correct')
    : f.state === 'incorrect' ? (q.mode === 'exercise' ? 'A reference solution' : '✘ Incorrect')
    : 'Compare your answer with this one';

  // The right answer, unless the highlighted option already shows it.
  let answer = null;
  if (q.mode === 'exercise') {
    answer = f.state === 'correct'
      ? h('details', null, h('summary', null, 'See a reference solution'), code(f.answer))
      : code(f.answer);
  } else if (q.mode === 'typed') {
    answer = [f.state === 'self-grade' ? null : h('div', { class: 'label' }, f.state === 'correct' ? 'The answer' : 'The answer is'),
      f.answerIsCode ? code(f.answer) : h('p', { html: md(f.answer) })];
  }

  const sql = f.sql;
  const sqlBlock = !sql ? null : sql.plan
    ? [h('div', { class: 'label' }, 'Query plan (SQLite)'), code(sql.plan.join('\n')),
      h('p', { class: 'sub small' }, 'SCAN reads every row; SEARCH jumps to matching rows via the index; COVERING means no trip back to the table.'),
      tables(sql.tables)]
    : [tables([sql.result]),
      h('p', { class: 'sub small' }, 'Rows that affect the result (deleting one would change it) are bold; the rest are dimmed.'),
      tables(sql.tables)];

  const acts = [];
  if (f.state === 'self-grade') {
    acts.push(button(key('Y', 'I got it right'), () => complete('right'), { primary: true, id: 'first-action' }));
    acts.push(button(key('N', 'I got it wrong'), () => complete('wrong')));
  } else {
    const nextLabel = f.passedAfterRetries ? 'Next (comes back a little sooner)' : 'Next';
    acts.push(button(key('Enter', nextLabel), () => complete('next'), { primary: true, id: 'first-action' }));
    if (f.canGuess) acts.push(button(key('G', 'I guessed'), () => complete('guessed')));
    if (f.canEasy) acts.push(button(key('E', 'Too easy'), () => complete('easy')));
    if (f.canOverride) acts.push(button(key('O', 'I was actually right'), () => complete('override')));
  }
  acts.push(f.flagged ? h('span', { class: 'sub small' }, 'Flagged, thanks.') : button(key('F', 'Flag question'), () => { flagging = true; render(); }));

  return h('div', { class: 'card' },
    h('div', { class: `verdict ${f.state}` }, verdict),
    answer,
    sqlBlock,
    mdBlock(f.explanation, 'explanation'),
    claudeCard(q, f),
    h('div', { class: 'actions' }, acts),
    flagging ? flagBox() : null,
    f.explain.via ? null : h('div', { class: 'claude-off' },
      'Claude explanations use Claude Code, the same one as MyHub\'s Claude page. Install it and sign in with your Claude account to turn them on.'));
}

// ---------- Claude's thread

/** The turns to show: the server's thread, plus the reply this page is streaming right now. */
function claudeTurns(q, f) {
  const turns = f.explain.turns.map((t, i) => ({ ...t, index: i }));
  if (live && live.questionId === q.id) {
    const shown = turns.filter(t => !t.running && !t.error);
    const text = live.text.split('\0')[0];
    shown.push({ kind: live.kind, text, error: live.error, running: !live.error, index: shown.length, streaming: true });
    return shown;
  }
  return turns;
}

/**
 * Open/closed state of the "Extended explanation" drop-down, per question. Unset: a saved explanation (from an earlier
 * visit) starts closed, one written while you watch starts open.
 */
const claudeOpen = new Map();

function isClaudeOpen(q, turns) {
  if (claudeOpen.has(q.id)) return claudeOpen.get(q.id);
  return turns.some(t => !t.saved);
}

/** X: open/close the saved explanation, or ask for one if there's none yet. */
function toggleClaude() {
  const q = state?.question, f = state?.feedback;
  if (!q || !f) return;
  const turns = claudeTurns(q, f);
  if (!turns.length) {
    if (f.explain.canAsk && !live) { claudeOpen.set(q.id, true); askClaude('first'); }
    return;
  }
  claudeOpen.set(q.id, !isClaudeOpen(q, turns));
  renderClaude();
}

/** Deletes the saved explanation and has Claude write it again. */
async function regenerate() {
  const id = qid();
  if (!id || live) return;
  try {
    state = await api('/api/explain/forget', { questionId: id });
  } catch (e) {
    notice = { kind: 'error', text: e.message };
    render();
    return;
  }
  claudeOpen.set(id, true);
  askClaude('first');
}

function claudeCard(q, f) {
  const turns = claudeTurns(q, f);
  if (!turns.length && !f.explain.canAsk) return null;
  return h('section', { class: 'claude', id: 'claude' }, claudeContent(q, f, turns));
}

function claudeContent(q, f, turns) {
  const busyWriting = turns.some(t => t.running);
  const canFollow = f.explain.canFollowUp && !live;
  const open = turns.length > 0 && isClaudeOpen(q, turns);
  const saved = turns.length > 0 && turns.every(t => t.saved);
  const via = turns.find(t => t.via)?.via ?? f.explain.via;

  const head = h('button', {
    class: `claude-head ${open ? 'open' : ''}`,
    type: 'button',
    'aria-expanded': String(open),
    title: turns.length ? 'Show or hide (X)' : 'Ask Claude to write it (X)',
    onclick: toggleClaude,
  },
    h('span', { class: 'chev' }, turns.length ? '▸' : '+'),
    h('span', { class: 'title' }, 'Extended explanation'),
    saved ? h('span', { class: 'pill' }, 'saved') : null,
    h('span', { class: 'spacer' }),
    turns.length
      ? h('span', { class: 'via' }, via ? `by Claude · ${via}` : 'by Claude')
      : h('span', { class: 'ask' }, h('kbd', null, 'X'), ' Ask Claude'));
  if (!open) return [head];

  return [
    head,
    turns.map((t, i) => h('div', { class: 'turn' },
      i === 0 && t.kind === 'first' ? null : h('div', { class: 'kind' }, KIND_LABEL[t.kind] ?? 'Explanation'),
      t.text ? replyBlocks(q.id, t.index, t.text, t.running) : null,
      t.running ? h('div', { class: 'thinking' }, h('span', { class: 'dots' }, h('i'), h('i'), h('i')), t.text ? 'Writing…' : 'Thinking…') : null,
      t.error ? h('div', { class: 'err' }, t.error) : null)),
    canFollow ? h('div', { class: 'followups' },
      h('span', { class: 'sub small' }, 'Keep going:'),
      button(key('M', 'More code examples'), () => askClaude('more-examples')),
      button(key('D', 'Go deeper'), () => askClaude('deeper')),
      button(key('B', 'Both'), () => askClaude('both')),
      h('span', { class: 'spacer' }),
      f.explain.via ? button('Regenerate', regenerate, { cls: 'small ghost', title: 'Delete the saved explanation and ask Claude again' }) : null) : null,
    busyWriting ? null : turns.some(t => t.error) && f.explain.canAsk && !live
      ? h('div', { class: 'followups' }, button('Try again', () => askClaude('first'), { primary: true })) : null];
}

/** Re-draws only Claude's card (while streaming or running a demo), so focus and the rest of the page stay put. */
function renderClaude() {
  if (state?.phase !== 'feedback') return;
  const q = state.question, f = state.feedback;
  const box = document.getElementById('claude');
  const turns = claudeTurns(q, f);
  if (!box) { render(); return; }
  box.replaceChildren(...claudeContent(q, f, turns).flat(Infinity).filter(Boolean));
}

/** Splits a reply into prose and fenced code blocks. An unclosed fence (still streaming) runs to the end. */
function splitBlocks(text) {
  const blocks = [];
  const fence = /^[ \t]*```[ \t]*([\w#+-]*)[ \t]*$/gm;
  let pos = 0, inCode = false, lang = '', m;
  const add = piece => {
    piece = inCode ? piece.replace(/^\r?\n/, '').replace(/\s+$/, '') : piece.trim();
    if (piece) blocks.push(inCode ? { code: piece, lang: lang.toLowerCase() } : { prose: piece });
  };
  while ((m = fence.exec(text))) {
    add(text.slice(pos, m.index));
    if (!inCode) lang = m[1];
    inCode = !inCode;
    pos = m.index + m[0].length;
  }
  add(text.slice(pos));
  return blocks;
}

const DEMO_LANG = {
  csharp: { label: 'C# demo', hl: 'csharp', run: 'csharp' }, cs: { label: 'C# demo', hl: 'csharp', run: 'csharp' },
  'c#': { label: 'C# demo', hl: 'csharp', run: 'csharp' },
  'csharp-fragment': { label: 'C# (sketch, not runnable)', hl: 'csharp' },
  sql: { label: 'SQL demo', hl: 'sql', run: 'sql' }, sqlite: { label: 'SQL demo', hl: 'sql', run: 'sql' },
  text: { label: 'Diagram', diagram: true }, '': { label: 'Code' },
};

function replyBlocks(questionId, turnIndex, text, writing) {
  const blocks = splitBlocks(text);
  return blocks.map((b, i) => {
    if (b.prose) return proseWithSections(b.prose);
    const spec = DEMO_LANG[b.lang] ?? { label: b.lang, hl: null };
    const runKey = `${questionId}:${turnIndex}:${i}`;
    const run = demoRuns.get(runKey);
    const stillWriting = writing && i === blocks.length - 1;
    const pre = h('pre', { class: 'code' });
    pre.append(highlight(b.code, spec.hl));
    return h('figure', { class: `demo ${spec.diagram ? 'diagram' : ''}` },
      h('div', { class: 'demo-head' },
        h('span', { class: 'lang' }, spec.label),
        h('span', { class: 'spacer' }),
        button('Copy', e => copyText(b.code, e.currentTarget), { cls: 'small ghost' }),
        spec.run ? button(run?.running ? 'Running…' : run?.result || run?.error ? '▶ Run again' : '▶ Run',
          () => runDemo(runKey, spec.run, b.code), { cls: 'small', disabled: stillWriting || run?.running }) : null),
      pre,
      run && !run.running ? demoOutput(run, spec.run) : null);
  });
}

/** Prose from a reply. A line that's only a bold label ("**Context**") becomes a section heading. */
function proseWithSections(text) {
  const out = [];
  let para = [];
  const flush = () => {
    const body = para.join('\n').trim();
    if (body) out.push(h('div', { class: 'prose', html: md(body) }));
    para = [];
  };
  for (const line of text.split('\n')) {
    const m = /^\s*\*\*([^*]{2,40}?)\*\*:?\s*$/.exec(line);
    if (m) { flush(); out.push(h('h4', { class: 'section' }, m[1])); } else para.push(line);
  }
  flush();
  return out;
}

function demoOutput(run, language) {
  if (run.error) return h('div', { class: 'demo-out' }, h('div', { class: 'errors' }, run.error));
  const r = run.result;
  if (language === 'sql') {
    return h('div', { class: 'demo-out' },
      r.error ? h('div', { class: 'errors' }, r.error) : null,
      r.results.length ? [h('div', { class: 'label' }, r.results.length === 1 ? 'Result' : 'Results'), tables(r.results)] : null,
      r.tables.length ? h('details', null, h('summary', null, `Tables after running (${r.tables.length})`), tables(r.tables)) : null);
  }
  return h('div', { class: 'demo-out' },
    r.errors.length ? [h('div', { class: 'label' }, "Didn't compile"), h('div', { class: 'errors' }, r.errors.join('\n'))] : null,
    !r.errors.length ? h('div', { class: 'label' }, 'Output') : null,
    !r.errors.length ? h('pre', { class: 'out' }, r.output || '(nothing printed)') : null,
    r.error ? h('div', { class: 'errors' }, r.error) : null);
}

async function copyText(text, btn) {
  try {
    await navigator.clipboard.writeText(text);
    btn.textContent = 'Copied';
  } catch {
    btn.textContent = 'Copy failed';
  }
  setTimeout(() => { btn.textContent = 'Copy'; }, 1500);
}

// ---------- syntax highlighting for demos (no library: CSP allows nothing external)

const CS_KEYWORDS = new Set(('abstract as async await base bool break byte case catch char checked class const continue decimal default ' +
  'delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in init int interface ' +
  'internal is lock long namespace new null object operator out override params private protected public readonly record ref ' +
  'required return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked ' +
  'unsafe ushort using var virtual void volatile when where while with yield get set value nameof').split(' '));
const SQL_KEYWORDS = new Set(('select from where and or not null is in exists join left right inner outer full cross on as group by ' +
  'order having limit offset union all intersect except distinct case when then else end insert into values update set delete ' +
  'create table primary key integer int text real index unique references foreign default with recursive over partition rows ' +
  'between like asc desc count sum avg min max coalesce cast drop alter view begin commit rollback').split(' '));

/** Returns a fragment of spans. Text is always inserted as text, never as HTML. */
function highlight(source, lang) {
  const frag = document.createDocumentFragment();
  if (!lang) { frag.append(source); return frag; }
  const re = lang === 'sql'
    ? /(--[^\n]*)|('(?:[^']|'')*')|(\b\d+(?:\.\d+)?\b)|([A-Za-z_]\w*)/g
    : /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)|(\$?@?"(?:[^"\\]|\\.|"")*"|'(?:[^'\\]|\\.)')|(\b\d+(?:\.\d+)?[fFdDmMlLuU]?\b)|([A-Za-z_]\w*)/g;
  let pos = 0, m;
  const span = (cls, text) => { const s = document.createElement('span'); s.className = cls; s.textContent = text; frag.append(s); };
  while ((m = re.exec(source))) {
    if (m.index > pos) frag.append(source.slice(pos, m.index));
    const [tok, com, str, num, word] = m;
    if (com) {
      // A comment after code on the same line is the trace ("// prints 3"); a whole-line comment is ordinary.
      const lineStart = source.lastIndexOf('\n', m.index - 1) + 1;
      span(source.slice(lineStart, m.index).trim() ? 'tok-trace' : 'tok-com', tok);
    } else if (str) span('tok-str', tok);
    else if (num) span('tok-num', tok);
    else if (word && (lang === 'sql' ? SQL_KEYWORDS.has(word.toLowerCase()) : CS_KEYWORDS.has(word))) span('tok-kw', tok);
    else if (word && lang !== 'sql' && /^[A-Z]/.test(word)) span('tok-type', tok);
    else frag.append(tok);
    pos = m.index + tok.length;
  }
  if (pos < source.length) frag.append(source.slice(pos));
  return frag;
}

function flagBox() {
  const input = h('input', { type: 'text', id: 'flag-note', placeholder: "What's wrong with it? (optional)", maxlength: 500 });
  input.addEventListener('keydown', e => {
    if (e.key === 'Enter') { e.preventDefault(); saveFlag(input.value); }
    if (e.key === 'Escape') { flagging = false; render(); }
  });
  return h('div', { class: 'flagbox' }, input, button('Flag', () => saveFlag(input.value), { primary: true }), button('Cancel', () => { flagging = false; render(); }));
}

// ---------- stats

function statsView() {
  if (!stats) return h('p', { class: 'loading' }, notice ? '' : 'Loading…');
  const s = stats;
  const pct = v => v == null ? '–' : `${Math.round(v * 100)}%`;
  const tile = (n, l) => h('div', { class: 'tile' }, h('div', { class: 'n' }, n), h('div', { class: 'l' }, l));
  return [
    h('div', { class: 'tiles' },
      tile(s.currentStreak, `day streak (best ${s.longestStreak})`),
      tile(`${s.correctToday}/${s.answeredToday}`, 'right today'),
      tile(pct(s.recentAccuracy), `right, last 30 days (${s.recentAnswers})`),
      tile(`${s.seen}/${s.questionsTotal}`, 'questions seen'),
      tile(s.typed, 'at the typed stage'),
      tile(s.mature, 'well learned (21+ days)')),
    h('div', { class: 'card' }, h('h2', null, 'Coming up (next 14 days)'), bars(s.forecast, d => d.count, true)),
    h('div', { class: 'card' }, h('h2', null, 'Answers (last 30 days)'), bars(s.activity, d => d.count, false)),
    h('div', { class: 'card' }, h('h2', null, 'By topic'),
      h('table', { class: 'topics' },
        h('thead', null, h('tr', null, h('th', null, 'Topic'), h('th', { class: 'num' }, 'Questions'), h('th', { class: 'num' }, 'Seen'), h('th', { class: 'num' }, 'Learned'), h('th', { class: 'num' }, 'Right (30 days)'))),
        h('tbody', null, s.topics.map(t => h('tr', null,
          h('td', null, t.topic), h('td', { class: 'num' }, t.questions), h('td', { class: 'num' }, t.seen), h('td', { class: 'num' }, t.mature), h('td', { class: 'num' }, pct(t.recentAccuracy))))))),
    s.leeches.length ? h('div', { class: 'card' }, h('h2', null, 'Questions you keep missing'),
      s.leeches.map(l => h('div', { class: 'leech' }, h('div', { html: md(l.prompt) }), h('div', { class: 'sub small' }, `${l.id} · wrong ${l.wrong} of ${l.attempts}`)))) : null];
}

function bars(days, value, labelValues) {
  const max = Math.max(1, ...days.map(value));
  const fmt = d => new Date(d + 'T00:00:00').toLocaleDateString(undefined, { day: 'numeric', month: 'short' });
  return [
    h('div', { class: 'bars' }, days.map(d => {
      const bar = h('div', { class: `bar-v ${value(d) ? '' : 'zero'}`, title: `${fmt(d.day)}: ${value(d)}` });
      bar.style.height = `${Math.max(1, (value(d) / max) * 100)}%`;
      return h('div', { class: 'col' }, labelValues && value(d) ? h('div', { class: 'val' }, value(d)) : null, bar);
    })),
    days.length ? h('div', { class: 'axis' }, h('span', null, fmt(days[0].day)), h('span', null, fmt(days[days.length - 1].day))) : null];
}

// ------------------------------------------------------------------ focus & keys

function afterRender() {
  if (!state || view !== 'study') return;
  const id = `${state.phase}:${state.question?.id ?? ''}`;
  const area = document.getElementById('editor');
  if (area && editor) area.scrollTop = editor.scroll;
  if (flagging) { document.getElementById('flag-note')?.focus(); return; }
  if (focusedFor === id || busy) return;
  focusedFor = id;
  const target = document.getElementById('typed') || (area && !area.readOnly ? area : null)
    || document.getElementById('first-action') || document.getElementById('start-all') || document.getElementById('done');
  target?.focus({ preventScroll: true });
}

document.addEventListener('keydown', e => {
  if (!state || view !== 'study' || busy || e.ctrlKey || e.altKey || e.metaKey) return;
  const target = e.target;
  if (target.matches('input, textarea')) return;
  if (e.key === 'Enter' && target.matches('button')) return; // the button handles it
  const k = e.key.toLowerCase();

  if (state.phase === 'question' && state.question.mode === 'choice' && /^[1-9]$/.test(e.key)) {
    const index = Number(e.key) - 1;
    if (index < state.question.options.length) { e.preventDefault(); choose(index); }
    return;
  }
  if (state.phase !== 'feedback') return;
  const f = state.feedback;
  const run = fn => { e.preventDefault(); fn(); };
  if (f.state === 'self-grade') {
    if (k === 'y') run(() => complete('right'));
    else if (k === 'n') run(() => complete('wrong'));
  } else if (e.key === 'Enter') run(() => complete('next'));
  else if (k === 'g' && f.canGuess) run(() => complete('guessed'));
  else if (k === 'e' && f.canEasy) run(() => complete('easy'));
  else if (k === 'o' && f.canOverride) run(() => complete('override'));
  const ex = f.explain;
  if (k === 'x' && (ex.turns.length || (ex.canAsk && !live))) run(toggleClaude);
  else if (k === 'm' && ex.canFollowUp && !live) run(() => askClaude('more-examples'));
  else if (k === 'd' && ex.canFollowUp && !live) run(() => askClaude('deeper'));
  else if (k === 'b' && ex.canFollowUp && !live) run(() => askClaude('both'));
  else if (k === 'f' && !f.flagged) run(() => { flagging = true; render(); });
});

// Due counts change with time: refresh the home screen when the module comes back into view.
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState !== 'visible' || !token) return;
  loadTheme(); // the theme may have changed in MyHub's settings meanwhile
  if (view === 'study' && (!state || state.phase === 'home')) refresh();
});

if (token) { loadTheme(); refresh(); } else render();
