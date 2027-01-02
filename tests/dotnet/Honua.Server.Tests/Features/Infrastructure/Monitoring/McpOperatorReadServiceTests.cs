// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class McpOperatorReadServiceTests
{
    private static readonly ClaimsPrincipal AdminPrincipal = new(
        new ClaimsIdentity([new Claim(ClaimTypes.Name, "ops-admin"), new Claim(ClaimTypes.Role, "admin")], "TestAuth"));

    private static readonly ClaimsPrincipal ReadPrincipal = new(
        new ClaimsIdentity([new Claim(ClaimTypes.Name, "ops-reader"), new Claim(AdminApiKeyPermission.PermissionClaimType, "admin:read")], "ApiKey"));

    private static ImportListEntry Entry(string importId, string status) => new(importId, status) { StartedAt = DateTimeOffset.UnixEpoch };

    [UnitTest]
    public async Task ListImportsAsync_ReturnsOnlyImportsVisibleToTenant()
    {
        var service = ImportService(
            [Entry("imp-a", "Failed"), Entry("imp-b", "Succeeded"), Entry("no-job-left", "Failed")],
            [
                ImportJob(new() { Id = "imp-a", TenantId = "tenant-a", Status = ExecutionJobStatus.Failed, Error = "Missing CRS" }),
                ImportJob(new() { Id = "imp-b", TenantId = "tenant-b", Status = ExecutionJobStatus.Succeeded }),
            ]);

        var result = await service.ListImportsAsync(AdminPrincipal, new McpListImportsArgument(), CancellationToken.None);

        result.GetProperty("importCount").GetInt32().Should().Be(1);
        var item = result.GetProperty("imports")[0];
        item.GetProperty("jobId").GetString().Should().Be("imp-a");
        item.GetProperty("errorMessage").GetString().Should().Be("Missing CRS");
    }

    [UnitTest]
    public async Task ListImportsAsync_FailedImport_GivesItsErrorCodeAndCorrelationId()
    {
        var service = ImportService(
            [Entry("job-a", "Failed")],
            [ImportJob(new ImportJobFixture { Id = "job-a", TenantId = "tenant-a", Status = ExecutionJobStatus.Failed }) with
            {
                ErrorCode = "object_forbidden",
                Audit = new OperationAuditInfo { TenantId = "tenant-a", CorrelationId = "corr-a" },
            }]);

        var result = await service.ListImportsAsync(AdminPrincipal, new McpListImportsArgument(), CancellationToken.None);

        result.GetProperty("imports")[0].GetProperty("errorCode").GetString().Should().Be("object_forbidden");
        result.GetProperty("imports")[0].GetProperty("correlationId").GetString().Should().Be("corr-a");
    }

    [UnitTest]
    public async Task ListImportsAsync_ImportWithoutAJob_NamesItsDatasetAndItsRejectedRows()
    {
        var service = ImportService([Entry("imp-a", "Succeeded") with { Report = SampleReport() }], []);

        var item = (await service.ListImportsAsync(AdminPrincipal, new McpListImportsArgument(), CancellationToken.None)).GetProperty("imports")[0];

        item.GetProperty("reportId").GetString().Should().Be("imp-a");
        item.GetProperty("dataset").GetProperty("table").GetString().Should().Be("parcels");
        item.GetProperty("sourceName").GetString().Should().Be("parcels.geojson");
        item.GetProperty("outcome").GetString().Should().Be("succeeded-with-issues");
        item.GetProperty("rowsRejected").GetInt32().Should().Be(2);
        (item.TryGetProperty("jobId", out var jobId) && jobId.ValueKind != JsonValueKind.Null).Should().BeFalse("it ran during its request");
    }

    [UnitTest]
    public async Task ListImportsAsync_CursorThatIsNotFromAnEarlierAnswer_IsRefused()
    {
        var service = ImportService([], []);

        var act = () => service.ListImportsAsync(AdminPrincipal, new McpListImportsArgument { Cursor = "imp-a" }, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>().WithMessage("*nextCursor*");
    }

    private static McpOperatorReadService ImportService(ImportListEntry[] imports, ExecutionJobRecord[] jobs)
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => jobs.SingleOrDefault(job => job.OperationId == call.Arg<string>()));
        return BuildAuthorizedService(services =>
        {
            services.AddSingleton<IImportReportStore>(new StubImportReportStore(SampleReport(), []) { Imports = imports });
            services.AddSingleton(jobStore);
            services.AddSingleton(TenantContextFor("tenant-a"));
        });
    }

    [UnitTest]
    public async Task GetImportReportAsync_PagesRejectedRowsAndHidesForeignTenant()
    {
        var reportStore = BuildSampleReportStore();
        var service = BuildAuthorizedService(services =>
        {
            services.AddSingleton<IImportReportStore>(reportStore);
            services.AddSingleton(TenantContextFor("tenant-a"));
        });

        var page1 = await service.GetImportReportAsync(
            AdminPrincipal,
            new McpGetImportReportArgument { ReportId = "imp-a", Action = "rejected", Offset = 0, Limit = 1 },
            CancellationToken.None);

        page1.GetProperty("totalRows").GetInt32().Should().Be(2);
        page1.GetProperty("nextOffset").GetInt32().Should().Be(1);
        page1.GetProperty("rows")[0].GetProperty("reason").GetString().Should().Be("Invalid polygon");

        var foreignService = BuildAuthorizedService(services =>
        {
            services.AddSingleton<IImportReportStore>(reportStore);
            services.AddSingleton(TenantContextFor("tenant-b"));
        });
        var act = () => foreignService.GetImportReportAsync(
            AdminPrincipal,
            new McpGetImportReportArgument { ReportId = "imp-a" },
            CancellationToken.None);
        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    public async Task ImportTools_SourceValues_AreQuotedToAFullAdministratorOnly()
    {
        const string value = "row-value";
        var reports = new StubImportReportStore(
            SampleReport() with { ErrorCode = "import.source_file_invalid", ErrorMessage = $"Row 4 holds '{value}'." },
            [new ImportReportRow
            {
                Entry = 1, SourceRow = 4, FeatureId = value, Category = ImportRowCategories.TypeMismatch,
                Action = ImportRowActions.Rejected, Reason = $"Column 'score' holds '{value}'.", Field = "score",
            }]);
        reports.Imports = [Entry("imp-a", "Failed") with { Report = await reports.GetAsync("imp-a", CancellationToken.None) }, Entry("imp-b", "Failed")];
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.GetAsync("imp-b", Arg.Any<CancellationToken>())
            .Returns(ImportJob(new() { Id = "imp-b", TenantId = "tenant-a", Status = ExecutionJobStatus.Failed, Error = $"Row 4 holds '{value}'." }));
        var service = BuildAuthorizedService(services =>
        {
            services.AddSingleton<IImportReportStore>(reports);
            services.AddSingleton(jobStore);
            services.AddSingleton(TenantContextFor("tenant-a"));
        });

        var (report, imports) = await ReadImportsAsync(service, ReadPrincipal);
        var (fullReport, fullImports) = await ReadImportsAsync(service, AdminPrincipal);

        report.GetRawText().Should().Contain("type-mismatch").And.Contain("score").And.NotContain(value);
        imports.GetRawText().Should().Contain("imp-a").And.Contain("imp-b").And.NotContain(value);
        fullReport.GetRawText().Should().Contain(value);
        fullImports.GetRawText().Should().Contain(value);
    }

    private static async Task<(JsonElement Report, JsonElement Imports)> ReadImportsAsync(
        McpOperatorReadService service, ClaimsPrincipal principal)
        => (await service.GetImportReportAsync(principal, new McpGetImportReportArgument { ReportId = "imp-a" }, CancellationToken.None),
            await service.ListImportsAsync(principal, new McpListImportsArgument(), CancellationToken.None));

    [UnitTest]
    public async Task ListProposalsAsync_FiltersToTenantAndAwaitingStatus()
    {
        var proposals = new[]
        {
            Proposal("p-a", "tenant-a", OperationProposalStatus.AwaitingApproval),
            Proposal("p-b", "tenant-b", OperationProposalStatus.AwaitingApproval),
            Proposal("p-c", "tenant-a", OperationProposalStatus.Succeeded),
        };
        var proposalStore = Substitute.For<IOperationProposalStore>();
        proposalStore.ListActiveAsync(Arg.Any<OperationClass?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var kind = call.Arg<OperationClass?>();
                return proposals.Where(p => !kind.HasValue || p.Kind == kind).ToArray();
            });

        var service = BuildAuthorizedService(services =>
        {
            services.AddSingleton(proposalStore);
            services.AddSingleton(TenantContextFor("tenant-a"));
        });

        var result = await service.ListProposalsAsync(
            AdminPrincipal,
            new McpListProposalsArgument { Status = "AwaitingApproval" },
            CancellationToken.None);

        result.GetProperty("proposalCount").GetInt32().Should().Be(1);
        result.GetProperty("proposals")[0].GetProperty("proposalId").GetString().Should().Be("p-a");
    }

    [UnitTest]
    public async Task ListProposalsAsync_EndedStatus_ListsEndedProposalsOfTheTenantWithTheirReason()
    {
        var proposalStore = Substitute.For<IOperationProposalStore>();
        proposalStore.ListActiveAsync(Arg.Any<OperationClass?>(), Arg.Any<CancellationToken>()).Returns([]);
        proposalStore.ListEndedAsync(
                Arg.Is<EndedProposalQuery>(query => query.Status == OperationProposalStatus.Failed), Arg.Any<CancellationToken>())
            .Returns(
            [
                Proposal("p-failed", "tenant-a", OperationProposalStatus.Failed) with { ResolutionReason = "The layer is in use." },
                Proposal("p-foreign", "tenant-b", OperationProposalStatus.Failed),
            ]);
        var service = BuildAuthorizedService(services =>
        {
            services.AddSingleton(proposalStore);
            services.AddSingleton(TenantContextFor("tenant-a"));
        });

        var result = await service.ListProposalsAsync(
            AdminPrincipal, new McpListProposalsArgument { Status = "Failed" }, CancellationToken.None);

        result.GetProperty("proposalCount").GetInt32().Should().Be(1);
        result.GetProperty("truncated").GetBoolean().Should().BeFalse();
        result.GetProperty("proposals")[0].GetProperty("proposalId").GetString().Should().Be("p-failed");
        result.GetProperty("proposals")[0].GetProperty("resolutionReason").GetString().Should().Be("The layer is in use.");
    }

    [UnitTheory]
    [InlineData(200)]
    [InlineData(201)]
    public async Task ListProposalsAsync_EndedStatus_SaysWhetherOlderProposalsWereLeftOut(int stored)
    {
        var proposalStore = Substitute.For<IOperationProposalStore>();
        EndedProposalQuery? asked = null;
        proposalStore.ListEndedAsync(Arg.Do<EndedProposalQuery>(query => asked = query), Arg.Any<CancellationToken>())
            .Returns(call => Enumerable.Range(0, Math.Min(stored, call.Arg<EndedProposalQuery>().Limit))
                .Select(index => Proposal($"p-{index}", "tenant-a", OperationProposalStatus.Failed)).ToArray());
        var service = BuildAuthorizedService(services =>
        {
            services.AddSingleton(proposalStore);
            services.AddSingleton(TenantContextFor("tenant-a"));
        });

        var result = await service.ListProposalsAsync(
            AdminPrincipal, new McpListProposalsArgument { Status = "Failed", RequestedBy = " agent " }, CancellationToken.None);

        result.GetProperty("proposalCount").GetInt32().Should().Be(200);
        result.GetProperty("truncated").GetBoolean().Should().Be(stored > 200);
        asked!.RequestedBy.Should().Be("agent");
        asked.Owner.Should().Be(new ProposalOwnerScope("tenant-a"));
    }

    [UnitTest]
    public async Task ListProposalsAsync_ProposalCanNoLongerBeApproved_IsSettledAndLeftOut()
    {
        var stale = Proposal("p-stale", "tenant-a", OperationProposalStatus.AwaitingApproval);
        var unreadable = Proposal("p-unreadable", "tenant-a", OperationProposalStatus.AwaitingApproval);
        var proposalStore = Substitute.For<IOperationProposalStore>();
        proposalStore.ListActiveAsync(Arg.Any<OperationClass?>(), Arg.Any<CancellationToken>()).Returns([stale, unreadable]);
        var settlement = Substitute.For<IOperationProposalSettlement>();
        settlement.SettleAsync(stale, Arg.Any<CancellationToken>())
            .Returns(stale with { Status = OperationProposalStatus.Rejected });
        settlement.SettleAsync(unreadable, Arg.Any<CancellationToken>())
            .Returns<Task<OperationProposal>>(_ => throw new InvalidOperationException("Target cannot be read."));
        var service = BuildAuthorizedService(services =>
        {
            services.AddLogging();
            services.AddSingleton(proposalStore);
            services.AddSingleton(settlement);
            services.AddSingleton(TenantContextFor("tenant-a"));
        });

        var result = await service.ListProposalsAsync(
            AdminPrincipal, new McpListProposalsArgument { Status = "AwaitingApproval" }, CancellationToken.None);

        result.GetProperty("proposalCount").GetInt32().Should().Be(1);
        result.GetProperty("proposals")[0].GetProperty("proposalId").GetString().Should().Be("p-unreadable");
    }

    [UnitTest]
    public async Task ListImportsAsync_DeniesUnauthorizedCaller()
    {
        var service = BuildUnauthorizedService(_ => { });

        var act = () => service.ListImportsAsync(AdminPrincipal, new McpListImportsArgument(), CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
    }

    private sealed record ImportJobFixture
    {
        public required string Id { get; init; }
        public required string TenantId { get; init; }
        public required ExecutionJobStatus Status { get; init; }
        public string? Error { get; init; }
    }

    private static McpOperatorReadService BuildAuthorizedService(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return new McpOperatorReadService(new AllowAllAuthorizationService(), services.BuildServiceProvider());
    }

    private static McpOperatorReadService BuildUnauthorizedService(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return new McpOperatorReadService(new DenyAllAuthorizationService(), services.BuildServiceProvider());
    }

    private static ITenantContext TenantContextFor(string tenantId)
    {
        var context = Substitute.For<ITenantContext>();
        context.TenantId.Returns(tenantId);
        context.Source.Returns(TenantContextSource.Claim);
        return context;
    }

    private static ImportReport SampleReport() => new()
    {
        ReportId = "imp-a",
        TenantId = "tenant-a",
        Dataset = new ImportReportDataset { Table = "parcels" },
        SourceName = "parcels.geojson",
        SourceKind = "upload",
        LoadMode = "append",
        Outcome = ImportReportOutcomes.SucceededWithIssues,
        StartedAt = DateTimeOffset.UtcNow,
        RowsStored = 10,
        RowsRejected = 2,
    };

    private static StubImportReportStore BuildSampleReportStore() => new(
        SampleReport(),
        [
            new ImportReportRow { Entry = 1, SourceRow = 4, Category = "geometry", Action = ImportRowActions.Rejected, Reason = "Invalid polygon" },
            new ImportReportRow { Entry = 2, SourceRow = 9, Category = "schema", Action = ImportRowActions.Rejected, Reason = "Bad integer" },
        ]);

    private static ExecutionJobRecord ImportJob(ImportJobFixture fixture) => new()
    {
        OperationId = fixture.Id,
        Status = fixture.Status,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        ErrorMessage = fixture.Error,
        Audit = new OperationAuditInfo
        {
            RequestedBy = "operator",
            SubmitterSecurityContext = new JobSecurityContext("operator", fixture.TenantId, [], "role"),
        },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.FileImport,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            WorkloadName = "file-import",
        },
    };

    private static OperationProposal Proposal(string id, string tenantId, OperationProposalStatus status) => new()
    {
        ProposalId = id,
        TenantId = tenantId,
        Kind = OperationClass.ServicePublish,
        Status = status,
        RequestedBy = "agent",
        Plan = new OperationProposalPlan { Summary = "Publish parcels", RiskLevel = ProposalRiskLevel.Medium },
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class AllowAllAuthorizationService : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
            => Task.FromResult(AuthorizationResult.Success());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
            => Task.FromResult(AuthorizationResult.Success());
    }

    private sealed class DenyAllAuthorizationService : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
            => Task.FromResult(AuthorizationResult.Failed());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
            => Task.FromResult(AuthorizationResult.Failed());
    }

    private sealed class StubImportReportStore(ImportReport report, IReadOnlyList<ImportReportRow> rows) : IImportReportStore
    {
        public IReadOnlyList<ImportListEntry> Imports { get; set; } = [];

        public Task<ImportListPage> ListImportsAsync(ImportListQuery query, CancellationToken ct) => Task.FromResult(new ImportListPage(Imports, null));
        public Task BeginAsync(ImportReport r, CancellationToken ct) => throw new NotSupportedException();
        public Task AppendRowsAsync(ImportReportRowBatch b, CancellationToken ct) => throw new NotSupportedException();
        public Task CompleteAsync(ImportReport r, CancellationToken ct) => throw new NotSupportedException();
        public Task<ImportReport?> GetAsync(string reportId, CancellationToken ct)
            => Task.FromResult(string.Equals(report.ReportId, reportId, StringComparison.Ordinal) ? report : null);
        public Task<IReadOnlyList<ImportReport>> ListForDatasetAsync(ImportReportDatasetQuery q, CancellationToken ct) => throw new NotSupportedException();
        public Task<ImportReportRowPage> ListRowsAsync(ImportReportRowQuery query, CancellationToken ct)
        {
            var filtered = rows.Where(r => query.Action is null || r.Action == query.Action).ToArray();
            var slice = filtered.Skip(query.Offset).Take(query.Limit).ToArray();
            return Task.FromResult(new ImportReportRowPage { Rows = slice, Offset = query.Offset, Limit = query.Limit, Total = filtered.Length });
        }
        public Task<IReadOnlyList<string>> ListRejectedPropertyNamesAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<ImportRejectedRow> ReadRejectedRowsAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ImportReport>> ListNeedingAttentionAsync(ImportReportScope s, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> AcknowledgeAsync(ImportReportAcknowledgement a, CancellationToken ct) => throw new NotSupportedException();
    }
}
