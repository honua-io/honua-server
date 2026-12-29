// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;

namespace Honua.Infrastructure.Scene;

// Carries the lease admitted for the current scope to the executor that runs the job. A job that
// reaches an executor without one, such as a publish outside HTTP, is admitted when it starts.
internal sealed class SceneJobBudget(SceneJobAdmissionControl control) : IAsyncDisposable
{
    private SceneJobLease? _admitted;

    public long MaxSourceBytes => control.Budgets.MaxSourceBytes;

    public async Task AdmitAsync(SceneJobSource source, CancellationToken cancellationToken)
    {
        var lease = await control.AdmitAsync(source, cancellationToken).ConfigureAwait(false);
        try
        {
            Attach(lease);
        }
        catch
        {
            await lease.CloseAsync(SceneJobOutcome.Cancelled).ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync()
        => new(ReleaseUnstartedAsync(SceneJobOutcome.Cancelled));

    public SceneJobLease Admitted
        => _admitted ?? throw new InvalidOperationException("The scene job must be admitted before its source is prepared.");

    public Task RenewAdmittedAsync(SceneJobSource source, CancellationToken cancellationToken)
        => _admitted?.RenewAsync(source, cancellationToken) ?? Task.CompletedTask;

    // Bounds the work between admission and start, such as reading an upload, because the job holds
    // capacity during it. Every call for one job draws on the same allowance.
    public async Task<T> PrepareAsync<T>(Func<CancellationToken, Task<T>> prepare, CancellationToken cancellationToken)
    {
        var lease = Admitted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(lease.PreparationTimeLeft);
        try
        {
            return await lease.RunHoldingSourceAsync(prepare, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw lease.RefusePreparation();
        }
    }

    public void Attach(SceneJobLease lease)
    {
        if (Interlocked.CompareExchange(ref _admitted, lease, null) is not null)
        {
            throw new InvalidOperationException("This scope already holds an admitted scene job.");
        }
    }

    public SceneJobLease? Detach() => Interlocked.Exchange(ref _admitted, null);

    public Task ReleaseUnstartedAsync(SceneJobOutcome outcome)
        => Detach()?.CloseAsync(outcome) ?? Task.CompletedTask;

    public SceneLimitExceededException RefuseSource(SceneSourceKind sourceKind, long maximum, long? requested)
        => control.Refuse(sourceKind, new SceneLimitDiagnostic(SceneLimit.SourceBytes, maximum, requested));

    public async Task<T> RunAsync<T>(
        SceneJobSource source,
        Func<SceneJobLease, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        var admitted = Detach();
        var lease = admitted ?? await control.AdmitAsync(source, cancellationToken).ConfigureAwait(false);
        var outcome = SceneJobOutcome.Failed;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await (admitted?.RenewAsync(source, cancellationToken) ?? Task.CompletedTask).ConfigureAwait(false);
            lease.Start();
            deadline.CancelAfter(lease.MaxDuration);
            var result = await lease.RunHoldingSourceAsync(token => work(lease, token), deadline.Token).ConfigureAwait(false);
            outcome = SceneJobOutcome.Published;
            return result;
        }
        catch (SceneLimitExceededException)
        {
            outcome = SceneJobOutcome.LimitExceeded;
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = SceneJobOutcome.Cancelled;
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            outcome = SceneJobOutcome.LimitExceeded;
            throw lease.RefuseDuration();
        }
        finally
        {
            await lease.CloseAsync(outcome).ConfigureAwait(false);
        }
    }
}
