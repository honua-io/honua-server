// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.OperationsToolset;

// One stored record: where its answers are, and the value that was put into it.
internal sealed record StoredRecord(string Store, string Value, IReadOnlyDictionary<string, string> Ids)
{
    public string Fill(string route)
        => Ids.Aggregate(route, static (path, id) => path.Replace($"{{{id.Key}}}", Uri.EscapeDataString(id.Value), StringComparison.Ordinal));

    public bool IsIn(string body) => body.Contains(Value, StringComparison.Ordinal);
}

// Puts a recognisable value into each store that the test reads.
internal sealed class StoredContent(AgentJourneyHost host, HttpClient admin)
{
    private readonly List<StoredRecord> _records = [];

    public IReadOnlyList<StoredRecord> Records => _records;

    private IServiceProvider Services => host.Fixture.Services;

    public async Task SeedAsync()
    {
        string[] capabilities = ["Query", "Create", "Update", "Delete", "Sync"];
        host.Fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, capabilities);
        host.Fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: capabilities);
        await SeedProposedImportAsync();
        await SeedOperationResultAsync();
        await SeedPublicationAsync();
        await SeedImportAsync();
        await SeedFailedImportJobAsync();
        await SeedFeatureEditAsync();
        await SeedConflictAsync();
    }

    private string Keep(string store, params (string Name, string Id)[] ids)
    {
        var value = ValueFor(store);
        _records.Add(new StoredRecord(store, value, ids.ToDictionary(static id => id.Name, static id => id.Id)));
        return value;
    }

    private static string ValueFor(string store) => $"kept-{store}-value";

    private async Task SeedProposedImportAsync()
    {
        const string Store = "proposed-import";
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        var proposed = await new McpJsonRpcClient(agent).CallToolAsync("honua_ingest_dataset", JsonSerializer.SerializeToElement(new
        {
            format = "csv",
            data = $"id,name,longitude,latitude\n1,{ValueFor(Store)},-157.8,21.3\n",
            datasetName = $"inspections{Guid.NewGuid():N}",
        }));
        AgentJourneyAssertions.ShouldBeProposal(proposed);
        Keep(Store, ("proposal", proposed.GetProperty("proposalId").GetString()!));
    }

    private async Task SeedOperationResultAsync()
    {
        const string Store = "operation-result";
        var handle = $"opinst-{Guid.NewGuid():N}";
        var values = new Dictionary<string, string> { ["rowErrors"] = $"Row 2: Column 'name' holds '{Keep(Store, ("handle", handle))}'." };
        (await Services.GetRequiredService<IOperationInstanceStore>().TryCreateAsync(new OperationHandle
        {
            OperationInstanceId = handle,
            OperationId = McpApprovedToolCall.OperationId,
            TenantId = new TenantContextOptions().DefaultTenantId,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = OperationHandleStatus.Completed,
            Result = new OperationResultSummary { Summary = "The import has finished.", Details = values },
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        })).Should().BeTrue();
    }

    // The kept value is the id of a public link that needs no token.
    private async Task SeedPublicationAsync()
    {
        const string Store = "publication-link";
        var link = new { linkId = ValueFor(Store), label = "Share", createdBy = "publisher", createdAt = DateTimeOffset.UtcNow };
        var published = await PostAsync("/api/v1/console/publications",
            new { kind = "map", title = "Inspections", policy = new { publicLink = new { enabled = true, links = new[] { link } } } });
        var route = published.GetProperty("route");
        Keep(Store, ("publication", route.GetProperty("publicationId").GetString()!), ("publicationVersion", route.GetProperty("activeVersionId").GetString()!));
    }

    private async Task SeedImportAsync()
    {
        const string Store = "import-report";
        var table = $"report_{Guid.NewGuid():N}"[..24];
        var body = $"""
            id,name,lon,lat,score,inspected_on
            1,alpha,-157.85,21.30,91,2026-11-02
            2,bravo,-157.86,21.31,88,{ValueFor(Store)}
            3,charlie,-157.87,21.32,75,2026-11-04
            4,delta,-157.88,21.33,82,2026-11-05
            5,echo,-157.89,21.34,79,2026-11-06
            6,foxtrot,-157.90,21.35,90,2026-11-07
            """;
        using var content = new MultipartFormDataContent
        {
            { new StringContent(body, Encoding.UTF8, "application/octet-stream"), "File", "inspections.csv" },
            { new StringContent(table), "TableName" },
            { new StringContent("CreateOnly"), "LoadMode" },
            { new StringContent("4326"), "SourceSrid" },
        };
        using var response = await admin.PostAsync("/api/v1/admin/import/upload", content);
        using var reports = JsonDocument.Parse(await admin.GetStringAsync($"/api/v1/admin/import/reports?table={table}"));
        var report = reports.RootElement.GetProperty("reports").EnumerateArray().First();
        Keep(Store, ("report", report.GetProperty("reportId").GetString()!));
    }

    private async Task SeedFailedImportJobAsync()
    {
        const string Store = "import-job";
        var job = $"job-{Guid.NewGuid():N}";
        var message = $"Row 2: Column 'name' holds '{Keep(Store, ("job", job))}'.";
        await Services.GetRequiredService<IExecutionJobStore>().SetAsync(new ExecutionJobRecord
        {
            OperationId = job,
            Status = ExecutionJobStatus.Failed,
            Version = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = message,
            Warnings = [message],
            Audit = new OperationAuditInfo { RequestedBy = "publisher" },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.FileImport,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "import",
                Parameters = new Dictionary<string, string> { [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "file-import" },
            },
        });
        await Services.GetRequiredService<IUniversalProgressStore>().SetProgressAsync(job, new ImportProgress
        {
            JobId = job,
            Status = ImportStatus.Failed,
            TableName = "inspections",
            Format = SupportedFileFormat.Csv,
            StartedAt = DateTimeOffset.UtcNow,
            ErrorCode = ImportValidationErrorCodes.SourceFileInvalid,
            ErrorMessage = message,
            Warnings = [message],
        });
    }

    private async Task SeedFeatureEditAsync()
    {
        const string Store = "feature-event";
        var adds = $$$"""[{"attributes":{"name":"{{{Keep(Store)}}}"},"geometry":{"x":-122.5,"y":37.5,"spatialReference":{"wkid":4326} } }]""";
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", ["adds"] = adds });
        using var response = await admin.PostAsync($"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/applyEdits", form);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"success\":true");
    }

    private async Task SeedConflictAsync()
    {
        const string Store = "replica-conflict";
        var created = await PostAsync($"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            new { replicaName = Guid.NewGuid().ToString("N"), layers = "0", syncModel = "perReplica", f = "json" });
        var replica = created.GetProperty("replicaID").GetString()!;
        var conflict = Guid.NewGuid().ToString("N");
        var state = JsonSerializer.Serialize(new { attributes = new { objectid = 1, name = Keep(Store, ("replica", replica), ("conflict", conflict)) } });
        await Services.GetRequiredService<IReplicaConflictRepository>().UpsertAsync(new ReplicaConflictRecord
        {
            ConflictId = conflict,
            ReplicaId = replica,
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = 0,
            ObjectId = 1,
            ConflictType = ReplicaConflictType.Attribute,
            Status = ReplicaConflictStatus.Pending,
            ServerGeneration = 5,
            BaseStateJson = state,
            ClientStateJson = state,
            ServerStateJson = state,
            DetectedAt = DateTimeOffset.UtcNow,
        });
    }

    private async Task<JsonElement> PostAsync(string path, object body)
    {
        using var response = await admin.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{path} answered {text}");
        using var json = JsonDocument.Parse(text);
        return json.RootElement.Clone();
    }
}
