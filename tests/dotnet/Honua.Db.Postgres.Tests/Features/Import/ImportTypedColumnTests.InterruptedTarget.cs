// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task TryHoldTargetAsync_AfterAReplaceCommitted_SaysWhetherTheStoppedJobCommittedIt()
    {
        var dataset = await CreateKeyedDatasetAsync("interrupted_commit");
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(Parcels((10, "a")))))
        {
            (await dataset.Service.ImportFileAsync(dataset.Request(stream, ImportLoadMode.Replace) with { ReportId = "job-committed" }))
                .Success.Should().BeTrue();
        }

        await using (var committed = await dataset.Service.TryHoldTargetAsync(dataset.Job("job-committed"), CancellationToken.None))
        {
            committed.Should().NotBeNull();
            committed!.DataCommitted.Should().BeTrue();
        }

        await using var other = await dataset.Service.TryHoldTargetAsync(dataset.Job("job-other"), CancellationToken.None);
        other!.DataCommitted.Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task TryHoldTargetAsync_WhileAnImportSessionHoldsTheTarget_ReturnsNull()
    {
        var dataset = await CreateKeyedDatasetAsync("interrupted_live");
        var created = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((10, "a")));
        await using var live = await fixture.DataSource.OpenConnectionAsync();
        await using (var hold = live.CreateCommand())
        {
            hold.CommandText = "SELECT pg_advisory_lock(hashtextextended(@key, 0))";
            hold.Parameters.AddWithValue("key", $"honua.file-import.replace:{dataset.Schema}.{created.PhysicalTableName}");
            await hold.ExecuteNonQueryAsync();
        }

        await using var held = await dataset.Service.TryHoldTargetAsync(dataset.Job("job-live"), CancellationToken.None);
        held.Should().BeNull();
    }
}
