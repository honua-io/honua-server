// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ExportEndpointTests
{
    private const string RowRuleField = "category";
    private const string ReadableCategory = "test";
    private const int ReadableFeatures = 3;
    private const int AllFeatures = 5;
    private const string CrewRole = "export-field-crew";
    private const string CrewCategoryClaim = "crew_category";

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    [Endpoint("GET /api/v1/admin/exports/{exportId}")]
    [Endpoint("GET /api/v1/exports/{exportId}/{version}/{fileName}")]
    public async Task Export_RequesterWithARowRule_HoldsOnlyTheirRowsAndOnlyTheyAndWholeLayerReadersGetIt()
    {
        using var requester = SignInCrew(ReadableCategory);
        using var otherCrew = SignInCrew("sample");
        await using var rule = await RestrictCrewAsync(new ReadRestriction { ByRowRule = true });

        var version = await ExportAsAsync(requester);

        var collection = await ReadCollectionAsync(version.CollectionKey);
        collection.Capture.FeatureCount.Should().Be(ReadableFeatures);
        collection.IsPartOfLayer.Should().BeTrue();
        (await requester.GetStringAsync($"{ExportsRoute}/{_exportId}")).Should().Contain("\"isPartOfLayer\":true");
        var file = $"/api/v1/exports/{_exportId}/{version.Version}/{_exportId}.parquet";
        (await StatusOfAsync(requester, file)).Should().Be(HttpStatusCode.OK);
        (await StatusOfAsync(_client, file)).Should().Be(HttpStatusCode.OK, "an administrator may read the whole Layer");
        (await StatusOfAsync(otherCrew, file)).Should().Be(HttpStatusCode.Forbidden, "their row rule gives them other rows");

        await rule.RemoveAsync();
        (await StatusOfAsync(otherCrew, file)).Should().Be(HttpStatusCode.OK, "they may read the whole Layer now");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RequesterWithAHiddenField_LeavesTheFieldOut()
    {
        using var requester = SignInCrew("field-rule");
        await using var rule = await RestrictCrewAsync(new ReadRestriction { ByRowRule = false });

        var version = await ExportAsAsync(requester);

        var collection = await ReadCollectionAsync(version.CollectionKey);
        collection.Capture.FeatureCount.Should().Be(AllFeatures);
        collection.IsPartOfLayer.Should().BeTrue();
        collection.Artifacts.Geoparquet.Fields.Should().NotContain(RowRuleField).And.Contain(IdentityField);
        collection.Artifacts.Pmtiles.Fields.Should().NotContain(RowRuleField);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RequesterWithARowRule_DoesNotReplaceAVersionOfTheWholeLayer()
    {
        var whole = await PublishAsync(IdentityField);
        using var requester = SignInCrew(ReadableCategory);
        await using var rule = await RestrictCrewAsync(new ReadRestriction { ByRowRule = true });

        var (status, json) = await RunAsync(PublishBody(IdentityField), requester);
        using (json)
        {
            status.Should().Be(OperationStatus.Failed);
            Property(json!.RootElement, "errorMessage").GetString().Should().Contain("Choose another export id");
        }

        (await StatusOfAsync(_client, $"/api/v1/exports/{_exportId}/{whole.Version}/{_exportId}.parquet")).Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RowRuleAddedWhileTheLayerIsRead_FailsAndKeepsThePreviousVersion()
    {
        using var requester = SignInCrew(ReadableCategory);
        var previous = await ExportAsAsync(requester);
        var rule = new ReadRestriction { ByRowRule = true };
        host.AfterUpload = async () =>
        {
            host.AfterUpload = null;
            rule = await RestrictCrewAsync(rule);
        };

        var (status, json) = await RunAsync(PublishBody(IdentityField), requester);
        await using var added = rule;
        using (json)
        {
            status.Should().Be(OperationStatus.Failed);
            json!.RootElement.GetRawText().Should().Contain("read-rules-unchanged");
        }

        (await _client.GetStringAsync($"{ExportsRoute}/{_exportId}")).Should().Contain($"\"currentVersion\":\"{previous.Version}\"");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_WithoutARequester_IsMadeOnlyOfALayerWithoutReadRules()
    {
        (await RunWithoutRequesterAsync($"{_exportId}-a")).Status.Should().Be(OperationStatus.Completed);
        await using var rule = await RestrictCrewAsync(new ReadRestriction { ByRowRule = true });

        var refused = await RunWithoutRequesterAsync($"{_exportId}-b");

        refused.Status.Should().Be(OperationStatus.Failed);
        refused.ErrorMessage.Should().Be(ExportRequester.NoRequester);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RequesterKeyRevokedBeforeTheJobRuns_Fails()
    {
        var services = _fixture.Services;
        await using var scope = services.CreateAsyncScope();
        var keys = scope.ServiceProvider.GetRequiredService<IAdminApiKeyStore>();
        var issued = await keys.CreateAsync(ReadableCategory, ["admin"], DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
        var principal = ApiKeyAuthenticationHandler.CreatePrincipal(issued.Record)!;
        await keys.RevokeAsync(issued.Record.Id, CancellationToken.None);

        var failed = await RunSubmissionAsync(new TileOperationSubmission(StartRequest(_exportId), "test")
        {
            Requester = JobSecurityContextCapture.Capture(principal, new RbacOptions())
        });

        failed.Status.Should().Be(OperationStatus.Failed);
        failed.ErrorMessage.Should().Be(ExportRequester.NotConfirmed);
    }

    private Task<TileOperationProgress> RunWithoutRequesterAsync(string exportId)
        => RunSubmissionAsync(new TileOperationSubmission(StartRequest(exportId), TileCacheJobService.SchedulerIdentityName));

    private static TileOperationStartRequest StartRequest(string exportId) => new()
    {
        Operation = TileCacheExecutionSpecBuilder.ExportOperation,
        ExportId = exportId,
        ServiceId = WebAppFixture.TestServiceId,
        LayerId = WebAppFixture.TestLayerId,
        TileMatrixSetId = "WebMercatorQuad",
        IdentityField = IdentityField,
        MinZoom = 0,
        MaxZoom = 1,
    };

    private async Task<TileOperationProgress> RunSubmissionAsync(TileOperationSubmission submission)
    {
        var jobs = _fixture.Services.GetRequiredService<ITileCacheJobService>();
        var jobId = await jobs.SubmitAsync(submission);
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (await jobs.GetAsync(jobId) is { Status: OperationStatus.Completed or OperationStatus.Failed } ended)
            {
                return ended;
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"Job {jobId} did not end.");
    }

    private HttpClient SignInCrew(string category)
        => _fixture.CreateClient(client => client.DefaultRequestHeaders.Authorization = new("Bearer", ExportHost.IssueToken(
        [
            new Claim("sub", $"crew-{category}"),
            new Claim("jti", Guid.NewGuid().ToString("D")),
            new Claim("roles", "admin"),
            new Claim("roles", CrewRole),
            new Claim("scope", OperatorScopeCatalog.Full),
            new Claim(CrewCategoryClaim, category),
        ])));

    private async Task<PublishedExportVersion> ExportAsAsync(HttpClient requester)
    {
        var (status, json) = await RunAsync(PublishBody(IdentityField), requester);
        using (json)
        {
            status.Should().Be(OperationStatus.Completed, Property(json!.RootElement, "errorMessage").ToString());
            return ReadPublished(json.RootElement);
        }
    }

    private async Task<ReadRestriction> RestrictCrewAsync(ReadRestriction restriction)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var layer = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[WebAppFixture.TestLayerId].Metadata.Name;
        if (restriction.ByRowRule)
        {
            await scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>().CreatePolicyAsync(new RlsPolicy
            {
                PolicyId = restriction.PolicyId,
                Role = CrewRole,
                Service = "*",
                Layer = layer,
                Attribute = RowRuleField,
                ClaimType = CrewCategoryClaim,
            });
        }
        else
        {
            await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().CreatePolicyAsync(new FieldMaskPolicy
            {
                PolicyId = restriction.PolicyId,
                Role = CrewRole,
                Service = "*",
                Layer = layer,
                Attribute = RowRuleField,
            });
        }

        return restriction with { Services = _fixture.Services };
    }

    private static async Task<HttpStatusCode> StatusOfAsync(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        return response.StatusCode;
    }

    private sealed record ReadRestriction : IAsyncDisposable
    {
        public required bool ByRowRule { get; init; }

        public Guid PolicyId { get; } = Guid.NewGuid();

        public IServiceProvider? Services { get; init; }

        public async Task RemoveAsync()
        {
            await using var scope = Services!.CreateAsyncScope();
            _ = ByRowRule
                ? await scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>().DeletePolicyAsync(PolicyId)
                : await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(PolicyId);
        }

        public async ValueTask DisposeAsync() => await RemoveAsync();
    }
}
