// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Honua.ControlPlane;

// While a serving task runs a job, ECS must not pick that task for scale-in. The ECS agent protects the task
// through its task-protection endpoint (the task role needs ecs:UpdateTaskProtection). Protection also holds back
// a rolling update, and CloudFormation fails an update after three hours, so it is a short lease: extended while
// this task's deployment is the service's current one, and left to run out once a newer deployment replaces it.
// Outside ECS the agent endpoint is absent and holds do nothing. Protection is best effort: a refused or failed
// call is logged and the job runs regardless.
internal sealed partial class EcsTaskScaleInProtection(
    ILogger logger,
    TaskDeploymentWatch deployment,
    HttpMessageHandler? agentHandler = null) : IDisposable
{
    internal const string AgentUriVariable = "ECS_AGENT_URI";
    private const string NoReason = "not given";

    // Two hours lets most long jobs finish and leaves an hour of the three for start-up, draining and settling.
    internal static readonly TimeSpan MaxLease = TimeSpan.FromHours(2);
    internal static readonly TimeSpan RenewalInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    private readonly Uri? _stateEndpoint = ResolveStateEndpoint(Environment.GetEnvironmentVariable(AgentUriVariable));
    private readonly HttpClient _agent = new(agentHandler ?? CreateAgentHandler()) { Timeout = TimeSpan.FromSeconds(5) };
    private readonly TimeProvider _clock = deployment.Clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private bool _maintaining;
    private int _activeHolds;
    private DateTimeOffset _heldSince;
    private DateTimeOffset _neededUntil;
    private DateTimeOffset _renewAt;
    private DateTimeOffset _protectedUntil = DateTimeOffset.MinValue;

    // Later than _protectedUntil when the answer to a request was lost: ECS may have applied it.
    private DateTimeOffset _possiblyProtectedUntil = DateTimeOffset.MinValue;

    internal Uri? StateEndpoint { get; init; }

    private Uri? Endpoint => StateEndpoint ?? _stateEndpoint;

    public async Task<IAsyncDisposable> HoldAsync(TimeSpan jobDuration)
    {
        if (Endpoint is null)
        {
            return NoHold.Instance;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = _clock.GetUtcNow();
            if (_activeHolds++ == 0)
            {
                _heldSince = now;
                _neededUntil = now;
            }

            var needed = now + jobDuration + ExpiryMargin;
            _neededUntil = needed > _neededUntil ? needed : _neededUntil;
            await ExtendAsync().ConfigureAwait(false);
            StartMaintenance();
        }
        finally
        {
            _gate.Release();
        }

        return new Hold(this);
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        _agent.Dispose();
        _gate.Dispose();
    }

    // Extends the lease of a running job, or repeats a clear that failed. True while there is more to do.
    private async Task<bool> MaintainAsync()
    {
        await _gate.WaitAsync(_stopping.Token).ConfigureAwait(false);
        try
        {
            if (_activeHolds > 0 && _clock.GetUtcNow() >= _renewAt)
            {
                await ExtendAsync().ConfigureAwait(false);
            }
            else if (_activeHolds == 0 && MayBeProtected)
            {
                await ClearAsync().ConfigureAwait(false);
            }

            _maintaining = _activeHolds > 0 || MayBeProtected;
            return _maintaining;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool MayBeProtected => _possiblyProtectedUntil > _clock.GetUtcNow();

    private void StartMaintenance()
    {
        if (!_maintaining)
        {
            _maintaining = true;
            _ = RunMaintenanceAsync(_stopping.Token);
        }
    }

    private async Task RunMaintenanceAsync(CancellationToken stopping)
    {
        try
        {
            do
            {
                await Task.Delay(MaintenanceInterval, _clock, stopping).ConfigureAwait(false);
            }
            while (await MaintainAsync().ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            // Disposal ends the loop; a protection still set runs out by itself.
        }
    }

    private async Task ExtendAsync()
    {
        var state = await deployment.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        _renewAt = now + RenewalInterval;
        var limit = LeaseStart(state) + MaxLease;
        var until = _neededUntil < limit ? _neededUntil : limit;
        var minutes = (int)Math.Floor((until - now).TotalMinutes);
        if (minutes < 1 || until <= _protectedUntil)
        {
            return;
        }

        var answer = await SetProtectionAsync(minutes).ConfigureAwait(false);
        if (answer is AgentAnswer.Accepted)
        {
            _protectedUntil = _possiblyProtectedUntil = until;
        }
        else if (answer is AgentAnswer.Lost)
        {
            _possiblyProtectedUntil = until;
        }
    }

    // A task that cannot read its deployment state counts from its first running job, so an update still ends.
    private DateTimeOffset LeaseStart(TaskDeploymentState state)
        => deployment.LastCurrentAt is { } current && (state is not TaskDeploymentState.Unknown || current > _heldSince)
            ? current
            : _heldSince;

    private async Task ReleaseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (--_activeHolds == 0)
            {
                await ClearAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ClearAsync()
    {
        _protectedUntil = DateTimeOffset.MinValue;
        if (await SetProtectionAsync(expiryMinutes: null).ConfigureAwait(false) is AgentAnswer.Accepted)
        {
            _possiblyProtectedUntil = DateTimeOffset.MinValue;
        }
    }

    private async Task<AgentAnswer> SetProtectionAsync(int? expiryMinutes)
    {
        var body = expiryMinutes is { } minutes
            ? $"{{\"ProtectionEnabled\":true,\"ExpiresInMinutes\":{minutes.ToString(CultureInfo.InvariantCulture)}}}"
            : "{\"ProtectionEnabled\":false}";
        try
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _agent.PutAsync(Endpoint, content, CancellationToken.None).ConfigureAwait(false);
            var answer = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (response.IsSuccessStatusCode && ReportsProtection(answer))
            {
                return AgentAnswer.Accepted;
            }

            LogRefusal(expiryMinutes, (int)response.StatusCode, RefusalReason(answer));
            return (int)response.StatusCode >= 500 ? AgentAnswer.Lost : AgentAnswer.Refused;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            ProtectionUnavailable(logger, expiryMinutes is not null, exception);
            return AgentAnswer.Lost;
        }
    }

    // The agent answers 200 with a "failure" object when ECS declines, for example with DEPLOYMENT_BLOCKED.
    private static bool ReportsProtection(string body)
    {
        using var answer = JsonDocument.Parse(body);
        return answer.RootElement.ValueKind == JsonValueKind.Object && answer.RootElement.TryGetProperty("protection", out _);
    }

    private static string RefusalReason(string body)
    {
        try
        {
            using var answer = JsonDocument.Parse(body);
            return Text(answer.RootElement, "failure", "Reason") ?? Text(answer.RootElement, "error", "Code") ?? NoReason;
        }
        catch (JsonException)
        {
            return NoReason;
        }
    }

    private static string? Text(JsonElement answer, string section, string name)
        => answer.ValueKind == JsonValueKind.Object
            && answer.TryGetProperty(section, out var details) && details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    private void LogRefusal(int? expiryMinutes, int statusCode, string reason)
    {
        var enable = expiryMinutes is not null;
        if (reason.StartsWith("AccessDenied", StringComparison.Ordinal))
        {
            ProtectionDenied(logger, enable, reason);
            return;
        }

        ProtectionRefused(logger, enable, statusCode, reason);
    }

    internal static HttpClientHandler CreateAgentHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
    };

    private static Uri? ResolveStateEndpoint(string? agentUri)
        => Uri.TryCreate(agentUri, UriKind.Absolute, out var root)
            ? new Uri(root.ToString().TrimEnd('/') + "/task-protection/v1/state")
            : null;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "ECS did not set task scale-in protection (enable: {Enable}, status {StatusCode}, reason {Reason}).")]
    private static partial void ProtectionRefused(ILogger logger, bool enable, int statusCode, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "ECS denied setting task scale-in protection (enable: {Enable}, reason {Reason}); check that the task role allows ecs:UpdateTaskProtection.")]
    private static partial void ProtectionDenied(ILogger logger, bool enable, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The ECS agent could not be reached to set task scale-in protection (enable: {Enable}).")]
    private static partial void ProtectionUnavailable(ILogger logger, bool enable, Exception exception);

    private enum AgentAnswer
    {
        Accepted,
        Refused,
        Lost,
    }

    private sealed class Hold(EcsTaskScaleInProtection owner) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
            => Interlocked.Exchange(ref _released, 1) == 0 ? new ValueTask(owner.ReleaseAsync()) : ValueTask.CompletedTask;
    }

    internal sealed class NoHold : IAsyncDisposable
    {
        public static readonly NoHold Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
