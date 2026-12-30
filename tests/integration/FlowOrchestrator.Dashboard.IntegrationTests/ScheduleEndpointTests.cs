using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// Integration tests for the schedule management endpoints and the manual flow trigger endpoint.
/// </summary>
public sealed class ScheduleEndpointTests : IDisposable
{
    private readonly DashboardTestServer _server = new();
    private readonly HttpClient _client;

    public ScheduleEndpointTests() => _client = _server.CreateClient();

    public void Dispose() => _server.Dispose();

    private static string JobId(Guid flowId, string triggerKey) =>
        $"flow-{flowId:D}-{triggerKey}";

    private static StringContent JsonBody(object obj) =>
        new(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json");

    [Fact]
    public async Task GET_api_schedules_returns_200_with_empty_array_when_no_jobs()
    {
        // Arrange
        _server.TriggerInspector.GetJobsAsync()
            .Returns(Array.Empty<RecurringTriggerInfo>());
        _server.FlowStore.GetAllAsync()
            .Returns(Array.Empty<FlowDefinitionRecord>());

        // Act
        var response = await _client.GetAsync("/flows/api/schedules");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("[", body);
    }

    [Fact]
    public async Task GET_api_schedules_returns_jobs_with_metadata()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");

        _server.TriggerInspector.GetJobsAsync().Returns(new[]
        {
            new RecurringTriggerInfo(
                Id: jobId,
                Cron: "0 * * * *",
                NextExecution: DateTime.UtcNow.AddHours(1),
                LastExecution: null,
                LastJobId: null,
                LastJobState: null,
                TimeZoneId: "UTC")
        });
        _server.FlowStore.GetAllAsync().Returns(new[]
        {
            new FlowDefinitionRecord { Id = flowId, Name = "HourlyFlow", IsEnabled = true }
        });

        // Act
        var response = await _client.GetAsync("/flows/api/schedules");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("HourlyFlow", body);
        Assert.Contains("0 * * * *", body);
    }

    [Fact]
    public async Task POST_schedules_trigger_calls_TriggerOnce_for_active_job()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        _server.ScheduleStateStore.GetAsync(jobId).Returns(default(FlowScheduleState?));

        // Act
        var response = await _client.PostAsync($"/flows/api/schedules/{jobId}/trigger", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _server.TriggerDispatcher.Received(1).TriggerOnce(jobId);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("success", body);
    }

    [Fact]
    public async Task POST_schedules_trigger_calls_EnqueueTriggerAsync_for_paused_job()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");

        _server.ScheduleStateStore.GetAsync(jobId)
            .Returns(new FlowScheduleState
            {
                JobId = jobId,
                FlowId = flowId,
                TriggerKey = "cron",
                IsPaused = true,
                FlowName = "PausedFlow"
            });

        // Act
        var response = await _client.PostAsync($"/flows/api/schedules/{jobId}/trigger", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _server.TriggerDispatcher.Received(1)
            .EnqueueTriggerAsync(flowId, "cron", Arg.Any<CancellationToken>());
        _server.TriggerDispatcher.DidNotReceive().TriggerOnce(Arg.Any<string>());
    }

    [Fact]
    public async Task POST_schedules_pause_removes_recurring_job_and_saves_state()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");

        _server.FlowStore.GetByIdAsync(flowId)
            .Returns(new FlowDefinitionRecord { Id = flowId, Name = "DailyFlow", IsEnabled = true });
        _server.ScheduleStateStore.GetAsync(jobId).Returns(default(FlowScheduleState?));

        // Act
        var response = await _client.PostAsync($"/flows/api/schedules/{jobId}/pause", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _server.TriggerDispatcher.Received(1).Remove(jobId);
        await _server.ScheduleStateStore.Received(1)
            .SaveAsync(Arg.Is<FlowScheduleState>(s => s!.JobId == jobId && s.IsPaused));
    }

    [Fact]
    public async Task POST_schedules_pause_returns_400_for_invalid_job_id()
    {
        // Arrange

        // Act
        var response = await _client.PostAsync("/flows/api/schedules/not-a-valid-job/pause", null);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        _server.TriggerDispatcher.DidNotReceive().Remove(Arg.Any<string>());
    }

    [Fact]
    public async Task POST_schedules_resume_registers_recurring_job_with_cron_override()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        const string cron = "*/15 * * * *";
        const string manifestJson = """{"triggers":{"cron":{"inputs":{"cronExpression":"*/15 * * * *"}}}}""";

        _server.FlowStore.GetByIdAsync(flowId)
            .Returns(new FlowDefinitionRecord
            {
                Id = flowId,
                Name = "FrequentFlow",
                IsEnabled = true,
                ManifestJson = manifestJson
            });
        _server.ScheduleStateStore.GetAsync(jobId)
            .Returns(new FlowScheduleState
            {
                JobId = jobId,
                FlowId = flowId,
                TriggerKey = "cron",
                IsPaused = true,
                CronOverride = cron
            });

        // Act
        var response = await _client.PostAsync($"/flows/api/schedules/{jobId}/resume", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _server.TriggerDispatcher.Received(1).RegisterOrUpdate(jobId, flowId, "cron", cron);
    }

    [Fact]
    public async Task POST_schedules_resume_returns_404_when_flow_not_found()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        _server.FlowStore.GetByIdAsync(flowId).Returns(default(FlowDefinitionRecord?));
        _server.ScheduleStateStore.GetAsync(jobId).Returns(default(FlowScheduleState?));

        // Act
        var response = await _client.PostAsync($"/flows/api/schedules/{jobId}/resume", null);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        _server.TriggerDispatcher.DidNotReceive()
            .RegisterOrUpdate(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task PUT_schedules_cron_updates_expression_and_calls_RegisterOrUpdate_for_active_job()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        const string newCron = "0 0 * * *";
        var manifestJson = """{"triggers":{"cron":{"inputs":{"cronExpression":"0 * * * *"}}}}""";

        _server.FlowStore.GetByIdAsync(flowId)
            .Returns(new FlowDefinitionRecord
            {
                Id = flowId,
                Name = "NightlyFlow",
                IsEnabled = true,
                ManifestJson = manifestJson
            });
        _server.ScheduleStateStore.GetAsync(jobId).Returns(default(FlowScheduleState?));

        // Act
        var response = await _client.PutAsync(
            $"/flows/api/schedules/{jobId}/cron",
            JsonBody(new { cronExpression = newCron }));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _server.TriggerDispatcher.Received(1).RegisterOrUpdate(jobId, flowId, "cron", newCron);
        await _server.ScheduleStateStore.Received(1)
            .SaveAsync(Arg.Is<FlowScheduleState>(s => s!.CronOverride == newCron));
    }

    [Fact]
    public async Task PUT_schedules_cron_saves_override_without_registering_when_paused()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        const string newCron = "0 12 * * 1";
        var manifestJson = """{"triggers":{"cron":{"inputs":{"cronExpression":"0 * * * *"}}}}""";

        _server.FlowStore.GetByIdAsync(flowId)
            .Returns(new FlowDefinitionRecord
            {
                Id = flowId,
                Name = "WeeklyFlow",
                IsEnabled = true,
                ManifestJson = manifestJson
            });
        _server.ScheduleStateStore.GetAsync(jobId)
            .Returns(new FlowScheduleState { JobId = jobId, FlowId = flowId, TriggerKey = "cron", IsPaused = true });

        // Act
        var response = await _client.PutAsync(
            $"/flows/api/schedules/{jobId}/cron",
            JsonBody(new { cronExpression = newCron }));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _server.TriggerDispatcher.DidNotReceive()
            .RegisterOrUpdate(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
        await _server.ScheduleStateStore.Received(1)
            .SaveAsync(Arg.Is<FlowScheduleState>(s => s!.CronOverride == newCron));
    }

    [Theory]
    [InlineData("every day at noon")]
    [InlineData("61 * * * *")]
    [InlineData("0 6 * * *\\u0000")]
    [InlineData("* * * * * * * *")]
    public async Task PUT_schedules_cron_returns_400_and_persists_nothing_when_cronExpression_is_unparseable(string badCron)
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        _server.FlowStore.GetByIdAsync(flowId)
            .Returns(new FlowDefinitionRecord
            {
                Id = flowId,
                Name = "NightlyFlow",
                IsEnabled = true,
                ManifestJson = """{"triggers":{"cron":{"inputs":{"cronExpression":"0 * * * *"}}}}"""
            });
        _server.ScheduleStateStore.GetAsync(jobId).Returns(default(FlowScheduleState?));

        // Act
        var response = await _client.PutAsync(
            $"/flows/api/schedules/{jobId}/cron",
            JsonBody(new { cronExpression = badCron }));

        // Assert — nothing reaches the runtime or the persisted overrides.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        _server.TriggerDispatcher.DidNotReceive()
            .RegisterOrUpdate(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
        await _server.ScheduleStateStore.DidNotReceive().SaveAsync(Arg.Any<FlowScheduleState>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0 6 * * *")]
    public async Task PUT_schedules_cron_returns_400_and_puts_the_state_back_when_the_runtime_rejects_the_expression(string? before)
    {
        // Arrange — the expression parses here, but the runtime's own validation refuses it.
        const string newCron = "0 0 * * *";
        var (flowId, jobId) = FlowWithCron(ManifestCron, before is null ? null : new FlowScheduleState { CronOverride = before });
        var saved = new List<string?>();
        if (before is not null)
        {
            Stateful(jobId, new FlowScheduleState { JobId = jobId, CronOverride = before });
        }

        _server.ScheduleStateStore.When(s => s.SaveAsync(Arg.Any<FlowScheduleState>())).Do(call => saved.Add(call.Arg<FlowScheduleState>().CronOverride));
        _server.TriggerDispatcher
            .When(d => d.RegisterOrUpdate(jobId, flowId, "cron", newCron))
            .Do(_ => throw new ArgumentException("CRON expression is invalid."));

        // Act
        var response = await _client.PutAsync(
            $"/flows/api/schedules/{jobId}/cron",
            JsonBody(new { cronExpression = newCron }));

        // Assert - stored first, for the hosts that follow the stored state, and taken back.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([newCron, before], saved);
    }

    [Theory]
    [InlineData("resume", true, false)]
    [InlineData("resume", true, true)]
    [InlineData("cron", false, false)]
    [InlineData("cron", false, true)]
    [InlineData("cron", true, false)]
    [InlineData("pause", false, false)]
    public async Task Change_of_a_schedule_that_the_runtime_cannot_make_is_taken_back(string action, bool isPaused, bool isChangedElsewhere)
    {
        // Arrange - Hangfire writes to a storage of its own, which can be away or locked while that of the flows is not. Meanwhile another host can store a change that succeeds.
        var (_, jobId) = FlowWithCron(ManifestCron, null);
        var stored = Stateful(jobId, new FlowScheduleState { JobId = jobId, IsPaused = isPaused, CronOverride = "0 6 * * *" });
        _server.TriggerDispatcher.WhenForAnyArgs(d => d.RegisterOrUpdate(default!, default, default!, default!)).Do(_ =>
        {
            if (isChangedElsewhere)
                stored.State = new FlowScheduleState { JobId = jobId, IsPaused = true, CronOverride = "0 9 * * *" };
            throw new TimeoutException("lock");
        });
        _server.TriggerDispatcher.WhenForAnyArgs(d => d.Remove(default!)).Do(_ => throw new TimeoutException("lock"));

        // Act
        var error = await Record.ExceptionAsync(async () => (action == "cron"
            ? await _client.PutAsync($"/flows/api/schedules/{jobId}/cron", JsonBody(new { cronExpression = "0 0 * * *" }))
            : await _client.PostAsync($"/flows/api/schedules/{jobId}/{action}", null)).EnsureSuccessStatusCode());

        // Assert - the caller hears of the failure, and the next start does not make the change after all. Only a pause stays: the runtime can have removed the job, and then nothing but the stored pause
        // keeps the schedule on the page.
        Assert.NotNull(error);
        Assert.Equal(
            isChangedElsewhere ? (true, "0 9 * * *") : (isPaused || action == "pause", "0 6 * * *"),
            (stored.State.IsPaused, stored.State.CronOverride));
    }

    [Fact]
    public async Task New_cron_of_a_paused_schedule_removes_a_job_that_a_failed_pause_has_left()
    {
        // Arrange - otherwise the answer is 200, the page shows the new cron, and the job goes on with the old one.
        var (_, jobId) = FlowWithCron(ManifestCron, null);
        var stored = Stateful(jobId, new FlowScheduleState { JobId = jobId });
        var isJobThere = true;
        var failures = 1;
        _server.TriggerDispatcher.When(d => d.Remove(jobId)).Do(_ =>
        {
            if (failures-- > 0)
                throw new TimeoutException("lock");
            isJobThere = false;
        });
        await Record.ExceptionAsync(() => _client.PostAsync($"/flows/api/schedules/{jobId}/pause", null));
        var isLeft = isJobThere;

        // Act
        var response = await _client.PutAsync($"/flows/api/schedules/{jobId}/cron", JsonBody(new { cronExpression = "0 0 * * *" }));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((true, false), (isLeft, isJobThere));
        Assert.Equal((true, "0 0 * * *"), (stored.State.IsPaused, stored.State.CronOverride));
    }

    [Fact]
    public async Task New_cron_of_a_paused_schedule_does_not_remove_the_job_of_a_resume_on_another_host()
    {
        // Arrange - another host resumes the schedule as soon as it can read the new cron.
        var (_, jobId) = FlowWithCron(ManifestCron, null);
        var stored = Stateful(jobId, new FlowScheduleState { JobId = jobId, IsPaused = true });
        var isJobThere = false;
        _server.TriggerDispatcher.When(d => d.Remove(jobId)).Do(_ => isJobThere = false);
        _server.ScheduleStateStore.When(s => s.SaveAsync(Arg.Any<FlowScheduleState>())).Do(call =>
        {
            stored.State = new FlowScheduleState { JobId = jobId, CronOverride = call.Arg<FlowScheduleState>().CronOverride };
            isJobThere = true;
        });

        // Act
        var response = await _client.PutAsync($"/flows/api/schedules/{jobId}/cron", JsonBody(new { cronExpression = "0 0 * * *" }));

        // Assert - it would be active in the store and have no job, so that it neither fires nor shows on the page.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((false, "0 0 * * *"), (stored.State.IsPaused, stored.State.CronOverride));
        Assert.True(isJobThere);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("cron")]
    [InlineData("trigger")]
    public async Task Id_of_a_schedule_with_a_GUID_in_upper_case_means_the_same_schedule(string action)
    {
        // Arrange - the runtimes compare ids by character: a second schedule used to run beside the first.
        var (flowId, jobId) = FlowWithCron(ManifestCron, null);
        var sent = $"flow-{flowId.ToString("D").ToUpperInvariant()}-cron";

        // Act
        var response = action == "cron"
            ? await _client.PutAsync($"/flows/api/schedules/{sent}/cron", JsonBody(new { cronExpression = "0 0 * * *" }))
            : await _client.PostAsync($"/flows/api/schedules/{sent}/{action}", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(jobId, _server.TriggerDispatcher.ReceivedCalls().First().GetArguments()[0]);
        Assert.Equal(action == "pause" ? 2 : 1, _server.TriggerDispatcher.ReceivedCalls().Count());   // pausing also removes a job that has the id as it was sent
        await _server.ScheduleStateStore.Received(action == "trigger" ? 0 : 1).SaveAsync(Arg.Is<FlowScheduleState>(s => s.JobId == jobId));
    }

    [Fact]
    public async Task Pausing_a_schedule_under_an_id_in_upper_case_also_stops_a_job_that_was_made_with_that_id()
    {
        // Arrange - an earlier version made a second job for such an id, and the page still lists it under that id.
        var (flowId, jobId) = FlowWithCron(ManifestCron, null);
        var sent = $"flow-{flowId.ToString("D").ToUpperInvariant()}-cron";

        // Act
        var response = await _client.PostAsync($"/flows/api/schedules/{sent}/pause", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _server.TriggerDispatcher.Received(1).Remove(jobId);
        _server.TriggerDispatcher.Received(1).Remove(sent);
    }

    [Fact]
    public async Task Schedule_can_be_paused_while_the_runtime_hangs_over_another_one()
    {
        // Arrange
        var (flowId, jobId) = FlowWithCron(ManifestCron, null);
        var other = Enumerable.Range(0, 1000).Select(i => JobId(flowId, $"other{i}")).First(id => (uint)id.GetHashCode(StringComparison.Ordinal) % 64 != (uint)jobId.GetHashCode(StringComparison.Ordinal) % 64);
        var hangs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _server.TriggerDispatcher.WhenForAnyArgs(d => d.RegisterOrUpdate(default!, default, default!, default!)).Do(_ =>
        {
            hangs.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(60));
        });
        var first = Task.Run(() => _client.PutAsync($"/flows/api/schedules/{jobId}/cron", JsonBody(new { cronExpression = "0 0 * * *" })));
        await hangs.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        var paused = await _client.PostAsync($"/flows/api/schedules/{other}/pause", null).WaitAsync(TimeSpan.FromSeconds(30));
        var isFirstDone = first.IsCompleted;
        release.Set();

        // Assert
        Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
        Assert.False(isFirstDone);
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
    }

    [Fact]
    public async Task Change_that_fails_does_not_undo_the_one_that_was_sent_after_it()
    {
        // Arrange - the first request hangs in the runtime; the second one comes meanwhile.
        var (flowId, jobId) = FlowWithCron(ManifestCron, null);
        var stored = Stateful(jobId, new FlowScheduleState { JobId = jobId });
        var record = await _server.FlowStore.GetByIdAsync(flowId);
        var hangs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isSecondHere = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _server.TriggerDispatcher.WhenForAnyArgs(d => d.RegisterOrUpdate(default!, default, default!, default!)).Do(_ =>
        {
            hangs.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(60));
            throw new TimeoutException("lock");
        });
        var first = Task.Run(() => _client.PutAsync($"/flows/api/schedules/{jobId}/cron", JsonBody(new { cronExpression = "0 0 * * *" })));
        await hangs.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _server.FlowStore.GetByIdAsync(flowId).Returns(_ =>
        {
            isSecondHere.TrySetResult();
            return record;
        });

        // Act
        var second = Task.Run(() => _client.PostAsync($"/flows/api/schedules/{jobId}/pause", null));
        await isSecondHere.Task.WaitAsync(TimeSpan.FromSeconds(30));
        release.Set();
        var error = await Record.ExceptionAsync(async () => (await first).EnsureSuccessStatusCode());
        var answer = await second;

        // Assert
        Assert.NotNull(error);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.True(stored.State.IsPaused);
        Assert.Null(stored.State.CronOverride);
        _server.TriggerDispatcher.Received(1).Remove(jobId);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("cron")]
    public async Task Change_of_a_schedule_that_cannot_be_stored_changes_nothing(string action)
    {
        // Arrange - the runtime used to be told first: the caller got an error, and the schedule had changed.
        var (_, jobId) = FlowWithCron(ManifestCron, new FlowScheduleState());
        _server.ScheduleStateStore.SaveAsync(Arg.Any<FlowScheduleState>()).Returns(Task.FromException(new InvalidOperationException("away")));

        // Act
        await Record.ExceptionAsync(() => action == "cron"
            ? _client.PutAsync($"/flows/api/schedules/{jobId}/cron", JsonBody(new { cronExpression = "0 0 * * *" }))
            : _client.PostAsync($"/flows/api/schedules/{jobId}/{action}", null));

        // Assert
        Assert.Empty(_server.TriggerDispatcher.ReceivedCalls());
    }

    [Fact]
    public async Task PUT_schedules_cron_returns_400_when_cronExpression_missing()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");

        // Act
        var response = await _client.PutAsync(
            $"/flows/api/schedules/{jobId}/cron",
            JsonBody(new { other = "field" }));

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PUT_schedules_cron_returns_404_when_flow_not_found()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        _server.FlowStore.GetByIdAsync(flowId).Returns(default(FlowDefinitionRecord?));
        _server.ScheduleStateStore.GetAsync(jobId).Returns(default(FlowScheduleState?));

        // Act
        var response = await _client.PutAsync(
            $"/flows/api/schedules/{jobId}/cron",
            JsonBody(new { cronExpression = "0 * * * *" }));

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task POST_api_flows_trigger_calls_engine_TriggerAsync_and_returns_200()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(flowId);
        flow.Manifest.Returns(new FlowManifest());
        _server.Flows = new FlowRegistry(new[] { flow });

        // Act
        var response = await _client.PostAsync($"/flows/api/flows/{flowId}/trigger", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _server.FlowOrchestrator.Received(1).TriggerAsync(
            Arg.Is<ITriggerContext>(ctx => ctx!.Flow.Id == flowId && ctx.Trigger.Key == "manual"),
            Arg.Any<CancellationToken>());
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("runId", body);
    }

    [Fact]
    public async Task POST_api_flows_trigger_returns_404_when_flow_not_found()
    {
        // Arrange
        _server.Flows = new FlowRegistry(Array.Empty<IFlowDefinition>());

        // Act
        var response = await _client.PostAsync($"/flows/api/flows/{Guid.NewGuid()}/trigger", null);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await _server.FlowOrchestrator.DidNotReceive()
            .TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task POST_api_flows_trigger_returns_400_for_invalid_json_body()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(flowId);
        flow.Manifest.Returns(new FlowManifest());
        _server.Flows = new FlowRegistry(new[] { flow });
        using var content = new StringContent("not-json", Encoding.UTF8, "application/json");

        // Act
        using var response = await _client.PostAsync($"/flows/api/flows/{flowId}/trigger", content);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task POST_api_flows_trigger_with_json_body_passes_trigger_data_to_engine()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(flowId);
        flow.Manifest.Returns(new FlowManifest());
        _server.Flows = new FlowRegistry(new[] { flow });
        using var content = new StringContent("""{"orderId":42}""", Encoding.UTF8, "application/json");

        // Act
        using var response = await _client.PostAsync($"/flows/api/flows/{flowId}/trigger", content);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _server.FlowOrchestrator.Received(1).TriggerAsync(
            Arg.Is<ITriggerContext>(ctx => ctx!.Trigger.Data != null),
            Arg.Any<CancellationToken>());
    }

    private const string ManifestCron = "0 3 * * *";

    private sealed class StoredState(FlowScheduleState state)
    {
        public FlowScheduleState State { get; set; } = state;
    }

    /// <summary>Makes the state store keep what is saved.</summary>
    private StoredState Stateful(string jobId, FlowScheduleState state)
    {
        var stored = new StoredState(state);
        _server.ScheduleStateStore.GetAsync(jobId).Returns(_ => stored.State);
        _server.ScheduleStateStore.When(s => s.SaveAsync(Arg.Any<FlowScheduleState>())).Do(call => stored.State = call.Arg<FlowScheduleState>());
        return stored;
    }

    private (Guid FlowId, string JobId) FlowWithCron(string cron, FlowScheduleState? state)
    {
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        var record = new FlowDefinitionRecord { Id = flowId, Name = "Nightly", IsEnabled = true, ManifestJson = """{"triggers":{"cron":{"type":"Cron","inputs":{"cronExpression":"CRON"}}}}""".Replace("CRON", cron, StringComparison.Ordinal) };
        _server.FlowStore.GetByIdAsync(flowId).Returns(record);
        _server.FlowStore.GetAllAsync().Returns([record]);
        if (state is not null)
        {
            (state.JobId, state.FlowId, state.TriggerKey, state.FlowName) = (jobId, flowId, "cron", "Nightly");
        }

        _server.ScheduleStateStore.GetAsync(jobId).Returns(state);
        _server.ScheduleStateStore.GetAllAsync().Returns(state is null ? [] : [state]);
        return (flowId, jobId);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("0 6 * * *", "0 6 * * *")]
    [InlineData(ManifestCron, null)]
    public async Task Pause_KeepsAnOverride_AndMakesNone(string? before, string? after)
    {
        // Arrange - pausing used to store the expression of the manifest, which then won over every later deploy. The last row is one that an earlier version left behind.
        var (_, jobId) = FlowWithCron(ManifestCron, before is null ? null : new FlowScheduleState { CronOverride = before });

        // Act
        var response = await _client.PostAsync($"/flows/api/schedules/{jobId}/pause", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _server.ScheduleStateStore.Received(1).SaveAsync(Arg.Is<FlowScheduleState>(s => s.IsPaused && s.CronOverride == after));
    }

    [Fact]
    public async Task PauseThenDeployThenResume_UsesTheCronOfTheNewVersion()
    {
        // Arrange - what is saved is what the next request reads.
        var (flowId, jobId) = FlowWithCron(ManifestCron, null);
        _server.ScheduleStateStore.When(s => s.SaveAsync(Arg.Any<FlowScheduleState>())).Do(call => _server.ScheduleStateStore.GetAsync(jobId).Returns(call.Arg<FlowScheduleState>()));

        // Act
        await _client.PostAsync($"/flows/api/schedules/{jobId}/pause", null);
        var deployed = new FlowDefinitionRecord { Id = flowId, Name = "Nightly", IsEnabled = true, ManifestJson = """{"triggers":{"cron":{"type":"Cron","inputs":{"cronExpression":"30 6 * * *"}}}}""" };
        _server.FlowStore.GetByIdAsync(flowId).Returns(deployed);
        var response = await _client.PostAsync($"/flows/api/schedules/{jobId}/resume", null);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _server.TriggerDispatcher.Received(1).RegisterOrUpdate(jobId, flowId, "cron", "30 6 * * *");
    }

    [Theory]
    [InlineData(true, "0 6 * * *")]
    [InlineData(false, null)]
    public async Task Pause_WithoutPersistOverrides_DoesNotBringBackAnOverrideFromBeforeTheRestart(bool persistsOverrides, string? stored)
    {
        // Arrange - a restart without PersistOverrides has put the job back on the manifest; the row with the override is still there.
        using var server = DashboardTestServer.WithServices(s => { s.AddSingleton(new FlowSchedulerOptions { PersistOverrides = persistsOverrides }); s.AddFlowDashboard(); });
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        server.FlowStore.GetByIdAsync(flowId).Returns(new FlowDefinitionRecord { Id = flowId, Name = "Nightly", ManifestJson = """{"triggers":{"cron":{"type":"Cron","inputs":{"cronExpression":"0 3 * * *"}}}}""" });
        server.ScheduleStateStore.GetAsync(jobId).Returns(new FlowScheduleState { JobId = jobId, FlowId = flowId, FlowName = "Nightly", TriggerKey = "cron", CronOverride = "0 6 * * *" });
        server.TriggerInspector.GetJobsAsync().Returns([new RecurringTriggerInfo(jobId, ManifestCron, null, null, null, null, null)]);

        // Act
        await server.Client.PostAsync($"/flows/api/schedules/{jobId}/pause", null);
        await server.Client.PostAsync($"/flows/api/schedules/{jobId}/resume", null);

        // Assert
        await server.ScheduleStateStore.Received(1).SaveAsync(Arg.Is<FlowScheduleState>(s => s.IsPaused && s.CronOverride == stored));
        await server.ScheduleStateStore.Received(1).SaveAsync(Arg.Is<FlowScheduleState>(s => !s.IsPaused && s.CronOverride == stored));
        server.TriggerDispatcher.Received(1).RegisterOrUpdate(jobId, flowId, "cron", stored ?? ManifestCron);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task NewCron_WithoutPersistOverrides_IsForTheJobThatRuns_NotForThePauseFromBeforeTheRestart(bool persistsOverrides, bool isJobThere, bool staysPaused)
    {
        // Arrange - a restart without PersistOverrides starts a paused schedule again and leaves the row as it is. Then the job counts; without a job, or with PersistOverrides, the row does.
        using var server = DashboardTestServer.WithServices(s => { s.AddSingleton(new FlowSchedulerOptions { PersistOverrides = persistsOverrides }); s.AddFlowDashboard(); });
        var flowId = Guid.NewGuid();
        var jobId = JobId(flowId, "cron");
        server.FlowStore.GetByIdAsync(flowId).Returns(new FlowDefinitionRecord { Id = flowId, Name = "Nightly", ManifestJson = """{"triggers":{"cron":{"type":"Cron","inputs":{"cronExpression":"0 3 * * *"}}}}""" });
        server.ScheduleStateStore.GetAsync(jobId).Returns(new FlowScheduleState { JobId = jobId, FlowId = flowId, FlowName = "Nightly", TriggerKey = "cron", IsPaused = true });
        server.TriggerInspector.GetJobsAsync().Returns(isJobThere ? [new RecurringTriggerInfo(jobId, ManifestCron, null, null, null, null, null)] : []);

        // Act
        var response = await server.Client.PutAsync($"/flows/api/schedules/{jobId}/cron", JsonBody(new { cronExpression = "0 0 * * *" }));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await server.ScheduleStateStore.Received(1).SaveAsync(Arg.Is<FlowScheduleState>(s => s.IsPaused == staysPaused && s.CronOverride == "0 0 * * *"));
        server.TriggerDispatcher.Received(staysPaused ? 0 : 1).RegisterOrUpdate(jobId, flowId, "cron", "0 0 * * *");
        server.TriggerDispatcher.Received(staysPaused ? 1 : 0).Remove(jobId);
    }

    [Fact]
    public async Task ActiveSchedule_WithoutAnOverride_ShowsTheCronOfTheManifest()
    {
        // Arrange - on Service Bus another host has removed the override, and this one has not heard of it yet.
        var (_, jobId) = FlowWithCron(ManifestCron, new FlowScheduleState());
        _server.TriggerInspector.GetJobsAsync().Returns([new RecurringTriggerInfo(jobId, "0 6 * * *", null, null, null, null, null)]);

        // Act
        var body = await _client.GetStringAsync("/flows/api/schedules");

        // Assert
        Assert.Contains($"\"cron\":\"{ManifestCron}\"", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "0 6 * * *")]
    [InlineData(false, ManifestCron)]
    public async Task ActiveSchedule_WhoseRowHasItsIdInUpperCase_ShowsTheCronThatTheStoreHasForIt(bool storeIgnoresCase, string expected)
    {
        // Arrange - up to 2.3 a change was stored under the id as it was sent. SQL Server finds that row under the right id, PostgreSQL does not.
        var (flowId, jobId) = FlowWithCron(ManifestCron, null);
        var row = new FlowScheduleState { JobId = $"flow-{flowId.ToString("D").ToUpperInvariant()}-cron", FlowId = flowId, FlowName = "Nightly", TriggerKey = "cron", CronOverride = "0 6 * * *" };
        _server.ScheduleStateStore.GetAllAsync().Returns([row]);
        _server.ScheduleStateStore.GetAsync(jobId).Returns(storeIgnoresCase ? row : null);
        _server.TriggerInspector.GetJobsAsync().Returns([new RecurringTriggerInfo(jobId, "0 1 * * *", null, null, null, null, null)]);

        // Act
        var body = await _client.GetStringAsync("/flows/api/schedules");

        // Assert
        using var json = JsonDocument.Parse(body);
        Assert.Equal(expected, Assert.Single(json.RootElement.EnumerateArray().ToList()).GetProperty("cron").GetString());
    }

    [Theory]
    [InlineData("""{"triggers":{"cron":{"type":"Cron","inputs":null}}}""")]
    [InlineData("""{"triggers":{"cron":{"type":"Cron","inputs":{"cronExpression":5}}}}""")]
    [InlineData("""{"triggers":null}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task List_SurvivesAnOddManifest(string manifest)
    {
        // Arrange
        var flowId = Guid.NewGuid();
        _server.TriggerInspector.GetJobsAsync().Returns([]);
        _server.FlowStore.GetAllAsync().Returns([new FlowDefinitionRecord { Id = flowId, Name = "Odd", ManifestJson = manifest }]);
        _server.ScheduleStateStore.GetAllAsync().Returns([new FlowScheduleState { JobId = JobId(flowId, "cron"), FlowId = flowId, FlowName = "Odd", TriggerKey = "cron", IsPaused = true }]);

        // Act
        var response = await _client.GetAsync("/flows/api/schedules");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(ManifestCron)]
    [InlineData(" " + ManifestCron + " ")]
    public async Task SettingTheCronOfTheManifest_RemovesTheOverride(string cron)
    {
        // Arrange
        var (flowId, jobId) = FlowWithCron(ManifestCron, new FlowScheduleState { CronOverride = "0 6 * * *" });
        using var body = new StringContent($$"""{"cronExpression":"{{cron}}"}""", System.Text.Encoding.UTF8, "application/json");

        // Act
        var response = await _client.PutAsync($"/flows/api/schedules/{jobId}/cron", body);

        // Assert
        _server.TriggerDispatcher.Received(1).RegisterOrUpdate(jobId, flowId, "cron", ManifestCron);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _server.ScheduleStateStore.Received(1).SaveAsync(Arg.Is<FlowScheduleState>(s => s.CronOverride == null));
    }

    [Fact]
    public async Task PausedSchedule_ShowsTheCronOfTheManifest()
    {
        // Arrange
        FlowWithCron(ManifestCron, new FlowScheduleState { IsPaused = true });
        _server.TriggerInspector.GetJobsAsync().Returns([]);

        // Act
        var body = await _client.GetStringAsync("/flows/api/schedules");

        // Assert
        Assert.Contains($"\"cron\":\"{ManifestCron}\"", body, StringComparison.Ordinal);
    }
}
