// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Import;

public sealed class ImportReportRecorderTests
{
    private readonly IImportReportStore _store = Substitute.For<IImportReportStore>();
    private readonly List<ImportReportRowBatch> _written = [];

    public ImportReportRecorderTests()
        => _store.AppendRowsAsync(Arg.Do<ImportReportRowBatch>(_written.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

    [UnitTest]
    public async Task RecordAsync_MoreRowsThanTheCap_CountsEveryRowAndListsOnlyTheCap()
    {
        var recorder = new ImportReportRecorder(_store, "report", NullLogger.Instance);
        const int total = ImportReportRecorder.MaxListedRows + 25;
        for (var row = 1; row <= total; row++)
        {
            await recorder.RecordAsync(Rejected(row, "{\"name\":\"x\"}"), CancellationToken.None);
        }

        await recorder.FlushAsync(CancellationToken.None);
        var report = recorder.ApplyTo(EmptyReport());

        report.RowsRejected.Should().Be(total);
        report.Categories[ImportRowCategories.InvalidGeometry].Should().Be(total);
        report.RowsListed.Should().Be(ImportReportRecorder.MaxListedRows);
        report.RowListTruncated.Should().BeTrue();
        report.RejectedRowsTruncated.Should().BeTrue();
        _written.SelectMany(static batch => batch.Rows).Select(static row => row.SourceRow)
            .Should().Equal(Enumerable.Range(1, ImportReportRecorder.MaxListedRows).Select(static row => (int?)row));
        _written.Select(static batch => batch.FirstEntry).Should().BeInAscendingOrder().And.StartWith(1);
    }

    [UnitTest]
    public void RecordUnlisted_RowsAreCountedOnly_SaysThatTheListIsNotComplete()
    {
        var recorder = new ImportReportRecorder(_store, "report", NullLogger.Instance);

        recorder.RecordUnlisted(ImportRowCategories.UnreadableRow, 3);

        var report = recorder.ApplyTo(EmptyReport());
        report.RowsRejected.Should().Be(3);
        report.RowListTruncated.Should().BeTrue();
    }

    [UnitTest]
    public async Task RecordAsync_RowSourceOverTheRowLimit_ListsTheRowWithoutItsSource()
    {
        var recorder = new ImportReportRecorder(_store, "report", NullLogger.Instance);
        var oversized = new string('x', ImportReportRecorder.MaxRowSourceBytes + 1);

        await recorder.RecordAsync(Rejected(1, "{\"name\":\"kept\"}"), CancellationToken.None);
        await recorder.RecordAsync(Rejected(2, $"{{\"name\":\"{oversized}\"}}"), CancellationToken.None);
        await recorder.FlushAsync(CancellationToken.None);

        var rows = _written.SelectMany(static batch => batch.Rows).ToArray();
        rows.Should().HaveCount(2);
        rows[0].SourcePropertiesJson.Should().NotBeNull();
        rows[1].SourcePropertiesJson.Should().BeNull();
        recorder.ApplyTo(EmptyReport()).RejectedRowsTruncated.Should().BeTrue();
    }

    [UnitTest]
    public async Task RecordAsync_StoreFails_KeepsCountingAndStopsListing()
    {
        _store.AppendRowsAsync(Arg.Any<ImportReportRowBatch>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("store unavailable")));
        var recorder = new ImportReportRecorder(_store, "report", NullLogger.Instance);

        await recorder.RecordAsync(Rejected(1, null), CancellationToken.None);
        await recorder.FlushAsync(CancellationToken.None);
        await recorder.RecordAsync(Rejected(2, null), CancellationToken.None);

        var report = recorder.ApplyTo(EmptyReport());
        report.RowsRejected.Should().Be(2);
        report.RowsListed.Should().Be(0);
        report.RowListTruncated.Should().BeTrue();
    }

    [UnitTest]
    public async Task RecordAsync_RejectedRowWithoutItsSource_MarksTheDownloadIncomplete()
    {
        var recorder = new ImportReportRecorder(_store, "report", NullLogger.Instance);

        await recorder.RecordAsync(Rejected(1, "{\"name\":\"kept\"}"), CancellationToken.None);
        recorder.ApplyTo(EmptyReport()).RejectedRowsTruncated.Should().BeFalse();
        await recorder.RecordAsync(Rejected(2, null) with { SourceOmitted = true }, CancellationToken.None);
        await recorder.FlushAsync(CancellationToken.None);

        var report = recorder.ApplyTo(EmptyReport());
        report.RowsListed.Should().Be(2);
        report.RejectedRowsTruncated.Should().BeTrue();
    }

    private static ImportRowIssue Rejected(int row, string? properties) => new()
    {
        SourceRow = row,
        Category = ImportRowCategories.InvalidGeometry,
        Action = ImportRowActions.Rejected,
        Reason = "The geometry is invalid and could not be repaired into a valid shape.",
        SourcePropertiesJson = properties,
    };

    private static ImportReport EmptyReport() => new()
    {
        ReportId = "report",
        Dataset = new ImportReportDataset { Table = "parcels" },
        SourceName = "parcels.csv",
        SourceKind = "file",
        LoadMode = nameof(ImportLoadMode.Append),
        StartedAt = DateTimeOffset.UnixEpoch,
    };
}
