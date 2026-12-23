// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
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
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class McpOperatorReadServiceTests
{
    private static readonly ClaimsPrincipal AdminPrincipal = new(
        new ClaimsIdentity([new Claim(ClaimTypes.Name, "ops-admin"), new Claim(ClaimTypes.Role, "admin")], "TestAuth"));

    [UnitTest]
    public async Task ListImportsAsync_ReturnsOnlyFileImportsVisibleToTenant()
    {
        var jobStore = new StubExecutionJobStore(
        [
            ImportJob("imp-a", "tenant-a", ExecutionJobStatus.Failed, "Missing CRS"),
            ImportJob("imp-b", "tenant-b", ExecutionJobStatus.Succeeded, null),
        ]);
        var service = BuildService(services =>
        {
            services.AddSingleton<IExecutionJobStore>(jobStore);
            services.AddSingleton<ITenantContext>(new FixedTenantContext("tenant-a"));
        });

        var result = await service.ListImportsAsync(AdminPrincipal, new McpListImportsArgument(), CancellationToken.None);

        jobStore.LastQuery!.Kind.Should().Be(ExecutionJobKind.FileImport);
        result.GetProperty("importCount").GetInt32().Should().Be(1);
        var item = result.GetProperty("imports")[0];
        item.GetProperty("jobId").GetString().Should().Be("imp-a");
        item.GetProperty("errorMessage").GetString().Should().Be("Missing CRS");
    }

    [UnitTest]
    public async Task GetImportReportAsync_PagesRejectedRowsAndHidesForeignTenant()
    {
        var reportStore = new StubImportReportStore(
            new ImportReport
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
            },
            [
                new ImportReportRow { Entry = 1, SourceRow = 4, Category = "geometry", Action = ImportRowActions.Rejected, Reason = "Invalid polygon" },
                new ImportReportRow { Entry = 2, SourceRow = 9, Category = "schema", Action = ImportRowActions.Rejected, Reason = "Bad integer" },
            ]);
        var service = BuildService(services =>
        {
            services.AddSingleton<IImportReportStore>(reportStore);
            services.AddSingleton<ITenantContext>(new FixedTenantContext("tenant-a"));
        });

        var page1 = await service.GetImportReportAsync(
            AdminPrincipal,
            new McpGetImportReportArgument { ReportId = "imp-a", Action = "rejected", Offset = 0, Limit = 1 },
            CancellationToken.None);

        page1.GetProperty("totalRows").GetInt32().Should().Be(2);
        page1.GetProperty("nextOffset").GetInt32().Should().Be(1);
        page1.GetProperty("rows")[0].GetProperty("reason").GetString().Should().Be("Invalid polygon");

        var foreignService = BuildService(services =>
        {
            services.AddSingleton<IImportReportStore>(reportStore);
            services.AddSingleton<ITenantContext>(new FixedTenantContext("tenant-b"));
        });
        var act = () => foreignService.GetImportReportAsync(
            AdminPrincipal,
            new McpGetImportReportArgument { ReportId = "imp-a" },
            CancellationToken.None);
        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    public async Task ListProposalsAsync_FiltersToTenantAndAwaitingStatus()
    {
        var proposalStore = new StubProposalStore(
        [
            Proposal("p-a", "tenant-a", OperationProposalStatus.AwaitingApproval),
            Proposal("p-b", "tenant-b", OperationProposalStatus.AwaitingApproval),
            Proposal("p-c", "tenant-a", OperationProposalStatus.Succeeded),
        ]);
        var service = BuildService(services =>
        {
            services.AddSingleton<IOperationProposalStore>(proposalStore);
            services.AddSingleton<ITenantContext>(new FixedTenantContext("tenant-a"));
        });

        var result = await service.ListProposalsAsync(
            AdminPrincipal,
            new McpListProposalsArgument { Status = "AwaitingApproval" },
            CancellationToken.None);

        result.GetProperty("proposalCount").GetInt32().Should().Be(1);
        result.GetProperty("proposals")[0].GetProperty("proposalId").GetString().Should().Be("p-a");
    }

    [UnitTest]
    public async Task ListImportsAsync_DeniesUnauthorizedCaller()
    {
        var service = BuildService(allowAuth: false, _ => { });

        var act = () => service.ListImportsAsync(AdminPrincipal, new McpListImportsArgument(), CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
    }

    private static McpOperatorReadService BuildService(Action<IServiceCollection> configure)
        => BuildService(allowAuth: true, configure);

    private static McpOperatorReadService BuildService(bool allowAuth, Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return new McpOperatorReadService(new FixedAuthorizationService(allowAuth), services.BuildServiceProvider());
    }

    private static ExecutionJobRecord ImportJob(string id, string tenantId, ExecutionJobStatus status, string? error) => new()
    {
        OperationId = id,
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        ErrorMessage = error,
        Audit = new OperationAuditInfo
        {
            RequestedBy = "operator",
            SubmitterSecurityContext = new JobSecurityContext("operator", tenantId, [], "role"),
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

    private sealed class FixedAuthorizationService(bool allow) : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
            => Task.FromResult(allow ? AuthorizationResult.Success() : AuthorizationResult.Failed());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
            => Task.FromResult(allow ? AuthorizationResult.Success() : AuthorizationResult.Failed());
    }

    private sealed class FixedTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId => tenantId;
        public TenantContextSource Source => TenantContextSource.Claim;
        public bool RequireTenantId(out string resolvedTenantId, out string? reason)
        {
            resolvedTenantId = tenantId;
            reason = null;
            return true;
        }
    }

    private sealed class StubExecutionJobStore(IReadOnlyList<ExecutionJobRecord> jobs) : IExecutionJobStore
    {
        public ExecutionJobQuery? LastQuery { get; private set; }

        public Task<ExecutionJobPage> QueryAsync(ExecutionJobQuery query, CancellationToken cancellationToken = default)
        {
            LastQuery = query;
            var filtered = jobs.Where(j => !query.Kind.HasValue || j.Spec.Kind == query.Kind).ToArray();
            return Task.FromResult(new ExecutionJobPage { Items = filtered });
        }

        public Task<bool> TryCreateAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ExecutionJobRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TrySetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExecutionJobRecord>> ListActiveAsync(ExecutionJobKind? kind = null, int? limit = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubImportReportStore(ImportReport report, IReadOnlyList<ImportReportRow> rows) : IImportReportStore
    {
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

    private sealed class StubProposalStore(IReadOnlyList<OperationProposal> proposals) : IOperationProposalStore
    {
        public Task<IReadOnlyList<OperationProposal>> ListActiveAsync(OperationClass? kind = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OperationProposal>>(proposals.Where(p => !kind.HasValue || p.Kind == kind).ToArray());
        public Task<bool> TryCreateAsync(OperationProposal proposal, TimeSpan? ttl = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationProposal?> GetAsync(string proposalId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TrySetAsync(OperationProposal proposal, TimeSpan? ttl = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
