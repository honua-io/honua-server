// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ControlPlane;

internal enum TaskDeploymentState
{
    Unknown,
    Current,
    Superseded,
}

internal interface ITaskDeploymentProbe
{
    Task<TaskDeploymentState> ReadAsync(CancellationToken cancellationToken);
}

// Claim loops poll every few seconds and share one answer, so the platform is asked at most once per interval.
// A failed read never turns a superseded task back into a claiming one; only a positive answer does.
internal sealed partial class TaskDeploymentWatch(ILogger logger, TimeProvider? clock = null) : IDisposable
{
    internal static readonly TimeSpan ReadInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _nextReadAt = DateTimeOffset.MinValue;
    private bool _readFailed;

    internal TimeProvider Clock { get; } = clock ?? TimeProvider.System;

    internal ITaskDeploymentProbe? Probe { get; set; }

    internal DateTimeOffset? LastCurrentAt { get; private set; }

    private TaskDeploymentState State { get; set; }

    public async Task<TaskDeploymentState> ReadAsync(CancellationToken cancellationToken)
    {
        if (Probe is not { } probe)
        {
            return TaskDeploymentState.Unknown;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Clock.GetUtcNow() >= _nextReadAt)
            {
                await RefreshAsync(probe, cancellationToken).ConfigureAwait(false);
                _nextReadAt = Clock.GetUtcNow() + ReadInterval;
            }

            return State;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task RefreshAsync(ITaskDeploymentProbe probe, CancellationToken cancellationToken)
    {
        var askedAt = Clock.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeout);
        var answer = TaskDeploymentState.Unknown;
        try
        {
            answer = await probe.ReadAsync(timeout.Token).ConfigureAwait(false);
            _readFailed = false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            if (!_readFailed)
            {
                DeploymentUnreadable(logger, exception);
            }

            _readFailed = true;
        }

        if (answer is TaskDeploymentState.Current)
        {
            LastCurrentAt = askedAt;
        }

        if (answer is TaskDeploymentState.Superseded && State is not TaskDeploymentState.Superseded)
        {
            DeploymentSuperseded(logger);
        }

        if (answer is not TaskDeploymentState.Unknown || State is not TaskDeploymentState.Superseded)
        {
            State = answer;
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "A newer deployment is replacing this task; it claims no more jobs and finishes the ones it runs.")]
    private static partial void DeploymentSuperseded(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "This task could not read its deployment state; it keeps claiming jobs, and scale-in protection ends at its limit. Check that the task role allows ecs:DescribeTasks and ecs:DescribeServices.")]
    private static partial void DeploymentUnreadable(ILogger logger, Exception exception);
}
