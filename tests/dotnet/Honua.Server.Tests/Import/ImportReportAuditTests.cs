// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Import;

public sealed class ImportReportAuditTests
{
    private readonly List<AuditEvent> _audited = [];

    [UnitTest]
    public async Task ImportFileAsync_RowsRejected_AuditsTheCompletedImportInUserTerms()
    {
        var importer = CreateImporter();
        ImportsEightRowsAndRejectsTwo(importer.Inner);

        await importer.Reporting.ImportFileAsync(Request(), progress: null);

        var audit = _audited.Should().ContainSingle().Subject;
        audit.Action.Should().Be(ImportAuditRecord.Completed);
        audit.Outcome.Should().Be(AuditOutcome.Success);
        audit.Actor.Should().Be("oidc:subject:https%3A%2F%2Flogin.example.org%2F:auth0%7C65f0c1");
        audit.ActorType.Should().Be(AuditActorType.UserId);
        audit.ResourceId.Should().Be("honua_data.parcels");
        using var details = JsonDocument.Parse(audit.Details);
        details.RootElement.GetProperty("fileName").GetString().Should().Be("parcels.csv");
        details.RootElement.GetProperty("dataset").GetString().Should().Be("honua_data.parcels");
        details.RootElement.GetProperty("rowsStored").GetInt32().Should().Be(8);
        details.RootElement.GetProperty("rowsRejected").GetInt32().Should().Be(2);
        details.RootElement.GetProperty("outcome").GetString().Should().Be(ImportReportOutcomes.SucceededWithIssues);
        details.RootElement.GetProperty("actorName").GetString().Should().Be("Leilani Kahale");
        details.RootElement.GetProperty("actorSubject").GetString().Should().Be("auth0|65f0c1");
    }

    [UnitTest]
    public async Task ImportFileAsync_ImporterThrows_AuditsAFailedImport()
    {
        var importer = CreateImporter();
        importer.Inner.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<IProgress<ImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ImportResult>(new InvalidOperationException("disk full")));

        var import = () => importer.Reporting.ImportFileAsync(Request(), progress: null);

        await import.Should().ThrowAsync<InvalidOperationException>();
        var audit = _audited.Should().ContainSingle().Subject;
        audit.Action.Should().Be(ImportAuditRecord.Failed);
        audit.Outcome.Should().Be(AuditOutcome.Failure);
    }

    [UnitTest]
    public async Task ImportFileAsync_StartedWithAnApiKey_AuditsTheApiKeyActor()
    {
        var importer = CreateImporter();
        ImportsEightRowsAndRejectsTwo(importer.Inner);

        await importer.Reporting.ImportFileAsync(
            Request() with { RequestedBy = "api-key:7f3a", RequestedByType = AuditActorType.ApiKey },
            progress: null);

        var audit = _audited.Should().ContainSingle().Subject;
        audit.Actor.Should().Be("api-key:7f3a");
        audit.ActorType.Should().Be(AuditActorType.ApiKey);
    }

    private (IFileImportService Inner, IFileImportService Reporting) CreateImporter()
    {
        var inner = Substitute.For<IFileImportService>();
        var audit = Substitute.For<IAuditLog>();
        audit.RecordAsync(Arg.Do<AuditEvent>(_audited.Add), Arg.Any<CancellationToken>()).Returns("audit-1");
        var services = new ServiceCollection()
            .AddSingleton(Substitute.For<IImportReportStore>())
            .AddSingleton(audit)
            .AddSingleton<ILogger<ReportingFileImportService>>(NullLogger<ReportingFileImportService>.Instance)
            .BuildServiceProvider();
        return (inner, ReportingFileImportService.Decorate(services, inner));
    }

    private static void ImportsEightRowsAndRejectsTwo(IFileImportService inner)
        => inner.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<IProgress<ImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var recorder = call.Arg<ImportRequest>().RowRecorder!;
                foreach (var row in new[] { 3, 7 })
                {
                    await recorder.RecordAsync(new ImportRowIssue
                    {
                        SourceRow = row,
                        Category = ImportRowCategories.InvalidGeometry,
                        Action = ImportRowActions.Rejected,
                        Reason = "The geometry is invalid and could not be repaired into a valid shape.",
                    }, CancellationToken.None);
                }

                return new ImportResult { Success = true, FeatureCount = 8, TableName = "parcels", Format = SupportedFileFormat.Csv };
            });

    private static ImportRequest Request() => new()
    {
        FileName = "parcels.csv",
        TableName = "parcels",
        TargetSchema = "honua_data",
        RequestedBy = "oidc:subject:https%3A%2F%2Flogin.example.org%2F:auth0%7C65f0c1",
        RequestedByType = AuditActorType.UserId,
        RequestedByName = "Leilani Kahale",
        RequestedBySubject = "auth0|65f0c1",
    };
}
