// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Configurable <see cref="IDatabaseMigrationRunner"/> stub with invocation recording for unit and component tests.
/// </summary>
public sealed class StubDatabaseMigrationRunner : IDatabaseMigrationRunner
{
    private readonly Lock _gate = new();
    private readonly List<string> _plannedConnectionStrings = [];
    private readonly List<string> _runConnectionStrings = [];

    public DatabaseMigrationPlan Plan { get; set; } = DatabaseMigrationPlan.Succeeded();

    public DatabaseMigrationResult Result { get; set; } = DatabaseMigrationResult.Succeeded();

    public Func<string, Assembly, CancellationToken, Task<DatabaseMigrationPlan>>? OnPlanAsync { get; set; }

    public Func<string, Assembly, CancellationToken, Task<DatabaseMigrationResult>>? OnRunAsync { get; set; }

    public IReadOnlyList<string> PlannedConnectionStrings
    {
        get
        {
            lock (_gate)
            {
                return _plannedConnectionStrings.ToArray();
            }
        }
    }

    public IReadOnlyList<string> RunConnectionStrings
    {
        get
        {
            lock (_gate)
            {
                return _runConnectionStrings.ToArray();
            }
        }
    }

    public int PlanCallCount => PlannedConnectionStrings.Count;

    public int RunCallCount => RunConnectionStrings.Count;

    public Task<DatabaseMigrationPlan> PlanMigrationsAsync(
        string connectionString,
        Assembly migrationsAssembly,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _plannedConnectionStrings.Add(connectionString);
        }

        if (OnPlanAsync is not null)
        {
            return OnPlanAsync(connectionString, migrationsAssembly, cancellationToken);
        }

        return Task.FromResult(Plan);
    }

    public Task<DatabaseMigrationResult> RunMigrationsAsync(
        string connectionString,
        Assembly migrationsAssembly,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _runConnectionStrings.Add(connectionString);
        }

        if (OnRunAsync is not null)
        {
            return OnRunAsync(connectionString, migrationsAssembly, cancellationToken);
        }

        return Task.FromResult(Result);
    }
}
