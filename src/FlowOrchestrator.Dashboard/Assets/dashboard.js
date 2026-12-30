const BASE = '{{BASE_PATH}}/api';
let currentPage = 'overview';
let allFlows = [];
let allRuns = [];
let runsTotal = 0;
// A text / run-id search does not count its matches (the server returns total:null + hasMore),
// so runsTotal is then only a lower bound and the pager shows "more" instead of "of N".
let runsTotalExact = true;
let runsHasMore = false;
// The server stops counting at a cap (totalCapped:true): runsCountCap is that cap, shown as "N+".
let runsCountCap = 0;
// Keyset cursors: runsCursors[n] is the server's nextCursor for reaching page n from page n-1. A page
// reached that way is stable while new runs start; any other page falls back to skip. Reset when the
// filters or the page size change (runsCursorSig).
let runsCursors = {};
let runsCursorSig = '';
// Set when the server turned a status synonym ("Completed") into the status filter; kept until
// the user changes a filter, so auto-refresh does not wipe it.
let runsAliasNotice = '';
let runsWindowNotice = '';
let runsPage = 1;
const runsPageSizeStorageKey = 'flow-dashboard:runs-page-size';
const runsPageSizeAllowed = [10, 20, 50, 100];
let runsPageSize = (() => {
  // Persist Runs page size across reloads. URL param wins (set in restoreRunsFiltersFromRoute);
  // localStorage is the user's last sticky choice; default 20.
  try {
    const stored = parseInt(localStorage.getItem(runsPageSizeStorageKey) || '', 10);
    if (runsPageSizeAllowed.includes(stored)) return stored;
  } catch {}
  return 20;
})();
let runsSearchDebounceTimer = null;
let selectedRunId = null;
let selectedStepKey = null;
let currentRunView = 'timeline'; // 'timeline' | 'dag' | 'gantt' | 'events'
let currentRun = null; // cache of last loaded run for tab re-renders
let currentRunManifest = null; // cached resolved manifest for DAG/Gantt
let pinnedManifest = null; // { runId, manifest } of the last pinned run whose graph was opened
let eventsDrawerOpen = false;
let runsView = 'list'; // 'list' | 'detail'
let selectedFlowDetail = null;
const autoRefreshStorageEnabledKey = 'flow-dashboard:auto-refresh-enabled';
// Fixed fallback cadence — the user-tunable interval dropdown was removed when SSE
// became primary. Polling now only runs as a fallback for stalled streams, so a
// single sensible default beats giving users a knob with no everyday effect.
const fallbackPollingSeconds = 5;
let autoRefreshEnabled = true;
let autoRefreshTimer = null;

// ── Realtime (SSE) state ─────────────────────────────────────────────
// Strategy: Server-Sent Events is the primary live channel. Polling
// (setInterval(refresh, fallbackPollingSeconds * 1000)) is the FALLBACK,
// activated only when the SSE stream goes silent for >20s or fails to
// reconnect 3+ times. On the next successful event, polling stops.
const sseStaleThresholdMs = 20000;
const sseDegradedFailureThreshold = 3;
let eventStream = null;
let sseLastEventAt = 0;
let sseFailedReconnects = 0;
let sseDegraded = false;
let sseWatchdogTimer = null;

function $(id) { return document.getElementById(id); }

// Escape an arbitrary string for safe embedding inside a single-quoted JS
// string literal — escape backslashes FIRST, then single quotes. Used when we
// must build an inline onclick="fn('...')" handler (e.g. SVG <g> elements).
// CodeQL flags the lone .replace(/'/) form as incomplete sanitization.
function escJsString(s) {
  return String(s == null ? '' : s).replace(/\\/g, '\\\\').replace(/'/g, "\\'");
}

// Same-origin guard for every dashboard fetch. The dashboard only ever talks
// to its own API base, so any URL that resolves to a different origin is a
// client-side request-forgery vector (CodeQL: js/client-side-request-forgery).
// Throws synchronously before the network call.
function assertSameOriginUrl(url) {
  const parsed = new URL(url, window.location.origin);
  if (parsed.origin !== window.location.origin) {
    throw new Error('Refusing cross-origin dashboard fetch: ' + parsed.origin);
  }
  return parsed.toString();
}

// ── Signed-in user (GET /api/me) ──
// method: "none" | "basic" | "oidc". Under OIDC a fetch never sees the identity provider's redirect:
// an expired session surfaces as a 401 on an API call, so the page reloads once to sign in again.
let dashboardAccess = { method: 'none', user: null, canOperate: true, canSignOut: false };
let _sessionExpiredHandled = false;
const _nativeFetch = window.fetch.bind(window);
window.fetch = async function (input, init) {
  const res = await _nativeFetch(input, init);
  if (res.status === 401 && dashboardAccess.method === 'oidc' && !_sessionExpiredHandled) {
    _sessionExpiredHandled = true;
    showToast('Your session expired. Signing you in again…', 'info');
    setTimeout(() => location.reload(), 1500);
  }
  return res;
};

async function loadDashboardAccess() {
  try {
    const r = await _nativeFetch(BASE + '/me');
    if (!r.ok) return;
    dashboardAccess = await r.json();
  } catch { return; }
  // Viewers do not get state-changing buttons; the server enforces the same rule with a 403.
  document.body.classList.toggle('fo-readonly', !dashboardAccess.canOperate);
  const el = $('sidebar-user');
  // An unprotected dashboard shows nothing here while anonymous callers may operate (Development or an
  // explicit opt-in), and "Anonymous · View only" where it is read-only.
  const anonymous = dashboardAccess.method === 'none';
  if (!el || (anonymous && dashboardAccess.canOperate)) return;
  el.innerHTML = '<span class="sidebar-user-name" title="' + (anonymous ? 'No dashboard sign-in is configured' : 'Signed in via ' + (dashboardAccess.method === 'oidc' ? 'single sign-on' : dashboardAccess.method === 'bearer' ? 'access token' : 'Basic Auth')) + '">'
    + esc(anonymous ? 'Anonymous' : (dashboardAccess.user || 'Signed in')) + '</span>'
    + (dashboardAccess.canOperate ? '' : '<span class="chip chip--readonly">View only</span>')
    + (dashboardAccess.canSignOut ? '<a class="sidebar-signout" href="' + BASE.replace(/\/api$/, '') + '/signout">Sign out</a>' : '');
  el.hidden = false;
}

async function fetchJSON(url, opts) {
  const safe = assertSameOriginUrl(url);
  const r = await fetch(safe, opts || undefined);
  if (!r.ok) {
    const err = new Error(r.statusText || ('HTTP ' + r.status));
    err.status = r.status;
    throw err;
  }
  return r.json();
}

// AbortController-aware page-scoped fetches. Reset on navigation / run select.
let pageController = null;
let runDetailController = null;

function newPageController() {
  if (pageController) { try { pageController.abort(); } catch {} }
  pageController = new AbortController();
  return pageController;
}

function newRunDetailController() {
  if (runDetailController) { try { runDetailController.abort(); } catch {} }
  runDetailController = new AbortController();
  return runDetailController;
}

// Robust: when controller.abort(reason) was called with a string reason, fetch
// rejects with that bare string — so e.name / e.code are undefined and the
// only signal is that the controller is now in `aborted` state. Check both
// shapes plus the literal "AbortError" DOMException.
function isAbortError(e) {
  if (e == null) return false;
  if (typeof e === 'string') return /abort|navigation|run-changed|unload/i.test(e);
  if (e.name === 'AbortError' || e.code === 20) return true;
  if ((pageController && pageController.signal && pageController.signal.aborted) ||
      (runDetailController && runDetailController.signal && runDetailController.signal.aborted)) {
    // Most fetches in flight at this moment ARE the aborted ones.
    return true;
  }
  if (typeof e.message === 'string' && /abort|aborted/i.test(e.message)) return true;
  return false;
}

// withBusy — disable + aria-busy a button while an async op runs. Idempotent.
async function withBusy(btn, fn) {
  if (!btn) return fn();
  if (btn.dataset.busy === '1') return; // de-dupe double-clicks
  const prevAriaBusy = btn.getAttribute('aria-busy');
  btn.dataset.busy = '1';
  btn.setAttribute('aria-busy', 'true');
  btn.disabled = true;
  try {
    return await fn();
  } finally {
    btn.dataset.busy = '';
    if (prevAriaBusy === null) btn.removeAttribute('aria-busy'); else btn.setAttribute('aria-busy', prevAriaBusy);
    btn.disabled = false;
  }
}
function fmt(iso) { if (!iso) return '\u2014'; return new Date(iso).toLocaleTimeString('en-US',{hour12:false}); }
function fmtDate(iso) { if (!iso) return '\u2014'; const d=new Date(iso); return d.toLocaleDateString('en-US',{month:'short',day:'numeric'})+' '+d.toLocaleTimeString('en-US',{hour12:false}); }
function duration(s,e) { if(!s) return ''; const ms=(e?new Date(e):new Date())-new Date(s); return ms<1000?ms+'ms':(ms/1000).toFixed(1)+'s'; }
function fmtDurationMs(ms) { if (ms == null) return '—'; if (ms < 1000) return Math.round(ms) + 'ms'; if (ms < 60000) return (ms/1000).toFixed(1) + 's'; return Math.round(ms/60000) + 'm'; }
// HTML-encode for BOTH text and attribute context: & < > " ' are all encoded, so every esc()
// result is safe inside a quoted attribute value as well as between tags. Falsy input
// (including 0) renders as '' — the historical contract every caller relies on.
function esc(s) { return s ? escapeHtml(s) : ''; }
function escapeHtml(s) {
  if (s == null) return '';
  return String(s).replace(/[&<>"']/g, function(c) {
    return c === '&' ? '&amp;' : c === '<' ? '&lt;' : c === '>' ? '&gt;' : c === '"' ? '&quot;' : '&#39;';
  });
}
// A value passed as a single-quoted string argument of an inline handler attribute, e.g.
// onclick="fn('...')": JS-escape first (the browser HTML-decodes the attribute before the
// script runs), then HTML-encode so the value cannot close the attribute either.
function escJsAttr(s) { return escapeHtml(escJsString(s)); }
function prettyJson(raw) {
  if (raw === null || raw === undefined) return '\u2014';
  if (typeof raw === 'object') return esc(JSON.stringify(raw, null, 2));

  const text = String(raw);
  if (!text.trim()) return '\u2014';

  try {
    return esc(JSON.stringify(JSON.parse(text), null, 2));
  } catch {
    return esc(text);
  }
}
// Shared inline icons (stroke-width 2, sized by CSS).
const ICON_COPY = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg>';
const ICON_LINK = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M10 13a5 5 0 0 0 7.54.54l3-3a5 5 0 0 0-7.07-7.07l-1.72 1.71"/><path d="M14 11a5 5 0 0 0-7.54-.54l-3 3a5 5 0 0 0 7.07 7.07l1.71-1.71"/></svg>';
const ICON_RETRY = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="1 4 1 10 7 10"/><path d="M3.51 15a9 9 0 1 0 2.13-9.36L1 10"/></svg>';
const ICON_PLAY = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polygon points="6 4 20 12 6 20 6 4"/></svg>';
const ICON_PAUSE = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" aria-hidden="true"><line x1="8" y1="5" x2="8" y2="19"/><line x1="16" y1="5" x2="16" y2="19"/></svg>';
const ICON_X = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" aria-hidden="true"><line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/></svg>';
const ICON_BACK = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="15 18 9 12 15 6"/></svg>';
const ICON_SEND = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><line x1="22" y1="2" x2="11" y2="13"/><polygon points="22 2 15 22 11 13 2 9 22 2"/></svg>';
// Step status glyphs drawn inside .step-circle.
const STEP_ICONS = {
  Succeeded: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="20 6 9 17 4 12"/></svg>',
  Failed: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3" stroke-linecap="round" aria-hidden="true"><line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/></svg>',
  Running: '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="5" fill="currentColor"/></svg>',
  Skipped: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" aria-hidden="true"><line x1="6" y1="12" x2="18" y2="12"/></svg>'
};

// Open/closed state of every collapsible I/O panel, keyed by run + step + panel title.
// The run detail is re-rendered on every live update; without this a panel the operator
// just expanded would snap shut on the next SSE tick.
const _panelOpenState = new Map();
document.addEventListener('toggle', (e) => {
  const d = e.target;
  if (d && d.tagName === 'DETAILS' && d.dataset && d.dataset.pk) _panelOpenState.set(d.dataset.pk, d.open);
}, true);

function renderDetailPanel(title, raw, openByDefault, variant, panelKey) {
  if (raw === null || raw === undefined) return '';
  if (typeof raw === 'string' && !raw.trim()) return '';
  if (typeof raw === 'object' && !Array.isArray(raw) && Object.keys(raw).length === 0) return '';

  const cssClass = variant ? ' step-detail-' + variant : '';
  const pk = (selectedRunId || '') + '|' + (panelKey || '') + '|' + title;
  const open = _panelOpenState.has(pk) ? _panelOpenState.get(pk) : !!openByDefault;
  return '<details class="step-detail' + cssClass + '" data-pk="' + esc(pk) + '"' + (open ? ' open' : '') + '>'
    + '<summary class="step-detail-title"><span>' + esc(title) + '</span><button type="button" class="copy-panel-btn" onclick="event.preventDefault();event.stopPropagation();copyPanelContent(this)" title="Copy to clipboard" aria-label="Copy ' + esc(title) + '">' + ICON_COPY + '</button></summary>'
    + '<div class="step-detail-body">' + prettyJson(raw) + '</div>'
    + '</details>';
}
function renderRunTriggerPanels(run) {
  const dataPanel = renderDetailPanel('Trigger data', run.triggerDataJson, false, null, '$run');
  const headersPanel = renderDetailPanel('Trigger headers', run.triggerHeaders, false, null, '$run');
  if (!dataPanel && !headersPanel) return '';

  return '<div class="trigger-panels">' + dataPanel + headersPanel + '</div>';
}
function getStepAttemptCount(step) {
  if (typeof step.attemptCount === 'number' && Number.isFinite(step.attemptCount) && step.attemptCount > 0) {
    return step.attemptCount;
  }

  if (Array.isArray(step.attempts) && step.attempts.length > 0) {
    return step.attempts.length;
  }

  return 1;
}
// `expanded` opens Input / Output by default — used by the DAG / Gantt inspector, which
// shows a single step the operator explicitly picked.
function renderStepDebugPanels(step, expanded) {
  const key = step.stepKey;
  // Blocked steps never executed — no input/output/error panels to show
  if (step.status === 'Skipped') {
    const tracePanel = renderWhyWhenSkippedPanel(step);
    if (tracePanel) return tracePanel;
    // Surface the skip reason carried on errorMessage (handler-provided message or the
    // prerequisite-cascade reason). Falls back to the generic hint only when no reason exists.
    if (step.errorMessage && String(step.errorMessage).trim()) {
      return '<div class="step-note">' + esc(step.errorMessage) + '</div>';
    }
    return '<div class="step-note">Not executed — retry the failed step to resume this flow.</div>';
  }
  const attemptCount = getStepAttemptCount(step);
  const attemptsPanel = attemptCount > 1
    ? renderDetailPanel('Attempts (' + attemptCount + ')', step.attempts, false, null, key)
    : '';
  const errorPanel = renderDetailPanel('Error', step.errorMessage, step.status === 'Failed', 'error', key);
  const inputPanel = renderDetailPanel('Input', step.inputJson, !!expanded, null, key);
  const outputPanel = renderDetailPanel('Output', step.outputJson, !!expanded, null, key);
  const panels = renderAttemptServers(step) + errorPanel + inputPanel + outputPanel + attemptsPanel;
  return panels ? '<div class="step-panels">' + panels + '</div>' : '';
}
// "Ran on <server>" for each attempt that recorded one (FlowStepAttempts.ServerId). Hidden when none did:
// a custom store, or rows written before 2.0.
function renderAttemptServers(step) {
  const all = Array.isArray(step.attempts) ? step.attempts : [];
  const withServer = all.filter(a => a && a.serverId);
  if (withServer.length === 0) return '';
  return '<div class="step-note attempt-servers">' + withServer.map(a =>
    '<span class="attempt-server">' + (all.length > 1 ? 'Attempt ' + esc(String(a.attempt)) + ' ran on ' : 'Ran on ')
    + '<code title="' + esc(a.serverId) + '">' + esc(serverLabel(a.serverId)) + '</code></span>').join(' · ') + '</div>';
}
// Server ids are "{machine}:{pid}:{guid}"; show the machine and pid with the first 8 hex digits of the guid.
function serverLabel(id) {
  const s = String(id || '');
  const cut = s.lastIndexOf(':');
  return cut > 0 ? s.slice(0, cut) + ' · ' + shortServerId(s) : shortServerId(s);
}
function shortServerId(id) {
  const s = String(id || '');
  const tail = s.slice(s.lastIndexOf(':') + 1);
  return tail.length > 8 ? tail.slice(0, 8) : tail;
}
function renderWhyWhenSkippedPanel(step) {
  const traceJson = step && step.evaluationTraceJson;
  if (!traceJson) return '';
  let trace;
  try { trace = JSON.parse(traceJson); } catch { return ''; }
  if (!trace || typeof trace.expression !== 'string') return '';
  const expression = esc(trace.expression);
  const resolved = esc(trace.resolved || '');
  const result = trace.result === true ? 'true' : 'false';
  return '<div class="step-panels"><div class="step-detail">'
    + '<div class="step-detail-title"><span>Why skipped</span></div>'
    + '<dl class="step-detail-body why-skipped">'
    +   '<dt>Expression</dt><dd>' + expression + '</dd>'
    +   '<dt>Resolved</dt><dd>' + resolved + ' → <strong>' + result + '</strong></dd>'
    + '</dl>'
    + '</div></div>';
}
function stepStatusLabel(s) { return s === 'Skipped' ? 'Blocked' : s === 'TimedOut' ? 'Timed out' : s; }
// Status as dot + word. `s` is a server enum, but it is still escaped — never trust a wire value.
function statusBadge(s) {
  const v = String(s || 'Pending');
  return '<span class="badge badge-'+esc(v.toLowerCase())+'">'+esc(stepStatusLabel(v))+'</span>';
}
// Opens the Runs list filtered to one status (the value is always a literal from this file).
function openRunsWithStatus(status) {
  location.hash = '#/runs' + (status ? '?status=' + encodeURIComponent(status) : '');
}
function openRun(runId) {
  location.hash = '#/runs/' + encodeURIComponent(runId);
}
// First line of an error message — the exception type + message, without the stack trace.
function firstLine(text) {
  const s = String(text || '').trim();
  const nl = s.indexOf('\n');
  return (nl >= 0 ? s.slice(0, nl) : s).trim();
}

function readAutoRefreshEnabled() {
  try {
    const stored = localStorage.getItem(autoRefreshStorageEnabledKey);
    if (stored === null) return true;
    return stored !== 'false';
  } catch {
    return true;
  }
}

function persistAutoRefreshSettings() {
  try {
    localStorage.setItem(autoRefreshStorageEnabledKey, autoRefreshEnabled ? 'true' : 'false');
  } catch {}
}

function updateAutoRefreshUI() {
  const enabledEl = $('auto-refresh-enabled');
  const statusEl = $('refresh-status');
  const pulseEl = $('refresh-pulse');

  if (enabledEl) enabledEl.checked = autoRefreshEnabled;
  if (statusEl) {
    if (!autoRefreshEnabled) {
      statusEl.textContent = 'Paused';
    } else if (sseDegraded) {
      statusEl.textContent = 'Polling';
    } else {
      statusEl.textContent = 'Live';
    }
  }
  if (pulseEl) {
    pulseEl.style.animationPlayState = autoRefreshEnabled ? 'running' : 'paused';
    pulseEl.style.opacity = autoRefreshEnabled ? '1' : '.35';
  }
}

// Starts the FALLBACK polling timer. Called by the SSE watchdog when the realtime
// stream is unavailable. On its own, this no longer runs — SSE is the primary path.
function startFallbackPolling() {
  if (autoRefreshTimer) return; // already running
  if (!autoRefreshEnabled) return;
  autoRefreshTimer = setInterval(refresh, fallbackPollingSeconds * 1000);
}

function stopFallbackPolling() {
  if (autoRefreshTimer) {
    clearInterval(autoRefreshTimer);
    autoRefreshTimer = null;
  }
}

// SSE event stream — owns the EventSource lifecycle, fan-out to page handlers,
// and the watchdog that flips us to polling fallback when the stream stalls.
const FlowEventStream = (function () {
  let es = null;

  function url() {
    return BASE + '/events/stream';
  }

  function dispatch(type, evt) {
    sseLastEventAt = Date.now();
    if (sseDegraded) exitDegraded();

    // Targeted refetch instead of full page re-render. The same state will
    // also be picked up by the next polling tick if we ever drop back, so
    // these handlers can fail silently without leaving the UI stale.
    try {
      if (type === 'run.started' || type === 'run.completed' || type === 'run.blocked' || type === 'run.unpinned') {
        if (currentPage === 'overview') refresh({ silent: true });
        if (currentPage === 'runs' && runsView === 'list') refresh({ silent: true });
        if (currentPage === 'runs' && runsView === 'detail' && evt && evt.runId === selectedRunId) {
          selectRun(selectedRunId, true, selectedStepKey, currentRunView);
        }
      } else if (type === 'step.completed' || type === 'step.retried') {
        if (currentPage === 'runs' && runsView === 'detail' && evt && evt.runId === selectedRunId) {
          selectRun(selectedRunId, true, selectedStepKey, currentRunView);
        }
      }
    } catch (e) { console.error('sse.dispatch', e); }
  }

  function attachListeners() {
    if (!es) return;
    // Heartbeat comments fire onmessage with empty data — track liveness either way.
    es.onmessage = () => { sseLastEventAt = Date.now(); };
    es.onopen = () => { sseFailedReconnects = 0; sseLastEventAt = Date.now(); };
    es.onerror = () => {
      sseFailedReconnects++;
      // EventSource auto-reconnects; we only act if the stream stays stale long enough.
      if (sseFailedReconnects >= sseDegradedFailureThreshold) enterDegraded();
    };
    ['run.started', 'run.completed', 'run.blocked', 'run.unpinned', 'step.completed', 'step.retried'].forEach((type) => {
      es.addEventListener(type, (ev) => {
        let payload = null;
        try { payload = JSON.parse(ev.data); } catch {}
        dispatch(type, payload);
      });
    });
  }

  function enterDegraded() {
    if (sseDegraded) return;
    sseDegraded = true;
    startFallbackPolling();
    updateAutoRefreshUI();
  }

  function exitDegraded() {
    if (!sseDegraded) return;
    sseDegraded = false;
    stopFallbackPolling();
    updateAutoRefreshUI();
  }

  function ensureWatchdog() {
    if (sseWatchdogTimer) return;
    sseWatchdogTimer = setInterval(() => {
      if (!autoRefreshEnabled) return;
      if (!es) return;
      const stale = sseLastEventAt > 0 && (Date.now() - sseLastEventAt) > sseStaleThresholdMs;
      if (stale) enterDegraded();
    }, 5000);
  }

  function stopWatchdog() {
    if (sseWatchdogTimer) {
      clearInterval(sseWatchdogTimer);
      sseWatchdogTimer = null;
    }
  }

  function connect() {
    if (es) return;
    if (!autoRefreshEnabled) return;
    if (typeof EventSource === 'undefined') {
      // Old browser — fall straight back to polling.
      enterDegraded();
      return;
    }
    try {
      es = new EventSource(url());
      sseLastEventAt = Date.now();
      attachListeners();
      ensureWatchdog();
    } catch (e) {
      console.error('sse.connect', e);
      enterDegraded();
    }
  }

  function close() {
    if (es) { try { es.close(); } catch {} es = null; }
    stopWatchdog();
    exitDegraded();
  }

  return { connect, close };
})();

function initAutoRefreshSettings() {
  autoRefreshEnabled = readAutoRefreshEnabled();
  updateAutoRefreshUI();
  if (autoRefreshEnabled) FlowEventStream.connect();
}

function onAutoRefreshEnabledChange() {
  const enabledEl = $('auto-refresh-enabled');
  autoRefreshEnabled = !!(enabledEl && enabledEl.checked);
  persistAutoRefreshSettings();
  updateAutoRefreshUI();
  if (autoRefreshEnabled) {
    FlowEventStream.connect();
    refresh();
  } else {
    FlowEventStream.close();
    stopFallbackPolling();
  }
}

function _navigate(page) {
  currentPage = page;
  document.querySelectorAll('.page').forEach(p => p.classList.remove('active'));
  document.querySelectorAll('.nav-item').forEach(n => {
    n.classList.remove('active');
    n.removeAttribute('aria-current');
  });
  $('page-'+page).classList.add('active');
  const navEl = document.querySelector('.nav-item[data-page="'+page+'"]');
  if (navEl) {
    navEl.classList.add('active');
    navEl.setAttribute('aria-current', 'page');
  }
  closeSidebar();
  refresh();
}

// ── Theme + density toggles ──────────────────────────────────────────
function _currentTheme() {
  return document.documentElement.getAttribute('data-theme') === 'dark' ? 'dark' : 'light';
}

function applyTheme(theme) {
  if (theme === 'dark') document.documentElement.setAttribute('data-theme', 'dark');
  else document.documentElement.removeAttribute('data-theme');
  try { localStorage.setItem('fo-theme', theme); } catch {}
  // Update toggle visual state.
  const btn = $('theme-toggle');
  if (btn) {
    btn.setAttribute('aria-pressed', theme === 'dark' ? 'true' : 'false');
    btn.setAttribute('title', theme === 'dark' ? 'Switch to light mode' : 'Switch to dark mode');
    btn.setAttribute('aria-label', theme === 'dark' ? 'Switch to light mode' : 'Switch to dark mode');
  }
}

function toggleTheme() {
  const next = _currentTheme() === 'dark' ? 'light' : 'dark';
  applyTheme(next);
}

function setDensity(density) {
  const allowed = ['compact','cozy','comfortable'];
  if (!allowed.includes(density)) density = 'cozy';
  if (density === 'cozy') document.documentElement.removeAttribute('data-density');
  else document.documentElement.setAttribute('data-density', density);
  try { localStorage.setItem('fo-density', density); } catch {}
  document.querySelectorAll('.density-group .icon-btn').forEach(b => {
    b.setAttribute('aria-pressed', b.dataset.density === density ? 'true' : 'false');
  });
}

function _initThemeAndDensityUI() {
  applyTheme(_currentTheme());
  const density = document.documentElement.getAttribute('data-density') || 'cozy';
  setDensity(density);
}

// ── Command palette (Cmd / Ctrl + K) ─────────────────────────────────
let _cmdkOpen = false;
let _cmdkResults = [];
let _cmdkActiveIdx = 0;
let _cmdkReturnFocus = null;
// Server-backed quick run search for the palette: runs fetched via the cheap
// top-level-only path (deep=false), merged with the client-side allRuns.
let _cmdkServerRuns = [];
let _cmdkRunsAbort = null;
let _cmdkRunsDebounceTimer = null;

function openCmdK() {
  if (_cmdkOpen) return;
  _cmdkOpen = true;
  _cmdkReturnFocus = document.activeElement;
  _cmdkCancelRunsFetch();
  _cmdkServerRuns = [];
  $('cmdk-backdrop').classList.add('open');
  const dlg = $('cmdk'); dlg.classList.add('open'); dlg.removeAttribute('hidden');
  const input = $('cmdk-input'); input.value = ''; input.focus();
  renderCmdK('');
}

function _cmdkCancelRunsFetch() {
  if (_cmdkRunsDebounceTimer) { clearTimeout(_cmdkRunsDebounceTimer); _cmdkRunsDebounceTimer = null; }
  if (_cmdkRunsAbort) { try { _cmdkRunsAbort.abort(); } catch {} _cmdkRunsAbort = null; }
}

function closeCmdK() {
  if (!_cmdkOpen) return;
  _cmdkOpen = false;
  _cmdkCancelRunsFetch();
  $('cmdk-backdrop').classList.remove('open');
  const dlg = $('cmdk'); dlg.classList.remove('open'); dlg.setAttribute('hidden', '');
  if (_cmdkReturnFocus && typeof _cmdkReturnFocus.focus === 'function') {
    try { _cmdkReturnFocus.focus(); } catch {}
  }
  _cmdkReturnFocus = null;
}

function _cmdkScore(haystack, needle) {
  if (!needle) return 1;
  const h = (haystack || '').toLowerCase();
  const n = needle.toLowerCase();
  if (h === n) return 1000;
  if (h.startsWith(n)) return 500;
  const i = h.indexOf(n);
  if (i >= 0) return 200 - i;
  // Subsequence match.
  let idx = 0;
  for (const c of n) {
    idx = h.indexOf(c, idx);
    if (idx === -1) return 0;
    idx++;
  }
  return 50;
}

function _cmdkBuildItems() {
  const items = [];
  for (const f of (allFlows || [])) {
    items.push({ kind: 'flow', label: f.name, sub: 'Flow · v' + f.version, action: () => { closeCmdK(); navigate('flows'); openFlowDetail(f.id); } });
  }
  // Client-side runs first (instant), then server quick-search runs; dedupe by id.
  const seenRuns = new Set();
  const pushRun = (r) => {
    if (!r || !r.id || seenRuns.has(r.id)) return;
    seenRuns.add(r.id);
    items.push({ kind: 'run', label: r.id.slice(0, 8) + '… ' + (r.flowName || ''), sub: 'Run · ' + r.status, action: () => { closeCmdK(); navigate('runs'); selectRun(r.id); } });
  };
  for (const r of (allRuns || [])) pushRun(r);
  for (const r of (_cmdkServerRuns || [])) pushRun(r);
  items.push({ kind: 'action', label: 'Toggle dark mode', sub: 'Theme', action: () => { closeCmdK(); toggleTheme(); } });
  items.push({ kind: 'action', label: 'Density: Cozy', sub: 'Display', action: () => { closeCmdK(); setDensity('cozy'); } });
  items.push({ kind: 'action', label: 'Density: Compact', sub: 'Display', action: () => { closeCmdK(); setDensity('compact'); } });
  items.push({ kind: 'action', label: 'Density: Comfortable', sub: 'Display', action: () => { closeCmdK(); setDensity('comfortable'); } });
  items.push({ kind: 'action', label: 'Go to Overview', sub: 'Navigation', action: () => { closeCmdK(); navigate('overview'); } });
  items.push({ kind: 'action', label: 'Go to Flows', sub: 'Navigation', action: () => { closeCmdK(); navigate('flows'); } });
  items.push({ kind: 'action', label: 'Go to Runs', sub: 'Navigation', action: () => { closeCmdK(); navigate('runs'); } });
  items.push({ kind: 'action', label: 'Go to Schedules', sub: 'Navigation', action: () => { closeCmdK(); navigate('scheduled'); } });
  items.push({ kind: 'action', label: 'Go to Webhooks', sub: 'Navigation', action: () => { closeCmdK(); navigate('webhooks'); } });
  items.push({ kind: 'action', label: 'Go to Servers', sub: 'Navigation', action: () => { closeCmdK(); navigate('servers'); } });
  return items;
}

function renderCmdK(query) {
  const list = $('cmdk-list');
  const items = _cmdkBuildItems();
  const q = (query || '').trim();
  const scored = items
    .map(it => ({ it, score: _cmdkScore(it.label, q) + _cmdkScore(it.sub, q) * 0.3 }))
    .filter(x => x.score > 0)
    .sort((a, b) => b.score - a.score)
    .slice(0, 30);
  _cmdkResults = scored.map(x => x.it);
  _cmdkActiveIdx = 0;
  if (_cmdkResults.length === 0) {
    list.innerHTML = '<div class="cmdk-empty">No matches</div>';
    return;
  }
  list.innerHTML = _cmdkResults.map((it, i) => {
    const icon = it.kind === 'flow' ? '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><polyline points="22 12 18 12 15 21 9 3 6 12 2 12"/></svg>'
              : it.kind === 'run'  ? '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><circle cx="12" cy="12" r="10"/><polyline points="12 6 12 12 16 14"/></svg>'
              :                       '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><polyline points="9 11 12 14 22 4"/><path d="M21 12v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11"/></svg>';
    return '<button type="button" role="option" id="cmdk-item-' + i + '" data-idx="' + i + '" class="cmdk-item' + (i === 0 ? ' cmdk-item-active' : '') + '" onclick="_cmdkActivate(' + i + ')">'
      + '<span class="cmdk-item-icon">' + icon + '</span>'
      + '<span class="cmdk-item-label"><span>' + esc(it.label) + '</span><span class="cmdk-item-sub">' + esc(it.sub) + '</span></span>'
      + '</button>';
  }).join('');
  const inp = $('cmdk-input'); if (inp) inp.setAttribute('aria-activedescendant', 'cmdk-item-0');
}

function _cmdkSetActive(idx) {
  if (idx < 0) idx = _cmdkResults.length - 1;
  if (idx >= _cmdkResults.length) idx = 0;
  _cmdkActiveIdx = idx;
  document.querySelectorAll('#cmdk-list .cmdk-item').forEach((el, i) => {
    el.classList.toggle('cmdk-item-active', i === idx);
  });
  const active = $('cmdk-item-' + idx);
  if (active) active.scrollIntoView({ block: 'nearest' });
  const inp = $('cmdk-input'); if (inp) inp.setAttribute('aria-activedescendant', 'cmdk-item-' + idx);
}

function _cmdkActivate(idx) {
  const it = _cmdkResults[idx];
  if (it && typeof it.action === 'function') it.action();
}

// Palette input: instant client-side paint, then debounce-fetch the server quick
// search (cheap top-level-only path) so runs outside the loaded page are findable.
function _cmdkOnInput(value) {
  renderCmdK(value);
  const q = (value || '').trim();
  _cmdkCancelRunsFetch();
  if (q.length < 2) {
    if (_cmdkServerRuns.length) { _cmdkServerRuns = []; renderCmdK(value); }
    return;
  }
  _cmdkRunsDebounceTimer = setTimeout(() => { _cmdkFetchServerRuns(q); }, 150);
}

async function _cmdkFetchServerRuns(query) {
  const ctrl = new AbortController();
  _cmdkRunsAbort = ctrl;
  try {
    const runs = await fetchJSON(BASE + '/runs?take=20&deep=false&search=' + encodeURIComponent(query), { signal: ctrl.signal });
    if (!_cmdkOpen || ctrl.signal.aborted) return;
    _cmdkServerRuns = Array.isArray(runs) ? runs : [];
    const inp = $('cmdk-input');
    renderCmdK(inp ? inp.value : query);
  } catch (e) {
    if (isAbortError(e)) return;
    // Non-fatal: the palette still shows client-side results.
  } finally {
    if (_cmdkRunsAbort === ctrl) _cmdkRunsAbort = null;
  }
}

document.addEventListener('keydown', (e) => {
  // Open palette on Cmd/Ctrl+K from anywhere.
  if ((e.metaKey || e.ctrlKey) && (e.key === 'k' || e.key === 'K')) {
    e.preventDefault();
    if (_cmdkOpen) closeCmdK(); else openCmdK();
    return;
  }
  if (!_cmdkOpen) return;
  if (e.key === 'Escape') { e.preventDefault(); closeCmdK(); return; }
  if (e.key === 'ArrowDown') { e.preventDefault(); _cmdkSetActive(_cmdkActiveIdx + 1); return; }
  if (e.key === 'ArrowUp')   { e.preventDefault(); _cmdkSetActive(_cmdkActiveIdx - 1); return; }
  if (e.key === 'Enter')     { e.preventDefault(); _cmdkActivate(_cmdkActiveIdx); return; }
});

// Bind input listener once on DOM ready (script runs after body so element exists).
(function bindCmdK(){
  const input = document.getElementById('cmdk-input');
  if (input) input.addEventListener('input', () => _cmdkOnInput(input.value));
})();

// ── Mobile sidebar (≤991px) ──────────────────────────────────────────
function toggleSidebar() {
  const sidebar = $('sidebar');
  const backdrop = $('sidebar-backdrop');
  if (!sidebar || !backdrop) return;
  const willOpen = !sidebar.classList.contains('open');
  sidebar.classList.toggle('open', willOpen);
  backdrop.classList.toggle('open', willOpen);
  document.querySelectorAll('.hamburger').forEach(h => h.setAttribute('aria-expanded', willOpen ? 'true' : 'false'));
  if (willOpen) {
    // Focus first nav item for keyboard users.
    const firstNav = sidebar.querySelector('.nav-item');
    if (firstNav) firstNav.focus();
  }
}

function closeSidebar() {
  const sidebar = $('sidebar');
  const backdrop = $('sidebar-backdrop');
  if (sidebar) sidebar.classList.remove('open');
  if (backdrop) backdrop.classList.remove('open');
  document.querySelectorAll('.hamburger').forEach(h => h.setAttribute('aria-expanded', 'false'));
}

// Escape closes sidebar drawer (mobile)
document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape') {
    const sidebar = $('sidebar');
    if (sidebar && sidebar.classList.contains('open')) {
      closeSidebar();
      const hamburger = document.querySelector('.page.active .hamburger');
      if (hamburger) hamburger.focus();
    }
  }
});

function navigate(page) {
  if (page !== 'runs') { selectedRunId = null; selectedStepKey = null; }
  if (page === 'runs') {
    selectedRunId = null;
    selectedStepKey = null;
    showRunsListView();
    history.replaceState(null, '', '#/runs');
  } else {
    history.replaceState(null, '', '#/'+page);
  }
  _navigate(page);
}

// Overview
// A compact run row shared by the Overview tables. Every server value is escaped; the
// run id goes into the inline handler through escJsAttr.
function overviewRunRow(r, showDuration) {
  const id = String(r.id || '');
  const started = r.startedAt ? '<span title="'+esc(fmtDate(r.startedAt))+'">'+esc(relativeTime(r.startedAt))+'</span>' : '—';
  return '<tr class="row-link" tabindex="0" onclick="openRun(\''+escJsAttr(id)+'\')" onkeydown="if(event.key===\'Enter\'){openRun(\''+escJsAttr(id)+'\')}">'
    +'<td>'+statusBadge(r.status)+'</td>'
    +'<td class="cell-strong">'+esc(r.flowName||'Unknown')+'</td>'
    +'<td class="cell-mono col-optional-sm">'+esc(id.slice(0,8))+'</td>'
    +'<td class="cell-dim">'+started+'</td>'
    +(showDuration ? '<td class="cell-mono num">'+esc(duration(r.startedAt, r.completedAt)||'—')+'</td>' : '')
    +'</tr>';
}

// A run with a parked step, for "Needs attention": nothing but a deploy or an operator moves it.
function overviewBlockedRow(b, flows) {
  const id = String(b.runId || '');
  const flow = flows.find(f => f.id === b.flowId);
  return '<tr class="row-link" tabindex="0" onclick="openRun(\''+escJsAttr(id)+'\')" onkeydown="if(event.key===\'Enter\'){openRun(\''+escJsAttr(id)+'\')}">'
    +'<td><span class="chip chip--blocked" title="'+esc(b.stepKey+': '+blockedReasonText(b))+'">Cannot run</span></td>'
    +'<td class="cell-strong">'+esc(flow ? flow.name : 'Unknown')+'</td>'
    +'<td class="cell-mono col-optional-sm">'+esc(id.slice(0,8))+'</td>'
    +'<td class="cell-dim"><span title="'+esc(fmtDate(b.since))+'">'+esc(relativeTime(b.since))+'</span></td>'
    +'<td class="cell-mono num">'+esc(duration(b.since, null)||'—')+'</td>'
    +'</tr>';
}

async function loadOverview(opts) {
  const silent = !!(opts && opts.silent);
  const attentionEl = $('ov-attention');
  const runsTbl = $('ov-runs-table');
  // First-paint skeleton — only when caller is not auto-refreshing in-place.
  if (!silent && attentionEl && !attentionEl.innerHTML.trim()) {
    attentionEl.innerHTML = skeletonRows(3, 4);
    runsTbl.innerHTML = skeletonRows(6, 4);
  }
  const signal = newPageController().signal;
  try {
    const [stats, flows, runs, schedules, hourly, failed, active, blocked] = await Promise.all([
      fetchJSON(BASE+'/runs/stats', { signal }),
      fetchJSON(BASE+'/flows', { signal }),
      fetchJSON(BASE+'/runs?take=10', { signal }),
      fetchJSON(BASE+'/schedules', { signal }).catch(() => []),
      // Server-side aggregation: 24×1h buckets with status counts + p50/p95 per bucket.
      fetchJSON(BASE+'/runs/timeseries?bucket=hour&hours=24', { signal }).catch(() => ({ buckets: [] })),
      // The two lists an operator acts on: what broke, and what is still in flight.
      fetchJSON(BASE+'/runs?status=Failed&take=8', { signal }).catch(() => []),
      fetchJSON(BASE+'/runs/active', { signal }).catch(() => []),
      // Pinned runs with a step this deployment cannot run; empty where nothing is pinned.
      fetchJSON(BASE+'/runs/blocked', { signal }).catch(() => null)
    ]);
    const activeCount = stats.activeRuns ?? 0;
    const failedToday = stats.failedToday ?? 0;
    $('ov-flows').textContent = flows.length;
    $('ov-active').textContent = activeCount;
    $('ov-done').textContent = stats.completedToday ?? 0;
    $('ov-fail').textContent = failedToday;
    $('ov-scheduled').textContent = schedules.length;
    const failStat = $('ov-stat-fail'); if (failStat) failStat.classList.toggle('is-alert', failedToday > 0);
    const activeStat = $('ov-stat-active'); if (activeStat) activeStat.classList.toggle('is-busy', activeCount > 0);

    renderActivityHeatmap(bucketsFromTimeseries(hourly && hourly.buckets));

    // Needs attention: failures first (newest first), then in-flight runs (oldest first —
    // the longest-running one is the likeliest to be stuck).
    const failedList = (Array.isArray(failed) ? failed : (failed && failed.items) || []).slice(0, 8);
    const activeList = (Array.isArray(active) ? active : [])
      .slice()
      .sort((a, b) => new Date(a.startedAt || 0) - new Date(b.startedAt || 0))
      .slice(0, 8);
    // One row per run, whatever the number of its steps that wait.
    const blockedList = ((blocked && blocked.items) || []).filter((b, i, all) => all.findIndex(x => x.runId === b.runId) === i).slice(0, 8);
    const blockedIds = new Set(blockedList.map(b => b.runId));
    const attention = failedList.concat(activeList.filter(r => !blockedIds.has(r.id)));
    const attentionCount = attention.length + blockedList.length;
    const summary = $('ov-attention-summary');
    if (summary) {
      summary.textContent = attentionCount === 0 ? ''
        : (blockedList.length ? blockedList.length + ' cannot run · ' : '') + failedList.length + ' recent failure' + (failedList.length !== 1 ? 's' : '') + ' · ' + activeCount + ' running';
    }
    attentionEl.innerHTML = attentionCount === 0
      ? '<div class="ov-quiet">No failed or running runs.</div>'
      : '<table class="recent-table"><thead><tr><th>Status</th><th>Flow</th><th class="col-optional-sm">Run</th><th>Started</th><th class="num">Duration</th></tr></thead><tbody>'
        + blockedList.map(b => overviewBlockedRow(b, flows)).join('')
        + attention.map(r => overviewRunRow(r, true)).join('') + '</tbody></table>';

    runsTbl.innerHTML = runs.length === 0
      ? '<div class="ov-quiet">No runs recorded yet.</div>'
      : '<table class="recent-table"><thead><tr><th>Status</th><th>Flow</th><th class="col-optional-sm">Run</th><th>Started</th></tr></thead><tbody>'
        + runs.map(r => overviewRunRow(r, false)).join('') + '</tbody></table>';
  } catch(e) {
    if (isAbortError(e)) return;
    console.error('Overview load error', e);
    if (!silent) {
      attentionEl.innerHTML = '<div class="empty-msg empty-msg--error">Failed to load. <button class="btn-retry" onclick="loadOverview()">Retry</button></div>';
      runsTbl.innerHTML = '';
      showError('Failed to load overview', e.message);
    }
  }
}

// Flows
function parseManifest(json) { try { return json ? JSON.parse(json) : null; } catch { return null; } }
function getCronExpression(manifest) {
  if (!manifest || !manifest.triggers) return null;
  for (const t of Object.values(manifest.triggers)) {
    if (t.type && t.type.toLowerCase() === 'cron' && t.inputs && t.inputs.cronExpression) return t.inputs.cronExpression;
  }
  return null;
}

async function loadFlows(opts) {
  const silent = !!(opts && opts.silent);
  const grid = $('flows-grid');
  if (!silent && grid && !grid.innerHTML.trim()) {
    grid.innerHTML = skeletonRows(8, 7);
  }
  const signal = newPageController().signal;
  try {
    // Fetch flows + per-flow timeseries + last-run snapshot in parallel.
    // The 24h timeseries (server-aggregated) feeds sparkline + health badge per card.
    // The light /runs?take=N call gives us "last run timestamp" without scanning 500 rows client-side.
    // Per-flow 24h timeseries is fetched lower down (one call per card); we
    // only need flows + the lightweight last-runs list at this point. The
    // aggregate timeseries call below was a remnant of the pre-per-card layout
    // and is no longer consumed — dropped to silence js/unused-local-variable.
    const [flows, lastRunsList] = await Promise.all([
      fetchJSON(BASE+'/flows', { signal }),
      fetchJSON(BASE+'/runs?take=200', { signal }).catch(() => [])
    ]);
    allFlows = flows;
    const enabledCount = allFlows.filter(f => f.isEnabled).length;
    $('flow-count-label').innerHTML = '<span class="num">' + allFlows.length + '</span>flow' + (allFlows.length!==1?'s':'')
      + (enabledCount !== allFlows.length ? ' · ' + (allFlows.length - enabledCount) + ' disabled' : '');

    const sel = $('runs-filter-flow');
    const curVal = sel.value;
    sel.innerHTML = '<option value="">All flows</option>' + allFlows.map(f => '<option value="'+esc(f.id)+'"'+(f.id===curVal?' selected':'')+'>'+esc(f.name)+'</option>').join('');

    // The aggregate /timeseries doesn't carry flowId per bucket, so for cards we issue a per-flow
    // timeseries fetch in parallel. Cap at 16 concurrent requests; the dashboard fetches 1 per card.
    const flowSeries = await Promise.all(allFlows.map(f =>
      fetchJSON(BASE+'/runs/timeseries?bucket=hour&hours=24&flowId=' + encodeURIComponent(f.id), { signal })
        .catch(() => ({ buckets: [] }))
    ));
    const seriesByFlow = {};
    allFlows.forEach((f, i) => { seriesByFlow[f.id] = (flowSeries[i] && flowSeries[i].buckets) || []; });

    // Map last run per flow from the lightweight runs list — used for relative-time pill.
    const lastRunsItems = Array.isArray(lastRunsList) ? lastRunsList : (lastRunsList && lastRunsList.items) || [];
    const lastRunByFlow = {};
    for (const r of lastRunsItems) {
      const fid = r.flowId || (allFlows.find(f => f.name === r.flowName) || {}).id;
      if (!fid || lastRunByFlow[fid]) continue; // list is already started-desc, first wins
      lastRunByFlow[fid] = r;
    }

    // One dense row per flow, ordered so the flows that need a look come first:
    // a failing last run, then running, then everything else by name.
    const rank = (f) => {
      const lr = lastRunByFlow[f.id];
      if (!lr) return 3;
      return lr.status === 'Failed' ? 0 : lr.status === 'Running' ? 1 : 2;
    };
    const ordered = allFlows.slice().sort((a, b) => rank(a) - rank(b) || String(a.name).localeCompare(String(b.name)));
    grid.innerHTML = allFlows.length === 0
      ? '<div class="empty-msg">No flows registered. Use <code>options.AddFlow&lt;T&gt;()</code> to register flows.</div>'
      : '<table class="flows-table"><thead><tr>'
        + '<th>Flow</th><th>Last run</th><th class="num">Runs 24 h</th><th class="num">Success</th><th class="num col-optional">p95</th>'
        + '<th class="col-optional">Activity 24 h</th><th class="num col-optional-sm">Steps</th><th class="col-optional">Schedule</th>'
        + '</tr></thead><tbody>'
        + ordered.map(f => {
        const m = parseManifest(f.manifestJson);
        const stepCount = m ? Object.keys(m.steps||{}).length : 0;
        const cronExpr = getCronExpression(m);
        const buckets = seriesByFlow[f.id] || [];
        const totals = buckets.map(b => b.total || 0);
        const sumTotal = totals.reduce((a, b) => a + b, 0);
        const sumOk = buckets.reduce((a, b) => a + (b.succeeded || 0), 0);
        const sumFail = buckets.reduce((a, b) => a + (b.failed || 0), 0);
        const sumCancelled = buckets.reduce((a, b) => a + (b.cancelled || 0), 0);
        const sumRunning = buckets.reduce((a, b) => a + (b.running || 0), 0);
        const completed = sumOk + sumFail + sumCancelled;
        const p95s = buckets.map(b => b.p95DurationMs).filter(v => typeof v === 'number');
        const p95 = p95s.length ? Math.max(...p95s) : null;
        // Success rate is meaningful only over completed runs — 30 runs all still running ≠ 0% ok.
        const successRate = completed > 0 ? Math.round((sumOk / completed) * 100) : null;
        const lastRun = lastRunByFlow[f.id];
        const lastStatus = lastRun ? lastRun.status : 'None';
        const lastRel = lastRun ? relativeTime(lastRun.startedAt) : 'no recent runs';

        // Success rate: colour only when it is a problem; a healthy flow reads as plain text.
        let successCell = '<span class="dim">—</span>';
        if (completed > 0) {
          const cls = sumFail === 0 ? '' : (successRate >= 90 ? 'text-warn' : 'text-danger');
          successCell = '<span class="' + cls + '" title="Last 24 h: ' + sumOk + ' ok, ' + sumFail + ' failed' + (sumRunning ? ', ' + sumRunning + ' running' : '') + '">' + successRate + '%</span>';
        } else if (sumRunning > 0) {
          successCell = '<span class="text-warn">' + sumRunning + ' running</span>';
        }
        const sparkSvg = totals.some(v => v > 0)
          ? sparklinePath(totals, 96, 18, { cls: 'flow-card-spark' })
          : '<span class="dim">—</span>';
        const lastCell = lastRun
          ? '<span class="flow-last-run"><span class="flow-last-run-dot ' + esc(lastStatus) + '"></span>'
            + '<span class="' + (lastStatus === 'Failed' ? 'text-danger' : '') + '">' + esc(stepStatusLabel(lastStatus)) + '</span>'
            + '<span class="dim" title="' + esc(fmtDate(lastRun.startedAt)) + '">' + esc(lastRel) + '</span></span>'
          : '<span class="dim">No recent runs</span>';
        const fid = escJsAttr(f.id);
        return '<tr class="' + (f.isEnabled ? '' : 'is-disabled') + '" tabindex="0" onclick="openFlowDetail(\''+fid+'\')" onkeydown="if(event.key===\'Enter\'||event.key===\' \'){event.preventDefault();openFlowDetail(\''+fid+'\')}">'
          +'<td><span class="flow-name">'+esc(f.name)+'</span><span class="flow-version">v'+esc(f.version)+'</span>'
          +(f.isEnabled ? '' : ' <span class="badge badge-disabled flow-state">Disabled</span>')+'</td>'
          +'<td>'+lastCell+'</td>'
          +'<td class="num">'+(sumTotal || '<span class="dim">0</span>')+'</td>'
          +'<td class="num">'+successCell+'</td>'
          +'<td class="num cell-mono col-optional">'+(p95 !== null ? esc(fmtDurationMs(p95)) : '—')+'</td>'
          +'<td class="col-optional">'+sparkSvg+'</td>'
          +'<td class="num col-optional-sm">'+stepCount+'</td>'
          +'<td class="cell-mono col-optional">'+(cronExpr ? esc(cronExpr) : '—')+'</td>'
          +'</tr>';
      }).join('') + '</tbody></table>';
  } catch(e) {
    if (isAbortError(e)) return;
    console.error('Flows load error', e);
    if (!silent) {
      grid.innerHTML = '<div class="empty-msg empty-msg--error">Failed to load flows. <button class="btn-retry" onclick="loadFlows()">Retry</button></div>';
      showError('Failed to load flows', e.message);
    }
  }
}

function relativeTime(iso) {
  if (!iso) return '';
  const ms = Date.now() - new Date(iso).getTime();
  if (ms < 0) return 'in the future';
  const sec = Math.round(ms / 1000);
  if (sec < 60) return sec + 's ago';
  const min = Math.round(sec / 60);
  if (min < 60) return min + 'm ago';
  const hr = Math.round(min / 60);
  if (hr < 48) return hr + 'h ago';
  const day = Math.round(hr / 24);
  return day + 'd ago';
}

let _flowDetailReturnFocus = null;

async function openFlowDetail(id) {
  selectedFlowDetail = allFlows.find(f => f.id === id);
  if (!selectedFlowDetail) return;
  _flowDetailReturnFocus = document.activeElement;
  $('flow-list-panel').classList.add('hide');
  const panel = $('flow-detail-panel');
  panel.classList.add('show');
  renderFlowDetail();
  // Focus first tab so keyboard users land inside the panel.
  const firstTab = panel.querySelector('[role="tab"][aria-selected="true"]') || panel.querySelector('[role="tab"]');
  if (firstTab) firstTab.focus();
}

function closeFlowDetail() {
  selectedFlowDetail = null;
  $('flow-list-panel').classList.remove('hide');
  $('flow-detail-panel').classList.remove('show');
  if (_flowDetailReturnFocus && typeof _flowDetailReturnFocus.focus === 'function') {
    try { _flowDetailReturnFocus.focus(); } catch {}
  }
  _flowDetailReturnFocus = null;
}

function switchFlowTab(tabId) {
  document.querySelectorAll('#flow-detail-panel .detail-tab').forEach(t => {
    t.classList.remove('active');
    t.setAttribute('aria-selected', 'false');
    t.setAttribute('tabindex', '-1');
  });
  document.querySelectorAll('#flow-detail-panel .tab-content').forEach(t => t.classList.remove('active'));
  const btn = document.querySelector('#flow-detail-panel .detail-tab[data-tab="'+tabId+'"]');
  if (btn) {
    btn.classList.add('active');
    btn.setAttribute('aria-selected', 'true');
    btn.setAttribute('tabindex', '0');
  }
  const panel = $(tabId);
  if (panel) panel.classList.add('active');
}

// Tablist arrow-key navigation (W3C ARIA Authoring Practices pattern)
document.addEventListener('keydown', (e) => {
  const target = e.target;
  if (!target || target.getAttribute('role') !== 'tab') return;
  const tablist = target.closest('[role="tablist"]');
  if (!tablist) return;
  const tabs = Array.from(tablist.querySelectorAll('[role="tab"]'));
  const idx = tabs.indexOf(target);
  if (idx < 0) return;
  let next = -1;
  if (e.key === 'ArrowRight') next = (idx + 1) % tabs.length;
  else if (e.key === 'ArrowLeft') next = (idx - 1 + tabs.length) % tabs.length;
  else if (e.key === 'Home') next = 0;
  else if (e.key === 'End') next = tabs.length - 1;
  if (next >= 0) {
    e.preventDefault();
    tabs[next].focus();
    tabs[next].click();
  }
});

function renderFlowDetail() {
  const f = selectedFlowDetail;
  if (!f) return;
  const m = parseManifest(f.manifestJson);

  $('fd-name').textContent = f.name;
  const fdStatus = $('fd-status');
  if (fdStatus) {
    fdStatus.className = 'badge ' + (f.isEnabled ? 'badge-enabled' : 'badge-disabled');
    fdStatus.textContent = f.isEnabled ? 'Enabled' : 'Disabled';
  }
  const fid = escJsAttr(f.id);
  $('fd-actions').innerHTML =
    '<button class="btn btn-ghost" onclick="location.hash=\'#/runs?flow=\'+encodeURIComponent(\''+fid+'\')">Runs</button>'
    + (f.isEnabled
      ? '<button class="btn btn-ghost" onclick="toggleFlow(\''+fid+'\',false, event)">Disable</button>'
      : '<button class="btn btn-ghost" onclick="toggleFlow(\''+fid+'\',true, event)">Enable</button>')
    + '<button class="btn btn-primary" onclick="triggerFlow(\''+fid+'\', event)">' + ICON_PLAY + 'Trigger</button>';

  // Manifest tab
  $('fd-manifest').innerHTML = '<table class="manifest-table"><tbody>'
    +'<tr><td class="key">ID</td><td class="mono">'+esc(f.id)+'</td></tr>'
    +'<tr><td class="key">Version</td><td class="mono">'+esc(f.version)+'</td></tr>'
    +'<tr><td class="key">Steps</td><td>'+(m?Object.keys(m.steps||{}).length:'—')+'</td></tr>'
    +'<tr><td class="key">Triggers</td><td>'+(m?Object.keys(m.triggers||{}).map(k => '<span class="mono">'+esc(k)+'</span>').join(', ') || '—':'—')+'</td></tr>'
    +'<tr><td class="key">Created</td><td class="mono">'+esc(fmtDate(f.createdAt))+'</td></tr>'
    +'<tr><td class="key">Updated</td><td class="mono">'+esc(fmtDate(f.updatedAt))+'</td></tr>'
    +'</tbody></table><div id="fd-versions"></div>';
  loadFlowVersions(f.id);

  // Steps tab
  if (m && m.steps && Object.keys(m.steps).length > 0) {
    let rows = '';
    for (const [key, step] of Object.entries(m.steps)) {
      const ra = step.runAfter ? Object.keys(step.runAfter).join(', ') : '\u2014';
      const inputs = step.inputs ? Object.entries(step.inputs).map(([k,v]) => esc(k)+': '+esc(JSON.stringify(v))).join('<br>') : '\u2014';
      rows += '<tr><td class="mono">'+esc(key)+'</td><td><span class="step-type-tag">'+esc(step.type)+'</span></td><td class="mono">'+inputs+'</td><td class="mono">'+esc(ra)+'</td></tr>';
    }
    $('fd-steps').innerHTML = '<table class="manifest-table"><thead><tr><th>Key</th><th>Type</th><th>Inputs</th><th>Runs after</th></tr></thead><tbody>'+rows+'</tbody></table>';
  } else {
    $('fd-steps').innerHTML = '<div class="empty-msg">No steps defined in manifest.</div>';
  }

  // Triggers tab - only Webhook trigger type has external URL for integration
  if (m && m.triggers && Object.keys(m.triggers).length > 0) {
    let rows = '';
    let triggerRowIdx = 0;
    const hasWebhook = Object.values(m.triggers).some(t => { const ty = (t.type||'').toLowerCase(); return ty === 'webhook'; });
    for (const [key, trigger] of Object.entries(m.triggers)) {
      const inputParts = trigger.inputs ? Object.entries(trigger.inputs).map(([k, v]) => {
        if (k === 'webhookSecret' && typeof v === 'string') {
          const id = 'ws-' + triggerRowIdx;
          return esc(k) + ': <span id="' + id + '" data-secret="' + esc(v) + '">\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022</span> <button class="btn-sm btn-sm-ghost" onclick="toggleWebhookSecret(\'' + id + '\', this)">Show</button>';
        }
        return esc(k) + ': ' + esc(JSON.stringify(v));
      }) : [];
      const inputs = inputParts.length ? inputParts.join('<br>') : '\u2014';
      triggerRowIdx++;
      rows += '<tr><td class="mono">'+esc(key)+'</td><td><span class="step-type-tag">'+esc(trigger.type)+'</span></td><td class="mono">'+inputs+'</td></tr>';
    }
    // The webhook URL is the same for every webhook trigger of a flow (it is keyed by flow id),
    // so it is shown once below the table rather than repeated per row.
    let webhookSection = '';
    if (hasWebhook) {
      const webhookBase = window.location.origin + '{{BASE_PATH}}' + '/api/webhook/';
      const urlByFlowId = webhookBase + selectedFlowDetail.id;
      webhookSection = '<div class="webhook-section"><div class="webhook-section-title">Webhook URL</div><div class="webhook-section-row"><code>'+esc(urlByFlowId)+'</code><button class="btn-copy" data-url="'+esc(urlByFlowId)+'" onclick="copyWebhookUrl(this.dataset.url)">'+ICON_COPY.replace('<svg ', '<svg width="12" height="12" ')+'Copy</button></div><div class="webhook-section-hint">POST a JSON body to trigger a run. Send the <code>X-Webhook-Key</code> header when <code>webhookSecret</code> is configured.</div></div>';
    }
    $('fd-triggers').innerHTML = '<table class="manifest-table"><thead><tr><th>Key</th><th>Type</th><th>Inputs</th></tr></thead><tbody>'+rows+'</tbody></table>'+webhookSection;
  } else {
    $('fd-triggers').innerHTML = '<div class="empty-msg">No triggers defined in manifest.</div>';
  }

  // Schedule tab
  loadFlowSchedule();

  // DAG tab
  renderDAG(m);

  // Raw JSON tab
  $('fd-json').innerHTML = '<div class="json-viewer">'+(m ? esc(JSON.stringify(m, null, 2)) : 'No manifest data.')+'</div>';

  // Mermaid tab — fetched lazily from /api/flows/{id}/mermaid
  renderMermaidTab(f.id);
}

// Versions that runs were pinned to, with the runs still on them: an old step handler can go once its versions show none.
// Nothing is shown for a flow that was never pinned.
async function loadFlowVersions(flowId) {
  let versions = [];
  try { versions = await fetchJSON(BASE + '/flows/' + encodeURIComponent(flowId) + '/versions'); } catch { /* optional */ }
  const target = $('fd-versions');
  if (!target || !selectedFlowDetail || selectedFlowDetail.id !== flowId) return;
  target.innerHTML = versions.length === 0 ? '' :
    '<div class="section-label">Pinned versions</div>'
    + '<table class="manifest-table"><thead><tr><th>Version</th><th>First pinned</th><th>Manifest</th><th>Runs in flight</th></tr></thead><tbody>'
    + versions.map(v => '<tr><td class="mono">'+esc(v.flowVersion)+'</td><td class="mono">'+esc(fmtDate(v.createdAt))+'</td>'
      + '<td class="mono" title="'+esc(v.manifestHash||'')+'">'+(v.manifestHash ? esc(v.manifestHash.slice(0,12)) : '—')+'</td>'
      + '<td class="mono">'+esc(String(v.activeRuns))+'</td></tr>').join('')
    + '</tbody></table>';
}

function renderMermaidTab(flowId) {
  const host = $('fd-mermaid');
  host.innerHTML = '<div class="empty-msg">Loading Mermaid…</div>';
  fetch('{{BASE_PATH}}/api/flows/'+flowId+'/mermaid', { headers: { 'Accept': 'text/plain' } })
    .then(r => r.ok ? r.text() : Promise.reject(r.statusText))
    .then(text => {
      const safe = esc(text);
      host.innerHTML =
        '<div class="tab-intro">'
        +'<div>Mermaid source — renders in GitHub, Notion and Confluence Markdown.</div>'
        +'<button class="btn-copy" onclick="copyMermaid(this)" data-mermaid="'+safe.replace(/"/g,'&quot;')+'">'
          +ICON_COPY.replace('<svg ', '<svg width="12" height="12" ')
          +'Copy'
        +'</button>'
        +'</div>'
        +'<div class="json-viewer">'+safe+'</div>';
    })
    .catch(err => { host.innerHTML = '<div class="empty-msg">Failed to load Mermaid: '+esc(String(err))+'</div>'; });
}

function copyMermaid(btn) {
  const tmp = document.createElement('textarea');
  tmp.innerHTML = btn.dataset.mermaid;
  const text = tmp.value;
  navigator.clipboard.writeText(text).then(() => showSuccess('Mermaid copied!')).catch(() => showError('Copy failed'));
}

function renderDAG(manifest) {
  const container = $('fd-dag');
  if (!manifest || !manifest.steps || Object.keys(manifest.steps).length === 0) {
    container.innerHTML = '<div class="empty-msg">No steps to visualize.</div>';
    return;
  }

  const steps = manifest.steps;
  const keys = Object.keys(steps);
  const nodeW = 180, nodeH = 44, padX = 60, padY = 30;

  const levels = {};

  function getLevel(key) {
    if (levels[key] !== undefined) return levels[key];
    const step = steps[key];
    if (!step.runAfter || Object.keys(step.runAfter).length === 0) {
      levels[key] = 0;
      return 0;
    }
    let maxParent = 0;
    for (const dep of Object.keys(step.runAfter)) {
      if (steps[dep]) maxParent = Math.max(maxParent, getLevel(dep) + 1);
    }
    levels[key] = maxParent;
    return maxParent;
  }

  keys.forEach(k => getLevel(k));

  const byLevel = {};
  keys.forEach(k => { const l = levels[k]; if (!byLevel[l]) byLevel[l] = []; byLevel[l].push(k); });
  const maxLevel = Math.max(...Object.keys(byLevel).map(Number));

  const positions = {};
  for (let l = 0; l <= maxLevel; l++) {
    const group = byLevel[l] || [];
    group.forEach((k, i) => {
      positions[k] = {
        x: l * (nodeW + padX) + 20,
        y: i * (nodeH + padY) + 20
      };
    });
  }

  const svgW = (maxLevel + 1) * (nodeW + padX) + 40;
  const maxNodesInLevel = Math.max(...Object.values(byLevel).map(g => g.length));
  const svgH = maxNodesInLevel * (nodeH + padY) + 40;

  // Colours come from CSS classes (.dag-n / .dag-edge) so the graph follows the theme.
  let svg = '<div class="dag-svg"><svg width="'+svgW+'" height="'+svgH+'" xmlns="http://www.w3.org/2000/svg">';
  svg += '<defs><marker id="arrowhead" markerWidth="8" markerHeight="6" refX="8" refY="3" orient="auto"><polygon class="dag-arrow" points="0 0, 8 3, 0 6"/></marker></defs>';

  for (const [key, step] of Object.entries(steps)) {
    if (step.runAfter) {
      for (const dep of Object.keys(step.runAfter)) {
        if (positions[dep] && positions[key]) {
          const from = positions[dep], to = positions[key];
          svg += '<line class="dag-edge" x1="'+(from.x+nodeW)+'" y1="'+(from.y+nodeH/2)+'" x2="'+to.x+'" y2="'+(to.y+nodeH/2)+'" marker-end="url(#arrowhead)"/>';
        }
      }
    }
  }

  for (const [key, step] of Object.entries(steps)) {
    const p = positions[key];
    svg += '<g class="dag-n" transform="translate('+p.x+','+p.y+')">'
      +'<rect class="dag-node-bg" width="'+nodeW+'" height="'+nodeH+'" rx="6"/>'
      +'<text class="dag-k" x="10" y="19">'+esc(key)+'</text>'
      +'<text class="dag-t" x="10" y="35">'+esc(step.type)+'</text>'
      +'</g>';
  }

  svg += '</svg></div>';
  container.innerHTML = svg;
}

function renderRunDAG(steps, manifest, selectedKey) {
  if (!manifest || !manifest.steps || Object.keys(manifest.steps).length === 0) {
    return '<div class="empty-msg">No DAG available — flow manifest not loaded.</div>';
  }

  // Build status lookup from runtime steps
  const statusMap = {};
  const stepMap = {};
  for (const s of steps) { statusMap[s.stepKey] = s.status; stepMap[s.stepKey] = s; }

  const mSteps = manifest.steps;
  const keys = Object.keys(mSteps);
  const nodeW = 220, nodeH = 72, padX = 90, padY = 22;

  // Compute DAG levels (same algorithm as renderDAG)
  const levels = {};
  function getLevel(key) {
    if (levels[key] !== undefined) return levels[key];
    const step = mSteps[key];
    if (!step.runAfter || Object.keys(step.runAfter).length === 0) return (levels[key] = 0);
    let max = 0;
    for (const dep of Object.keys(step.runAfter)) {
      if (mSteps[dep]) max = Math.max(max, getLevel(dep) + 1);
    }
    return (levels[key] = max);
  }
  keys.forEach(k => getLevel(k));

  const byLevel = {};
  keys.forEach(k => { const l = levels[k]; (byLevel[l] = byLevel[l] || []).push(k); });
  const maxLevel = Math.max(...Object.keys(byLevel).map(Number));

  const positions = {};
  for (let l = 0; l <= maxLevel; l++) {
    (byLevel[l] || []).forEach((k, i) => {
      positions[k] = { x: l * (nodeW + padX) + 20, y: i * (nodeH + padY) + 20 };
    });
  }

  const svgW = (maxLevel + 1) * (nodeW + padX) + 40;
  const maxNodes = Math.max(...Object.values(byLevel).map(g => g.length));
  const svgH = maxNodes * (nodeH + padY) + 40;

  // Status → CSS class. Every colour is a --fo-* token (see .dag-n.s-* in dashboard.css),
  // so the graph is legible in both themes.
  const KNOWN_STATUS = ['Succeeded','Failed','Running','Skipped','Pending'];
  function nodeStyle(status) {
    const s = KNOWN_STATUS.includes(status) ? status : 'Pending';
    return { status: s, label: stepStatusLabel(s), cls: s === 'Running' ? 'dag-node-running' : '' };
  }

  let svg = '<div class="dag-svg"><svg width="'+svgW+'" height="'+svgH+'" xmlns="http://www.w3.org/2000/svg">';

  // Arrow marker — one, coloured by the edge-agnostic ring token.
  svg += '<defs><marker id="dag-arr" markerWidth="8" markerHeight="6" refX="8" refY="3" orient="auto"><polygon class="dag-arrow" points="0 0, 8 3, 0 6"/></marker></defs>';

  // Draw edges
  for (const [key, step] of Object.entries(mSteps)) {
    if (!step.runAfter) continue;
    for (const dep of Object.keys(step.runAfter)) {
      if (!positions[dep] || !positions[key]) continue;
      const from = positions[dep], to = positions[key];
      const depStatus = KNOWN_STATUS.includes(statusMap[dep]) ? statusMap[dep] : 'Pending';
      svg += '<line class="dag-edge e-'+depStatus+'"'
        +' x1="'+(from.x+nodeW)+'" y1="'+(from.y+nodeH/2)+'"'
        +' x2="'+to.x+'" y2="'+(to.y+nodeH/2)+'"'
        +' marker-end="url(#dag-arr)"/>';
    }
  }

  // Find blocked-reason helper
  function blockedReason(key) {
    const step = mSteps[key];
    if (!step || !step.runAfter) return null;
    for (const dep of Object.keys(step.runAfter)) {
      const depStatus = statusMap[dep];
      if (depStatus && depStatus !== 'Succeeded') return dep;
    }
    return null;
  }

  // Draw nodes — clicking selects the step (updates URL + inspector)
  for (const [key, step] of Object.entries(mSteps)) {
    if (!positions[key]) continue;
    const p = positions[key];
    const status = statusMap[key] || 'Pending';
    const ns = nodeStyle(status);
    const safeKey = escJsAttr(key);
    const runtimeStep = stepMap[key];
    const attemptCount = runtimeStep ? getStepAttemptCount(runtimeStep) : 1;
    const dur = runtimeStep && runtimeStep.startedAt ? duration(runtimeStep.startedAt, runtimeStep.completedAt) : '\u2014';
    const metaText = dur + (attemptCount > 1 ? '  ·  ×'+attemptCount+' attempts' : '');
    const classList = ['dag-n', 's-'+ns.status, ns.cls, selectedKey===key ? 'dag-node-selected' : '', status==='Skipped' ? 'dag-node-blocked' : ''].filter(Boolean).join(' ');
    const blockedOn = status==='Skipped' ? blockedReason(key) : null;
    const tooltip = esc(key)+'\n'+esc(step.type||'')+(attemptCount>1?'\n\u00d7'+attemptCount+' attempts':'')
      + (blockedOn ? '\nBlocked because "'+esc(blockedOn)+'" did not succeed.' : '');
    svg += '<g class="'+classList+'" transform="translate('+p.x+','+p.y+')"'
      +' onclick="selectStep(\''+safeKey+'\')"'
      +' style="cursor:pointer">'
      +'<title>'+tooltip+'</title>'
      +'<rect class="dag-node-bg" width="'+nodeW+'" height="'+nodeH+'" rx="6"/>'
      // step key (monospace, top)
      +'<text class="dag-k" x="10" y="20">'+esc(key.length>24?key.slice(0,23)+'…':key)+'</text>'
      // step type
      +'<text class="dag-t" x="10" y="37">'+esc((step.type||'').slice(0,28))+'</text>'
      // duration · attempts
      +'<text class="dag-m" x="10" y="'+(nodeH-10)+'">'+esc(metaText)+'</text>'
      // status word (bottom-right)
      +'<text class="dag-s" x="'+(nodeW-10)+'" y="'+(nodeH-10)+'" text-anchor="end">'+esc(ns.label)+'</text>'
      +'</g>';
  }

  svg += '</svg></div>';
  return svg;
}

async function toggleFlow(id, enable, ev) {
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/flows/'+id+'/'+(enable?'enable':'disable'), {method:'POST'});
      if (!res.ok) { showError('Failed to ' + (enable?'enable':'disable') + ' flow', 'HTTP ' + res.status); return; }
      await loadFlows();
      selectedFlowDetail = allFlows.find(f => f.id === id);
      renderFlowDetail();
      showSuccess(enable ? 'Flow enabled' : 'Flow disabled');
    } catch(e) { showError('Failed to toggle flow', e.message); }
  });
}

async function triggerFlow(id, ev) {
  // Prompt for an optional JSON body so flows that read @triggerBody().xxx in
  // their When clauses or step inputs can be exercised from the dashboard.
  const raw = prompt(
    'Trigger body (JSON). Leave blank for an empty payload.\nExample: {"amount": 1500}',
    '{}'
  );
  if (raw === null) return; // user cancelled
  let body = '{}';
  if (raw.trim().length > 0) {
    try {
      JSON.parse(raw); // validate
      body = raw;
    } catch (e) {
      showError('Invalid JSON', e.message);
      return;
    }
  }
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/flows/'+id+'/trigger', {method:'POST', headers:{'Content-Type':'application/json'}, body});
      const data = await res.json();
      if (data.runId) {
        showSuccess('Flow triggered (' + data.runId.slice(0, 8) + '…)');
        navigate('runs');
      } else {
        showError(data.error || 'Trigger failed');
      }
    } catch(e) { showError('Failed to trigger flow', e.message); }
  });
}

function copyWebhookUrl(url) {
  navigator.clipboard.writeText(url).then(() => showSuccess('Webhook URL copied')).catch(() => showError('Copy failed'));
}

function copyRunLink(runId) {
  const url = location.origin + location.pathname + '#/runs/' + runId;
  navigator.clipboard.writeText(url).then(() => showSuccess('Run link copied!')).catch(() => showError('Copy failed'));
}

function copyStepLink(runId, stepKey) {
  const url = location.origin + location.pathname + '#/runs/' + runId + '/steps/' + encodeURIComponent(stepKey);
  navigator.clipboard.writeText(url).then(() => showSuccess('Step link copied!')).catch(() => showError('Copy failed'));
}

function copyPanelContent(btn) {
  const body = btn.closest('.step-detail').querySelector('.step-detail-body');
  const text = body ? body.textContent : '';
  navigator.clipboard.writeText(text).then(() => showSuccess('Copied!')).catch(() => showError('Copy failed'));
}

// ── Central toast / error feedback system ────────────────────────────
// kind: 'info' | 'success' | 'warning' | 'error'
function showToast(msg, kind, opts) {
  const region = $('toast-region') || document.body;
  // Cap stacked toasts at 5 to prevent runaway accumulation.
  const existing = region.querySelectorAll('.toast');
  if (existing.length >= 5) existing[0].remove();
  const k = ['info','success','warning','error'].includes(kind) ? kind : 'info';
  const t = document.createElement('div');
  t.className = 'toast toast-' + k;
  t.setAttribute('role', k === 'error' ? 'alert' : 'status');
  t.textContent = msg;
  region.appendChild(t);
  const dwell = (opts && opts.dwell) || (k === 'error' ? 6000 : 2400);
  setTimeout(() => { t.classList.add('toast-out'); setTimeout(() => t.remove(), 400); }, dwell);
  return t;
}

function showError(msg, detail) {
  const text = detail ? (msg + ' — ' + detail) : msg;
  return showToast(text, 'error');
}

function showSuccess(msg) { return showToast(msg, 'success'); }

// ── Skeleton state helpers ───────────────────────────────────────────
function skeletonRows(rows, cols) {
  const r = Math.max(1, rows | 0);
  const c = Math.max(1, cols | 0);
  let html = '<table class="recent-table" aria-hidden="true"><tbody>';
  for (let i = 0; i < r; i++) {
    html += '<tr>';
    for (let j = 0; j < c; j++) {
      html += '<td><span class="skeleton skeleton-line" style="width:' + (50 + ((i + j) * 13) % 40) + '%"></span></td>';
    }
    html += '</tr>';
  }
  return html + '</tbody></table>';
}

// Block placeholders (kept for any caller that renders a list of blocks rather than rows).
function skeletonCards(n) {
  let html = '<div class="skeleton-card" aria-hidden="true">';
  for (let i = 0; i < n; i++) {
    html += '<span class="skeleton skeleton-line" style="width:' + (60 + (i * 11) % 30) + '%;margin:8px 0"></span>';
  }
  return html + '</div>';
}

// ── Sparkline + heatmap visualisation helpers ────────────────────────
// `points` is a numeric array. Renders an SVG path (line + optional fill)
// sized to fit a given width/height with min/max normalised across values.
function sparklinePath(points, w, h, opts) {
  if (!points || points.length === 0) return '';
  const max = Math.max(1, ...points);
  const min = 0;
  const range = max - min || 1;
  const stepX = points.length > 1 ? w / (points.length - 1) : w;
  let d = '';
  let fill = '';
  for (let i = 0; i < points.length; i++) {
    const x = (i * stepX).toFixed(2);
    const y = (h - ((points[i] - min) / range) * h).toFixed(2);
    d += (i === 0 ? 'M' : 'L') + x + ',' + y + ' ';
  }
  // Build a closed area beneath the line for the fill underlay.
  fill = d + 'L' + w.toFixed(2) + ',' + h + ' L0,' + h + ' Z';
  const stroke = (opts && opts.color) || 'currentColor';
  return '<svg class="' + ((opts && opts.cls) || 'stat-card-spark') + '" viewBox="0 0 ' + w + ' ' + h + '" preserveAspectRatio="none" aria-hidden="true">'
    + '<path class="spark-fill" d="' + fill + '" fill="' + stroke + '"/>'
    + '<path d="' + d.trim() + '" stroke="' + stroke + '"/>'
    + '</svg>';
}

// Adapt server-side timeseries response to the existing { hour, success, failed, skipped, running, total }
// shape used by renderActivityHeatmap. Skipped maps to Cancelled per UI conventions.
function bucketsFromTimeseries(serverBuckets) {
  return (serverBuckets || []).map(b => ({
    hour: new Date(b.timestamp),
    end: new Date(new Date(b.timestamp).getTime() + 3600000),
    total: b.total || 0,
    success: b.succeeded || 0,
    failed: b.failed || 0,
    skipped: b.cancelled || 0,
    running: b.running || 0,
    p50: b.p50DurationMs,
    p95: b.p95DurationMs
  }));
}

// Group an array of runs into 24 hourly buckets ending now. Returns an
// array of { hour: Date, success, failed, skipped, running, total }.
// Kept as a fallback for environments that don't expose /api/runs/timeseries (default-impl returns []).
function bucketRunsByHour(runs, now) {
  now = now || new Date();
  const buckets = [];
  const HOUR_MS = 3600000;
  // Anchor the latest bucket at the current hour.
  const latestBucketStart = new Date(now.getFullYear(), now.getMonth(), now.getDate(), now.getHours());
  for (let i = 23; i >= 0; i--) {
    const start = new Date(latestBucketStart.getTime() - i * HOUR_MS);
    const end = new Date(start.getTime() + HOUR_MS);
    buckets.push({ hour: start, end, success: 0, failed: 0, skipped: 0, running: 0, total: 0 });
  }
  for (const r of (runs || [])) {
    const t = r.startedAt ? new Date(r.startedAt).getTime() : 0;
    if (!t) continue;
    const idx = buckets.findIndex(b => t >= b.hour.getTime() && t < b.end.getTime());
    if (idx < 0) continue;
    const b = buckets[idx];
    b.total++;
    const s = (r.status || '').toLowerCase();
    if (s === 'succeeded') b.success++;
    else if (s === 'failed') b.failed++;
    else if (s === 'skipped') b.skipped++;
    else if (s === 'running') b.running++;
  }
  return buckets;
}

// Render the 24h activity heatmap into #ov-heatmap and update the summary line.
function renderActivityHeatmap(buckets) {
  const el = $('ov-heatmap');
  if (!el) return;
  const max = Math.max(1, ...buckets.map(b => b.total));
  let html = '';
  for (const b of buckets) {
    const hour = b.hour.getHours();
    if (b.total === 0) {
      html += '<div class="ov-bar ov-bar-empty" title="' + hour + ':00 — no runs"></div>';
      continue;
    }
    const ratio = b.total / max;
    const heightPct = Math.max(8, Math.round(ratio * 100));
    const segs = ['success','failed','skipped','running'].map(k => {
      const n = b[k]; if (!n) return '';
      const pct = (n / b.total) * heightPct;
      return '<span class="ov-bar-segment ' + k + '" style="height:' + pct.toFixed(2) + '%"></span>';
    }).join('');
    const tip = hour + ':00 — ' + b.total + ' run' + (b.total !== 1 ? 's' : '')
      + (b.success ? ', ' + b.success + ' succeeded' : '')
      + (b.failed ? ', ' + b.failed + ' failed' : '')
      + (b.skipped ? ', ' + b.skipped + ' cancelled' : '')
      + (b.running ? ', ' + b.running + ' running' : '');
    html += '<div class="ov-bar" title="' + tip + '" aria-label="' + tip + '">' + segs + '</div>';
  }
  el.innerHTML = html;
  // Hour labels every 6 columns so the axis reads without a legend.
  const bars = el.children;
  for (let i = 0; i < bars.length; i += 6) {
    const b = buckets[i];
    if (!b) continue;
    const lbl = document.createElement('span');
    lbl.className = 'ov-bar-label';
    lbl.textContent = String(b.hour.getHours()).padStart(2, '0') + ':00';
    bars[i].appendChild(lbl);
  }
  // Summary footer.
  const total = buckets.reduce((a, b) => a + b.total, 0);
  const failed = buckets.reduce((a, b) => a + b.failed, 0);
  const summary = $('ov-heatmap-summary');
  if (summary) {
    summary.textContent = total === 0
      ? 'No runs'
      : total + ' runs · ' + failed + ' failed';
  }
}

// ── Filter chips (Runs page) ─────────────────────────────────────────
function renderFilterChips() {
  const container = $('runs-filter-chips');
  if (!container) return;
  const params = (Router.parse() || {}).params || {};
  const flow = params.flow || $('runs-filter-flow').value;
  const status = params.status || $('runs-filter-status').value;
  const q = params.q || $('runs-filter-search').value;
  const chips = [];
  if (flow) {
    const flowMeta = (allFlows || []).find(f => f.id === flow);
    chips.push({ key: 'flow', label: 'Flow: ' + (flowMeta ? flowMeta.name : flow.slice(0, 8) + '…') });
  }
  if (status) chips.push({ key: 'status', label: 'Status: ' + (status === 'Skipped' ? 'Blocked' : status) });
  if (q) chips.push({ key: 'q', label: 'Search: "' + (q.length > 24 ? q.slice(0, 23) + '…' : q) + '"' });
  if (q && params.deep === '1' && dashboardAccess.canOperate) chips.push({ key: 'deep', label: 'Incl. step output / errors' });
  if (chips.length === 0) { container.innerHTML = ''; return; }
  container.innerHTML = chips.map(c =>
    '<span class="filter-chip">' + esc(c.label)
    + '<button class="filter-chip-remove" type="button" onclick="removeRunsFilter(\'' + c.key + '\')" aria-label="Remove filter ' + esc(c.label) + '">×</button>'
    + '</span>'
  ).join('') + '<button class="filter-chip-clear-all" type="button" onclick="clearAllRunsFilters()">Clear all</button>';
}

function runStatusDisplayLabel(status) {
  if (status === 'Skipped') return 'Blocked';
  if (status === 'TimedOut') return 'Timed Out';
  return status;
}

// Reflects how the server applied the search term (see RunListRequest.DescribeSearch):
// a status name becomes the status filter, a synonym also explains itself, and a free-text
// search states the start-time window it was bounded to.
function applyRunsSearchResult(search) {
  runsWindowNotice = '';
  if (search && search.kind === 'status' && search.appliedStatus) {
    const statusEl = $('runs-filter-status');
    const searchEl = $('runs-filter-search');
    if (statusEl) statusEl.value = search.appliedStatus;
    if (searchEl) searchEl.value = '';
    runsAliasNotice = search.alias
      ? 'No run status named "' + search.alias + '" — showing ' + runStatusDisplayLabel(search.appliedStatus) + ' runs.'
      : '';
    Router.replaceParams({ status: search.appliedStatus, q: '' });
  } else if (search && search.kind === 'text' && search.from) {
    const fromMs = Date.parse(search.from);
    const days = Math.max(1, Math.round((Date.now() - fromMs) / 86400000));
    const scope = search.stepPayloads
      ? 'run id, flow, trigger, status, step output and errors'
      : 'run id, flow, trigger and status';
    runsWindowNotice = 'Searching ' + scope + ' of runs started since ' + formatTimestamp(search.from)
      + (search.windowDefaulted ? ' (last ' + days + ' day' + (days === 1 ? '' : 's') + ')' : '') + '.';
  }
  renderRunsSearchNotice();
}

function renderRunsSearchNotice() {
  const el = $('runs-search-notice');
  if (!el) return;
  el.textContent = [runsAliasNotice, runsWindowNotice].filter(Boolean).join(' ');
}

function removeRunsFilter(key) {
  if (key === 'flow') { $('runs-filter-flow').value = ''; }
  else if (key === 'status') { $('runs-filter-status').value = ''; }
  else if (key === 'q') { $('runs-filter-search').value = ''; }
  else if (key === 'deep' && $('runs-filter-deep')) { $('runs-filter-deep').checked = false; }
  onRunsFilterChange();
}

function clearAllRunsFilters() {
  $('runs-filter-flow').value = '';
  $('runs-filter-status').value = '';
  $('runs-filter-search').value = '';
  if ($('runs-filter-deep')) $('runs-filter-deep').checked = false;
  onRunsFilterChange();
}

function scrollToStep(stepKey) {
  const node = document.querySelector('.step-node[data-step-key="'+CSS.escape(stepKey)+'"]');
  if (!node) return;
  const card = node.querySelector('.step-card');
  if (card) card.classList.add('step-target');
  node.scrollIntoView({ behavior: 'smooth', block: 'center' });
  setTimeout(() => { if (card) card.classList.remove('step-target'); }, 4000);
}

async function resolveFlowManifest(run) {
  // A pinned run is drawn from the version it is executed from. That never changes, so one read per run is enough.
  if (run.pinned) {
    if (pinnedManifest && pinnedManifest.runId === run.id) return pinnedManifest.manifest;
    try {
      const own = await fetchJSON(BASE + '/runs/' + encodeURIComponent(run.id) + '/manifest');
      pinnedManifest = { runId: run.id, manifest: parseManifest(own.manifestJson) };
      return pinnedManifest.manifest;
    } catch { return null; } // not available on this host; the latest version would be the wrong graph
  }
  // Try allFlows cache first
  let flow = allFlows.find(f => f.name === run.flowName || f.id === run.flowId);
  if (flow) return parseManifest(flow.manifestJson);
  // Cache miss (e.g. navigated directly to run URL) — fetch on demand
  try {
    const flows = await fetchJSON(BASE + '/flows');
    flow = flows.find(f => f.name === run.flowName || f.id === run.flowId);
    if (flow) { allFlows = flows; return parseManifest(flow.manifestJson); }
  } catch {}
  return null;
}

async function switchRunView(view) {
  if (!['timeline','dag','gantt','events'].includes(view)) view = 'timeline';
  currentRunView = view;
  if (selectedRunId) setRunRoute(selectedRunId, selectedStepKey, view);
  const tabsEl = $('run-tabs');
  if (tabsEl) tabsEl.innerHTML = renderTabs(view);
  const bodyEl = $('run-tab-body');
  if (!bodyEl || !currentRun) return;
  // Lazy-fetch manifest the first time DAG or Gantt is opened.
  if ((view === 'dag' || view === 'gantt') && !currentRunManifest) {
    bodyEl.innerHTML = '<div class="loading-inline"><div class="spinner"></div><span>Loading graph…</span></div>';
    const run = currentRun;
    const manifest = await resolveFlowManifest(run);
    if (currentRun !== run || currentRunView !== view) return; // another run or tab meanwhile, or the run was refreshed
    currentRunManifest = manifest;
  }
  bodyEl.innerHTML = renderActiveTab(currentRun, currentRunManifest, view);
  if (view === 'timeline' && selectedStepKey) scrollToStep(selectedStepKey);
  if (view === 'events') openEventsDrawer(selectedRunId);
  else closeEventsDrawer();
}

function renderTabs(activeView) {
  const tabs = [
    { key:'timeline', label:'Steps' },
    { key:'dag',      label:'Graph' },
    { key:'gantt',    label:'Timing' },
    { key:'events',   label:'Events' }
  ];
  return tabs.map(t => {
    const on = activeView === t.key;
    return '<button type="button" role="tab" aria-selected="'+(on?'true':'false')+'" tabindex="'+(on?'0':'-1')+'" class="tab'+(on?' active':'')+'" onclick="switchRunView(\''+t.key+'\')">'+t.label+'</button>';
  }).join('');
}

function renderActiveTab(run, manifest, view) {
  const steps = run.steps || [];
  switch (view) {
    case 'dag':
      return '<div class="run-dag-wrap">'
        +(!manifest && run.pinned
          ? '<div class="empty-msg">The version of the flow that this run is pinned to is not available on the dashboard host, so its graph cannot be drawn.</div>'
          : renderRunDAG(steps, manifest, selectedStepKey))
        +renderStepInspector(findStep(steps, selectedStepKey))
        +'</div>';
    case 'gantt':
      return '<div class="gantt-wrap">'
        +renderGantt(steps, manifest, selectedStepKey)
        +renderStepInspector(findStep(steps, selectedStepKey))
        +'</div>';
    case 'events':
      return '<div class="run-tab-pad">'
        +(steps.length===0?'<div class="empty-msg">No steps recorded yet.</div>':renderTimeline(steps, run.id, run.signalAuthorization))
        +'</div>';
    case 'timeline':
    default: {
      // Steps first; the trigger payload is reference material and sits collapsed below them.
      const triggerPanels = renderRunTriggerPanels(run);
      return '<div class="run-tab-pad">'
        +(steps.length===0?'<div class="empty-msg">No steps recorded yet.</div>':renderTimeline(steps, run.id, run.signalAuthorization))
        +(triggerPanels ? '<div class="section-label" style="margin-top:16px">Trigger</div>' + triggerPanels : '')
        +'</div>';
    }
  }
}

function findStep(steps, key) {
  if (!key || !steps) return null;
  return steps.find(s => s.stepKey === key) || null;
}

function isTerminalStatus(s) { return s === 'Succeeded' || s === 'Failed' || s === 'Cancelled'; }

// Header: one row with the flow name, status and every action; one row of facts (mono for
// ids and times); a progress bar while running; then — for failed runs — the failing steps
// and their error line, so the cause is visible without opening anything.
function renderRunHeader(run, steps) {
  const total = steps.length;
  const completed = steps.filter(s => isTerminalStatus(s.status) || s.status === 'Skipped').length;
  const pct = total ? Math.round((completed / total) * 100) : 0;
  const isRunning = run.status === 'Running';
  const failedSteps = steps.filter(s => s.status === 'Failed');
  const failedCount = failedSteps.length;
  const runId = escJsAttr(run.id);
  const actions = []
    .concat(isRunning ? ['<button class="btn-action danger" onclick="cancelRun(\''+runId+'\', event)">'+ICON_X+'Cancel</button>'] : [])
    .concat(failedCount > 0 ? ['<button class="btn-action" onclick="retryAllFailed(\''+runId+'\', event)">'+ICON_RETRY+'Retry failed ('+failedCount+')</button>'] : [])
    .concat(isRunning && run.pinned && run.manifestHash ? ['<button class="btn-action" onclick="unpinRun(\''+runId+'\',\''+escJsAttr(run.manifestHash)+'\', event)" title="Let this run follow the latest version of its flow">Unpin</button>'] : [])
    .concat(['<button class="btn-action'+(isRunning ? '' : ' primary')+'" onclick="rerunAll(\''+runId+'\', event)">'+ICON_PLAY+'Re-run</button>'])
    .concat(['<button class="icon-only" onclick="copyRunLink(\''+runId+'\')" title="Copy link to this run" aria-label="Copy link to this run">'+ICON_LINK+'</button>']);
  const progress = isRunning && total > 0
    ? '<div class="run-progress"><span class="live-dot">Running</span><div class="progress-bar" role="progressbar" aria-valuemin="0" aria-valuemax="'+total+'" aria-valuenow="'+completed+'"><div class="progress-fill" style="width:'+pct+'%"></div></div>'
      +'<span class="progress-label">'+completed+' / '+total+' steps</span></div>'
    : '';
  const failures = failedCount > 0
    ? '<div class="run-failures" role="alert">'
      + failedSteps.slice(0, 5).map(s =>
          '<div class="run-failure"><button type="button" class="run-failure-key" onclick="selectStep(\''+escJsAttr(s.stepKey)+'\')">'+esc(s.stepKey)+'</button>'
          +'<div class="run-failure-msg">'+(s.errorMessage ? esc(firstLine(s.errorMessage)) : 'Failed without an error message.')+'</div></div>'
        ).join('')
      + (failedCount > 5 ? '<div class="run-failure-msg">and '+(failedCount-5)+' more</div>' : '')
      + '</div>'
    : '';
  return '<div class="detail-header">'
    +'<div class="run-head-row">'
    +  '<div class="run-head-title"><button type="button" class="back-btn" onclick="backToRunsList()" aria-label="Back to runs list">'+ICON_BACK+'Runs</button>'
    +  '<span class="crumb-sep" aria-hidden="true">/</span><h2>'+esc(run.flowName||'Run')+'</h2>'+statusBadge(run.status)+'</div>'
    +  '<div class="run-header-actions">'+actions.join('')+'</div>'
    +'</div>'
    +'<dl class="run-meta">'
    +  '<div><dt>Run</dt><dd class="detail-runid">'+esc(run.id)+'</dd></div>'
    +  '<div><dt>Trigger</dt><dd>'+esc(run.triggerKey||'—')+'</dd></div>'
    +  '<div><dt>Started</dt><dd>'+esc(fmtDate(run.startedAt))+'</dd></div>'
    +  '<div><dt>Duration</dt><dd>'+esc(duration(run.startedAt,run.completedAt)||'—')+'</dd></div>'
    +  (run.pinned ? '<div><dt>Version</dt><dd>'+esc(run.flowVersion||'—')+' <span class="chip" title="This run finishes on the steps it started with, whatever is deployed meanwhile">pinned</span></dd></div>' : '')
    +  (run.sourceRunId ? '<div><dt>Re-run of</dt><dd><a href="#/runs/'+encodeURIComponent(run.sourceRunId)+'">'+esc(String(run.sourceRunId).substring(0,8))+'</a></dd></div>' : '')
    +  '<div id="lineage-derived"></div>'
    +'</dl>'
    +progress
    +'</div>'
    +renderBlockedSteps(isRunning ? run.blocked : null)
    +failures;
}

// What a parked step of a pinned run waits for: { stepKey, reason, detail, since, reported }. The detail of a missing version
// is its hash, which only operators get.
function blockedReasonText(b) {
  if (b.reason === 'MissingHandler') return 'No step handler for type "' + (b.detail || '?') + '" is deployed.';
  if (b.reason === 'IntegrityMismatch') return 'The stored version of the flow is damaged; the step is not executed.' + (b.detail ? ' ' + b.detail : '');
  return 'The version of the flow this run is pinned to is not available.' + (b.detail ? ' ' + b.detail : '');
}

function renderBlockedSteps(blocked) {
  if (!blocked || blocked.length === 0) return '';
  return '<div class="run-failures run-blocked" role="status">'
    + '<div class="run-blocked-title">'+(blocked.length === 1 ? 'A step' : blocked.length+' steps')+' of this pinned run cannot run in the current deployment. '
    // Until it is reported this is most likely a deploy that is still going on. An unpin cannot be undone.
    + 'The run goes on by itself once what is missing is deployed' + (blocked.some(b => b.reported) ? '; otherwise unpin or cancel it.' : '.') + '</div>'
    + blocked.slice(0, 5).map(b =>
        '<div class="run-failure"><span class="run-failure-key">'+esc(b.stepKey)+'</span>'
        +'<div class="run-failure-msg">'+esc(blockedReasonText(b))+' Waiting since '+esc(fmtDate(b.since))+'.</div></div>'
      ).join('')
    + (blocked.length > 5 ? '<div class="run-failure-msg">and '+(blocked.length-5)+' more</div>' : '')
    + '</div>';
}

function renderStepInspector(step) {
  if (!step) return '<div class="step-inspector-empty">Select a step to see its input, output and error.</div>';
  const attemptCount = getStepAttemptCount(step);
  const timing = step.status === 'Skipped' || step.status === 'Pending'
    ? ''
    : '<div class="step-timing"><span>Started '+esc(fmt(step.startedAt))+'</span><span>Ended '+esc(fmt(step.completedAt))+'</span><span>'+esc(duration(step.startedAt,step.completedAt))+'</span></div>';
  return '<div class="step-inspector">'
    +'<div class="step-card-header"><div class="step-title"><span class="step-key">'+esc(step.stepKey)+'</span>'
    +(step.status!=='Skipped'?'<span class="step-type">'+esc(step.stepType||'')+'</span>':'')+'</div>'
    +'<div class="step-meta"><span class="step-badge '+esc(step.status)+'">'+esc(stepStatusLabel(step.status))+'</span>'
    +(attemptCount>1?'<span class="step-attempts">×'+attemptCount+' attempts</span>':'')
    +'</div></div>'
    +timing
    +renderStepDebugPanels(step, true)
    +'</div>';
}

function selectStep(stepKey) {
  selectedStepKey = stepKey || null;
  if (selectedRunId) setRunRoute(selectedRunId, selectedStepKey, currentRunView);
  if (currentRun) {
    const bodyEl = $('run-tab-body');
    if (bodyEl) bodyEl.innerHTML = renderActiveTab(currentRun, currentRunManifest, currentRunView);
    if (currentRunView === 'timeline' && selectedStepKey) scrollToStep(selectedStepKey);
  }
}

async function cancelRun(runId, ev) {
  if (!confirm('Cancel run "'+runId+'"?')) return;
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/runs/'+runId+'/cancel', { method:'POST' });
      const data = await res.json();
      if (!res.ok || data.accepted === false) {
        showError(data.message || data.error || 'Cancel request rejected');
      } else {
        showSuccess('Cancel requested');
      }
      await selectRun(runId, true, selectedStepKey, currentRunView);
    } catch(e) { showError('Failed to cancel run', e.message); }
  });
}

async function unpinRun(runId, manifestHash, ev) {
  if (!confirm('Unpin run "'+runId+'"?\n\nFrom now on it follows the latest version of its flow. Steps and loops that version no longer has are skipped, '
    + 'and steps it has added may run. This cannot be undone.')) return;
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/runs/'+encodeURIComponent(runId)+'/unpin', {
        method: 'POST',
        headers: {'Content-Type':'application/json'},
        body: JSON.stringify({ expectedManifestHash: manifestHash })
      });
      const data = await res.json();
      if (res.ok) showSuccess('Run unpinned');
      else showError(data.error || 'Unpin failed');
      await selectRun(runId, true, selectedStepKey, currentRunView);
    } catch(e) { showError('Failed to unpin run', e.message); }
  });
}

async function retryAllFailed(runId, ev) {
  if (!currentRun) return;
  const failed = (currentRun.steps || []).filter(s => s.status === 'Failed');
  if (failed.length === 0) { showToast('No failed steps to retry', 'warning'); return; }
  if (!confirm('Retry '+failed.length+' failed step'+(failed.length!==1?'s':'')+'?')) return;
  await withBusy(ev && ev.currentTarget, async () => {
    let okCount = 0;
    for (const s of failed) {
      try {
        const res = await fetch(BASE+'/runs/'+runId+'/steps/'+encodeURIComponent(s.stepKey)+'/retry', { method:'POST' });
        if (res.ok) okCount++;
      } catch(e) { console.error('Retry failed for', s.stepKey, e); }
    }
    if (okCount > 0) showSuccess('Retried ' + okCount + ' step' + (okCount !== 1 ? 's' : ''));
    else showError('Retry failed for all steps');
    await selectRun(runId, true, selectedStepKey, currentRunView);
  });
}

async function rerunAll(runId, ev) {
  if (!confirm('Re-run this flow with the original trigger payload?')) return;
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/runs/'+runId+'/rerun', { method:'POST' });
      const data = await res.json();
      if (!res.ok || !data.runId) { showError(data.error || 'Re-run failed'); return; }
      showSuccess('Re-run started');
      await selectRun(data.runId, false, null, 'timeline');
    } catch(e) { showError('Failed to re-run', e.message); }
  });
}

function openEventsDrawer(runId) {
  if (!runId) return;
  eventsDrawerOpen = true;
  let drawer = $('events-drawer');
  if (!drawer) {
    drawer = document.createElement('div');
    drawer.id = 'events-drawer';
    drawer.className = 'events-drawer';
    document.body.appendChild(drawer);
  }
  drawer.innerHTML =
    '<div class="events-drawer-header">'
    +'<span class="events-drawer-title">Events'+(selectedStepKey?'<span class="mono">'+esc(selectedStepKey)+'</span>':'')+'</span>'
    +'<button type="button" class="events-drawer-close" onclick="switchRunView(\'timeline\')" aria-label="Close events">'+ICON_X+'</button>'
    +'</div>'
    +'<div class="events-drawer-body" id="events-drawer-body">Loading events\u2026</div>';
  drawer.classList.add('open');
  loadEventsIntoDrawer(runId);
}

function closeEventsDrawer() {
  eventsDrawerOpen = false;
  const drawer = $('events-drawer');
  if (drawer) drawer.classList.remove('open');
}

async function loadEventsIntoDrawer(runId) {
  const body = $('events-drawer-body');
  if (!body) return;
  try {
    const events = await fetchJSON(BASE+'/runs/'+encodeURIComponent(runId)+'/events?take=500');
    if (!events || events.length === 0) {
      body.innerHTML = '<div class="step-inspector-empty">No timeline for this run yet.</div>';
      return;
    }
    const filtered = selectedStepKey ? events.filter(e => e.stepKey === selectedStepKey) : events;
    if (filtered.length === 0) {
      body.innerHTML = '<div class="step-inspector-empty">No events for step '+esc(selectedStepKey||'')+'.</div>';
      return;
    }
    const groups = {};
    for (const e of filtered) {
      const k = e.stepKey || '(run)';
      (groups[k] = groups[k] || []).push(e);
    }
    let html = '';
    for (const k of Object.keys(groups)) {
      html += '<div class="event-group"><div class="event-group-title">'+esc(k)+'</div>';
      for (const e of groups[k]) {
        html += '<div class="event-item">'
          +'<span class="event-time">'+fmt(e.timestamp)+'</span>'
          +'<span class="event-kind">'+esc(e.type||'event')+'</span>'
          +'<span class="event-detail">'+esc(e.message||'')+'</span>'
          +'</div>';
      }
      html += '</div>';
    }
    body.innerHTML = html;
  } catch(err) {
    body.innerHTML = '<div class="step-inspector-empty">Failed to load events: '+esc(err.message||'unknown')+'</div>';
  }
}

function renderGantt(steps, manifest, selectedKey) {
  if (!steps || steps.length === 0) return '<div class="gantt-empty">No steps to chart.</div>';
  const executed = steps.filter(s => s.startedAt);
  if (executed.length === 0) return '<div class="gantt-empty">No step has started yet.</div>';
  const t0 = Math.min(...executed.map(s => new Date(s.startedAt).getTime()));
  const now = Date.now();
  const t1 = Math.max(...executed.map(s => s.completedAt ? new Date(s.completedAt).getTime() : now), t0 + 1);
  const span = Math.max(t1 - t0, 1);

  // Order by manifest level when available, else by startedAt
  let ordered = steps.slice();
  if (manifest && manifest.steps) {
    const mSteps = manifest.steps;
    const levels = {};
    function getLevel(key) {
      if (levels[key] !== undefined) return levels[key];
      const step = mSteps[key];
      if (!step || !step.runAfter || Object.keys(step.runAfter).length === 0) return (levels[key] = 0);
      let max = 0;
      for (const dep of Object.keys(step.runAfter)) if (mSteps[dep]) max = Math.max(max, getLevel(dep) + 1);
      return (levels[key] = max);
    }
    Object.keys(mSteps).forEach(k => getLevel(k));
    ordered.sort((a, b) => (levels[a.stepKey] ?? 99) - (levels[b.stepKey] ?? 99) || new Date(a.startedAt||0) - new Date(b.startedAt||0));
  } else {
    ordered.sort((a, b) => new Date(a.startedAt||0) - new Date(b.startedAt||0));
  }

  const rowH = 26, pad = 6, gutterW = 200, chartW = 640, axisH = 28, bottomPad = 12;
  const svgW = gutterW + chartW + 24;
  const svgH = axisH + ordered.length * (rowH + pad) + bottomPad;

  // Bar colours are CSS classes (.gantt-bar.s-*) backed by --fo-* tokens.
  const GANTT_STATUS = ['Succeeded','Failed','Running','Skipped','Pending'];

  let svg = '<div class="gantt-svg"><svg width="'+svgW+'" height="'+svgH+'" xmlns="http://www.w3.org/2000/svg">';
  svg += '<defs><pattern id="gantt-running-hatch" width="6" height="6" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><rect class="gantt-hatch-bg" width="6" height="6"/><line class="gantt-hatch-line" x1="0" y1="0" x2="0" y2="6"/></pattern></defs>';

  // Axis ticks
  for (let i = 0; i <= 5; i++) {
    const x = gutterW + (i / 5) * chartW;
    const secs = ((span / 5) * i) / 1000;
    svg += '<g class="gantt-axis">'
      +'<line x1="'+x+'" y1="'+axisH+'" x2="'+x+'" y2="'+svgH+'" stroke-dasharray="2 3"/>'
      +'<text class="gantt-axis-tick" x="'+x+'" y="'+(axisH-8)+'" text-anchor="middle">+'+secs.toFixed(secs<10?1:0)+'s</text>'
      +'</g>';
  }

  ordered.forEach((s, idx) => {
    const y = axisH + idx * (rowH + pad);
    const started = s.startedAt ? new Date(s.startedAt).getTime() : t0;
    const ended   = s.completedAt ? new Date(s.completedAt).getTime() : (s.status === 'Running' ? now : started);
    let x = gutterW + ((started - t0) / span) * chartW;
    let w = Math.max(((ended - started) / span) * chartW, 2);
    const st = GANTT_STATUS.includes(s.status) ? s.status : 'Pending';
    if (st === 'Pending' || st === 'Skipped') { x = gutterW; w = Math.max(chartW * 0.02, 6); }
    const selected = s.stepKey === selectedKey;
    const safeKey = escJsAttr(s.stepKey);
    svg += '<g onclick="selectStep(\''+safeKey+'\')" style="cursor:pointer">'
      +'<text class="gantt-gutter-label" x="10" y="'+(y+rowH*0.65)+'">'+esc(s.stepKey)+'</text>'
      +'<rect class="gantt-bar s-'+st+(selected?' gantt-bar-selected':'')+'" x="'+x+'" y="'+y+'" width="'+w+'" height="'+rowH+'"'
      +' rx="3">'
      +'<title>'+esc(s.stepKey)+' \u2014 '+esc(stepStatusLabel(s.status))+' \u00b7 '+duration(s.startedAt, s.completedAt)+'</title>'
      +'</rect>'
      +'<text class="gantt-duration" x="'+(x+w+6)+'" y="'+(y+rowH*0.65)+'">'+duration(s.startedAt, s.completedAt)+'</text>'
      +'</g>';
  });

  svg += '</svg></div>';
  return svg;
}

function toggleWebhookSecret(cellId, btn) {
  const cell = document.getElementById(cellId);
  if (!cell || !btn) return;
  const secret = cell.getAttribute('data-secret');
  if (cell.dataset.visible === 'true') {
    cell.textContent = '\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022';
    cell.dataset.visible = 'false';
    btn.textContent = 'Show';
  } else {
    cell.textContent = secret;
    cell.dataset.visible = 'true';
    btn.textContent = 'Hide';
  }
}

// Runs
function renderRunDetailEmpty() {
  $('runs-detail').innerHTML = '<div class="detail-empty">Select a run to see its steps.</div>';
}

function showRunsListView() {
  runsView = 'list';
  $('runs-list-panel').classList.remove('hide');
  $('runs-detail-panel').classList.remove('show');
}

function showRunsDetailView() {
  runsView = 'detail';
  $('runs-list-panel').classList.add('hide');
  $('runs-detail-panel').classList.add('show');
}

async function backToRunsList() {
  selectedRunId = null;
  selectedStepKey = null;
  currentRun = null;
  currentRunManifest = null;
  closeEventsDrawer();
  history.replaceState(null, '', '#/runs');
  showRunsListView();
  if (allRuns.length === 0) await loadRuns();
  else renderRuns();
}

function isRunsAutoRefreshBlocked() {
  const list = $('runs-list');
  return (list && list.scrollTop > 24);
}

function onRunsFilterChange() {
  runsPage = 1;
  selectedRunId = null;
  selectedStepKey = null;
  // Persist filter state into the URL so refresh + back/forward retain it.
  const flow = $('runs-filter-flow').value;
  const status = $('runs-filter-status').value;
  const q = $('runs-filter-search').value.trim();
  const deep = $('runs-filter-deep') && $('runs-filter-deep').checked ? '1' : '';
  runsAliasNotice = '';
  Router.replaceParams({ flow, status, q, deep, page: '1' });
  renderRunDetailEmpty();
  loadRuns();
}

function onRunsSearchInput() {
  if (runsSearchDebounceTimer) {
    clearTimeout(runsSearchDebounceTimer);
  }

  runsSearchDebounceTimer = setTimeout(() => {
    onRunsFilterChange();
  }, 300);
}

function onRunsSearchKeydown(event) {
  if (event.key !== 'Enter') return;
  if (runsSearchDebounceTimer) {
    clearTimeout(runsSearchDebounceTimer);
  }
  onRunsFilterChange();
}

async function changeRunsPage(delta) {
  const maxPage = Math.max(1, Math.ceil(runsTotal / runsPageSize));
  const nextPage = runsPage + delta;
  if (nextPage < 1 || nextPage > maxPage) return;

  runsPage = nextPage;
  Router.replaceParams({ page: String(runsPage) });
  await loadRuns();
}

async function gotoRunsPage(page) {
  const maxPage = Math.max(1, Math.ceil(runsTotal / runsPageSize));
  const target = Math.min(maxPage, Math.max(1, parseInt(page, 10) || 1));
  if (target === runsPage) return;
  runsPage = target;
  Router.replaceParams({ page: String(runsPage) });
  await loadRuns();
}

async function changeRunsPageSize(size) {
  const next = parseInt(size, 10);
  if (!runsPageSizeAllowed.includes(next) || next === runsPageSize) return;
  // Anchor on the first item of the current page so the user keeps the row they were looking at.
  const firstItemIdx = (runsPage - 1) * runsPageSize;
  runsPageSize = next;
  try { localStorage.setItem(runsPageSizeStorageKey, String(next)); } catch {}
  runsPage = Math.max(1, Math.floor(firstItemIdx / runsPageSize) + 1);
  Router.replaceParams({ size: String(runsPageSize), page: String(runsPage) });
  await loadRuns();
}

function onJumpToRunsPage(event) {
  if (event.key !== 'Enter') return;
  event.preventDefault();
  gotoRunsPage(event.target.value);
}

function buildPageNumbers(current, max) {
  // Numbered window with first/last anchors and ellipses. Always shows ≤ 7 entries.
  // Examples: 1 . 4 [5] 6 . 50    or    [1] 2 3 4 5 . 50    or    1 . 46 47 48 49 [50]
  if (max <= 7) {
    return Array.from({ length: max }, (_, i) => i + 1);
  }
  const pages = [1];
  if (current > 4) pages.push('...');
  const start = Math.max(2, current - 1);
  const end = Math.min(max - 1, current + 1);
  for (let i = start; i <= end; i++) pages.push(i);
  if (current < max - 3) pages.push('...');
  pages.push(max);
  return pages;
}

function renderRunsPagination() {
  const maxPage = Math.max(1, Math.ceil(runsTotal / runsPageSize));
  const hasRuns = runsTotal > 0;
  const start = hasRuns ? ((runsPage - 1) * runsPageSize) + 1 : 0;
  const end = hasRuns ? Math.min(runsPage * runsPageSize, runsTotal) : 0;

  const sizeOpts = runsPageSizeAllowed
    .map(n => '<option value="'+n+'"'+(n===runsPageSize?' selected':'')+'>'+n+'</option>')
    .join('');

  const pages = buildPageNumbers(runsPage, maxPage);
  const numberedHtml = pages.map(p => {
    if (p === '...') return '<span class="page-ellipsis" aria-hidden="true">…</span>';
    const active = p === runsPage ? ' page-num-active' : '';
    const aria = p === runsPage ? ' aria-current="page"' : '';
    return '<button class="page-num'+active+'" onclick="gotoRunsPage('+p+')"'+aria+'>'+p+'</button>';
  }).join('');

  // Without an exact total the last page is unknown, so jumping makes no sense.
  const showJump = runsTotalExact && maxPage >= 8;
  const jumpHtml = showJump
    ? '<span class="runs-page-jump"><label class="runs-page-jump-label" for="runs-page-jump-input">Go to</label>'
      + '<input id="runs-page-jump-input" class="runs-page-jump-input" type="number" inputmode="numeric" min="1" max="'+maxPage+'" placeholder="'+runsPage+'" onkeydown="onJumpToRunsPage(event)" aria-label="Jump to page (1 to '+maxPage+')"></span>'
    : '';

  $('runs-pagination').innerHTML =
    '<div class="runs-page-left">'
    + '<div class="runs-page-info">'+(!hasRuns ? 'No runs'
        : runsTotalExact ? ('Showing <b>'+start+'</b>–<b>'+end+'</b> of <b>'+(runsCountCap ? esc(runsCountCap.toLocaleString())+'+' : runsTotal)+'</b>')
        : ('Showing <b>'+start+'</b>–<b>'+(start + allRuns.length - 1)+'</b>'+(runsHasMore ? ' · more results' : '')))+'</div>'
    + '<label class="runs-page-size"><span>Rows</span>'
    +   '<select class="filter-select runs-page-size-select" onchange="changeRunsPageSize(this.value)" aria-label="Rows per page">'+sizeOpts+'</select>'
    + '</label>'
    + '</div>'
    + '<nav class="runs-page-controls" aria-label="Pagination" role="navigation" onkeydown="onPaginationKeydown(event)">'
    +   '<button class="btn-page" onclick="changeRunsPage(-1)" aria-label="Previous page"'+(runsPage<=1?' disabled':'')+'>'
    +     '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="15 18 9 12 15 6"/></svg>'
    +     '<span>Prev</span>'
    +   '</button>'
    +   '<div class="page-num-list" role="group" aria-label="Page numbers">'+numberedHtml+'</div>'
    +   '<button class="btn-page" onclick="changeRunsPage(1)" aria-label="Next page"'+(runsPage>=maxPage || !hasRuns?' disabled':'')+'>'
    +     '<span>Next</span>'
    +     '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="9 18 15 12 9 6"/></svg>'
    +   '</button>'
    +   jumpHtml
    + '</nav>';
}

function onPaginationKeydown(event) {
  // Don't hijack arrow keys while typing in the jump-to-page input.
  const t = event.target;
  if (t && (t.tagName === 'INPUT' || t.tagName === 'SELECT' || t.tagName === 'TEXTAREA')) return;
  if (event.key === 'ArrowLeft') { event.preventDefault(); changeRunsPage(-1); }
  else if (event.key === 'ArrowRight') { event.preventDefault(); changeRunsPage(1); }
  else if (event.key === 'Home') { event.preventDefault(); gotoRunsPage(1); }
  else if (event.key === 'End') { event.preventDefault(); gotoRunsPage(Math.ceil(runsTotal / runsPageSize)); }
}

function renderRuns(preserveScroll) {
  const runsListEl = $('runs-list');
  const listScrollTop = preserveScroll ? runsListEl.scrollTop : 0;

  runsListEl.innerHTML = allRuns.length === 0
    ? '<div class="empty-msg">No runs match these filters.</div>'
    : '<table class="runs-table"><thead><tr>'
      +'<th>Status</th><th>Flow</th><th>Run</th><th class="col-optional-sm">Trigger</th><th>Started</th><th class="num">Duration</th><th style="width:84px"><span class="visually-hidden">Actions</span></th>'
      +'</tr></thead><tbody>'
      + allRuns.map(r => {
        const active = r.id === selectedRunId ? 'run-row-active' : '';
        const trigger = r.triggerKey ? esc(r.triggerKey) : '—';
        const dur = duration(r.startedAt, r.completedAt);
        const isRunning = r.status === 'Running';
        const hasFailed = r.status === 'Failed';
        const rid = escJsAttr(r.id);
        const actions = '<div class="run-actions">'
          + (isRunning ? '<button class="run-action-btn danger" title="Cancel run" aria-label="Cancel run" onclick="event.stopPropagation();cancelRun(\''+rid+'\', event)">'+ICON_X+'</button>' : '')
          + (hasFailed ? '<button class="run-action-btn" title="Re-run" aria-label="Re-run" onclick="event.stopPropagation();rerunAll(\''+rid+'\', event)">'+ICON_RETRY+'</button>' : '')
          + '<button class="run-action-btn" title="Copy link" aria-label="Copy run link" onclick="event.stopPropagation();copyRunLink(\''+rid+'\')">'+ICON_LINK+'</button>'
          + '</div>';
        return '<tr class="'+active+'" tabindex="0" onclick="selectRun(\''+rid+'\')" onkeydown="if(event.key===\'Enter\'&&event.target===this){selectRun(\''+rid+'\')}">'
          +'<td>'+statusBadge(r.status)+'</td>'
          +'<td class="cell-strong">'+esc(r.flowName||'Unknown')+'</td>'
          +'<td class="run-id-cell" title="'+esc(r.id)+'">'+esc(String(r.id).slice(0,8))+'</td>'
          +'<td class="run-trigger-cell col-optional-sm" title="'+esc(r.triggerKey||'')+'">'+trigger+'</td>'
          +'<td class="cell-mono" title="'+esc(relativeTime(r.startedAt))+'">'+esc(fmtDate(r.startedAt))+'</td>'
          +'<td class="run-duration-cell">'+esc(dur||'—')+'</td>'
          +'<td style="text-align:right">'+actions+'</td>'
          +'</tr>';
      }).join('')
      +'</tbody></table>';

  if (preserveScroll) {
    runsListEl.scrollTop = listScrollTop;
  }

  renderFilterChips();
  renderRunsPagination();
}

async function loadRuns(preserveScroll) {
  const listEl = $('runs-list');
  if (listEl) {
    listEl.setAttribute('aria-busy', 'true');
    // Loading bar for user-initiated loads (search / filter / pagination). Silent
    // auto-refresh passes preserveScroll=true, so its 5 s tick never flashes the bar.
    if (!preserveScroll) listEl.classList.add('is-loading');
  }
  // Render skeleton on first paint (empty list and not preserving scroll position).
  if (listEl && !preserveScroll && !listEl.innerHTML.trim()) {
    listEl.innerHTML = '<table class="runs-table" aria-hidden="true"><thead><tr><th>Status</th><th>Flow</th><th>Run</th><th>Trigger</th><th>Started</th><th>Duration</th></tr></thead><tbody>'
      + Array.from({ length: 8 }).map(() =>
        '<tr><td><span class="skeleton skeleton-line" style="width:60px;height:14px"></span></td>'
        + '<td><span class="skeleton skeleton-line" style="width:120px"></span></td>'
        + '<td><span class="skeleton skeleton-line" style="width:80px"></span></td>'
        + '<td><span class="skeleton skeleton-line" style="width:80px"></span></td>'
        + '<td><span class="skeleton skeleton-line" style="width:100px"></span></td>'
        + '<td><span class="skeleton skeleton-line" style="width:50px"></span></td></tr>'
      ).join('') + '</tbody></table>';
  }
  const signal = newPageController().signal;
  try {
    const flowFilter = $('runs-filter-flow').value;
    const statusFilter = $('runs-filter-status').value;
    const searchFilter = $('runs-filter-search').value.trim();
    const skip = (runsPage - 1) * runsPageSize;
    const deepEl = $('runs-filter-deep');
    const cursorSig = [flowFilter, statusFilter, searchFilter, deepEl && deepEl.checked ? '1' : '', runsPageSize].join('\u0001');
    if (cursorSig !== runsCursorSig) { runsCursors = {}; runsCursorSig = cursorSig; }
    // Keyset when we came here with Next from the previous page (an index seek, and the page does not
    // shift as new runs start); skip otherwise (page 1, a jump, a reload).
    const cursor = runsPage > 1 ? runsCursors[runsPage] : null;
    let url = BASE+'/runs?includeTotal=true&take='+runsPageSize+(cursor ? '&after='+encodeURIComponent(cursor) : '&skip='+skip);
    if (flowFilter) url += '&flowId='+encodeURIComponent(flowFilter);
    if (statusFilter) url += '&status='+encodeURIComponent(statusFilter);
    if (searchFilter) url += '&search='+encodeURIComponent(searchFilter);
    if (searchFilter && deepEl && deepEl.checked) url += '&deep=1';

    const page = await fetchJSON(url, { signal });
    allRuns = Array.isArray(page.items) ? page.items : [];
    runsTotalExact = typeof page.total === 'number';
    runsHasMore = !!page.hasMore;
    runsCountCap = runsTotalExact && page.totalCapped ? page.total : 0;
    if (typeof page.nextCursor === 'string' && page.nextCursor) runsCursors[runsPage + 1] = page.nextCursor;
    // Without an exact total (a search, or a count that stopped at the cap), a lower bound one past
    // this page keeps the Next button and the page math working.
    runsTotal = runsTotalExact && !runsCountCap
      ? page.total
      : Math.max(runsCountCap, skip + allRuns.length + (runsHasMore ? 1 : 0));
    applyRunsSearchResult(page.search);

    const maxPage = Math.max(1, Math.ceil(runsTotal / runsPageSize));
    if (runsTotal > 0 && runsPage > maxPage) {
      runsPage = maxPage;
      Router.replaceParams({ page: String(runsPage) });
      await loadRuns(preserveScroll);
      return;
    }

    renderRuns(preserveScroll);
    if (listEl) { listEl.setAttribute('aria-busy', 'false'); listEl.classList.remove('is-loading'); }
  } catch(e) {
    if (isAbortError(e)) return;
    console.error('Runs load error', e);
    if (listEl) {
      listEl.setAttribute('aria-busy', 'false');
      listEl.classList.remove('is-loading');
      if (!preserveScroll) {
        listEl.innerHTML = '<div class="empty-msg empty-msg--error">Failed to load runs. <button class="btn-retry" onclick="loadRuns()">Retry</button></div>';
        showError('Failed to load runs', e.message);
      }
    }
  }
}

async function selectRun(id, preserveScroll, targetStepKey, view) {
  selectedRunId = id;
  selectedStepKey = targetStepKey || null;
  if (view && ['timeline','dag','gantt','events'].includes(view)) currentRunView = view;
  setRunRoute(id, selectedStepKey, currentRunView);

  showRunsDetailView();
  const detailEl = $('runs-detail');
  const detailScrollTop = preserveScroll && detailEl ? detailEl.scrollTop : 0;
  // Show immediate loading skeleton so the user sees feedback right away.
  if (!preserveScroll && detailEl) {
    detailEl.innerHTML = '<div class="loading-inline" aria-live="polite" aria-busy="true"><div class="spinner"></div><span>Loading run…</span></div>';
  }
  // Cancel any in-flight detail fetch — fixes race when user clicks a different run mid-load.
  const signal = newRunDetailController().signal;
  try {
    const run = await fetchJSON(BASE+'/runs/'+encodeURIComponent(id), { signal });
    if (selectedRunId !== id) return; // user navigated away mid-fetch
    currentRun = run;
    const steps = run.steps || [];
    if (currentRunView === 'dag' || currentRunView === 'gantt') {
      const manifest = await resolveFlowManifest(run);
      if (selectedRunId !== id) return; // user navigated away while the graph was loading
      currentRunManifest = manifest;
    } else {
      currentRunManifest = null; // resolved when a graph is opened: this may be another run, or no longer pinned
    }

    $('runs-detail').innerHTML =
      renderRunHeader(run, steps)
      +'<div class="tab-strip" id="run-tabs" role="tablist" aria-label="Run views">'+renderTabs(currentRunView)+'</div>'
      +'<div id="run-tab-body">'+renderActiveTab(run, currentRunManifest, currentRunView)+'</div>';

    if (preserveScroll) $('runs-detail').scrollTop = detailScrollTop;
    if (currentRunView === 'timeline' && selectedStepKey) scrollToStep(selectedStepKey);
    if (currentRunView === 'events') openEventsDrawer(id);
    else closeEventsDrawer();

    // Lineage — fire-and-forget; "Re-run of" link is in the header from server-side
    // sourceRunId; this fills in "Re-run as" descendants asynchronously.
    loadLineage(id, signal);
  } catch(e) {
    if (isAbortError(e)) return;
    console.error('Run detail error', e);
    if (detailEl && !preserveScroll) {
      // Build the retry button via DOM APIs instead of string interpolation:
      // `id` flows from the URL hash and was being concatenated into both an
      // HTML context and a JS-string context inside onclick="", which CodeQL
      // flagged as js/xss. The closure-bound listener removes the injection
      // vector entirely.
      detailEl.innerHTML = '';
      const wrap = document.createElement('div');
      wrap.className = 'empty-msg empty-msg--error';
      wrap.appendChild(document.createTextNode('Failed to load run. '));
      const retryBtn = document.createElement('button');
      retryBtn.type = 'button';
      retryBtn.className = 'btn-retry';
      retryBtn.textContent = 'Retry';
      retryBtn.addEventListener('click', () => selectRun(id));
      wrap.appendChild(retryBtn);
      detailEl.appendChild(wrap);
      showError('Failed to load run', e.message);
    }
  }
}

async function loadLineage(runId, signal) {
  try {
    const lineage = await fetchJSON(BASE+'/runs/'+encodeURIComponent(runId)+'/lineage', signal ? { signal } : undefined);
    if (selectedRunId !== runId) return; // user navigated away
    const target = $('lineage-derived');
    if (!target) return;
    if (!lineage || !lineage.derived || lineage.derived.length === 0) {
      target.innerHTML = '';
      return;
    }
    const items = lineage.derived.map(d =>
      '<a href="#/runs/'+encodeURIComponent(d.id)+'" title="'+esc(d.flowName||'')+' — '+esc(d.status)+'">'
      + esc(String(d.id).substring(0,8)) + '</a>'
    ).join('');
    target.innerHTML = '<dt>Re-run as</dt><dd>' + items + '</dd>';
  } catch(e) { /* lineage is optional and might be aborted on navigation */ }
}

// "Send signal" for a parked WaitForSignal step. A restricted signal (allowedRoles /
// authorizationPolicy on the step; run detail carries it in signalAuthorization) shows the
// button only to callers the server would accept — with data-signal-approver so view-only
// mode does not hide it from an approver who is not an operator — and otherwise names who
// may approve. The server enforces the same check; this only avoids offering a 403.
function renderSignalAction(runId, stepKey, restriction) {
  const button = (approver) => '<button class="btn-retry"'+(approver?' data-signal-approver':'')
    +' onclick="sendSignal(\''+escJsAttr(runId)+'\',\''+escJsAttr(stepKey)+'\', event)">'+ICON_SEND+'Send signal</button>';
  if (!restriction) return button(false);
  if (restriction.canSignal) return button(true);
  // Every restricted step the signal name reaches must be satisfied (the server's union rule).
  const reqs = restriction.requirements && restriction.requirements.length
    ? restriction.requirements
    : [{ allowedRoles: restriction.allowedRoles, policy: restriction.policy }];
  const parts = [];
  for (const r of reqs) {
    const roles = r.allowedRoles || [];
    if (roles.length) parts.push((roles.length === 1 ? 'role: ' : 'one of: ') + roles.join(', '));
    if (r.policy) parts.push('policy: ' + r.policy);
  }
  const label = restriction.unavailable ? 'Cannot be checked on this host right now'
    : restriction.flowUnregistered ? 'Flow not registered on this host'
    : restriction.misconfigured ? 'Signal restriction misconfigured'
    : 'Requires ' + parts.join(' + ');
  return '<span class="chip chip--readonly" title="'+esc(restriction.requirement || label)+'">'+esc(label)+'</span>';
}

// One row per step: status glyph, key + type, then start time · duration and the step's
// actions on the right. I/O panels sit collapsed under the row; a failed step opens its
// error panel by default.
function renderTimeline(steps, runId, signalAuthorization) {
  const total = steps.length;
  const failed = steps.filter(s => s.status === 'Failed').length;
  let html = '<div class="section-label">Steps <span class="count">'+total+(failed ? ' · '+failed+' failed' : '')+'</span></div>'
    + '<div class="timeline">';
  for (let i = 0; i < steps.length; i++) {
    const s = steps[i], last = i===steps.length-1;
    const status = String(s.status || 'Pending');
    const icon = STEP_ICONS[status] || '';
    const attemptCount = getStepAttemptCount(s);
    const sel = selectedStepKey === s.stepKey ? ' selected' : '';
    const ran = status !== 'Skipped' && status !== 'Pending' && s.startedAt;
    const when = ran
      ? '<span class="step-when" title="Started '+esc(fmt(s.startedAt))+(s.completedAt ? ', ended '+esc(fmt(s.completedAt)) : '')+'">'+esc(fmt(s.startedAt))+' · '+esc(duration(s.startedAt,s.completedAt))+'</span>'
      : '';
    html += '<div class="step-node" data-step-key="'+esc(s.stepKey)+'"><div class="step-connector">'
      +'<div class="step-circle '+esc(status)+'" aria-hidden="true">'+icon+'</div>'
      +'<div class="step-line '+(last?'last':'')+'"></div></div>'
      +'<div class="step-card '+esc(status)+sel+'">'
      +'<div class="step-card-header"><div class="step-title"><span class="step-key">'+esc(s.stepKey)+'</span>'+(status!=='Skipped'?'<span class="step-type">'+esc(s.stepType)+'</span>':'')+'</div>'
      +'<div class="step-meta">'
      +(attemptCount>1?'<span class="step-attempts" title="'+attemptCount+' attempts">×'+attemptCount+'</span>':'')
      +when
      +'<span class="step-badge '+esc(status)+'">'+esc(stepStatusLabel(status))+'</span>'
      +(status==='Failed'?'<button class="btn-retry" onclick="retryStep(\''+escJsAttr(runId)+'\',\''+escJsAttr(s.stepKey)+'\', event)">'+ICON_RETRY+'Retry</button>':'')
      +(status==='Pending' && s.stepType==='WaitForSignal'?renderSignalAction(runId, s.stepKey, signalAuthorization && signalAuthorization[s.stepKey]):'')
      +(status!=='Skipped'?'<button class="btn-copy-icon" onclick="copyStepLink(\''+escJsAttr(runId)+'\',\''+escJsAttr(s.stepKey)+'\')" title="Copy link to this step" aria-label="Copy link to step '+esc(s.stepKey)+'">'+ICON_LINK+'</button>':'')
      +'</div></div>'
      +renderStepDebugPanels(s)
      +'</div></div>';
  }
  return html + '</div>';
}

async function retryStep(runId, stepKey, ev) {
  if (!confirm('Retry step "'+stepKey+'"?')) return;
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/runs/'+runId+'/steps/'+encodeURIComponent(stepKey)+'/retry', {method:'POST'});
      const data = await res.json();
      if (data.success) {
        showSuccess('Step retried');
        await selectRun(runId, true);
      } else {
        showError(data.error || 'Retry failed');
      }
    } catch(e) { showError('Failed to retry step', e.message); }
  });
}

async function sendSignal(runId, stepKey, ev) {
  // Ask for the name the step waits for: the one in its inputs can be an expression, or left out.
  // BASE already ends in '/api' — do NOT prefix '/api/' again.
  let signalName = null;
  try {
    const res = await fetch(BASE+'/runs/'+runId+'/signals?stepKey='+encodeURIComponent(stepKey));
    const waiting = await res.json();
    if (!res.ok) { showError((waiting && waiting.error) || ('Could not read the name of the signal (status '+res.status+')')); return; }
    if (Array.isArray(waiting) && waiting.length) signalName = waiting[0].signalName;
  } catch(e) { showError('Could not read the name of the signal', e.message); return; }
  if (signalName === '***redacted***') { showError('Only an operator can see the name of this signal'); return; }
  if (!signalName) { showError('Step "'+stepKey+'" does not wait for a signal any more'); await selectRun(runId, true); return; }

  const raw = prompt('Payload JSON for signal "'+signalName+'":', '{"approved":true}');
  if (raw === null) return;

  let body = raw && raw.trim() ? raw : '{}';
  try { JSON.parse(body); }
  catch (e) { showError('Invalid JSON', e.message); return; }

  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/runs/'+runId+'/signals/'+encodeURIComponent(signalName), {
        method: 'POST',
        headers: {'Content-Type':'application/json'},
        body: body
      });
      const data = await res.json();
      if (res.ok && data.delivered) {
        showSuccess('Signal delivered');
        await selectRun(runId, true);
      } else if (res.status === 409) {
        showToast('Signal already delivered to step "'+(data.stepKey||stepKey)+'"', 'warning');
      } else if (res.status === 410) {
        // The step's timeoutSeconds passed: the server refused the signal and the step is failing.
        showToast('Wait for signal "'+signalName+'" timed out; signal not delivered', 'warning');
        await selectRun(runId, true);
      } else {
        showError(data.error || ('Signal delivery failed (status '+res.status+')'));
      }
    } catch(e) { showError('Failed to send signal', e.message); }
  });
}

// Scheduled Jobs
let allSchedules = [];

function scheduleBadge(state) {
  if (!state) return '<span class="dim">—</span>';
  const s = String(state).toLowerCase();
  const cls = s === 'succeeded' ? 'badge-succeeded'
    : s === 'failed' ? 'badge-failed'
    : s === 'skipped' ? 'badge-skipped'
    : (s === 'processing' || s === 'enqueued') ? 'badge-running'
    : 'badge-paused';
  return '<span class="badge '+cls+'">'+esc(state)+'</span>';
}

function renderScheduleTable(jobs, forFlow) {
  if (jobs.length === 0) return '<div class="empty-msg">No scheduled jobs'+(forFlow?' for this flow — add a Cron trigger to schedule it':'')+'.</div>';
  let html = '<table class="schedule-table"><thead><tr>';
  if (!forFlow) html += '<th>Flow</th>';
  html += '<th>Trigger</th><th>Cron</th><th>Next run</th><th>Last run</th><th>Last result</th><th><span class="visually-hidden">Actions</span></th></tr></thead><tbody>';
  for (const j of jobs) {
    html += '<tr>';
    if (!forFlow) html += '<td class="cell-strong">'+esc(j.flowName)+'</td>';
    html += '<td class="cell-mono">'+esc(j.triggerKey)+'</td>'
      +'<td><span class="badge-cron">'+esc(j.cron)+'</span></td>'
      +'<td class="cell-mono">'+(j.paused ? '<span class="badge badge-paused">Paused</span>' : esc(fmtDate(j.nextExecution)))+'</td>'
      +'<td class="cell-mono">'+esc(fmtDate(j.lastExecution))+'</td>'
      +'<td>'+scheduleBadge(j.lastJobState)+'</td>'
      +'<td><div class="schedule-actions">'
      +'<button class="btn-sm btn-sm-trigger" onclick="triggerScheduledJob(\''+escJsAttr(j.jobId)+'\', event)" title="Run this job now">'+ICON_PLAY+'Run now</button>'
      +(j.paused
        ?'<button class="btn-sm btn-sm-success" onclick="resumeScheduledJob(\''+escJsAttr(j.jobId)+'\', event)" title="Resume schedule">'+ICON_PLAY+'Resume</button>'
        :'<button class="btn-sm btn-sm-warning" onclick="pauseScheduledJob(\''+escJsAttr(j.jobId)+'\', event)" title="Pause schedule">'+ICON_PAUSE+'Pause</button>')
      +'</div></td></tr>';
  }
  return html + '</tbody></table>';
}

async function loadScheduled(opts) {
  const silent = !!(opts && opts.silent);
  const tableEl = $('scheduled-table');
  if (!silent && tableEl && !tableEl.innerHTML.trim()) {
    tableEl.innerHTML = skeletonRows(5, 6);
  }
  const signal = newPageController().signal;
  try {
    allSchedules = await fetchJSON(BASE+'/schedules', { signal });
    $('scheduled-count-label').innerHTML = '<span class="num">' + allSchedules.length + '</span>job' + (allSchedules.length!==1?'s':'');
    tableEl.innerHTML = renderScheduleTable(allSchedules, false);
  } catch(e) {
    if (isAbortError(e)) return;
    console.error('Scheduled load error', e);
    if (!silent && tableEl) {
      tableEl.innerHTML = '<div class="empty-msg empty-msg--error">Failed to load scheduled jobs. <button class="btn-retry" onclick="loadScheduled()">Retry</button></div>';
      showError('Failed to load scheduled jobs', e.message);
    }
  }
}

async function loadFlowSchedule() {
  if (!selectedFlowDetail) return;
  try {
    const schedules = await fetchJSON(BASE+'/schedules');
    const flowJobs = schedules.filter(j => j.flowId === selectedFlowDetail.id);
    $('fd-schedule').innerHTML = flowJobs.length === 0
      ? '<div class="empty-msg">No scheduled jobs for this flow. Add a Cron trigger to enable scheduling.</div>'
      : renderScheduleTable(flowJobs, true);
  } catch(e) {
    $('fd-schedule').innerHTML = '<div class="empty-msg">Failed to load schedule data.</div>';
  }
}

async function triggerScheduledJob(jobId, ev) {
  if (!confirm('Trigger job "'+jobId+'" now?')) return;
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/schedules/'+encodeURIComponent(jobId)+'/trigger', {method:'POST'});
      const data = await res.json();
      if (data.success) {
        showSuccess('Job triggered');
        await loadScheduled();
        if (selectedFlowDetail) await loadFlowSchedule();
      } else { showError(data.error || 'Trigger failed'); }
    } catch(e) { showError('Failed to trigger', e.message); }
  });
}

async function pauseScheduledJob(jobId, ev) {
  if (!confirm('Pause scheduled job? You can resume it later.')) return;
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/schedules/'+encodeURIComponent(jobId)+'/pause', {method:'POST'});
      const data = await res.json();
      if (data.success) {
        showSuccess('Schedule paused');
        await loadScheduled();
        if (selectedFlowDetail) await loadFlowSchedule();
      } else { showError(data.error || 'Pause failed'); }
    } catch(e) { showError('Failed to pause', e.message); }
  });
}

async function resumeScheduledJob(jobId, ev) {
  await withBusy(ev && ev.currentTarget, async () => {
    try {
      const res = await fetch(BASE+'/schedules/'+encodeURIComponent(jobId)+'/resume', {method:'POST'});
      const data = await res.json();
      if (data.success) {
        showSuccess('Schedule resumed');
        await loadScheduled();
        if (selectedFlowDetail) await loadFlowSchedule();
      } else { showError(data.error || 'Resume failed'); }
    } catch(e) { showError('Failed to resume', e.message); }
  });
}

// ── Smart auto-refresh pause ──────────────────────────────────────────
// Replaces the old scrollTop-only heuristic. Now we pause when:
//   • the tab is hidden (Page Visibility API),
//   • the user has focus inside an editable form control,
//   • the user is mid-scroll in the runs list (preserves position).
function isAutoRefreshBlocked() {
  if (document.visibilityState === 'hidden') return true;
  const ae = document.activeElement;
  if (ae) {
    const tag = ae.tagName;
    if (tag === 'INPUT' && !['checkbox','radio','range','submit','button','reset'].includes(ae.type)) return true;
    if (tag === 'TEXTAREA') return true;
    if (ae.isContentEditable) return true;
  }
  if (currentPage === 'runs' && runsView === 'list') {
    const list = $('runs-list');
    if (list && list.scrollTop > 24) return true;
  }
  return false;
}
// Keep legacy alias so any third-party caller of the old name still works.
function isRunsAutoRefreshBlocked() { return isAutoRefreshBlocked(); }

// Refresh logic — silent (no skeleton flash) for auto-refresh ticks.
// `opts.force === true` bypasses the pause heuristic; used by bootstrap and
// by the visibilitychange handler so initial paint + tab-resume don't get
// gated behind document.visibilityState === 'hidden' (true during headless
// automation and some iframe / background-tab scenarios).
async function refresh(opts) {
  const force = !!(opts && opts.force);
  const silent = opts && opts.silent !== undefined ? !!opts.silent : !force;
  if (!force && isAutoRefreshBlocked()) return;
  try {
    if (currentPage === 'overview') await loadOverview({ silent });
    if (currentPage === 'flows') await loadFlows({ silent });
    if (currentPage === 'runs') {
      if (runsView === 'detail' && selectedRunId) {
        await selectRun(selectedRunId, true, selectedStepKey, currentRunView);
      } else {
        await loadRuns(true);
      }
    }
    if (currentPage === 'scheduled') await loadScheduled({ silent });
    if (currentPage === 'webhooks') await loadWebhooks({ silent });
    if (currentPage === 'servers') await loadServers({ silent });
  } catch(e) { if (!isAbortError(e)) console.error('refresh', e); }
}

// ── Servers page ──
// Every replica's heartbeat row from GET /api/servers. Heartbeats do not travel on the SSE stream, so while
// the page is open it refreshes itself every serversPollMs on top of the shared refresh() loop.
const serversPollMs = 5000;
let serversPollTimer = null;
let allServers = [];

function ensureServersPolling() {
  if (serversPollTimer) return;
  serversPollTimer = setInterval(() => {
    if (currentPage === 'servers' && autoRefreshEnabled) refresh({ silent: true });
  }, serversPollMs);
}

function lastSeenLabel(seconds) {
  const sec = Math.max(0, Math.round(Number(seconds) || 0));
  if (sec < 60) return sec + 's ago';
  const min = Math.round(sec / 60);
  if (min < 60) return min + 'm ago';
  const hr = Math.round(min / 60);
  return hr < 48 ? hr + 'h ago' : Math.round(hr / 24) + 'd ago';
}

function serverStatusChip(status) {
  return status === 'Active'
    ? '<span class="chip chip--server-active">Active</span>'
    : '<span class="chip chip--server-stale" title="Missed its heartbeats: crashed, hung, or cannot reach the store">Stale</span>';
}

function displayVersion(v) {
  const s = String(v || '');
  const plus = s.indexOf('+');
  return plus > 0 ? s.slice(0, plus) : s;
}

function renderServersTable(data) {
  if (!data || data.tracked === false) {
    return '<div class="empty-msg">This storage backend does not track servers. The SQL Server, PostgreSQL and in-memory backends do; a custom backend can implement <code>IFlowServerStore</code>.</div>';
  }
  const servers = data.servers || [];
  if (servers.length === 0) return '<div class="empty-msg">No server has reported a heartbeat yet.</div>';
  let html = '<table class="recent-table servers-table"><thead><tr>'
    + '<th>Server</th><th>Machine</th><th class="num">PID</th><th>Runtime</th><th>Version</th>'
    + '<th>Started</th><th>Last heartbeat</th><th class="num">Active steps</th><th>Status</th>'
    + '</tr></thead><tbody>';
  for (const s of servers) {
    html += '<tr>'
      + '<td class="cell-mono" title="' + esc(s.serverId) + '">' + esc(shortServerId(s.serverId)) + '</td>'
      + '<td class="cell-strong">' + esc(s.machineName) + '</td>'
      + '<td class="cell-mono num">' + esc(String(s.processId)) + '</td>'
      + '<td>' + esc(s.runtime) + '</td>'
      + '<td class="cell-mono" title="' + esc(s.version) + '">' + (esc(displayVersion(s.version)) || '\u2014') + '</td>'
      + '<td class="cell-mono" title="' + esc(fmtDate(s.startedAt)) + '">' + esc(relativeTime(s.startedAt)) + '</td>'
      + '<td class="cell-mono" title="' + esc(fmtDate(s.lastHeartbeatAt)) + '">' + esc(lastSeenLabel(s.lastSeenSeconds)) + '</td>'
      + '<td class="cell-mono num">' + esc(String(s.activeStepCount)) + '</td>'
      + '<td>' + serverStatusChip(s.status) + '</td>'
      + '</tr>';
  }
  return html + '</tbody></table>';
}

async function loadServers(opts) {
  const silent = !!(opts && opts.silent);
  const tableEl = $('servers-table');
  if (!tableEl) return;
  if (!silent && !tableEl.innerHTML.trim()) tableEl.innerHTML = skeletonRows(3, 9);
  ensureServersPolling();
  const signal = newPageController().signal;
  try {
    const data = await fetchJSON(BASE + '/servers', { signal });
    allServers = (data && data.servers) || [];
    const active = allServers.filter(s => s.status === 'Active').length;
    const stale = allServers.length - active;
    $('servers-count-label').innerHTML = '<span class="num">' + active + '</span>active' + (stale > 0 ? ' · ' + stale + ' stale' : '');
    $('servers-note').textContent = data && data.tracked !== false
      ? 'Heartbeat every ' + Math.round(data.heartbeatIntervalSeconds) + ' s; a server is stale after ' + Math.round(data.staleAfterSeconds) + ' s without one.'
      : '';
    tableEl.innerHTML = renderServersTable(data);
  } catch(e) {
    if (isAbortError(e)) return;
    console.error('Servers load error', e);
    if (!silent) {
      tableEl.innerHTML = '<div class="empty-msg empty-msg--error">Failed to load servers. <button class="btn-retry" onclick="loadServers()">Retry</button></div>';
      showError('Failed to load servers', e.message);
    }
  }
}

// ── Webhooks page ──
// Mirrors the runs-page pager: Prev SVG button, numbered page list,
// Next SVG button, jump-to-page input. Reuses .btn-page / .page-num /
// .runs-pagination / .runs-page-* classes so visual styling stays in
// lock-step with the runs page.
let webhookPage = 1;
let webhookPageSize = 25;
const webhookPageSizeAllowed = [10, 25, 50, 100];
let webhookSearch = '';
let webhookFilter = 'all'; // all | rejected | accepted
let webhookSearchDebounce = null;

async function loadWebhooks(opts) {
  const silent = !!(opts && opts.silent);
  const listEl = $('webhook-list');
  const statsEl = $('webhook-stats');
  const pagerEl = $('webhook-pagination');
  if (!listEl) return;
  if (!silent && !listEl.innerHTML.trim()) listEl.innerHTML = skeletonRows(8, 5);
  const skip = Math.max(0, (webhookPage - 1) * webhookPageSize);
  const params = new URLSearchParams();
  params.set('take', String(webhookPageSize));
  params.set('skip', String(skip));
  params.set('includeTotal', 'true');
  if (webhookFilter === 'rejected') params.set('rejectedOnly', 'true');
  else if (webhookFilter === 'accepted') params.set('acceptedOnly', 'true');
  if (webhookSearch) params.set('q', webhookSearch);
  const url = BASE+'/webhooks/recent?' + params.toString();
  try {
    const [page, stats] = await Promise.all([
      fetchJSON(url),
      fetchJSON(BASE+'/webhooks/stats?hours=24').catch(() => ({ counts: {} }))
    ]);
    const items = page && Array.isArray(page.items) ? page.items : (Array.isArray(page) ? page : []);
    // A search skips the count (total:null); a lower bound one past this page keeps Next enabled.
    const exact = !!page && typeof page.total === 'number';
    const total = exact ? page.total : skip + items.length + (page && page.hasMore ? 1 : 0);
    if (statsEl) statsEl.innerHTML = renderWebhookStats(stats);
    listEl.innerHTML = items.length === 0
      ? '<div class="empty-msg">' + (webhookSearch ? 'No deliveries match your search.' : 'No webhook deliveries yet.') + '</div>'
      : renderWebhookTable(items);
    if (pagerEl) pagerEl.innerHTML = renderWebhookPager(total, exact, items.length, !!(page && page.hasMore));
  } catch (e) {
    if (isAbortError(e)) return;
    listEl.innerHTML = '<div class="empty-msg empty-msg--error">Failed to load webhook log. <button class="btn-retry" onclick="loadWebhooks()">Retry</button></div>';
  }
}

function onWebhookSearchInput(value) {
  if (webhookSearchDebounce) clearTimeout(webhookSearchDebounce);
  webhookSearchDebounce = setTimeout(function() {
    webhookSearch = (value || '').trim();
    webhookPage = 1;
    loadWebhooks();
  }, 250);
}

function onWebhookFilterChange(value) {
  webhookFilter = value;
  webhookPage = 1;
  loadWebhooks();
}

function setWebhookPage(page) {
  if (!Number.isFinite(page) || page < 1) return;
  webhookPage = page;
  loadWebhooks();
}

function changeWebhookPage(delta) {
  setWebhookPage(webhookPage + delta);
}

function gotoWebhookPage(page) {
  setWebhookPage(parseInt(page, 10));
}

function setWebhookPageSize(size) {
  size = parseInt(size, 10);
  if (!webhookPageSizeAllowed.includes(size)) return;
  webhookPageSize = size;
  webhookPage = 1;
  loadWebhooks();
}

function onWebhookJumpKeydown(event) {
  if (event.key === 'Enter') {
    const v = parseInt(event.target.value, 10);
    if (Number.isFinite(v) && v >= 1) gotoWebhookPage(v);
  }
}

function renderWebhookStats(stats) {
  const counts = (stats && stats.counts) || {};
  const entries = Object.entries(counts).sort(function(a, b) { return b[1] - a[1]; });
  if (entries.length === 0) return '';
  return '<div class="webhook-chips"><span class="webhook-chips-label">Rejections, last 24 h</span>' + entries.map(function(kv) {
    return '<span class="chip chip--reject">' + escapeHtml(kv[0]) + ' <strong>' + escapeHtml(String(Number(kv[1]) || 0)) + '</strong></span>';
  }).join('') + '</div>';
}

function renderWebhookTable(items) {
  return '<table class="recent-table"><thead><tr>'
    + '<th>Time</th><th>Flow</th><th>Trigger</th><th>Result</th>'
    + '<th>HTTP</th><th>Reason</th><th>HMAC</th><th>IP</th><th class="num">Bytes</th><th class="num">ms</th>'
    + '</tr></thead><tbody>'
    + items.map(function(r) {
        const accepted = r.isAccepted || r.IsAccepted;
        const reason = r.reason || r.Reason || '';
        const ts = r.receivedAt || r.ReceivedAt;
        const flowId = r.flowId || r.FlowId;
        const scheme = r.scheme || r.Scheme || '';
        const schemeCell = scheme
          ? '<span class="chip chip--scheme" title="HMAC signature header verified">' + escapeHtml(scheme) + '</span>'
          : '<span class="dim">—</span>';
        return '<tr>'
          + '<td class="cell-mono"><time>' + escapeHtml(formatTimestamp(ts)) + '</time></td>'
          + '<td class="cell-mono">' + escapeHtml(flowId ? String(flowId).slice(0, 8) : '(unknown)') + '</td>'
          + '<td class="cell-mono">' + escapeHtml(r.triggerKey || r.TriggerKey || '') + '</td>'
          + '<td>' + (accepted ? '<span class="chip chip--accept">accepted</span>' : '<span class="chip chip--reject">rejected</span>') + '</td>'
          + '<td class="cell-mono">' + escapeHtml(String(r.statusCode || r.StatusCode || '')) + '</td>'
          + '<td>' + escapeHtml(reason) + '</td>'
          + '<td>' + schemeCell + '</td>'
          + '<td class="cell-mono">' + escapeHtml(r.remoteIp || r.RemoteIp || '') + '</td>'
          + '<td class="cell-mono num">' + escapeHtml(String(Number(r.bodyBytes || r.BodyBytes || 0))) + '</td>'
          + '<td class="cell-mono num">' + escapeHtml(String(Math.round((Number(r.processingMs || r.ProcessingMs) || 0) * 10) / 10)) + '</td>'
          + '</tr>';
      }).join('')
    + '</tbody></table>';
}

function renderWebhookPager(total, exact, count, hasMore) {
  if (exact === undefined) exact = true;
  const maxPage = Math.max(1, Math.ceil(total / webhookPageSize));
  const cur = Math.min(webhookPage, maxPage);
  const has = total > 0;
  const start = has ? ((cur - 1) * webhookPageSize) + 1 : 0;
  const end = Math.min(total, cur * webhookPageSize);

  // Numbered pages — first, last, current ± 1, with ellipsis spacers.
  const wantedSet = new Set([1, maxPage, cur, cur - 1, cur + 1]);
  const wanted = Array.from(wantedSet).filter(function(p) { return p >= 1 && p <= maxPage; }).sort(function(a, b) { return a - b; });
  let numberedHtml = '';
  let last = 0;
  wanted.forEach(function(p) {
    if (last && p > last + 1) numberedHtml += '<span class="page-ellipsis" aria-hidden="true">…</span>';
    const active = p === cur ? ' page-num-active' : '';
    const aria = p === cur ? ' aria-current="page"' : '';
    numberedHtml += '<button class="page-num' + active + '" onclick="gotoWebhookPage(' + p + ')"' + aria + '>' + p + '</button>';
    last = p;
  });

  const sizeOpts = webhookPageSizeAllowed.map(function(s) {
    return '<option value="' + s + '"' + (s === webhookPageSize ? ' selected' : '') + '>' + s + '</option>';
  }).join('');
  const showJump = exact && maxPage >= 8;
  const jumpHtml = showJump
    ? '<span class="runs-page-jump"><label class="runs-page-jump-label" for="webhook-page-jump-input">Go to</label>'
      + '<input id="webhook-page-jump-input" class="runs-page-jump-input" type="number" inputmode="numeric" min="1" max="' + maxPage + '" placeholder="' + cur + '" onkeydown="onWebhookJumpKeydown(event)" aria-label="Jump to page (1 to ' + maxPage + ')"></span>'
    : '';

  return ''
    + '<div class="runs-page-left">'
    +   '<div class="runs-page-info">' + (!has ? 'No deliveries' : exact ? ('Showing <b>' + start + '</b>–<b>' + end + '</b> of <b>' + total + '</b>') : ('Showing <b>' + start + '</b>–<b>' + (start + count - 1) + '</b>' + (hasMore ? ' · more results' : ''))) + '</div>'
    +   '<label class="runs-page-size"><span>Rows</span>'
    +     '<select class="filter-select runs-page-size-select" onchange="setWebhookPageSize(this.value)" aria-label="Rows per page">' + sizeOpts + '</select>'
    +   '</label>'
    + '</div>'
    + '<nav class="runs-page-controls" aria-label="Pagination" role="navigation">'
    +   '<button class="btn-page" onclick="changeWebhookPage(-1)" aria-label="Previous page"' + (cur <= 1 ? ' disabled' : '') + '>'
    +     '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="15 18 9 12 15 6"/></svg>'
    +     '<span>Prev</span>'
    +   '</button>'
    +   '<div class="page-num-list" role="group" aria-label="Page numbers">' + numberedHtml + '</div>'
    +   '<button class="btn-page" onclick="changeWebhookPage(1)" aria-label="Next page"' + (cur >= maxPage || !has ? ' disabled' : '') + '>'
    +     '<span>Next</span>'
    +     '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="9 18 15 12 9 6"/></svg>'
    +   '</button>'
    +   jumpHtml
    + '</nav>';
}

function formatTimestamp(ts) {
  if (!ts) return '';
  try { return new Date(ts).toLocaleString(); } catch { return String(ts); }
}

document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'hidden') {
    // Drop the SSE connection while the tab is hidden — no point keeping a server
    // resource open for a viewer who can't see updates. Reopened on visibility return.
    FlowEventStream.close();
    stopFallbackPolling();
    return;
  }
  if (autoRefreshEnabled) {
    FlowEventStream.connect();
    // Single snapshot refresh so the user immediately sees the current state; SSE
    // delivers deltas from this point forward.
    refresh({ force: true });
  }
});

// Window focus / pageshow fire when the user alt-tabs back to the browser, or returns
// from BFCache. SSE may have been killed by the OS during sleep; reconnecting here is cheap.
window.addEventListener('focus', () => {
  if (autoRefreshEnabled) {
    FlowEventStream.connect();
    refresh({ force: true });
  }
});
window.addEventListener('pageshow', (e) => {
  if (e.persisted && autoRefreshEnabled) {
    FlowEventStream.connect();
    refresh({ force: true });
  }
});

// ── Router — single IIFE owning hash routing, query params, subscribers ──
const Router = (function () {
  const subscribers = [];
  let _suppressNext = false;
  // The only query keys the dashboard reads back from the hash. Property names are
  // always taken from this list, never from the URL, so a shared link carrying
  // `?__proto__=…` or `?constructor=…` cannot turn into a property write
  // (CodeQL js/remote-property-injection). Add a key here when a page starts
  // persisting new state in the hash.
  const PARAM_KEYS = ['flow', 'status', 'q', 'deep', 'page', 'size', 'view'];
  // The run statuses the Runs filter offers (index.html #runs-filter-status). A `status` read
  // from a shared link is dropped unless it is one of these, so the hash can only ever select a
  // known filter and never carries arbitrary text into the page.
  const RUN_STATUS_FILTERS = ['Running', 'Succeeded', 'Skipped', 'Failed', 'Cancelled', 'TimedOut'];

  function parse() {
    const hash = location.hash || '';
    if (!hash || hash === '#' || hash === '#/') {
      return { page: 'overview', runId: null, stepKey: null, view: null, params: {} };
    }
    const raw = hash.startsWith('#/') ? hash.slice(2) : hash.slice(1);
    const qIdx = raw.indexOf('?');
    const path = qIdx >= 0 ? raw.slice(0, qIdx) : raw;
    const query = qIdx >= 0 ? raw.slice(qIdx + 1) : '';
    const sp = new URLSearchParams(query);
    const params = {};
    for (const key of PARAM_KEYS) {
      const v = sp.get(key);
      if (v !== null) params[key] = v;
    }
    if (params.status !== undefined && !RUN_STATUS_FILTERS.includes(params.status)) delete params.status;
    let view = null;
    if (['timeline','dag','gantt','events'].includes(params.view)) view = params.view;
    const parts = path.split('/');
    const page = ['overview','flows','runs','scheduled','servers'].includes(parts[0]) ? parts[0] : 'overview';
    if (page !== 'runs') return { page, runId: null, stepKey: null, view: null, params };
    const runId = parts[1] || null;
    const stepKey = (parts[2] === 'steps' && parts[3]) ? decodeURIComponent(parts[3]) : null;
    return { page, runId, stepKey, view, params };
  }

  function _build(route) {
    let hash = '#/' + (route.page || 'overview');
    if (route.page === 'runs' && route.runId) {
      hash = '#/runs/' + route.runId;
      if (route.stepKey) hash += '/steps/' + encodeURIComponent(route.stepKey);
    }
    const params = route.params || {};
    const sp = new URLSearchParams();
    for (const [k, v] of Object.entries(params)) {
      if (v === null || v === undefined || v === '') continue;
      sp.set(k, String(v));
    }
    if (route.view && route.view !== 'timeline') sp.set('view', route.view);
    const qs = sp.toString();
    if (qs) hash += '?' + qs;
    return hash;
  }

  // Replace the URL without firing the change subscribers — for filter/page state.
  function replaceParams(patch) {
    const cur = parse();
    // Patch wins over the current hash; empty / null entries are dropped.
    const merged = {};
    for (const key of PARAM_KEYS) {
      const v = Object.prototype.hasOwnProperty.call(patch, key) ? patch[key] : cur.params[key];
      if (v !== null && v !== undefined && v !== '') merged[key] = v;
    }
    const next = _build(Object.assign({}, cur, { params: merged }));
    if (location.hash !== next) {
      _suppressNext = true;
      history.replaceState(null, '', next);
    }
  }

  // Set the run-detail route (run id + step key + view). Uses replaceState so it
  // does not pollute history with every step click.
  function setRunRoute(runId, stepKey, view) {
    const cur = parse();
    const next = _build({ page: 'runs', runId, stepKey, view, params: cur.params });
    if (location.hash !== next) {
      _suppressNext = true;
      history.replaceState(null, '', next);
    }
  }

  function go(page) {
    const next = _build({ page, params: {} });
    if (location.hash !== next) {
      history.pushState(null, '', next);
      _emit();
    }
  }

  function on(cb) { subscribers.push(cb); }

  function _emit() {
    const r = parse();
    for (const cb of subscribers) {
      try { cb(r); } catch (e) { console.error('Router subscriber threw', e); }
    }
  }

  window.addEventListener('hashchange', () => {
    if (_suppressNext) { _suppressNext = false; return; }
    _emit();
  });

  return { parse, go, on, replaceParams, setRunRoute };
})();

// Back-compat shim — older inline helpers still call setRunRoute / parseHash.
function setRunRoute(runId, stepKey, view) { Router.setRunRoute(runId, stepKey, view); }
function parseHash() { return Router.parse(); }

async function applyRoute(route) {
  _navigate(route.page);
  if (route.page === 'runs') {
    if (route.runId) {
      await selectRun(route.runId, false, route.stepKey, route.view);
    } else {
      showRunsListView();
      // Pre-fill filter inputs from URL params before loadRuns reads them.
      restoreRunsFiltersFromRoute(route.params || {});
      await loadRuns(false);
    }
    return;
  }
  // For non-runs pages, fire an immediate refresh so the user sees data right away
  // instead of waiting up to one auto-refresh interval (5s by default). Pre-1.22.1 the
  // page would render blank until the next refresh tick because applyRoute did not
  // call any per-page loader for overview / flows / scheduled.
  await refresh({ force: true });
}

function restoreRunsFiltersFromRoute(params) {
  const flow = params.flow || '';
  const status = params.status || '';
  const q = params.q || '';
  const page = parseInt(params.page || '1', 10);
  const sizeParam = parseInt(params.size || '', 10);
  if (runsPageSizeAllowed.includes(sizeParam)) {
    runsPageSize = sizeParam;
    try { localStorage.setItem(runsPageSizeStorageKey, String(sizeParam)); } catch {}
  }
  const flowEl = $('runs-filter-flow');
  const statusEl = $('runs-filter-status');
  const searchEl = $('runs-filter-search');
  if (flowEl && flowEl.value !== flow) flowEl.value = flow;
  if (statusEl && statusEl.value !== status) statusEl.value = status;
  if (searchEl && searchEl.value !== q) searchEl.value = q;
  const deepEl = $('runs-filter-deep');
  if (deepEl) deepEl.checked = params.deep === '1';
  if (Number.isFinite(page) && page >= 1) runsPage = page;
}

Router.on(applyRoute);

// Cleanup: kill the polling timer on tab close so it doesn't fire during unload.
window.addEventListener('beforeunload', () => {
  if (autoRefreshTimer) { clearInterval(autoRefreshTimer); autoRefreshTimer = null; }
  if (pageController) { try { pageController.abort(); } catch {} }
  if (runDetailController) { try { runDetailController.abort(); } catch {} }
});

_initThemeAndDensityUI();
initAutoRefreshSettings();
loadDashboardAccess();
const _initialRoute = Router.parse();
if (_initialRoute.page !== 'overview' || _initialRoute.runId) {
  applyRoute(_initialRoute);
}
// First paint must always happen — bypass the visibility / focus pause
// heuristic so the page renders immediately on load, even in background tabs.
if (!_initialRoute.runId && _initialRoute.page === 'overview') refresh({ force: true });
