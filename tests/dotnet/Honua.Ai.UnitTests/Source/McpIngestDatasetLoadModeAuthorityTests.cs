// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed class McpIngestDatasetLoadModeAuthorityTests
{
    private const string GeoJsonData =
        """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[-97.74,30.27]},"properties":{"name":"Capitol"}}]}""";

    [UnitTheory]
    [SecurityTest]
    [InlineData("createOnly", OperatorScopeCatalog.Create)]
    [InlineData("append", OperatorScopeCatalog.Update)]
    [InlineData("replace", OperatorScopeCatalog.Delete)]
    [InlineData("replace", OperatorScopeCatalog.Full)]
    public async Task InvokeAsync_ScopeGovernedCallerWithMatchingLoadModeScope_PermitsImport(
        string loadMode,
        string grantedScope)
    {
        var importService = CreateImportService();
        var context = BuildContext(importService, grantedScope);
        var tool = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance);
        using var arguments = BuildArguments(loadMode);

        Func<Task> invoke = () => tool.InvokeAsync(context, arguments.RootElement, CancellationToken.None);

        await invoke.Should().NotThrowAsync();
        await importService.Received(1).ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("createOnly", OperatorScopeCatalog.Update)]
    [InlineData("createOnly", OperatorScopeCatalog.Delete)]
    [InlineData("append", OperatorScopeCatalog.Create)]
    [InlineData("append", OperatorScopeCatalog.Delete)]
    [InlineData("replace", OperatorScopeCatalog.Create)]
    [InlineData("replace", OperatorScopeCatalog.Update)]
    public async Task InvokeAsync_ScopeGovernedCallerWithInsufficientLoadModeScope_RefusesImport(
        string loadMode,
        string grantedScope)
    {
        var importService = CreateImportService();
        var context = BuildContext(importService, grantedScope);
        var tool = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance);
        using var arguments = BuildArguments(loadMode);

        Func<Task> invoke = () => tool.InvokeAsync(context, arguments.RootElement, CancellationToken.None);

        await invoke.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await importService.DidNotReceive().ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("append", OperatorScopeCatalog.Create)]
    [InlineData("replace", OperatorScopeCatalog.Create)]
    [InlineData("replace", OperatorScopeCatalog.Update)]
    public async Task ProposeAsync_InsufficientScopeForLoadMode_RefusesBeforeProposalSubmission(
        string loadMode,
        string grantedScope)
    {
        var importService = Substitute.For<IFileImportService>();
        var context = BuildContext(importService, grantedScope);
        var tool = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance);
        using var arguments = BuildArguments(loadMode);

        Func<Task> propose = () => tool.ProposeAsync(context, arguments.RootElement, CancellationToken.None);

        await propose.Should().ThrowAsync<GeoprocessingAuthorizationException>();
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData(null, StagedImportOperation.ImportOperationId, OperatorOperation.Create)]
    [InlineData("createOnly", StagedImportOperation.ImportOperationId, OperatorOperation.Create)]
    [InlineData("append", StagedImportOperation.AppendOperationId, OperatorOperation.Update)]
    [InlineData("replace", StagedImportOperation.ReplaceOperationId, OperatorOperation.Delete)]
    public void ResolveReplayedOperations_MapsLoadModeToDistinctOperationAndScope(
        string? loadMode,
        string expectedOperationId,
        OperatorOperation expectedScope)
    {
        var tool = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance);
        var json = loadMode is null ? "{}" : $$"""{"loadMode":"{{loadMode}}"}""";
        using var document = JsonDocument.Parse(json);

        var operations = tool.ResolveReplayedOperations(document.RootElement);

        operations.Should().ContainSingle();
        operations[0].OperationId.Should().Be(expectedOperationId);
        operations[0].Scope.Should().Be(expectedScope);
    }

    private static IFileImportService CreateImportService()
    {
        var importService = Substitute.For<IFileImportService>();
        importService.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess("parcels", SupportedFileFormat.GeoJson, 1, 4326, physicalTableName: "parcels", schema: "honua_data"));
        return importService;
    }

    private static JsonDocument BuildArguments(string loadMode)
        => JsonDocument.Parse(
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"parcels","loadMode":"{{loadMode}}"}""");

    private static DefaultHttpContext BuildContext(IFileImportService importService, string grantedScope)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        var services = new ServiceCollection()
            .AddSingleton(importService)
            .AddSingleton(authorization)
            .BuildServiceProvider();

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "operator-1"),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim(OperatorScopeCatalog.ScopeGovernedClaimType, OperatorScopeCatalog.ScopeGovernedClaimValue),
                new Claim(OperatorScopeCatalog.ScopeClaimType, grantedScope),
            ],
            "Bearer");
        return new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(identity),
        };
    }
}
