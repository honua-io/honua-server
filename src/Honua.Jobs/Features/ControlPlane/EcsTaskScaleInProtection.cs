// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.ControlPlane;

// While a serving task runs a job, ECS service autoscaling must not pick that task for scale-in. The ECS agent
// protects the task through its task-protection endpoint (the task role needs ecs:UpdateTaskProtection) and the
// protection expires by itself if the task dies first. Outside ECS the agent endpoint is absent and holds do
// nothing. Protection is best effort: a refused or failed call is logged and the job runs regardless.
internal sealed partial class EcsTaskScaleInProtection(
    ILogger logger,
    HttpMessageHandler? agentHandler = null) : IDisposable
{
    internal const string AgentUriVariable = "ECS_AGENT_URI";
    private const int MaxExpiryMinutes = 2880;
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    private readonly Uri? _stateEndpoint = ResolveStateEndpoint(Environment.GetEnvironmentVariable(AgentUriVariable));
    private readonly HttpClient _agent = new(agentHandler ?? CreateAgentHandler()) { Timeout = TimeSpan.FromSeconds(5) };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _activeHolds;
    private DateTimeOffset _protectedUntil = DateTimeOffset.MinValue;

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
            _activeHolds++;
            var needed = DateTimeOffset.UtcNow + jobDuration + ExpiryMargin;
            if (needed > _protectedUntil)
            {
                var minutes = (int)Math.Min(MaxExpiryMinutes, Math.Ceiling((needed - DateTimeOffset.UtcNow).TotalMinutes));
                if (await SetProtectionAsync(minutes).ConfigureAwait(false))
                {
                    _protectedUntil = DateTimeOffset.UtcNow.AddMinutes(minutes);
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        return new Hold(this);
    }

    public void Dispose()
    {
        _agent.Dispose();
        _gate.Dispose();
    }

    private async Task ReleaseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (--_activeHolds == 0)
            {
                await SetProtectionAsync(expiryMinutes: null).ConfigureAwait(false);
                _protectedUntil = DateTimeOffset.MinValue;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> SetProtectionAsync(int? expiryMinutes)
    {
        var body = expiryMinutes is { } minutes
            ? $"{{\"ProtectionEnabled\":true,\"ExpiresInMinutes\":{minutes.ToString(CultureInfo.InvariantCulture)}}}"
            : "{\"ProtectionEnabled\":false}";
        try
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _agent.PutAsync(Endpoint, content, CancellationToken.None).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            ProtectionRefused(logger, expiryMinutes is not null, (int)response.StatusCode);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            ProtectionUnavailable(logger, expiryMinutes is not null, exception);
        }

        return false;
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
        Message = "The ECS agent refused to set task scale-in protection (enable: {Enable}, status {StatusCode}); check that the task role allows ecs:UpdateTaskProtection.")]
    private static partial void ProtectionRefused(ILogger logger, bool enable, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The ECS agent could not be reached to set task scale-in protection (enable: {Enable}).")]
    private static partial void ProtectionUnavailable(ILogger logger, bool enable, Exception exception);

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
