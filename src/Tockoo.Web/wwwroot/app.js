import { Graph, el } from './graph.js';

// Text always goes in as text nodes. Job output is untrusted and must never be parsed as HTML.
const h = (tag, props = {}, ...kids) => {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props ?? {})) {
    if (v == null || v === false) continue;
    if (k.startsWith('on')) e.addEventListener(k.slice(2), v); else if (k === 'class') e.className = v; else if (v === true) e.setAttribute(k, ''); else e.setAttribute(k, v);
  }
  e.append(...clean(kids));
  return e;
};
function clean(kids) { return kids.flat(Infinity).filter(k => k != null && k !== false); }
const $ = id => document.getElementById(id);
const main = $('main');
const place = window.tockoo ?? {};
if (place.environment) { $('environment').textContent = place.environment; $('environment').hidden = false; }
if (place.theme) { // the same colour on the browser tab
  const colour = getComputedStyle(document.documentElement).getPropertyValue('--brand').trim();
  document.querySelector('link[rel=icon]').href = 'data:image/svg+xml,' + encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><rect width="16" height="16" rx="3" fill="${colour}"/><path d="M4 5h8M8 5v7" stroke="#fff" stroke-width="2"/></svg>`);
}
let me, timer, generation = 0;

class ApiError extends Error { constructor(status, message) { super(message); this.status = status; } }
async function api(path, { method = 'GET', body, key } = {}) {
  const r = await fetch('/api' + path, {
    method, headers: { ...(body !== undefined && { 'Content-Type': 'application/json' }), ...(key && { 'Idempotency-Key': key }) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await r.text();
  const data = text && r.headers.get('content-type')?.includes('json') ? JSON.parse(text) : null;
  if (!r.ok) throw new ApiError(r.status, [data?.detail ?? `The server answered ${r.status}.`, ...(data?.errors ?? [])].join('\n'));
  return data;
}

const CLASS = {
  Succeeded: 'good', Failed: 'bad', TimedOut: 'bad', Rejected: 'bad', CompletedWithFailures: 'bad', Running: 'running', Dispatched: 'running', Queued: 'running', Ready: 'running',
  Blocked: 'warn', WaitingForIntervention: 'warn', RetryScheduled: 'warn', Unknown: 'warn', Unavailable: 'bad', Online: 'good',
};
const LABEL = { WaitingForIntervention: 'Needs attention', CompletedWithFailures: 'Finished with failures', RetryScheduled: 'Retry scheduled', TimedOut: 'Timed out' };
const DISPATCH = { NodeUnavailable: 'Node unavailable', ExecutionUnknown: 'Outcome unknown', QueuedForNode: 'Queued' };
const status = s => h('span', { class: `s ${CLASS[s] ?? 'idle'}` }, LABEL[s] ?? s);
const jobLabel = j => j.outcomeUnknown ? 'Outcome unknown' : j.status === 'Dispatched' ? DISPATCH[j.dispatchStatus] ?? 'Dispatched' : LABEL[j.status] ?? j.status;
const jobClass = j => j.outcomeUnknown || j.dispatchStatus === 'NodeUnavailable' ? 'warn' : CLASS[j.status] ?? 'idle';
const time = t => t ? h('time', { datetime: t, title: t }, new Date(t).toLocaleString()) : '–';
const span = (a, b) => {
  if (!a) return '–';
  const s = Math.max(0, Math.round((new Date(b ?? Date.now()) - new Date(a)) / 1000));
  return s < 60 ? `${s} s` : s < 3600 ? `${Math.floor(s / 60)} min ${s % 60} s` : `${Math.floor(s / 3600)} h ${Math.floor(s % 3600 / 60)} min`;
};
const enc = encodeURIComponent;
const runLink = r => h('a', { href: `#/runs/${r.runId}`, class: 'mono' }, r.runId.slice(-10));
const table = (heads, rows, empty) => h('div', { class: 'panel scroll' }, rows.length
  ? h('table', {}, h('thead', {}, h('tr', {}, heads.map(x => h('th', {}, x)))), h('tbody', {}, rows.map(r => h('tr', {}, r.map(c => c instanceof HTMLTableCellElement ? c : h('td', {}, c))))))
  : h('p', { class: 'dim', style: null }, '\u00a0\u00a0' + empty));

function toast(text) {
  const t = $('toast'); t.textContent = text; t.hidden = false;
  clearTimeout(toast.t); toast.t = setTimeout(() => { t.hidden = true; }, 7000);
}
/** Runs a change. The key is made once per click, so a retried request cannot act twice. */
async function change(button, path, body, done) {
  button.disabled = true;
  try { const r = await api(path, { method: 'POST', body: body ?? {}, key: crypto.randomUUID?.() ?? `${Date.now()}-${Math.random()}` }); done?.(r); }
  catch (e) { toast(e.message); }
  finally { button.disabled = false; }
}
const copy = text => h('button', { class: 'link', onclick: e => { navigator.clipboard?.writeText(text); e.target.textContent = 'Copied'; } }, 'Copy');

/** Loads now and then every few seconds; a failed refresh keeps the old data on screen and says so. */
async function live(load, every = 3000) {
  const mine = generation;
  let last = Date.now();
  const tick = async () => {
    try { await load(() => mine === generation); last = Date.now(); if (mine === generation) $('stale').hidden = true; }
    catch (e) {
      if (mine !== generation) return;
      if (e.status === 401) return signIn();
      if (!main.childElementCount || e.status === 404) { main.replaceChildren(h('p', { class: 'panel' }, e.message)); return; }
      $('stale').textContent = `Not updating since ${new Date(last).toLocaleTimeString()}`; $('stale').hidden = false;
    }
    if (mine === generation) timer = setTimeout(tick, every);
  };
  await tick();
}

function runRows(items) {
  return items.map(r => [runLink(r), r.dagId, r.revision, status(r.status), time(r.createdUtc), span(r.startedUtc, r.endedUtc), `${r.succeededJobs} of ${r.totalJobs}`, r.failedJobs ? h('span', { class: 'bad' }, r.failedJobs) : '0', r.createdBy]);
}
const RUN_HEADS = ['Run', 'DAG', 'Revision', 'Status', 'Started', 'Duration', 'Succeeded', 'Failed', 'By'];

const pauseButton = (d, s) => me.operator && h('button', { class: 'link', onclick: e => change(e.target, `/dags/${enc(d.dagId)}/schedule/${s.paused ? 'resume' : 'pause'}`, {}, route) }, s.paused ? 'Resume' : 'Pause');
const notStarted = s => s.lastResult && s.lastResult !== 'Started' && h('div', { class: 'warn' }, time(s.lastDueUtc), ' ', s.lastResult);

/** What a DAG starts after, and which of those have already had their run. */
function startAfter(d) {
  const s = d.startAfter;
  if (s.problem) return h('span', { class: 'bad' }, s.problem);
  return h('span', {}, 'After ', pauseButton(d, s),
    s.upstreams.map(u => h('div', {}, u.dagId, h('span', { class: 'dim' }, u.when === 'finished' ? ' finished' : ' succeeded'), ' ',
      !u.exists ? h('span', { class: 'warn' }, 'no such DAG') : u.pendingRunId && [runLink({ runId: u.pendingRunId }), ' ready'])),
    s.paused ? h('div', { class: 'warn' }, 'Paused') : s.heldByOpenRun && h('div', { class: 'dim' }, 'Starts when the current run has ended'), notStarted(s));
}

/** The schedule, when it starts next, and why the last start did not happen if it did not. */
function schedule(d) {
  if (d.startAfter) return startAfter(d);
  const s = d.schedule;
  if (!s) return 'By hand';
  return h('span', {}, h('span', { class: 'mono' }, s.cron), ` ${s.timeZone} `,
    pauseButton(d, s),
    h('div', { class: s.paused ? 'warn' : 'dim' }, s.paused ? 'Paused' : s.nextUtc ? ['Next: ', time(s.nextUtc)] : 'Starting up'),
    notStarted(s));
}

function overview() {
  return live(async current => {
    const [dags, running, waiting] = await Promise.all([api('/dags'), api('/runs?status=Running&pageSize=50'), api('/runs?status=WaitingForIntervention&pageSize=50')]);
    if (!current()) return;
    const active = [...waiting.items, ...running.items];
    main.replaceChildren(
      h('div', { class: 'row' }, h('h1', {}, 'Overview')),
      h('h2', {}, `Active runs (${active.length})`), table(RUN_HEADS, runRows(active), 'Nothing is running.'),
      h('h2', {}, `DAGs (${dags.length})`),
      table(['DAG', 'Revision', 'Jobs', 'Starts', 'Last run', 'Outcome', 'Failed jobs', ''], dags.map(d => [
        h('span', {}, d.latestRevision ? h('a', { href: `#/dags/${enc(d.dagId)}/${enc(d.latestRevision)}` }, d.dagId) : d.dagId, h('div', { class: 'dim' }, d.description ?? '')),
        d.latestRevision ?? 'Not published', d.jobs ?? '–', schedule(d), d.lastRun ? h('span', {}, runLink(d.lastRun), ' ', time(d.lastRun.createdUtc)) : 'Never', d.lastRun ? status(d.lastRun.status) : '–', d.lastRun?.failedJobs ?? '–',
        h('span', {}, h('a', { href: `#/runs?dagId=${enc(d.dagId)}` }, 'History'), ' ', me.operator && d.latestRevision && h('button', {
          onclick: e => change(e.target, `/dags/${enc(d.dagId)}/runs`, { revision: d.latestRevision }, r => { location.hash = `#/runs/${r.runId}`; }) }, 'Start run')),
      ]), 'No DAGs yet. Add one to the configured source or publish it through the API.'));
  }, 5000);
}

function history(query) {
  const go = extra => { const q = new URLSearchParams([...Object.entries({ ...query, cursor: '', ...extra })].filter(([, v]) => v)); location.hash = '#/runs' + (q.size ? '?' + q : ''); };
  const states = ['Pending', 'Running', 'WaitingForIntervention', 'Succeeded', 'CompletedWithFailures', 'Failed', 'Cancelled'];
  const body = h('div');
  main.replaceChildren(h('div', { class: 'row' }, h('h1', { class: 'grow' }, 'Run history'),
    h('input', { placeholder: 'DAG ID', 'aria-label': 'DAG ID', value: query.dagId ?? '', onchange: e => go({ dagId: e.target.value }) }),
    h('select', { 'aria-label': 'Status', onchange: e => go({ status: e.target.value }) }, h('option', { value: '' }, 'Any status'), states.map(s => h('option', { value: s, selected: s === query.status }, LABEL[s] ?? s))),
    h('input', { placeholder: 'Run or correlation ID', 'aria-label': 'Run or correlation ID', size: 34, value: query.search ?? '', onchange: e => go({ search: e.target.value }) })), body);
  return live(async current => {
    const r = await api('/runs?' + new URLSearchParams(query));
    if (!current()) return;
    body.replaceChildren(table(RUN_HEADS, runRows(r.items), 'No runs match.'), h('div', { class: 'row' },
      query.cursor && h('button', { onclick: () => window.history.back() }, 'Newer'), r.nextCursor && h('button', { onclick: () => go({ cursor: r.nextCursor }) }, 'Older')));
  }, 5000);
}

const legend = () => {
  const line = soft => el('svg', { width: 34, height: 8 }, el('path', { class: `edge ${soft ? 'soft' : ''}`, d: 'M0,4H34' }));
  return h('div', { class: 'legend' }, h('span', {}, line(false), ' Hard: needs success'), h('span', {}, line(true), ' Soft: needs an end, success or failure'),
    [['idle', 'Pending'], ['running', 'Running'], ['good', 'Succeeded'], ['bad', 'Failed'], ['warn', 'Blocked or needs attention']].map(([c, t]) => h('span', { class: 's ' + c }, t)));
};
const zoomButtons = g => h('div', { class: 'zoom' }, h('button', { 'aria-label': 'Zoom in', onclick: () => g().zoom(1.25) }, '+'), h('button', { 'aria-label': 'Zoom out', onclick: () => g().zoom(0.8) }, '−'), h('button', { onclick: () => g().fit() }, 'Fit'));

async function definition(dagId, revision) {
  let graph;
  return live(async current => {
    if (graph) return;
    const [d, revisions] = await Promise.all([api(`/dags/${enc(dagId)}/revisions/${enc(revision)}`), api(`/dags/${enc(dagId)}/revisions`)]);
    if (!current()) return;
    const box = h('div', { class: 'panel graph' }), info = h('div', { class: 'panel' }, h('p', { class: 'dim' }, 'Select a job to see its definition.'));
    main.replaceChildren(h('div', { class: 'row' }, h('h1', {}, dagId), h('select', { 'aria-label': 'Revision', onchange: e => { location.hash = `#/dags/${enc(dagId)}/${enc(e.target.value)}`; } },
      revisions.map(r => h('option', { value: r.revision, selected: r.revision === revision }, `${r.revision} (${r.status})`))), h('span', { class: 'dim grow' }, d.definition.description ?? ''),
    me.operator && d.record.status === 'published' && h('button', { class: 'primary', onclick: e => change(e.target, `/dags/${enc(dagId)}/runs`, { revision }, r => { location.hash = `#/runs/${r.runId}`; }) }, 'Start run')),
    legend(), h('br'), h('div', { class: 'split' }, box, info));
    graph = new Graph(box, d.definition.jobs, id => { graph.update(new Map(), id); info.replaceChildren(h('h2', {}, id), h('pre', { class: 'mono' }, JSON.stringify(d.definition.jobs.find(j => j.id === id), null, 2))); });
    box.append(zoomButtons(() => graph));
    graph.update(new Map());
  }, 60000);
}

function run(runId, selected) {
  let graph, data, detail, attempt, stream = 'stdout', logs = { key: '', after: -1 };
  const filter = { show: '', text: '', hardOnly: false };
  const head = h('div'), box = h('div', { class: 'panel graph' }), side = h('div', { class: 'panel' }), pre = h('pre', { class: 'mono', tabindex: 0, 'aria-label': 'Job output' }), jobs = h('div');
  const tools = h('div', { class: 'row' },
    h('select', { 'aria-label': 'Highlight', onchange: e => { filter.show = e.target.value; draw(); } }, h('option', { value: '' }, 'All jobs'), h('option', { value: 'Failed' }, 'Failed branch'), h('option', { value: 'Running' }, 'Running branch')),
    h('input', { placeholder: 'Find job, node or correlation ID', 'aria-label': 'Find job, node or correlation ID', size: 32, oninput: e => { filter.text = e.target.value.toLowerCase(); draw(); } }),
    h('label', {}, h('input', { type: 'checkbox', style: null, onchange: e => { filter.hardOnly = e.target.checked; draw(); } }), ' Hard edges only'), h('span', { class: 'grow' }), legend());
  main.replaceChildren(head, tools, h('div', { class: 'split' }, h('div', {}, box, jobs), side));

  /** A branch is every matching job plus everything up- and downstream of it. */
  function shown() {
    const t = filter.text;
    if (!filter.show && !t) return null;
    const inFlight = ['Running', 'Dispatched'];
    const hits = data.jobs.filter(j => (!filter.show || (filter.show === 'Running' ? inFlight.includes(j.status) : j.status === filter.show))
      && (!t || [j.jobId, j.assignedNode, j.correlationId ?? ''].some(x => x.toLowerCase().includes(t)))).map(j => j.jobId);
    const result = new Set(hits);
    if (filter.show) {
      const walk = (id, a, b, seen) => graph.edges.filter(e => e[a] === id && !seen.has(e[b])).forEach(e => { seen.add(e[b]); result.add(e[b]); walk(e[b], a, b, seen); });
      for (const id of hits) { walk(id, 'to', 'from', new Set()); walk(id, 'from', 'to', new Set()); }
    }
    return result;
  }
  function draw() {
    graph.update(new Map(data.jobs.map(j => [j.jobId, { cls: jobClass(j), label: jobLabel(j) + (j.latestAttempt > 1 ? ` (try ${j.latestAttempt})` : '') }])), selected, shown(), filter.hardOnly);
  }
  function select(id) {
    selected = id; attempt = null; detail = null; logs = { key: '', after: -1 };
    window.history.replaceState(null, '', `#/runs/${runId}/${enc(id)}`);
    draw(); refresh(() => true).catch(e => toast(e.message));
  }

  function drawHead() {
    const r = data.run, ended = r.endedUtc != null;
    head.replaceChildren(h('div', { class: 'row' }, h('h1', {}, h('a', { href: `#/runs?dagId=${enc(r.dagId)}` }, r.dagId), ' ', h('span', { class: 'mono dim' }, r.runId)), copy(r.runId), status(r.status),
      r.cancelRequested && !ended && h('span', { class: 'warn' }, 'Cancelling'), h('span', { class: 'dim grow' }, `Revision ${r.revision}, by ${r.createdBy}${r.scheduledForUtc ? ` for ${new Date(r.scheduledForUtc).toLocaleString()}` : ''}, `, time(r.createdUtc), `, ${span(r.startedUtc, r.endedUtc)}`), trace(r.traceId),
      me.operator && !ended && [h('button', { title: 'Re-check what can run. Also restarts a run whose orchestration was lost.', onclick: e => change(e.target, `/runs/${runId}/resume`, {}, () => toast('Resume requested.')) }, 'Resume'),
        h('button', { class: 'danger', disabled: r.cancelRequested, onclick: e => confirm('Cancel this run? Running commands will be stopped.') && change(e.target, `/runs/${runId}/cancel`, {}, () => toast('Cancel requested.')) }, 'Cancel run')]),
      links('Started after', data.startedAfter), links('Then started', data.started));
  }
  const links = (label, runs) => runs?.length ? h('p', {}, `${label}: `, runs.map((r, i) => [i ? ', ' : '', r.dagId, ' ', runLink(r), ' ', status(r.status)])) : '';
  const trace = id => id && me.traceUrlTemplate && h('a', { href: me.traceUrlTemplate.replace('{traceId}', enc(id)), target: '_blank', rel: 'noreferrer' }, 'Open trace');

  function drawSide() {
    if (!detail) { side.replaceChildren(h('p', { class: 'dim' }, 'Select a job to see its attempts and output.')); return; }
    const j = detail.job, a = detail.attempts.find(x => x.attempt === attempt), ended = data.run.endedUtc != null;
    const canRetry = me.operator && !data.run.cancelRequested && (j.status === 'Failed' || (j.outcomeUnknown && ['Running', 'Dispatched'].includes(j.status)));
    const canSkip = me.operator && !ended && ['Pending', 'Ready', 'Blocked', 'RetryScheduled', 'Failed'].includes(j.status);
    side.replaceChildren(...clean([
      h('div', { class: 'row' }, h('h2', { class: 'grow' }, j.jobId), h('span', { class: `s ${jobClass(j)}` }, jobLabel(j))),
      (canRetry || canSkip) && h('div', { class: 'row' },
        canRetry && h('button', { class: 'primary', onclick: e => (!j.outcomeUnknown || confirm('The last attempt may have finished, or may still be running. Running it again could repeat its effects. Retry anyway?'))
          && change(e.target, `/runs/${runId}/jobs/${enc(j.jobId)}/retry`, { expectedAttempt: j.latestAttempt, acceptDuplicateRisk: j.outcomeUnknown }, () => { attempt = null; toast('Retry requested.'); }) }, 'Retry job'),
        canSkip && h('button', { onclick: e => confirm('Skip this job? Jobs that need its success will stay blocked.') && change(e.target, `/runs/${runId}/jobs/${enc(j.jobId)}/skip`, {}, () => toast('Skip requested.')) }, 'Skip job')),
      h('dl', {}, h('dt', {}, 'Node'), h('dd', {}, j.assignedNode), h('dt', {}, 'Command'), h('dd', { class: 'mono' }, detail.definition.executable, ' ', detail.definition.arguments.join(' ')), h('dt', {}, 'Duration'), h('dd', {}, span(j.startedUtc, j.endedUtc))),
      h('h2', {}, 'Paths to this job'),
      h('ul', { class: 'crumbs' }, detail.breadcrumbs.paths.map(p => h('li', {}, p.map((s, i) => [i > 0 && h('span', { class: 'dim', title: `${s.via} dependency` }, s.via === 'soft' ? ' ⇢ ' : ' → '),
        s.jobId === j.jobId ? h('b', {}, s.jobId) : h('button', { class: 'link', onclick: () => select(s.jobId) }, s.jobId)]))), detail.breadcrumbs.truncated && h('li', { class: 'dim' }, 'More paths exist than are shown.')),
      a ? [h('div', { class: 'row' }, h('h2', { class: 'grow' }, 'Attempt'), h('select', { 'aria-label': 'Attempt', onchange: e => { attempt = +e.target.value; refresh(() => true); } }, detail.attempts.map(x => h('option', { value: x.attempt, selected: x.attempt === attempt }, `${x.attempt}: ${LABEL[x.status] ?? x.status}`)))),
        h('dl', {}, h('dt', {}, 'Exit code'), h('dd', {}, a.exitCode ?? '–'), h('dt', {}, 'Ran on'), h('dd', {}, a.actualNode ?? '–'), h('dt', {}, 'Started'), h('dd', {}, time(a.startedUtc)), h('dt', {}, 'Ended'), h('dd', {}, time(a.endedUtc)),
          h('dt', {}, 'Correlation'), h('dd', { class: 'mono' }, a.correlationId, ' ', copy(a.correlationId)), a.traceId && [h('dt', {}, 'Trace'), h('dd', { class: 'mono' }, a.traceId, ' ', copy(a.traceId), ' ', trace(a.traceId) ?? '')],
          a.errorSummary && [h('dt', {}, 'Reason'), h('dd', {}, a.errorSummary)]),
        h('div', { class: 'row' }, ['stdout', 'stderr'].map(s => h('button', { class: s === stream ? 'primary' : '', 'aria-pressed': String(s === stream), onclick: () => { stream = s; refresh(() => true); } }, s)), a.logsTruncated && h('span', { class: 'warn' }, 'Output is incomplete')), pre]
        : h('p', { class: 'dim' }, 'This job has not run yet.')]));
  }

  async function drawLogs() {
    if (!attempt) return;
    const key = `${selected}/${attempt}/${stream}`;
    if (logs.key !== key) { logs = { key, after: -1 }; pre.textContent = ''; }
    const mine = logs;
    for (let page; (page = await api(`/runs/${runId}/jobs/${enc(selected)}/logs?attempt=${attempt}&stream=${stream}&after=${mine.after}`)).length;) {
      if (logs !== mine || page[0].sequence <= mine.after) return;
      const follow = pre.scrollHeight - pre.scrollTop - pre.clientHeight < 30;
      pre.append(...page.map(c => c.content));
      mine.after = page.at(-1).sequence;
      if (follow) pre.scrollTop = pre.scrollHeight;
      if (page.length < 50) break;
    }
    if (logs === mine && mine.after < 0) pre.textContent = '';
  }

  let shownDetail = '', shownRun = '';
  async function refresh(current) {
    const fresh = await api(`/runs/${runId}/graph`);
    if (!current()) return;
    data = fresh;
    if (!graph) { graph = new Graph(box, data.definition.jobs, select); box.append(zoomButtons(() => graph)); }
    const order = new Map(data.definition.jobs.map((j, i) => [j.id, i]));
    draw(); drawHead();
    const text = JSON.stringify(data.jobs);
    if (text !== shownRun) {
      shownRun = text;
      jobs.replaceChildren(table(['Job', 'Node', 'Status', 'Tries', 'Exit code', 'Duration', 'Correlation ID'], [...data.jobs].sort((a, b) => order.get(a.jobId) - order.get(b.jobId)).map(j => [
        h('button', { class: 'link', onclick: () => select(j.jobId) }, j.jobId), j.assignedNode, h('span', { class: `s ${jobClass(j)}` }, jobLabel(j)), j.latestAttempt, j.lastExitCode ?? '–', span(j.startedUtc, j.endedUtc), h('span', { class: 'mono' }, j.correlationId ?? '–')]), ''));
    }
    if (selected) {
      const wanted = selected, d = await api(`/runs/${runId}/jobs/${enc(wanted)}`);
      if (!current() || wanted !== selected) return;
      detail = d;
      // Follow the newest attempt until the user picks an older one.
      if (!attempt || (attempt === refresh.newest && d.attempts[0]?.attempt > attempt)) attempt = d.attempts[0]?.attempt ?? null;
      refresh.newest = d.attempts[0]?.attempt;
    }
    // Redraw only on change, so focus and text selection survive polling.
    const key = JSON.stringify([detail, attempt, stream, data.run.endedUtc, data.run.cancelRequested]);
    if (key !== shownDetail) { shownDetail = key; drawSide(); }
    await drawLogs();
  }
  return live(refresh, 2500);
}

function nodes() {
  return live(async current => {
    const items = await api('/nodes');
    if (!current()) return;
    main.replaceChildren(h('div', { class: 'row' }, h('h1', {}, 'Nodes')), table(['Node', 'Status', 'Last heartbeat', 'Running', 'Queued', 'Machine', 'Allowed folders', 'Version'], items.map(n => [n.nodeId, status(n.status), `${n.secondsSinceSeen} s ago`,
      `${n.runningJobs} of ${n.maxConcurrent}`, n.queuedJobs, n.hostName, h('td', { class: 'wrap mono' }, n.capabilities.allowedRoots.join(', ') || 'None'), n.version])
      , 'No agent has registered yet.'));
  });
}
function audit() {
  return live(async current => {
    const items = await api('/audit');
    if (!current()) return;
    main.replaceChildren(h('div', { class: 'row' }, h('h1', {}, 'Audit')), table(['When', 'Who', 'Action', 'Target', 'Details'], items.map(a => [time(a.timestampUtc), a.actor, a.action, h('span', { class: 'mono' }, a.target), h('td', { class: 'wrap mono' }, a.metadata ?? '')]), 'Nothing recorded yet.'));
  }, 10000);
}

function signIn() {
  generation++;
  clearTimeout(timer);
  const input = h('input', { type: 'password', autocomplete: 'current-password', required: true, id: 'key' });
  main.replaceChildren(h('form', { class: 'panel sign-in', onsubmit: async e => {
    e.preventDefault();
    try { await api('/session', { method: 'POST', body: { apiKey: input.value } }); await start(); } catch (x) { toast(x.message); }
  } }, h('h1', {}, 'Sign in'), h('label', { for: 'key' }, 'API key'), input, h('button', { class: 'primary' }, 'Sign in')));
  input.focus();
}

function route() {
  generation++;
  clearTimeout(timer);
  $('stale').hidden = true;
  const [path, q] = location.hash.slice(1).split('?');
  const p = path.split('/').filter(Boolean).map(decodeURIComponent);
  for (const a of document.querySelectorAll('nav a')) a.classList.toggle('on', a.getAttribute('href') === '#/' + (p[0] ?? ''));
  main.replaceChildren();
  if (p[0] === 'runs') return p[1] ? run(p[1], p[2]) : history(Object.fromEntries(new URLSearchParams(q)));
  if (p[0] === 'dags' && p[2]) return definition(p[1], p[2]);
  if (p[0] === 'nodes') return nodes();
  if (p[0] === 'audit') return audit();
  return overview();
}

async function start() {
  try { me = await api('/session'); } catch (e) { if (e.status === 401) return signIn(); main.replaceChildren(h('p', { class: 'panel' }, e.message)); return; }
  $('nav-audit').hidden = !me.operator;
  $('user').replaceChildren(me.name, ' ', me.canSignOut ? h('button', { class: 'link', onclick: async () => { await api('/session', { method: 'DELETE' }); location.reload(); } }, 'Sign out') : '');
  window.onhashchange = route;
  route();
}
start();
