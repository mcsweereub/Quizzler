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
let view = 'today';        // 'today' | 'practice' | 'learn' | 'stats': the tab shown when no session is running
let lessons = null;        // LessonsDto: the Learn tab's list
let lesson = null;         // LessonDto: the lesson being read (null = the list)
let diagramStep = 0;       // which step of the lesson's diagram is shown
let diagramTimer = 0;      // autoplay
let stats = null;
let busy = false;
let notice = null;         // { kind: 'error' | 'info', text }
// What's chosen on the Today and Practice screens: { style, kinds: Set, topics: Set, plan, open: Set (expanded
// categories), showOptions } plus, for practice, shuffle. Nothing ticked = everything.
let todayPick = null;
let practicePick = null;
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
    if (state.phase === 'home') await loadPlans();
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
    if (state.phase === 'home') await loadPlans();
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

const filterOf = p => ({ style: p.style, kinds: [...p.kinds], topics: [...p.topics] });
const startToday = () => act('/api/session/start', { filter: filterOf(todayPick), mode: 'daily' });
const startPractice = (filter, shuffle) => act('/api/session/start', { filter, mode: 'practice', shuffle: !!shuffle });
// Past today's new-question limit: one more batch, as often as wanted.
const learnMore = more => act('/api/session/start', { filter: more.filter, moreNew: true });
const learnMoreButton = (more, primary) => more
  ? button(`Learn ${more.count} more new${more.label ? ` (${more.label})` : ''}`, () => learnMore(more), { primary, id: 'learn-more' })
  : null;
/** Leaves the session and shows its home screen (or the tab named in `to`). */
const tabOfMode = mode => mode === 'practice' ? 'practice' : mode === 'lesson' ? 'learn' : 'today';
const endSession = to => {
  view = typeof to === 'string' ? to : tabOfMode(state?.session?.mode);
  return act('/api/session/end', {});
};
const sessionMode = () => state && state.phase !== 'home' ? tabOfMode(state.session?.mode) : null;
const startLesson = (lessonId, part) => act('/api/lessons/start', { lessonId, part });

function submitWritten() {
  const text = typed?.text ?? '';
  if (!text.trim()) return;
  act('/api/answer/written', { questionId: qid(), text });
}

async function openLesson(id) {
  if (busy) return;
  busy = true;
  stopDiagram();
  try {
    lesson = await api(`/api/lessons/${encodeURIComponent(id)}`);
    diagramStep = 0;
    notice = null;
  } catch (e) {
    notice = { kind: 'error', text: e.message };
  } finally {
    busy = false;
  }
  render();
  window.scrollTo(0, 0);
}

function closeLesson() {
  stopDiagram();
  lesson = null;
  refresh();
}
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
  const writing = !live && state?.phase === 'feedback'
    && (state.feedback.explain.turns.some(t => t.running) || state.feedback.assessment?.running);
  if (!writing) return;
  pollTimer = setTimeout(async () => {
    try { state = await api('/api/state'); } catch { return; }
    if (state.phase === 'feedback' && !state.question?.scenario) renderClaude(); else render();
    pollWhileWriting();
  }, 1500);
}

// ------------------------------------------------------------------ MyHub's theme

/** Applies the theme chosen in MyHub (colours, radius, card opacity, font) as CSS variables; null keeps the defaults. */
async function loadTheme() {
  // Inside Orpheus the page is given the whole theme (window.__hubTheme); this is for opening it on its own.
  if (window.__hubTheme) return;
  let theme = null;
  try { theme = (await api('/api/theme')).theme; } catch { return; }
  const el = document.documentElement;
  if (!theme) { el.dataset.hubTheme = matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark'; return; }
  const vars = {
    '--hub-bg': theme.background, '--hub-surface': theme.surface, '--hub-surface-alt': theme.surfaceAlt,
    '--hub-line': theme.line, '--hub-text': theme.text, '--hub-subtext': theme.subText,
    '--hub-accent': theme.accent, '--hub-on-accent': theme.onAccent,
    '--hub-radius': `${theme.radius}px`, '--hub-radius-small': `${theme.radiusSmall}px`,
    '--hub-font': `"${theme.font}", "Segoe UI", sans-serif`,
  };
  for (const [k, v] of Object.entries(vars)) el.style.setProperty(k, v);
  el.style.colorScheme = theme.mode;
  el.dataset.hubTheme = theme.mode;
}

function initPicks() {
  const home = state?.home;
  if (!home) return;
  const fromSaved = s => ({ style: s?.style ?? 'mixed', kinds: new Set(s?.kinds ?? []), topics: new Set(s?.topics ?? []),
    plan: null, open: new Set(), showOptions: false });
  todayPick ??= fromSaved(home.savedFilter);
  practicePick ??= { ...fromSaved(home.savedPractice), shuffle: !!home.practiceShuffle };
}

/** Counts for the screen being shown: the Today or the Practice choice. */
async function loadPlans() {
  initPicks();
  if (view === 'learn') {
    try { lessons = await api('/api/lessons'); } catch (e) { notice = { kind: 'error', text: e.message }; }
    return;
  }
  if (view === 'stats' || !todayPick) return;
  const practice = view === 'practice';
  const pick = practice ? practicePick : todayPick;
  // Today also shows how you're doing and a lesson to carry on with. If those can't be read, studying still works.
  const extra = practice ? [] : [
    api('/api/stats').then(x => { stats = x; }).catch(() => {}),
    api('/api/lessons').then(x => { lessons = x; }).catch(() => {})];
  try {
    pick.plan = await api('/api/plan', { mode: practice ? 'practice' : 'daily', filter: filterOf(pick) });
  } catch (e) {
    notice = { kind: 'error', text: e.message };
  }
  await Promise.all(extra);
}

async function changePick(fn) {
  fn();
  render();
  await loadPlans();
  render();
}

async function openTab(tab) {
  notice = null;
  if (tab === 'stats') return showStats();
  view = tab;
  render();
  await refresh();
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
    : state.phase === 'home' && view === 'learn' ? learnView()
    : state.phase === 'home' ? homeView()
    : state.phase === 'finished' ? finishedView()
    : questionView();
  // Re-rendering replaces the DOM: keep the focused field (and its caret) focused.
  const active = document.activeElement;
  const activeId = active?.id;
  let selection = null;
  try { if (active?.setSelectionRange) selection = [active.selectionStart, active.selectionEnd]; } catch { /* not a text field */ }

  // Reading and answering keep to a comfortable width; the overviews use the room they have.
  root.classList.toggle('narrow', !!state && view !== 'stats' && (state.phase !== 'home' || (view === 'learn' && !!lesson)));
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
  const running = sessionMode();
  const shown = view === 'stats' ? 'stats' : running ?? view;
  const tab = (key, label) => h('button', {
    type: 'button',
    class: 'hk-tab',
    'aria-current': shown === key ? 'page' : null,
    disabled: running && key !== 'stats' && key !== running ? true : null,
    title: running && key !== 'stats' && key !== running ? 'Finish or end the current session first' : null,
    onclick: () => openTab(key),
  }, label);

  let progress = null;
  if (s && running && view !== 'stats' && state.phase !== 'finished') {
    if (s.mode === 'lesson') {
      progress = h('span', { class: 'progress' },
        h('span', { class: 'mode-chip' }, 'Lesson'), `${s.position} of ${s.total} · ${s.description}`);
    } else if (s.mode === 'practice') {
      progress = h('span', { class: 'progress' },
        h('span', { class: 'mode-chip' }, 'Practice'),
        `${s.answered} answered · ${s.correct} right · ${s.remaining} to go · ${s.description}`);
    } else {
      const meter = h('span', { class: 'hk-bar' }, h('i'));
      meter.firstChild.style.width = `${Math.round(100 * Math.max(0, s.position - 1) / Math.max(1, s.total))}%`;
      progress = h('span', { class: 'progress wide', title: s.description }, h('span', { class: 'mono' }, `${s.position} of ${s.total}`), meter,
        s.answered ? h('span', { class: 'mono ok' }, `${s.correct} of ${s.answered} right`) : null);
    }
  }
  // MyHub's own header already shows the module's name, so this bar is just navigation and progress.
  return [
    token && h('nav', { class: 'hk-tabs', 'aria-label': 'Quizzler' }, tab('today', 'Today'), tab('practice', 'Practice'), tab('learn', 'Learn'), tab('stats', 'Stats')),
    progress && h('div', { class: 'bar' }, progress, h('span', { class: 'spacer' }),
    running && view !== 'stats' && state.phase !== 'finished'
      ? button(s?.mode === 'practice' ? 'Stop practising' : s?.mode === 'lesson' ? 'Back to the lesson' : 'End session', () => endSession(), { cls: 'ghost' }) : null)];
}

function noToken() {
  return h('div', { class: 'card' },
    h('h1', null, 'Open Quizzler from MyHub'),
    h('p', { class: 'sub' }, 'This page needs the session token MyHub gives it. Open the Quizzler module in MyHub, ' +
      'or run quizzler-web yourself and use the link it prints.'));
}

// ---------- home: Today and Practice

const count = (n, l) => h('div', { class: 'count' }, h('div', { class: 'fig' }, n), h('div', { class: 'sub' }, l));
const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;

function homeView() {
  const home = state.home;
  if (!home.hasQuestions) {
    return h('div', { class: 'card' },
      h('h1', null, 'No questions yet'),
      h('p', { class: 'sub' }, 'Install Quizzler with tools/install.ps1 (the question bank is imported on start), or run quizzler import.'));
  }
  initPicks();
  return view === 'practice' ? practiceView(home) : todayView(home);
}

/** Everyday study: what spaced repetition says is due, plus today's new questions, optionally for some topics. */
function todayView(home) {
  const p = todayPick, plan = p.plan;
  const focused = p.topics.size > 0 || p.kinds.size > 0 || p.style !== 'mixed';
  const reviews = plan ? plan.reviews : home.dueReviews;
  const fresh = plan ? plan.new : home.newAvailable;
  const total = reviews + fresh;
  const showPicker = focused || p.showPicker;
  const pickTopics = () => { p.showPicker = true; render(); document.getElementById('focus-card')?.scrollIntoView({ block: 'nearest' }); };
  return [
    h('div', { class: 'hk-wide' },
      h('section', { class: 'hk-card hk-focal' },
        h('h1', { class: 'hk-headline' }, total > 0 ? `${plural(total, 'question')} today` : 'All caught up'),
        h('p', { class: 'hk-text' }, total > 0
          ? `${reviews} to review and ${fresh} new${focused ? ', in the topics you chose' : ''}.`
          : `Nothing is due${focused ? ' in the topics you chose' : ''}.${home.nextReview ? ` Next review ${home.nextReview}.` : ''}`),
        home.message ? h('p', { class: 'hk-text' }, home.message) : null,
        h('div', { class: 'hk-row' },
          total > 0 ? button('Start', startToday, { primary: true, id: 'start-today' }) : null,
          learnMoreButton(home.learnMore, total === 0),
          showPicker ? null : button('Choose topics', pickTopics),
          button('Practise anything', () => openTab('practice'), { cls: 'ghost' }))),
      stats ? todayFigures(stats) : null),
    showPicker ? h('div', { class: 'card', id: 'focus-card' },
      h('div', { class: 'card-head' },
        h('h2', null, 'Topics for today'),
        h('span', { class: 'sub small' }, 'Nothing ticked = everything.'),
        h('span', { class: 'spacer' }),
        focused ? null : button('Close', () => { p.showPicker = false; render(); }, { cls: 'small ghost' })),
      topicPicker(p, plan, 'daily'),
      optionsBlock(p, plan)) : null,
    stats ? h('div', { class: 'hk-two' },
      topicLevels(stats, plan),
      h('section', { class: 'card' }, h('h2', null, 'Coming up'), bars(stats.forecast, d => d.count, true),
        h('p', { class: 'hk-caption' }, 'Reviews due over the next two weeks'))) : null,
    carryOn(),
  ];
}

const percent = v => v == null ? '–' : `${Math.round(v * 100)}%`;

/** Four figures beside the headline: how it's going. */
function todayFigures(x) {
  const figure = (label, value, note) => h('div', null, h('div', { class: 'sub' }, label), h('div', { class: 'fig' }, value), h('div', { class: 'hk-caption' }, note));
  return h('section', { class: 'card figures' },
    figure('Day streak', x.currentStreak, `best ${x.longestStreak}`),
    figure('Right this month', percent(x.recentAccuracy), `of ${plural(x.recentAnswers, 'answer')}`),
    figure('Well learned', x.mature, `of ${x.questionsTotal} questions`),
    figure('Keep missing', x.leeches.length, x.leeches.length ? h('button', { type: 'button', class: 'link', onclick: showStats }, 'See which') : 'none, well done'));
}

/** The topics you got wrong most in the last 30 days, worst first: where a little practice helps most. */
function topicLevels(x, plan) {
  const names = new Map((plan?.categories ?? []).flatMap(c => c.topics).map(t => [t.topic, t]));
  const rows = x.topics.filter(t => t.recentAccuracy != null).sort((a, b) => a.recentAccuracy - b.recentAccuracy);
  return h('section', { class: 'card' },
    h('div', { class: 'card-head' }, h('h2', null, 'How well you know each topic'), h('span', { class: 'spacer' }), h('span', { class: 'hk-caption' }, 'right, last 30 days')),
    rows.length ? h('ul', { class: 'hk-list levels' }, rows.slice(0, 6).map(t => {
      const known = names.get(t.topic), bar = h('span', { class: 'hk-bar' }, h('i'));
      bar.firstChild.style.width = percent(t.recentAccuracy);
      return h('li', null, h('span', { class: 'hk-clip name', title: known?.name ?? t.topic }, known?.name ?? t.topic), bar,
        h('b', { class: 'mono' }, percent(t.recentAccuracy)), h('span', { class: 'hk-caption due' }, known?.due ? `${known.due} due` : 'none due'));
    })) : h('p', { class: 'sub' }, 'Answer a few questions and your topics show up here, weakest first.'),
    rows.length > 6 ? h('div', null, h('button', { type: 'button', class: 'link', onclick: showStats }, `All ${rows.length} topics`)) : null);
}

/** A lesson you've opened but not finished. */
function carryOn() {
  const l = (lessons?.categories ?? []).flatMap(c => c.topics).flatMap(t => t.lessons).find(x => x.opened && !x.read);
  return l ? h('section', { class: 'card row-card' },
    h('div', { class: 'hk-grow' }, h('h2', null, `Carry on: ${l.title}`), h('p', { class: 'sub' }, `Lesson, ${l.minutes} min read.`)),
    button('Open the lesson', () => { view = 'learn'; openLesson(l.id); })) : null;
}

/** Study as much as you like: every question in the chosen categories and topics, no daily limit. */
function practiceView(home) {
  const p = practicePick, plan = p.plan;
  const total = plan?.total ?? 0;
  return [
    h('div', { class: 'intro' },
      h('h1', null, 'Study as much as you like'),
      h('p', { class: 'sub' }, 'Pick whole categories or single topics and keep going for as long as you want: there\'s no daily limit. ' +
        'Questions you miss come back a few questions later. Answering one before it\'s due never pushes its next review further out, ' +
        'and new questions you get through are learned for real.'),
      home.message ? h('p', { class: 'notice info' }, home.message) : null),
    h('div', { class: 'card' },
      h('div', { class: 'card-head' }, h('h2', null, 'Topics'), h('span', { class: 'sub small' }, 'Nothing ticked = every topic.')),
      topicPicker(p, plan, 'practice'),
      h('div', { class: 'opt-row' },
        h('span', { class: 'opt-label' }, 'Order'),
        seg([['smart', 'Due, then new, then learned'], ['shuffle', 'Shuffled']], p.shuffle ? 'shuffle' : 'smart',
          v => { p.shuffle = v === 'shuffle'; render(); })),
      optionsBlock(p, plan)),
    h('div', { class: 'startbar' },
      h('div', { class: 'startbar-text' },
        h('strong', null, plan ? plural(total, 'question') : '…'),
        plan ? h('span', { class: 'sub small' }, `${plan.reviews} due · ${plan.new} new · ${plan.learned} learned`) : null),
      button('Start practising', () => startPractice(filterOf(p), p.shuffle), { primary: true, disabled: !plan || total === 0, id: 'start-practice' })),
  ];
}

/** Categories (tick one to take all its topics) that open up into their topics. */
function topicPicker(p, plan, mode) {
  if (!plan) return h('p', { class: 'sub small' }, 'Loading topics…');
  const all = plan.categories.flatMap(c => c.topics.map(t => t.topic));
  return h('div', { class: 'topics-pick' },
    h('div', { class: 'pick-tools' },
      h('span', { class: 'sub small' }, p.topics.size === 0 ? `All ${all.length} topics` : `${p.topics.size} of ${all.length} topics`),
      h('span', { class: 'spacer' }),
      button(p.open.size ? 'Collapse all' : 'Show all topics', () => {
        if (p.open.size) p.open.clear(); else plan.categories.forEach(c => p.open.add(c.key));
        render();
      }, { cls: 'small ghost' }),
      button('Clear', () => changePick(() => p.topics.clear()), { cls: 'small ghost', disabled: p.topics.size === 0 })),
    plan.categories.map(c => categoryRow(p, c, mode)));
}

function categoryRow(p, c, mode) {
  const keys = c.topics.map(t => t.topic);
  const picked = keys.filter(k => p.topics.has(k)).length;
  const sum = f => c.topics.reduce((n, t) => n + f(t), 0);
  const open = p.open.has(c.key);
  const box = h('input', {
    type: 'checkbox', checked: picked > 0 && picked === keys.length, 'aria-label': `All of ${c.name}`,
    onchange: e => changePick(() => keys.forEach(k => e.target.checked ? p.topics.add(k) : p.topics.delete(k))),
  });
  box.indeterminate = picked > 0 && picked < keys.length;
  return h('div', { class: `cat ${picked ? 'on' : ''}` },
    h('div', { class: 'cat-row' },
      h('label', { class: 'cat-main' }, box, h('span', { class: 'cat-name' }, c.name)),
      h('span', { class: 'cat-counts' }, countsText(mode, sum(t => t.total), sum(t => t.due), sum(t => t.unseen))),
      h('button', {
        type: 'button', class: 'cat-toggle', 'aria-expanded': String(open),
        onclick: () => { if (open) p.open.delete(c.key); else p.open.add(c.key); render(); },
      }, `${plural(c.topics.length, 'topic')} ${open ? '▴' : '▾'}`)),
    open ? h('div', { class: 'topic-grid' }, c.topics.map(t =>
      h('label', { class: `topic ${p.topics.has(t.topic) ? 'on' : ''}` },
        h('input', { type: 'checkbox', checked: p.topics.has(t.topic),
          onchange: e => changePick(() => { if (e.target.checked) p.topics.add(t.topic); else p.topics.delete(t.topic); }) }),
        h('span', { class: 'topic-name' }, t.name),
        h('span', { class: 'topic-counts' }, countsText(mode, t.total, t.due, t.unseen))))) : null);
}

function countsText(mode, total, due, unseen) {
  if (mode === 'practice') return plural(total, 'question') + (unseen ? ` · ${unseen} new` : '') + (due ? ` · ${due} due` : '');
  if (!due && !unseen) return 'nothing due';
  return [due ? `${due} due` : null, unseen ? `${unseen} unseen` : null].filter(Boolean).join(' · ');
}

/** Answer style and question types, folded away unless changed. */
function optionsBlock(p, plan) {
  const styles = [['mixed', 'As scheduled'], ['mc', 'Multiple choice'], ['typed', 'Typed']];
  const set = (p.style !== 'mixed' ? 1 : 0) + (p.kinds.size ? 1 : 0);
  const block = h('details', { class: 'more-options', open: p.showOptions || set > 0 ? true : null },
    h('summary', null, 'Answer style & question types', set ? h('span', { class: 'pill' }, `${set} changed`) : null),
    h('div', { class: 'opt-row' },
      h('span', { class: 'opt-label' }, 'Answer style'),
      seg(styles, p.style, v => changePick(() => { p.style = v; }))),
    h('p', { class: 'hint' }, p.style === 'mixed'
      ? 'As scheduled: multiple choice until you know a question, then typed from memory. Coding exercises only come with this style.'
      : p.style === 'mc' ? 'Only questions at the multiple-choice stage, including new ones.'
      : 'Only questions you already know, typed from memory. No new ones.'),
    h('div', { class: 'opt-row' },
      h('span', { class: 'opt-label' }, 'Question types'),
      h('div', { class: 'chips' }, (plan?.kinds ?? []).map(k =>
        chip(k.label, k.count, p.kinds.has(k.key), on => changePick(() => { if (on) p.kinds.add(k.key); else p.kinds.delete(k.key); }))))),
    h('p', { class: 'hint' }, p.kinds.size === 0 ? 'None picked = every type.' : ''));
  block.addEventListener('toggle', () => { p.showOptions = block.open; });
  return block;
}

function seg(options, value, onpick) {
  return h('div', { class: 'seg', role: 'radiogroup' }, options.map(([v, label]) =>
    h('button', { type: 'button', role: 'radio', 'aria-checked': String(v === value), class: v === value ? 'on' : null,
      disabled: busy || null, onclick: () => { if (v !== value) onpick(v); } }, label)));
}

function chip(label, n, on, ontoggle) {
  return h('button', { type: 'button', class: `chip ${on ? 'on' : ''}`, 'aria-pressed': String(on), disabled: busy || null,
    onclick: () => ontoggle(!on) }, label, n != null ? h('span', { class: 'c' }, n) : null);
}

function finishedView() {
  const f = state.finished;
  const pct = f.answered ? Math.round(100 * f.correct / f.answered) : 0;
  if (f.mode === 'lesson') {
    return [
      lastCompleted(),
      h('div', { class: 'hk-card hk-focal' },
        h('h1', { class: 'hk-headline' }, f.lesson.title),
        f.answered ? h('div', { class: 'counts' }, count(f.answered, 'answered'), count(`${pct}%`, 'right')) : null,
        h('p', { class: 'sub' }, 'Everything you answered is now in your reviews, and the lesson\'s quiz questions come first among your new ones, ' +
          'so it gets reinforced over the next few days.'),
        h('div', { class: 'actions' },
          button('Back to the lesson', () => endSession('learn'), { primary: true, id: 'done' }),
          button('All lessons', () => { lesson = null; endSession('learn'); }),
          button('Stats', showStats))),
    ];
  }
  const practice = f.mode === 'practice';
  return [
    lastCompleted(),
    h('div', { class: 'hk-card hk-focal' },
      h('h1', { class: 'hk-headline' }, practice ? 'You\'ve been through all of them' : 'Session done'),
      f.answered ? h('div', { class: 'counts' }, count(f.answered, 'answered'), count(`${pct}%`, 'right')) : null,
      !practice && f.nextReview ? h('p', { class: 'sub' }, `Next review ${f.nextReview}.`) : null,
      practice ? h('p', { class: 'sub' }, 'Go round again (questions you just got right keep their schedule), or pick other topics.') : null,
      h('div', { class: 'actions' },
        practice
          ? button('Go again', () => startPractice(f.again, f.shuffle), { primary: true, id: 'done' })
          : button('Done', () => endSession(), { primary: true, id: 'done' }),
        practice ? button('Pick other topics', () => endSession('practice')) : learnMoreButton(f.learnMore, false),
        practice ? null : button('Practise more →', () => endSession('practice')),
        button('Stats', showStats))),
  ];
}

// ---------- Learn: lessons

function learnView() {
  if (lesson) return lessonView(lesson);
  if (!lessons) return h('p', { class: 'loading' }, 'Loading lessons…');
  const intro = h('div', { class: 'intro' },
    h('h1', null, 'Understand it first, then remember it'),
    h('p', { class: 'sub' }, 'Each lesson is a proper read on one idea, with a step-by-step diagram of it working. ' +
      'At the end you analyse a scenario in writing and Claude marks it. The lesson\'s quiz questions then come first ' +
      'among your new questions, so the detail is reinforced over the following days with the context already in place.'));
  if (!lessons.categories.length) return [intro, h('div', { class: 'card' }, h('p', { class: 'sub' }, 'No lessons yet.'))];
  return [intro, lessons.categories.map(c => h('div', { class: 'card' },
    h('h2', null, c.name),
    c.topics.map(t => [
      h('div', { class: 'label' }, t.name),
      h('div', { class: 'lesson-grid' }, t.lessons.map(lessonCard)),
    ])))];
}

function lessonCard(l) {
  const status = l.read ? (l.checksDone >= l.checks ? 'Done' : 'Read') : l.opened ? 'Started' : 'New';
  return h('button', { type: 'button', class: `lesson-card ${l.read ? 'read' : ''}`, disabled: busy || null, onclick: () => openLesson(l.id) },
    h('div', { class: 'lesson-card-head' },
      h('span', { class: `pill status-${status.toLowerCase()}` }, status),
      h('span', { class: 'sub small' }, `${l.minutes} min read`)),
    h('div', { class: 'lesson-title' }, l.title),
    h('div', { class: 'sub small' }, l.summary),
    h('div', { class: 'lesson-progress sub small' },
      `Written check ${l.checksDone}/${l.checks} · quiz questions seen ${l.questionsSeen}/${l.questions}`));
}

function lessonView(l) {
  const after = Math.min(l.diagram?.after ?? 1, l.sections.length);
  const body = [];
  l.sections.forEach((s, i) => {
    body.push(h('section', { class: 'lesson-section' }, h('h2', null, s.heading), richText(s.text)));
    if (l.diagram && i + 1 === after) body.push(diagramView(l.diagram));
  });
  const checks = l.checks.length;
  return [
    h('div', { class: 'lesson-back' }, button('← All lessons', closeLesson, { cls: 'ghost small' })),
    h('article', { class: 'card lesson' },
      h('div', { class: 'eyebrow' }, `${l.topicName} · ${l.minutes} min read`),
      h('h1', null, l.title),
      h('p', { class: 'sub lesson-summary' }, l.summary),
      body),
    h('div', { class: 'card hero practice' },
      h('div', { class: 'eyebrow' }, 'Check your understanding'),
      h('h2', null, checks === 1 ? 'One written question' : `${checks} written questions`),
      h('ul', { class: 'check-list' }, l.checks.map(c => h('li', null, h('span', { html: md(c.prompt) }), c.answered ? h('span', { class: 'pill' }, 'answered') : null))),
      h('p', { class: 'sub small' }, l.claudeMarks
        ? 'Claude marks your answers against the key points; you confirm each result.'
        : 'Claude isn\'t set up, so you\'ll compare your answers with a model answer and mark them yourself.'),
      h('div', { class: 'actions' },
        button('Answer the written questions', () => startLesson(l.id, 'check'), { primary: true, id: 'start-lesson' }),
        l.questions ? button(`Quiz me on its ${l.questions} questions now`, () => startLesson(l.id, 'quiz')) : null),
      h('p', { class: 'hint' }, l.read
        ? `Read. Its quiz questions come first among your new ones (${l.questionsSeen} of ${l.questions} seen so far).`
        : 'Starting the written questions marks the lesson as read, and its quiz questions then come first among your new ones.')),
  ];
}

/** Markdown with paragraphs and "- " bullet lists (and ``` fences, which may contain blank lines). */
function richText(text) {
  const out = [];
  (text ?? '').split(/(```[a-zA-Z]*\n[\s\S]*?```)/).forEach(part => {
    if (part.startsWith('```')) { out.push(h('div', { html: md(part) })); return; }
    for (const para of part.split(/\n\s*\n/)) {
      const lines = para.trim().split('\n');
      if (!lines[0]) continue;
      // Runs of plain lines become a paragraph; runs of "- " or "1. " lines become a list.
      const kind = x => /^\s*[-*] /.test(x) ? 'ul' : /^\s*\d+\. /.test(x) ? 'ol' : 'p';
      let run = [], runKind = null;
      const flush = () => {
        if (!run.length) return;
        out.push(runKind === 'p'
          ? h('p', { html: md(run.join('\n')) })
          : h(runKind, { class: 'prose-list' }, run.map(x => h('li', { html: md(x.replace(/^\s*([-*]|\d+\.) /, '')) }))));
        run = [];
      };
      for (const line of lines) {
        if (kind(line) !== runKind) { flush(); runKind = kind(line); }
        run.push(line);
      }
      flush();
    }
  });
  return h('div', { class: 'rich' }, out);
}

// ---------- the lesson's diagram: boxes and arrows, one step at a time

const SVG = 'http://www.w3.org/2000/svg';
function s(tag, attrs, ...children) {
  const el = document.createElementNS(SVG, tag);
  for (const [k, v] of Object.entries(attrs ?? {})) if (v !== undefined && v !== null && v !== false) el.setAttribute(k, v);
  for (const c of children.flat(Infinity)) if (c !== null && c !== undefined && c !== false) el.append(c instanceof Node ? c : document.createTextNode(String(c)));
  return el;
}

const CELL_W = 225, CELL_H = 128, BOX_W = 140, BOX_H = 52;

function stepDiagram(by) {
  const steps = lesson?.diagram?.steps.length ?? 0;
  if (!steps) return;
  diagramStep = Math.max(0, Math.min(steps - 1, diagramStep + by));
  render();
}

function stopDiagram() {
  clearInterval(diagramTimer);
  diagramTimer = 0;
}

function playDiagram() {
  if (diagramTimer) { stopDiagram(); render(); return; }
  const steps = lesson.diagram.steps.length;
  if (diagramStep >= steps - 1) diagramStep = 0;
  diagramTimer = setInterval(() => {
    if (!lesson?.diagram || diagramStep >= lesson.diagram.steps.length - 1) { stopDiagram(); render(); return; }
    diagramStep++;
    render();
  }, 3200);
  render();
}

function diagramView(d) {
  const step = d.steps[Math.min(diagramStep, d.steps.length - 1)];
  const lit = new Set(step.highlight);
  const nodes = new Map(d.nodes.map(n => [n.id, n]));
  const xs = d.nodes.map(n => n.x), ys = d.nodes.map(n => n.y);
  const minX = Math.min(...xs), maxX = Math.max(...xs), minY = Math.min(...ys), maxY = Math.max(...ys);
  const cx = n => (n.x - minX) * CELL_W + CELL_W / 2;
  const cy = n => (n.y - minY) * CELL_H + CELL_H / 2;
  const width = (maxX - minX + 1) * CELL_W, height = (maxY - minY + 1) * CELL_H;
  const state = id => lit.size === 0 ? '' : lit.has(id) ? (step.bad ? 'on bad' : 'on') : 'dim';

  // An edge runs between the boxes' borders, not their centres.
  const clip = (n, dx, dy, half) => {
    const t = Math.min(dx ? (BOX_W / 2 + half) / Math.abs(dx) : Infinity, dy ? (BOX_H / 2 + half) / Math.abs(dy) : Infinity);
    return [cx(n) + dx * t, cy(n) + dy * t];
  };
  const edges = d.edges.map(e => {
    const a = nodes.get(e.from), b = nodes.get(e.to);
    const dx = cx(b) - cx(a), dy = cy(b) - cy(a);
    const len = Math.hypot(dx, dy) || 1;
    // Two edges between the same pair (there and back) sit side by side.
    const back = d.edges.some(o => o.from === e.to && o.to === e.from);
    const off = back ? 8 : 0, ox = -dy / len * off, oy = dx / len * off;
    const [x1, y1] = clip(a, dx, dy, 4), [x2, y2] = clip(b, -dx, -dy, 4);
    const k = `${e.from}>${e.to}`;
    // A pair's labels sit on either side of the pair, not on top of each other.
    const lx = back ? ox * 2.6 : 0, ly = back ? oy * 2.6 : 0;
    const mx = (x1 + x2) / 2 + lx, my = (y1 + y2) / 2 + ly;
    const st = state(k);
    const marker = st.includes('bad') ? 'arrow-bad' : st.includes('on') ? 'arrow-on' : 'arrow';
    return s('g', { class: `edge ${e.dashed ? 'dashed' : ''} ${st}` },
      s('line', { x1: x1 + ox, y1: y1 + oy, x2: x2 + ox, y2: y2 + oy, 'marker-end': `url(#${marker})` }),
      e.label ? s('g', { class: 'edge-label' },
        s('rect', { x: mx - e.label.length * 3.3 - 6, y: my - 9, width: e.label.length * 6.6 + 12, height: 18, rx: 4 }),
        s('text', { x: mx, y: my + 4, 'text-anchor': 'middle' }, e.label)) : null);
  });

  const boxes = d.nodes.map(n => {
    const x = cx(n) - BOX_W / 2, y = cy(n) - BOX_H / 2;
    const kind = n.kind || 'service';
    const shape = kind === 'store'
      ? [s('rect', { x, y: y + 6, width: BOX_W, height: BOX_H - 6, rx: 6 }), s('ellipse', { cx: cx(n), cy: y + 7, rx: BOX_W / 2, ry: 7 })]
      : kind === 'queue'
        ? [s('rect', { x, y, width: BOX_W, height: BOX_H, rx: 6 }),
          [0.62, 0.74, 0.86].map(f => s('line', { class: 'slot', x1: x + BOX_W * f, y1: y + 8, x2: x + BOX_W * f, y2: y + BOX_H - 8 }))]
        : s('rect', { x, y, width: BOX_W, height: BOX_H, rx: kind === 'client' ? BOX_H / 2 : 8 });
    const words = wrapLabel(n.label, kind === 'queue' ? 12 : 18);
    return s('g', { class: `node kind-${kind} ${state(n.id)}` }, shape,
      words.map((w, i) => s('text', { x: kind === 'queue' ? x + BOX_W * 0.31 : cx(n), y: cy(n) + 5 + (i - (words.length - 1) / 2) * 15, 'text-anchor': 'middle' }, w)));
  });

  const svg = s('svg', { class: 'diagram-svg', viewBox: `0 0 ${width} ${height}`, role: 'img', 'aria-label': step.caption },
    s('defs', null, ['arrow', 'arrow-on', 'arrow-bad'].map(m =>
      s('marker', { id: m, class: m, viewBox: '0 0 10 10', refX: 9, refY: 5, markerWidth: 9, markerHeight: 9, markerUnits: 'userSpaceOnUse', orient: 'auto-start-reverse' },
        s('path', { d: 'M0,0 L10,5 L0,10 z' })))),
    edges, boxes);
  svg.style.maxWidth = `${width}px`;

  const n = d.steps.length;
  return h('figure', { class: 'diagram' },
    svg,
    h('figcaption', { class: `diagram-caption ${step.bad ? 'bad' : ''}`, 'aria-live': 'polite' },
      h('span', { class: 'step-num' }, `${Math.min(diagramStep, n - 1) + 1}/${n}`), h('span', { html: md(step.caption) })),
    h('div', { class: 'diagram-controls' },
      button('◀ Back', () => { stopDiagram(); stepDiagram(-1); }, { cls: 'small', disabled: diagramStep === 0 }),
      button(diagramTimer ? '❚❚ Pause' : '▶ Play', playDiagram, { cls: 'small' }),
      button('Next ▶', () => { stopDiagram(); stepDiagram(1); }, { cls: 'small', disabled: diagramStep >= n - 1 }),
      h('div', { class: 'step-dots' }, d.steps.map((_, i) =>
        h('button', { type: 'button', class: `dot ${i === diagramStep ? 'on' : ''}`, 'aria-label': `Step ${i + 1}`,
          onclick: () => { stopDiagram(); diagramStep = i; render(); } }))),
      h('span', { class: 'sub small' }, '← → to step')));
}

function wrapLabel(text, max) {
  const lines = [];
  let line = '';
  for (const word of text.split(' ')) {
    if (line && (line + ' ' + word).length > max) { lines.push(line); line = word; } else line = line ? line + ' ' + word : word;
  }
  if (line) lines.push(line);
  return lines.slice(0, 3);
}

// ---------- question & feedback

function lastCompleted() {
  const c = state.lastCompleted;
  if (!c) return null;
  const text = c.requeued ? 'Last question: missed, so it comes back in a few questions.'
    : c.early ? `Last question: right. It wasn't due yet, so its schedule stays as it was (next review ${c.nextReview}).`
    : `Last question: next time ${c.nextMode}, ${c.nextReview}.`;
  return h('div', { class: 'toast' }, h('span', { class: c.correct ? 'ok' : 'no' }, c.correct ? '✔ ' : '✘ '), text);
}

function questionView() {
  const q = state.question;
  const f = state.feedback;

  syncDrafts(q);

  const card = h('section', { class: 'question' },
    h('div', { class: 'meta' },
      h('span', { class: 'pill' }, q.kindLabel), h('span', { class: 'pill', title: q.topic }, q.topicName),
      h('span', { class: 'pill' }, `difficulty ${q.difficulty}`),
      q.isNew ? h('span', { class: 'badge' }, 'NEW') : null),
    q.scenario ? h('div', { class: 'passage' }, h('div', { class: 'label' }, 'Read this'), richText(q.scenario.passage)) : null,
    mdBlock(q.prompt, 'prompt'),
    q.tablesError ? h('div', { class: 'notice error' }, q.tablesError) : null,
    // After a SQL answer the tables are shown again with the rows that matter, so don't show them twice.
    f?.sql ? null : tables(q.tables),
    q.code ? code(q.code) : null,
    q.mode === 'choice' ? choiceBlock(q, f)
      : q.mode === 'typed' ? typedBlock(q, f)
      : q.mode === 'written' ? writtenBlock(q, f)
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
      h('span', { class: 'body' }, q.optionsAreCode ? code(option) : h('span', { html: md(option) })),
      cls === 'correct' ? h('span', { class: 'mark' }, '✔ Right') : cls === 'wrong' ? h('span', { class: 'mark' }, '✘ Yours') : null);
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

function writtenBlock(q, f) {
  if (f) return [h('div', { class: 'label' }, 'Your answer'), h('div', { class: 'written-answer' }, f.response)];
  const field = h('textarea', { id: 'typed', rows: 9, class: 'written', value: typed.text,
    placeholder: 'Write your analysis in your own words. A few clear sentences is enough.' });
  const words = h('span', { class: 'sub small' });
  const countWords = () => { const n = typed.text.trim() ? typed.text.trim().split(/\s+/).length : 0; words.textContent = `${n} word${n === 1 ? '' : 's'}`; };
  field.addEventListener('input', () => { typed.text = field.value; countWords(); });
  field.addEventListener('keydown', e => { if (e.key === 'Enter' && e.ctrlKey) { e.preventDefault(); submitWritten(); } });
  countWords();
  return [
    h('div', { class: 'hint' }, q.scenario.claudeMarks
      ? `Claude marks it against the ${q.scenario.points} key points a good answer makes, then you confirm the result.`
      : `Then compare it with a model answer and the ${q.scenario.points} key points, and mark it yourself.`),
    field,
    h('div', { class: 'actions' },
      button(q.scenario.claudeMarks ? 'Submit for marking (Ctrl+Enter)' : 'Compare (Ctrl+Enter)', submitWritten, { primary: true }),
      words)];
}

/** Feedback on a written answer: Claude's marking (or the key points to mark against), the model answer, the outcome. */
function writtenFeedback(q, f) {
  const a = f.assessment;
  const verdictText = { right: '✔ Right', partly: '◐ Partly right', wrong: '✘ Not quite' };
  const verdictCls = { right: 'correct', partly: 'partly', wrong: 'incorrect' };
  let head;
  if (a?.running) head = h('div', { class: 'verdict self-grade' }, 'Claude is marking your answer', h('span', { class: 'dots' }, h('i'), h('i'), h('i')));
  else if (a?.verdict) head = h('div', { class: `verdict ${verdictCls[a.verdict]}` }, verdictText[a.verdict], a.via ? h('span', { class: 'via sub small' }, `marked by ${a.via}`) : null);
  else head = h('div', { class: 'verdict self-grade' }, a?.error ? 'Couldn\'t get Claude\'s marking' : 'Mark it yourself');

  const points = h('ul', { class: 'rubric' }, (f.rubric ?? []).map((p, i) => {
    const covered = a?.covered?.[i];
    const cls = a?.verdict ? (covered ? 'hit' : 'miss') : '';
    return h('li', { class: cls }, h('span', { class: 'mark' }, a?.verdict ? (covered ? '✔' : '✘') : '•'), h('span', { html: md(p) }));
  }));

  const suggested = a?.verdict;
  const pick = (outcome, k, label) => button(key(k, label), () => complete(outcome),
    { primary: suggested === outcome, id: suggested === outcome || (!suggested && outcome === 'right') ? 'first-action' : undefined });

  return h('div', { class: 'card' },
    head,
    a?.verdict && a.feedback ? h('div', { class: 'assessment', html: md(a.feedback) }) : null,
    a?.error ? h('div', { class: 'notice error' }, a.error, ' ', button('Ask again', () => act('/api/assess/retry', { questionId: q.id }), { cls: 'small' })) : null,
    h('div', { class: 'label' }, a?.verdict ? 'Key points' : 'A good answer makes these points'),
    points,
    h('details', { class: 'model', open: !a || !!a.error ? true : null }, h('summary', null, 'A model answer'), richText(f.answer)),
    mdBlock(f.explanation, 'explanation'),
    q.lesson ? lessonHint(q.lesson) : null,
    claudeCard(q, f),
    h('div', { class: 'actions' },
      h('span', { class: 'sub small' }, a?.running ? 'You can mark it now, or wait for Claude:' : suggested ? 'Agree with the marking, or change it:' : 'How did you do?'),
      pick('right', '1', 'Right'), pick('partly', '2', 'Partly'), pick('wrong', '3', 'Wrong'),
      f.flagged ? h('span', { class: 'sub small' }, 'Flagged, thanks.') : button(key('F', 'Flag'), () => { flagging = true; render(); })),
    flagging ? flagBox() : null);
}

function lessonHint(ref) {
  return h('p', { class: 'lesson-hint sub small' }, '📖 This is covered in the lesson ', h('strong', null, ref.title),
    ref.read ? '.' : ': you haven\'t read it yet. Find it under Learn.');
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
  if (q.mode === 'written') return writtenFeedback(q, f);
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
    q.lesson && f.state !== 'correct' ? lessonHint(q.lesson) : null,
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
  const pct = percent;
  const tile = (n, l) => h('div', { class: 'card tile' }, h('div', { class: 'fig' }, n), h('div', { class: 'sub' }, l));
  return [
    h('div', { class: 'tiles' },
      tile(s.currentStreak, `day streak (best ${s.longestStreak})`),
      tile(`${s.correctToday}/${s.answeredToday}`, 'right today'),
      tile(pct(s.recentAccuracy), `right, last 30 days (${s.recentAnswers})`),
      tile(`${s.seen}/${s.questionsTotal}`, 'questions seen'),
      tile(s.typed, 'at the typed stage'),
      tile(s.mature, 'well learned (21+ days)')),
    h('div', { class: 'hk-two' },
      h('div', { class: 'card' }, h('h2', null, 'Coming up (next 14 days)'), bars(s.forecast, d => d.count, true)),
      h('div', { class: 'card' }, h('h2', null, 'Answers (last 30 days)'), bars(s.activity, d => d.count, false))),
    h('div', { class: 'card' }, h('h2', null, 'By topic'),
      h('div', { class: 'hk-table-wrap', tabindex: 0, role: 'region', 'aria-label': 'By topic' }, h('table', { class: 'topics' },
        h('thead', null, h('tr', null, h('th', null, 'Topic'), h('th', { class: 'num' }, 'Questions'), h('th', { class: 'num' }, 'Seen'), h('th', { class: 'num' }, 'Learned'), h('th', { class: 'num' }, 'Right (30 days)'))),
        h('tbody', null, s.topics.map(t => h('tr', null,
          h('td', null, t.topic), h('td', { class: 'num' }, t.questions), h('td', { class: 'num' }, t.seen), h('td', { class: 'num' }, t.mature), h('td', { class: 'num' }, pct(t.recentAccuracy)))))))),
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
  if (!state || view === 'stats') return;
  const id = `${state.phase}:${state.question?.id ?? ''}`;
  const area = document.getElementById('editor');
  if (area && editor) area.scrollTop = editor.scroll;
  if (flagging) { document.getElementById('flag-note')?.focus(); return; }
  if (focusedFor === id || busy) return;
  focusedFor = id;
  const target = document.getElementById('typed') || (area && !area.readOnly ? area : null)
    || document.getElementById('first-action') || document.getElementById('start-today') || document.getElementById('start-practice') || document.getElementById('learn-more') || document.getElementById('done');
  target?.focus({ preventScroll: true });
}

document.addEventListener('keydown', e => {
  if (!state || view === 'stats' || busy || e.ctrlKey || e.altKey || e.metaKey) return;
  const target = e.target;
  if (target.matches('input, textarea')) return;
  if (e.key === 'Enter' && target.matches('button')) return; // the button handles it
  const k = e.key.toLowerCase();

  if (state.phase === 'home' && view === 'learn' && lesson?.diagram) {
    if (e.key === 'ArrowRight') { e.preventDefault(); stopDiagram(); stepDiagram(1); }
    else if (e.key === 'ArrowLeft') { e.preventDefault(); stopDiagram(); stepDiagram(-1); }
    return;
  }
  if (state.phase === 'feedback' && state.question.mode === 'written') {
    const run = fn => { e.preventDefault(); fn(); };
    const verdict = state.feedback.assessment?.verdict;
    if (e.key === '1') run(() => complete('right'));
    else if (e.key === '2') run(() => complete('partly'));
    else if (e.key === '3') run(() => complete('wrong'));
    else if (e.key === 'Enter' && verdict) run(() => complete('next'));
    else if (k === 'f' && !state.feedback.flagged) run(() => { flagging = true; render(); });
    else if (k === 'x' && (state.feedback.explain.turns.length || (state.feedback.explain.canAsk && !live))) run(toggleClaude);
    return;
  }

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
  if (view !== 'stats' && !lesson && (!state || state.phase === 'home')) refresh();
});

if (token) { loadTheme(); refresh(); } else render();
