'use strict';
const $ = id => document.getElementById(id);
const filterLabels = { grade: 'Grade', subject: 'Subject', curriculum: 'Curriculum', series: 'Series', type: 'Resource type' };
const engines = { A: ['Current SQL Search', 'ACTUAL TABLE SP'], B: ['Enhanced SQL Filters', 'ACTUAL PARAMETERIZED SQL'], C: ['Azure AI Search', 'ACTUAL AZURE REST'] };
let catalog = null;
let lastReport = null;
let busy = false;

/** Creates text-only DOM nodes, preventing resource metadata from becoming executable HTML. */
function element(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
}

/** Sends a same-origin request and surfaces real errors without local simulation. */
async function api(path, options) {
  const response = await fetch(path, Object.assign({ cache: 'no-store' }, options));
  const data = await response.json();
  if (!response.ok) throw new Error(data.Error || `HTTP ${response.status}`);
  return data;
}

/** Sets the accessible status message and error style. */
function status(message, error = false) {
  $('status').textContent = message;
  $('status').className = error ? 'error' : '';
}

/** Creates exact label-based filters from the approved SQL scope. */
function renderFilters() {
  $('filters').replaceChildren();
  for (const [key, label] of Object.entries(filterLabels)) {
    const group = element('div');
    const caption = element('label', label);
    caption.htmlFor = `filter-${key}`;
    const select = element('select');
    select.id = caption.htmlFor;
    select.append(new Option('All', ''));
    for (const value of catalog.Filters[key] || []) select.append(new Option(value, value));
    group.append(caption, select);
    $('filters').append(group);
  }
}

/** Rejects incomplete or malformed comparisons before rendering or enabling exports. */
function validateReport(report, request) {
  const result = report?.Result;
  const outcomes = result?.Outcomes;
  const plan = result?.Plan;
  if (!Array.isArray(outcomes) || outcomes.length !== 3 ||
      outcomes.map(o => o?.Engine).sort().join(',') !== 'A,B,C' ||
      !Array.isArray(report?.Resources) || !Array.isArray(plan?.Tokens) ||
      !plan.Filters || typeof plan.Filters !== 'object' || typeof plan.Invalid !== 'boolean' ||
      !Number.isFinite(result.TotalMilliseconds) || result.TotalMilliseconds < 0 ||
      !Number.isFinite(result.ScopeCheckMilliseconds) || result.ScopeCheckMilliseconds < 0 ||
      !result.Request || result.Request.Keyword !== request.Keyword) {
    throw new Error('Incomplete comparison response. No report exported.');
  }
  const entries = obj => JSON.stringify(Object.entries(obj || {}).sort(([a], [b]) => a.localeCompare(b)));
  if (entries(result.Request.Filters) !== entries(request.Filters))
    throw new Error('Comparison response does not match the requested filters.');
  const resources = new Set();
  for (const resource of report.Resources) {
    if (typeof resource?.Id !== 'string' || resources.has(resource.Id))
      throw new Error('Invalid or duplicate resource metadata.');
    resources.add(resource.Id);
  }
  for (const o of outcomes) {
    if (o.Error != null && (typeof o.Error !== 'string' || !o.Error.trim() || o.Hits !== null))
      throw new Error('Invalid engine error response.');
    if (o.Error == null && (!Array.isArray(o.Hits) || o.Hits.some(h => !resources.has(h?.Id)) ||
        new Set(o.Hits.map(h => h.Id)).size !== o.Hits.length))
      throw new Error('Incomplete or duplicate engine hits.');
    if (o.Milliseconds != null && (!Number.isFinite(o.Milliseconds) || o.Milliseconds < 0))
      throw new Error('Invalid engine timing.');
  }
}

// Compare IDs, never totals. Do not turn failed engines into zero-result sets.
function compareChannels(report) {
  const outcomes = report?.Result?.Outcomes;
  if (!Array.isArray(outcomes) || outcomes.map(o => o.Engine).sort().join() !== 'A,B,C' ||
      report.Result.Plan?.Invalid || outcomes.some(o => o.Error || !Array.isArray(o.Hits))) return null;
  const memberships = new Map();
  for (const key of ['A', 'B', 'C']) {
    const result = outcomes.find(o => o.Engine === key);
    for (const hit of result.Hits) {
      const id = hit.Id.toLowerCase();
      const current = memberships.get(id) || '';
      if (current.includes(key)) throw new Error('Duplicate channel ID within engine ' + key);
      memberships.set(id, current + key);
    }
  }
  const groups = { A: 0, B: 0, C: 0, AB: 0, AC: 0, BC: 0, ABC: 0 };
  for (const keys of memberships.values()) groups[keys]++;
  return { memberships, groups };
}

function channelSummary(report) {
  const diff = compareChannels(report);
  if (!diff) return '';
  const g = diff.groups;
  return ' | Channel IDs: all three ' + g.ABC + ', A only ' + g.A + ', B only ' + g.B +
    ', C only ' + g.C + ', A+B only ' + g.AB + ', A+C only ' + g.AC +
    ', B+C only ' + g.BC + '. B/C differences: ' + (g.B + g.C + g.AB + g.AC);
}

/** Creates the three result panels, preserving engine order and native ranking. */
function renderPanels(report) {
  $('panels').replaceChildren();
  const diff = compareChannels(report);
  const resources = new Map((report?.Resources || []).map(resource => [resource.Id, resource]));
  for (const [key, labels] of Object.entries(engines)) {
    const result = report?.Result.Outcomes.find(outcome => outcome.Engine === key);
    const panel = element('article', undefined, `panel${key === 'C' ? ' azure' : ''}`);
    const head = element('div', undefined, 'panel-head');
    head.append(element('div', labels[1], 'tag'), element('h3', labels[0]));
    head.append(element('div', result ? (result.Error ? 'Error' : `${result.Hits.length} results`) : '—', 'metric'));
    head.append(element('div', result?.Milliseconds == null ? 'No measured request' : `${result.Milliseconds.toFixed(1)} ms · engine request`, 'muted'));
    head.append(element('p', result?.Strategy || (result?.Error ? 'Native engine failed' : 'Run a comparison to begin'), 'strategy'));
    const list = element('div', undefined, 'hits');
    if (result?.Error) list.append(element('p', result.Error, 'empty error-text'));
    else if (!result?.Hits?.length) list.append(element('p', result ? 'No matching resources' : 'Awaiting search', 'empty'));
    else result.Hits.forEach((hit, index) => {
      const resource = resources.get(hit.Id);
      if (!resource) throw new Error('A returned ID is missing validated metadata.');
      const f = resource.Fields;
      const card = element('div', undefined, 'hit');
      card.append(element('div', `${index + 1}. ${f.title[0] || f.home_title[0] || f.display[0] || hit.Id}`, 'hit-title'));
      card.append(element('div', [f.subject.join(', '), f.grade.join(', '), f.type.join(', '), f.curriculum.join(', '), f.series.join(', ')].filter(Boolean).join(' · '), 'hit-meta'));
      const foundBy = diff?.memberships.get(hit.Id.toLowerCase());
      if (foundBy && foundBy !== 'ABC') card.append(element('strong', 'Found by ' + foundBy.split('').join(' + ') + ' only', 'hit-meta'));
      if (f.home_title[0] && f.title[0] && f.title[0] !== f.home_title[0])
        card.append(element('div', 'Home title: ' + f.home_title[0], 'hit-meta'));
      if (f.orderno?.[0]) card.append(element('div', 'Order code: ' + f.orderno[0], 'hit-meta'));
      if (hit.Score != null) card.append(element('div', `Native score: ${hit.Score.toFixed(3)}`, 'hit-meta'));
      card.append(element('div', hit.Id, 'hit-id'));
      list.append(card);
    });
    panel.append(head, list);
    $('panels').append(panel);
  }
}

/** Clears old results before every request so errors cannot leave stale evidence visible. */
function clearResults() {
  lastReport = null;
  $('exportBtn').disabled = true;
  $('csvBtn').disabled = true;
  $('timing').textContent = '';
  $('interpretation').hidden = true;
  renderPanels(null);
}

/** Prevent input/report mismatch while a comparison is in flight. */
function setBusy(value) {
  busy = value;
  $('searchBtn').disabled = value || !catalog;
  $('keyword').disabled = value;
  $('resetBtn').disabled = value;
  document.querySelectorAll('#filters select, [data-query]').forEach(node => { node.disabled = value; });
}

/** A changed query must never display or export the previous query's results. */
function criteriaChanged() {
  if (busy || !catalog) return;
  clearResults();
  status('Search criteria changed. Click Compare search to run.');
}

/** Reads the current query and calls only the real C# comparison endpoint. */
async function compare(event) {
  if (event) event.preventDefault();
  if (!catalog || busy) return;
  setBusy(true);
  clearResults();
  status('Executing actual SQL and Azure requests; checking scope before and after…');
  try {
    const Filters = {};
    for (const key of Object.keys(filterLabels)) {
      const value = $(`filter-${key}`).value;
      if (value) Filters[key] = value;
    }
    const request = { Keyword: $('keyword').value, Filters };
    const report = await api('/api/compare', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request) });
    validateReport(report, request);
    // Keep the count and dropdowns on the same verified SQL snapshot as the report.
    catalog = { CorpusCount: report.Result.CorpusCount, Filters: report.AvailableFilters };
    $('corpus').textContent = `${catalog.CorpusCount} approved channels`;
    renderFilters();
    for (const [key, value] of Object.entries(Filters)) $(`filter-${key}`).value = value;
    renderPanels(report);
    const plan = report.Result.Plan;
    const interpreted = [...Object.entries(plan.Filters).map(([k, v]) => `${filterLabels[k]}: ${v}`), ...(plan.RequestedGrade ? [`Grade intent: ${plan.RequestedGrade}`] : []), ...(plan.CandidateCount != null ? [`Eligible B/C scope: ${plan.CandidateCount}`] : [])].join(' · ');
    $('interpretation').textContent = `B/C shared interpretation: ${plan.Tokens.join(' + ') || '(no keyword tokens)'}${interpreted ? ' | ' + interpreted : ''}${plan.Note ? ' | ' + plan.Note : ''}`;
    $('interpretation').textContent += channelSummary(report);
    $('interpretation').hidden = false;
    $('timing').textContent = `Total ${report.Result.TotalMilliseconds.toFixed(1)} ms · scope checks ${report.Result.ScopeCheckMilliseconds.toFixed(1)} ms`;
    if (plan.Invalid) {
      status(`Search rejected: ${plan.Note || 'Invalid criteria'}`, true);
      return;
    }
    const failed = report.Result.Outcomes.filter(o => o.Error).length;
    // Partial responses are useful for diagnosis, but not exportable as comparison evidence.
    if (!failed) {
      lastReport = report;
      $('exportBtn').disabled = false;
      $('csvBtn').disabled = false;
    }
    status(failed ? `${failed} engine(s) failed. Do not treat incomplete results as a successful comparison.` : 'Comparison complete. Review relevance against approved expected IDs.', failed > 0);
  } catch (error) {
    clearResults();
    $('corpus').textContent = 'Rechecking access…';
    $('filters').replaceChildren();
    try {
      catalog = await api('/api/catalog');
      renderFilters();
      $('corpus').textContent = `${catalog.CorpusCount} approved channels`;
      status(error.message + ' Filters refreshed. Check your selection before retrying.', true);
    } catch {
      catalog = null;
      $('mode').textContent = 'UNAVAILABLE';
      $('corpus').textContent = 'Access unverified';
      status('Cannot verify access. Reload after checking the connection.', true);
    }
  } finally {
    setBusy(false);
  }
}

/** Resets keyword and all explicit filters without launching a request. */
function reset() {
  if (busy) return;
  $('keyword').value = '';
  for (const key of Object.keys(filterLabels)) if ($(`filter-${key}`)) $(`filter-${key}`).value = '';
  clearResults();
  status('Filters cleared. Enter a keyword or choose filters.');
}

/** Downloads an explicitly requested report; it may contain approved resource metadata. */
function download(text, filename, type) {
  const url = URL.createObjectURL(new Blob([text], { type }));
  const anchor = element('a');
  anchor.href = url;
  anchor.download = filename;
  anchor.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

/** Encodes a CSV cell and protects spreadsheet applications against formula injection. */
function csvCell(value) {
  let text = String(value ?? '');
  if (/^[\s]*[=+\-@]/.test(text) || /^[\t\r\n]/.test(text)) text = "'" + text;
  return `"${text.replace(/"/g, '""')}"`;
}

/** Exports the native result counts, error state and measured request latency. */
function exportCsv() {
  if (!lastReport) return;
  const r = lastReport.Result;
  const lines = [['Engine', 'Query', 'Filters', 'Grade intent', 'Eligible B/C scope', 'Corpus count', 'Result count', 'Latency ms', 'Strategy', 'Error', 'Total ms', 'Scope check ms', 'Timestamp UTC']];
  for (const o of r.Outcomes) lines.push([o.Engine, r.Request.Keyword, JSON.stringify(r.Request.Filters || {}), r.Plan.RequestedGrade, r.Plan.CandidateCount, r.CorpusCount, o.Hits?.length, o.Milliseconds, o.Strategy, o.Error, r.TotalMilliseconds, r.ScopeCheckMilliseconds, r.TimestampUtc]);
  download(lines.map(row => row.map(csvCell).join(',')).join('\r\n'), 'homev2-live-comparison.csv', 'text/csv;charset=utf-8');
}

/** Initializes the live-only application; unavailable services block searching. */
async function initialize() {
  renderPanels(null);
  $('searchForm').addEventListener('submit', compare);
  $('keyword').addEventListener('input', criteriaChanged);
  $('filters').addEventListener('change', criteriaChanged);
  $('resetBtn').addEventListener('click', reset);
  $('exportBtn').addEventListener('click', () => { if (lastReport) download(JSON.stringify(lastReport, null, 2), 'homev2-live-comparison.json', 'application/json'); });
  $('csvBtn').addEventListener('click', exportCsv);
  document.querySelectorAll('[data-query]').forEach(button => button.addEventListener('click', () => { if (!busy && catalog) { reset(); $('keyword').value = button.dataset.query; status('Example selected. Click Compare search to run.'); } }));
  try {
    catalog = await api('/api/catalog');
    $('mode').textContent = 'LIVE · SQL + AZURE';
    $('corpus').textContent = `${catalog.CorpusCount} approved channels`;
    renderFilters();
    $('searchBtn').disabled = false;
    status('Verified live scope. Enter a query or select an example, then click Compare search.');
  } catch (error) {
    catalog = null;
    $('mode').textContent = 'UNAVAILABLE';
    status(`Live connection unavailable: ${error.message}`, true);
  }
}
initialize();
