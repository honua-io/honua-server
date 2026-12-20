// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Scene;

// Carries the lease admitted for the current scope to the executor that runs the job. A job that
// reaches an executor without one, such as a publish outside HTTP, is admitted when it starts.
internal sealed class SceneJobBudget(SceneJobAdmissionControl control)
{
    private SceneJobLease? _admitted;

    // Applies the per-job and instance limits without a deployment ledger.
    public static SceneJobBudget WithoutLedger(IOptions<SceneGenerationServerOptions> options)
        => new(new SceneJobAdmissionControl(options, NullLogger<SceneJobAdmissionControl>.Instance));

    public async Task AdmitAsync(SceneJobSource source, CancellationToken cancellationToken)
        => Attach(await control.AdmitAsync(source, cancellationToken).ConfigureAwait(false));

    public Task RenewAdmittedAsync(SceneJobSource source, CancellationToken cancellationToken)
        => _admitted?.RenewAsync(source, cancellationToken) ?? Task.CompletedTask;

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
            if (admitted is not null)
            {
                await lease.RenewAsync(source, cancellationToken).ConfigureAwait(false);
            }

            lease.Start();
            deadline.CancelAfter(lease.MaxDuration);
            var result = await work(lease, deadline.Token).ConfigureAwait(false);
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
