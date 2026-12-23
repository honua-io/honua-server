// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

internal static class SceneJobTestSupport
{
    public static SceneJobAdmissionControl CreateControl(SceneBudgetOptions? budgets = null, ISceneJobLedger? ledger = null)
        => new(
            Options.Create(new SceneGenerationServerOptions { Budgets = budgets ?? new SceneBudgetOptions() }),
            NullLogger<SceneJobAdmissionControl>.Instance,
            ledger ?? new RecordingSceneJobLedger());

    public static SceneJobBudget CreateBudget(SceneBudgetOptions? budgets = null, ISceneJobLedger? ledger = null)
        => new(CreateControl(budgets, ledger));

    public static Task<SceneJobLease> AdmitAsync(SceneBudgetOptions? budgets = null, ISceneJobLedger? ledger = null)
        => CreateControl(budgets, ledger).AdmitAsync(
            new SceneJobSource(SceneSourceKind.Archive, Bytes: 0), CancellationToken.None);
}

internal sealed class RecordingSceneJobLedger : ISceneJobLedger
{
    public List<SceneJobReservation> Reservations { get; } = [];

    public List<SceneOutputReservation> Outputs { get; } = [];

    public List<SceneJobClosure> Closures { get; } = [];

    public SceneLimitDiagnostic? CapacityRefusal { get; set; }

    public SceneLimitDiagnostic? OutputRefusal { get; set; }

    public Exception? Failure { get; set; }

    public Task<SceneLimitDiagnostic?> ReserveCapacityAsync(
        SceneJobReservation reservation, SceneLedgerLimits limits, CancellationToken cancellationToken)
    {
        Reservations.Add(reservation);
        return Failure is null
            ? Task.FromResult(CapacityRefusal)
            : Task.FromException<SceneLimitDiagnostic?>(Failure);
    }

    public Task<SceneLimitDiagnostic?> ReserveOutputAsync(
        SceneOutputReservation reservation, SceneLedgerLimits limits, CancellationToken cancellationToken)
    {
        Outputs.Add(reservation);
        return Task.FromResult(OutputRefusal);
    }

    public Task CloseAsync(SceneJobClosure closure, CancellationToken cancellationToken)
    {
        Closures.Add(closure);
        return Task.CompletedTask;
    }

    public SceneUsage Usage { get; set; } = new();

    public bool OutputServed { get; set; }

    public Exception? ServedCheckFailure { get; set; }

    public Task<SceneUsage> ReadUsageAsync(CancellationToken cancellationToken)
        => Failure is null ? Task.FromResult(Usage) : Task.FromException<SceneUsage>(Failure);

    public Task<bool> TryClaimRolledBackOutputAsync(Guid jobId, CancellationToken cancellationToken)
        => ServedCheckFailure is null ? Task.FromResult(!OutputServed) : Task.FromException<bool>(ServedCheckFailure);

    public Task<IReadOnlyList<SceneStoredOutput>> ListReclaimableOutputAsync(
        TimeSpan grace, int maxRows, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SceneStoredOutput>>([]);

    public Task<bool> TryClaimUnservedOutputAsync(Guid jobId, TimeSpan grace, CancellationToken cancellationToken)
        => Task.FromResult(false);

    public Task MarkReclaimedAsync(Guid jobId, CancellationToken cancellationToken) => Task.CompletedTask;
}
