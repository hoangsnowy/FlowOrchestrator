using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// Locks down the runtime JS contract introduced in the PR2 polish pass:
/// the Router IIFE, AbortController plumbing, central toast/error feedback,
/// withBusy helper, smart auto-refresh pause, skeleton helpers, and the
/// removal of every <c>alert()</c> call. These are content-level checks
/// against the served HTML — they catch accidental regressions when later
/// edits remove or rename a load-bearing symbol.
/// </summary>
public sealed class DashboardJsContractTests : IDisposable
{
    private readonly DashboardTestServer _server = new();
    private readonly HttpClient _client;
    private readonly Lazy<Task<string>> _body;

    public DashboardJsContractTests()
    {
        _client = _server.CreateClient();
        _server.FlowStore.GetAllAsync().Returns(Array.Empty<FlowDefinitionRecord>());
        _body = new Lazy<Task<string>>(() => _client.GetStringAsync("/flows"));
    }

    public void Dispose() => _server.Dispose();

    // ── Hardline regression: no more alert() in the served bundle ─────────────

    [Fact]
    public async Task GET_root_does_not_contain_any_alert_calls()
    {
        // Arrange — the toast/error system replaced every alert(...) site.

        // Act
        var html = await _body.Value;

        // Assert — guard against re-introduction.
        Assert.DoesNotContain("alert(", html, StringComparison.Ordinal);
    }

    // ── Router module surface ─────────────────────────────────────────────────

    [Fact]
    public async Task GET_root_inlines_router_module()
    {
        // Arrange — the IIFE owns parse + go + replaceParams + on.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("const Router = (function", html);
        Assert.Contains("Router.parse(", html);
        Assert.Contains("Router.replaceParams(", html);
        Assert.Contains("Router.on(applyRoute)", html);
    }

    // ── AbortController wiring (race-condition fix) ───────────────────────────

    [Fact]
    public async Task GET_root_uses_abort_controllers_for_page_and_run_detail_fetches()
    {
        // Arrange

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("new AbortController(", html);
        Assert.Contains("function newPageController(", html);
        Assert.Contains("function newRunDetailController(", html);
        Assert.Contains("function isAbortError(", html);
    }

    // ── Toast / error feedback ────────────────────────────────────────────────

    [Fact]
    public async Task GET_root_inlines_toast_kinds()
    {
        // Arrange — showToast accepts info/success/warning/error.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("function showToast(", html);
        Assert.Contains("function showError(", html);
        Assert.Contains("function showSuccess(", html);
        Assert.Contains("toast-success", html);
        Assert.Contains("toast-warning", html);
        Assert.Contains("toast-error", html);
    }

    // ── Button busy state helper (no double-click) ────────────────────────────

    [Fact]
    public async Task GET_root_inlines_with_busy_helper()
    {
        // Arrange — withBusy disables a button + toggles aria-busy while a
        // promise is pending.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("async function withBusy(", html);
        Assert.Contains("aria-busy", html);
    }

    // ── Smart auto-refresh pause ──────────────────────────────────────────────

    [Fact]
    public async Task GET_root_pauses_auto_refresh_on_hidden_tab_and_form_focus()
    {
        // Arrange — replaces the legacy scrollTop-only heuristic.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("function isAutoRefreshBlocked(", html);
        Assert.Contains("document.visibilityState === 'hidden'", html);
        Assert.Contains("visibilitychange", html);
    }

    // ── Skeleton state helpers ────────────────────────────────────────────────

    [Fact]
    public async Task GET_root_inlines_skeleton_helpers_and_css()
    {
        // Arrange — placeholders during first paint of each page.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("function skeletonRows(", html);
        Assert.Contains("function skeletonCards(", html);
        Assert.Contains(".skeleton-line", html);
        Assert.Contains("@keyframes skeleton-shine", html);
    }

    // ── Run search / filter loading indicator ─────────────────────────────────

    [Fact]
    public async Task GET_root_inlines_runs_loading_bar_for_user_initiated_loads()
    {
        // Arrange — a slow run search / filter fetch shows an indeterminate loading
        // bar; the silent 5 s auto-refresh (preserveScroll=true) must not trigger it.

        // Act
        var html = await _body.Value;

        // Assert — CSS bar + keyframe, and the JS gate that only arms it for
        // user-initiated (non-preserveScroll) loadRuns calls.
        Assert.Contains(".runs-list.is-loading::before", html, StringComparison.Ordinal);
        Assert.Contains("@keyframes runs-loading-slide", html, StringComparison.Ordinal);
        Assert.Contains("if (!preserveScroll) listEl.classList.add('is-loading');", html, StringComparison.Ordinal);
    }

    // ── URL-persistent filter state ───────────────────────────────────────────

    [Fact]
    public async Task GET_root_persists_runs_filters_via_router_replace_params()
    {
        // Arrange — when the user changes a filter or pages, the URL keeps
        // flow / status / q / page so refresh + back/forward retain state.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("Router.replaceParams({ flow, status, q, deep, page", html);
        Assert.Contains("function restoreRunsFiltersFromRoute(", html);
    }

    [Fact]
    public async Task GET_root_router_reads_hash_params_through_an_allow_list()
    {
        // Arrange — CodeQL js/remote-property-injection (alerts #282/#283): the Router used
        // to copy every hash query key onto a plain object, so a shared link carrying
        // `?__proto__=…` became a property write. Names must come from PARAM_KEYS only.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("const PARAM_KEYS = ['flow', 'status', 'q', 'deep', 'page', 'size', 'view'];", html);
        Assert.Contains("for (const key of PARAM_KEYS)", html);
        Assert.DoesNotContain("for (const [k, v] of sp.entries()) params[k] = v;", html);
        Assert.DoesNotContain("delete merged[k]", html);
    }

    [Fact]
    public async Task GET_root_run_search_offers_opt_in_step_payload_search_and_reflects_the_applied_term()
    {
        // Arrange — step payloads are no longer searched by default: the SPA must offer the opt-in,
        // send deep=1 only when it is ticked, reflect a status shortcut, and page by hasMore when a
        // search returns no total.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("id=\"runs-filter-deep\"", html);
        Assert.Contains("Search step output / errors", html);
        Assert.Contains("if (searchFilter && deepEl && deepEl.checked) url += '&deep=1';", html);
        Assert.Contains("function applyRunsSearchResult(", html);
        Assert.Contains("id=\"runs-search-notice\"", html);
        Assert.Contains("runsTotalExact = typeof page.total === 'number';", html);
        Assert.Contains("runsHasMore = !!page.hasMore;", html);
        Assert.DoesNotContain("Search run, step, error, output", html);
    }

    [Fact]
    public async Task GET_root_run_list_pages_forward_by_cursor_and_shows_a_capped_total()
    {
        // Arrange — Next sends the server's nextCursor as ?after= (keyset, stable while runs start);
        // a count that stopped at the cap is shown as "N+" and does not end the pager.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("if (typeof page.nextCursor === 'string' && page.nextCursor) runsCursors[runsPage + 1] = page.nextCursor;", html);
        Assert.Contains("(cursor ? '&after='+encodeURIComponent(cursor) : '&skip='+skip)", html);
        Assert.Contains("runsCountCap = runsTotalExact && page.totalCapped ? page.total : 0;", html);
        Assert.Contains("esc(runsCountCap.toLocaleString())+'+'", html);
    }

    // ── Run status filter covers every terminal status ───────────────────────

    [Fact]
    public async Task GET_root_run_status_filter_lists_cancelled_and_timedout()
    {
        // Arrange — runs can terminate as Cancelled or TimedOut (RunTerminationClassifier
        // + engine control flow), so the status dropdown must offer them as filter options.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("<option value=\"Cancelled\">Cancelled</option>", html, StringComparison.Ordinal);
        Assert.Contains("<option value=\"TimedOut\">Timed Out</option>", html, StringComparison.Ordinal);
    }

    // ── Memory cleanup on unload ──────────────────────────────────────────────

    [Fact]
    public async Task GET_root_clears_timers_and_aborts_controllers_on_unload()
    {
        // Arrange — defends against a lingering setInterval firing after tab
        // close, and against fetch responses hitting a torn-down dispatcher.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("'beforeunload'", html);
        Assert.Contains("clearInterval(autoRefreshTimer)", html);
    }

    [Fact]
    public async Task GET_root_shows_the_signed_in_user_and_hides_operator_actions_for_viewers()
    {
        // Arrange — the server enforces viewer / operator with a 403; the SPA mirrors it so viewers
        // are not offered buttons that can only fail, and an expired OIDC session re-signs in.

        // Act
        var html = await _body.Value;

        // Assert
        Assert.Contains("id=\"sidebar-user\"", html);
        Assert.Contains("async function loadDashboardAccess(", html);
        Assert.Contains("_nativeFetch(BASE + '/me')", html);
        Assert.Contains("document.body.classList.toggle('fo-readonly', !dashboardAccess.canOperate);", html);
        Assert.Contains(".fo-readonly [onclick*=\"triggerFlow(\"]", html);
        Assert.Contains(".fo-readonly .runs-deep-toggle{display:none}", html);
        Assert.Contains(".fo-readonly [onclick*=\"rerunAll(\"]", html);
        Assert.Contains("res.status === 401 && dashboardAccess.method === 'oidc'", html);
        Assert.Contains("loadDashboardAccess();", html);
    }
}
