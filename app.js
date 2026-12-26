'use strict';

const byId = id => document.getElementById(id);
const text = (id, value) => { byId(id).textContent = value; };
const labels = { normal: 'OK', slow: 'Slow', network: 'Network', declined: 'Declined', ok: 'OK' };
const millis = n => Math.round(n) + ' ms';
const fieldLabels = { http_status: 'HTTP status', offers: 'Offers' };
const state = { list: [], filter: 'all', report: null, ref: null, request: 0 };
const item = (tag, style, value) => {
  const node = document.createElement(tag);
  node.className = style;
  if (value != null) node.textContent = value;
  return node;
};

async function request(path, method = 'GET') {
  const response = await fetch(path, { method });
  if (!response.ok) {
    if (response.status === 429) throw new Error('All six simulation slots are busy. Try again shortly.');
    if (response.status === 404) throw new Error('This request is no longer in memory. Refresh the list.');
    throw new Error('Could not load the trace service. Refresh to retry.');
  }
  return response.json();
}

function notice(message = '') {
  text('notice', message);
  byId('notice').hidden = !message;
}

function renderList() {
  const query = byId('query').value.trim().toLowerCase();
  const matching = state.list.filter(row =>
    (state.filter === 'all' || row.scenario === state.filter) &&
    (row.reference.toLowerCase().includes(query) || row.traceId.includes(query)));
  for (const button of document.querySelectorAll('[data-filter]')) {
    button.setAttribute('aria-pressed', String(button.dataset.filter === state.filter));
  }
  text('count', matching.length + ' / ' + state.list.length);
  byId('noHits').hidden = matching.length > 0;
  const rows = matching.map(row => {
    const button = item('button', 'trace ' + row.scenario);
    button.type = 'button';
    button.dataset.ref = row.reference;
    button.setAttribute('aria-pressed', String(state.ref === row.reference));
    const name = item('span', 'traceName');
    name.append(item('strong', '', row.reference),
      item('time', '', row.startedUtc.slice(11, 23)));
    button.append(item('span', 'dot'), name, item('span', 'flag', labels[row.scenario]),
      item('span', 'time', millis(row.durationMs)));
    button.addEventListener('click', () => selectTrace(row.reference, true));
    return button;
  });
  byId('history').replaceChildren(...rows);
  return matching;
}

function applyFilters() {
  const matching = renderList();
  if (!matching.length) {
    state.ref = null;
    state.report = null;
    state.request++;
    byId('details').hidden = true;
    byId('empty').hidden = false;
    text('empty', 'Try a different support reference or outcome.');
  } else if (!matching.some(row => row.reference === state.ref)) {
    selectTrace(matching[0].reference);
  }
}

function showEvent(span) {
  for (const button of byId('waterfall').children) {
    button.setAttribute('aria-pressed', String(button.dataset.span === span.id));
  }
  text('operation', span.operation);
  byId('code').className = 'flag ' + span.outcome;
  text('code', span.eventCode);
  text('suppressed', span.redacted ? span.redacted + ' fields hidden' : 'No raw fields');
  const entries = [
    ['Span ID', span.id],
    ['Start offset', '+' + span.startMs.toFixed(1) + ' ms'],
    ['Duration', span.durationMs.toFixed(1) + ' ms'],
    ['Span status', span.activityStatus],
    ...Object.entries(span.fields).map(([key, value]) => [fieldLabels[key], String(value)])
  ];
  byId('metadata').replaceChildren(...entries.map(([key, value]) => {
    const group = item('div', '');
    group.append(item('dt', '', key), item('dd', '', value));
    return group;
  }));
}

function showReport(report) {
  state.report = report;
  const { summary, spans } = report;
  byId('empty').hidden = true;
  byId('details').hidden = false;
  text('reference', summary.reference);
  text('explanation', summary.explanation);
  text('duration', millis(summary.durationMs));
  text('offers', summary.offers + ' / 3');
  text('outcome', labels[summary.scenario]);
  byId('outcome').className = 'flag ' + summary.scenario;
  text('traceId', summary.traceId);
  text('copyStatus', '');
  text('spanCount', spans.length + ' spans');
  const duration = summary.durationMs;
  byId('scale').replaceChildren(...[0, 1, 2, 3, 4].map(i => item('span', '', Math.round(duration * i / 4))));
  const nodes = new Map(spans.map(span => [span.id, span]));
  byId('waterfall').replaceChildren(...spans.map(span => {
    const parent = nodes.get(span.parentId);
    const depth = !parent ? 'root' : parent.parentId ? 'branch' : 'step';
    const line = item('button', 'spanRow span ' + depth + ' ' + span.outcome);
    line.type = 'button';
    line.dataset.span = span.id;
    line.setAttribute('aria-label', span.operation + ', ' + labels[span.outcome] + ', ' + millis(span.durationMs));
    const track = item('span', 'track');
    const bar = item('span', 'bar');
    const left = Math.max(0, Math.min(100, span.startMs * 100 / duration));
    bar.style.left = left + '%';
    bar.style.width = Math.max(0, Math.min(100 - left, span.durationMs * 100 / duration)) + '%';
    track.append(bar);
    line.append(item('span', 'label', span.operation), track, item('span', 'time', millis(span.durationMs)));
    line.addEventListener('click', () => showEvent(span));
    return line;
  }));
  showEvent(nodes.get(summary.focusSpanId));
}

async function selectTrace(reference, focus = false) {
  const turn = ++state.request;
  state.ref = reference;
  notice();
  for (const button of byId('history').children)
    button.setAttribute('aria-pressed', String(button.dataset.ref === reference));
  try {
    const report = await request('/api/traces/' + encodeURIComponent(reference));
    // Ignore a late response if another click or search has taken precedence.
    if (turn !== state.request) return;
    showReport(report);
    if (focus && matchMedia('(max-width: 820px)').matches) byId('reference').focus();
  } catch (error) {
    if (turn !== state.request) return;
    state.ref = null;
    byId('details').hidden = true;
    byId('empty').hidden = false;
    text('empty', error.message);
    renderList();
  }
}

function clearFilters() {
  state.filter = 'all';
  byId('query').value = '';
}

async function refresh() {
  const button = byId('refresh');
  button.disabled = true;
  notice();
  try {
    state.list = (await request('/api/traces')).traces;
    if (!state.report || state.report.summary.reference !== state.ref) state.ref = null;
    applyFilters();
  } catch (error) {
    notice(error.message);
    if (!state.report) text('empty', 'Waiting for the trace service.');
  } finally { button.disabled = false; }
}

byId('generator').addEventListener('submit', async event => {
  event.preventDefault();
  const button = byId('run');
  if (button.disabled) return;
  button.disabled = true;
  button.querySelector('span').textContent = 'Running…';
  notice();
  try {
    const report = await request('/api/simulations/' + byId('scenario').value, 'POST');
    state.request++;
    state.list = [report.summary, ...state.list.filter(row => row.reference !== report.summary.reference)].slice(0, 36);
    state.ref = report.summary.reference;
    clearFilters();
    renderList();
    byId('history').scrollTop = 0;
    showReport(report);
  } catch (error) { notice(error.message); }
  finally {
    button.disabled = false;
    button.querySelector('span').textContent = 'Run trace';
  }
});

byId('query').addEventListener('input', applyFilters);
byId('filters').addEventListener('click', event => {
  if (!event.target.dataset.filter) return;
  state.filter = event.target.dataset.filter;
  applyFilters();
});
byId('refresh').addEventListener('click', refresh);
byId('reset').addEventListener('click', () => { clearFilters(); applyFilters(); });
byId('copy').addEventListener('click', async () => {
  try {
    await navigator.clipboard.writeText(byId('traceId').textContent);
    text('copyStatus', 'Copied');
  } catch { text('copyStatus', 'Select the ID to copy it'); }
});
document.addEventListener('keydown', event => {
  if (event.key === '/' && event.target !== byId('query') && !event.altKey && !event.metaKey && !event.ctrlKey) {
    event.preventDefault();
    byId('query').focus();
  }
});
refresh();
