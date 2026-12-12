// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Studio;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Studio;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Drafts;
using Honua.Core.Features.Studio.Services;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// An agent makes a Map a person can open in Studio without guessing values the tools do not state.
[Protocol(TestProtocols.Mcp)]
public sealed class StudioMapAuthoringTests
{
    private readonly IGeoprocessingJobService _jobService = Substitute.For<IGeoprocessingJobService>();
    private readonly ServiceProvider _studio = new ServiceCollection().AddStudioPackageLifecycle().BuildServiceProvider();

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_create_map")]
    public async Task CreateMap_WithStudioSourceId_CreatesAValidStudioMapDrawingThatLayer()
    {
        var result = await CreateMapTool().InvokeAsync(
            StudioContext(),
            McpTestFactory.ParseJson("""
                {"sourceBindings":[{"sourceId":"svc-parks/0","protocol":"ogc_features","serviceId":"svc-parks","layerId":"0"}],
                 "initialView":{"bbox":[-157.9,21.28,-157.75,21.35]}}
                """),
            CancellationToken.None);

        result.IsError.Should().BeFalse(result.Content[0].Text);
        var content = result.StructuredContent!.Value;
        content.GetProperty("warnings").GetArrayLength().Should().Be(0);
        var draft = await Lifecycle.GetDraftAsync(content.GetProperty("draftId").GetGuid());
        draft.Should().NotBeNull();
        draft!.Family.Should().Be(StudioPackageFamily.Map);
        var body = draft.Envelope.Body!.Value;
        body.GetProperty("mapId").GetString().Should().Be(content.GetProperty("mapId").GetString());
        body.GetProperty("layers").EnumerateArray().Single().GetProperty("sourceId").GetString().Should().Be("svc-parks/0");
        body.GetRawText().Should().NotContain(MapDraftFactory.UnresolvedLocatorScheme);
        ShouldBeValid(draft.Envelope);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_create_map")]
    public async Task CreateMap_MapSaveFails_CreatesNoStudioDraft()
    {
        var store = Substitute.For<IPackageDraftStore>();
        store.SaveMapDraftAsync(Arg.Any<Map>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("draft store offline")));
        var mutations = Substitute.For<IStudioDraftMutationRuntime>();

        var act = () => CreateMapTool(store).InvokeAsync(
            StudioContext(services => services.AddSingleton(mutations)),
            McpTestFactory.ParseJson("""{"sourceBindings":[{"sourceId":"svc-parks/0"}]}"""),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await mutations.DidNotReceiveWithAnyArgs().CreateAsync(default!, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_create_map")]
    public async Task CreateMap_ServerWithoutStudio_SavesTheMapWithoutAStudioDraft()
    {
        var store = new InMemoryPackageDraftStore(new PackageDraftRetentionOptions(), TimeProvider.System);
        var context = McpTestFactory.AuthenticatedHttpContextWithServices(AddParksCatalog);

        var result = await CreateMapTool(store).InvokeAsync(
            context, McpTestFactory.ParseJson("""{"sourceBindings":[{"sourceId":"svc-parks/0"}]}"""), CancellationToken.None);

        result.IsError.Should().BeFalse(result.Content[0].Text);
        var content = result.StructuredContent!.Value;
        (content.TryGetProperty("draftId", out var draftId) && draftId.ValueKind != JsonValueKind.Null)
            .Should().BeFalse(draftId.ToString());
        (await store.GetMapDraftAsync(content.GetProperty("mapId").GetString()!, "test-user")).Should().NotBeNull();
    }

    [UnitTheory]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_create_map")]
    [InlineData("svc-missing/0")]
    [InlineData("svc-parks/7")]
    [InlineData("svc-restricted/0")]
    public async Task CreateMap_SourceIdThatIsNotALayerTheCallerCanRead_IsRefusedAndNothingIsSaved(string sourceId)
    {
        var store = Substitute.For<IPackageDraftStore>();

        var act = () => CreateMapTool(store).InvokeAsync(
            StudioContext(),
            McpTestFactory.ParseJson($$"""{"sourceBindings":[{"sourceId":"{{sourceId}}"}]}"""),
            CancellationToken.None);

        (await act.Should().ThrowAsync<GeoprocessingValidationException>())
            .WithMessage($"*'{sourceId}'*honua_list_layers*");
        await store.DidNotReceiveWithAnyArgs().SaveMapDraftAsync(default!, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_create_map")]
    public void CreateMap_UndeclaredArgument_IsRefused()
    {
        var act = () => McpDeclaredArgumentGuard.EnsureDeclared(CreateMapTool(), McpTestFactory.ParseJson("""{"zz":1}"""));

        act.Should().Throw<GeoprocessingValidationException>().WithMessage("*zz*");
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp tools/call honua_studio_create_draft")]
    public async Task CreateDraft_MapWithoutSchemaVersionOrBody_StartsAsAValidEmptyMapThatStaysValidWithALayer()
    {
        var context = StudioContext();
        var created = await new CreateStudioDraftTool(_jobService, NullLogger<CreateStudioDraftTool>.Instance).InvokeAsync(
            context, McpTestFactory.ParseJson("""{"packageKey":"parks-map","family":"map"}"""), CancellationToken.None);
        created.IsError.Should().BeFalse(created.Content[0].Text);
        var draftId = created.StructuredContent!.Value.GetProperty("draftId").GetGuid();
        var draft = (await Lifecycle.GetDraftAsync(draftId))!;
        draft.Envelope.SchemaVersion.Should().Be(StudioPackageFamilyRegistry.CurrentSchemaVersion);
        ShouldBeValid(draft.Envelope);

        var added = await new AddStudioLayerTool(_jobService, NullLogger<AddStudioLayerTool>.Instance).InvokeAsync(
            context,
            McpTestFactory.ParseJson($$$"""{"draftId":"{{{draftId}}}","generation":1,"layer":{"id":"parks","sourceId":"svc-parks/0"}}"""),
            CancellationToken.None);

        added.IsError.Should().BeFalse(added.Content[0].Text);
        ShouldBeValid((await Lifecycle.GetDraftAsync(draftId))!.Envelope);
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp tools/call honua_studio_update_draft")]
    public async Task UpdateDraft_WithoutPackageKeyOrSchemaVersion_KeepsThem()
    {
        var context = StudioContext();
        var created = await new CreateStudioDraftTool(_jobService, NullLogger<CreateStudioDraftTool>.Instance).InvokeAsync(
            context, McpTestFactory.ParseJson("""{"packageKey":"parks-map","family":"map"}"""), CancellationToken.None);
        var draftId = created.StructuredContent!.Value.GetProperty("draftId").GetGuid();

        var updated = await new UpdateStudioDraftTool(_jobService, NullLogger<UpdateStudioDraftTool>.Instance).InvokeAsync(
            context,
            McpTestFactory.ParseJson($$"""{"draftId":"{{draftId}}","generation":1,"workspaceId":"parks"}"""),
            CancellationToken.None);

        updated.IsError.Should().BeFalse(updated.Content[0].Text);
        var draft = (await Lifecycle.GetDraftAsync(draftId))!;
        draft.PackageKey.Should().Be("parks-map");
        draft.WorkspaceId.Should().Be("parks");
        draft.Envelope.SchemaVersion.Should().Be(StudioPackageFamilyRegistry.CurrentSchemaVersion);
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp tools/list")]
    public void DraftSchemas_StateTheAcceptedSchemaVersion_AndDoNotRequireItOrThePackageKeyOnUpdate()
    {
        var create = StudioMcpSchemas.CreateDraftArgumentSchema;
        create.GetProperty("required").EnumerateArray().Select(name => name.GetString()).Should().Equal("packageKey", "family");
        create.GetProperty("properties").GetProperty("schemaVersion").GetProperty("enum").EnumerateArray()
            .Select(value => value.GetString()).Should().Equal(StudioPackageFamilyRegistry.CurrentSchemaVersion);

        StudioMcpSchemas.UpdateDraftArgumentSchema.GetProperty("required").EnumerateArray()
            .Select(name => name.GetString()).Should().Equal("draftId", "generation");
    }

    private IStudioPackageLifecycleService Lifecycle => _studio.GetRequiredService<IStudioPackageLifecycleService>();

    private CreateMapTool CreateMapTool(IPackageDraftStore? store = null) => new(
        _jobService,
        new MapDraftFactory(new GuidDraftIdentifierGenerator(), TimeProvider.System),
        store ?? new InMemoryPackageDraftStore(new PackageDraftRetentionOptions(), TimeProvider.System),
        NullLogger<CreateMapTool>.Instance);

    private DefaultHttpContext StudioContext(Action<IServiceCollection>? configure = null)
        => McpTestFactory.AuthenticatedHttpContextWithServices(services =>
        {
            services.AddSingleton(Lifecycle);
            services.AddSingleton(_studio.GetRequiredService<IStudioPackageValidator>());
            McpTestFactory.AddAllowingStudioAuthorization(services);
            AddParksCatalog(services);
            configure?.Invoke(services);
        });

    // svc-parks/0 is a layer anyone signed in can read; svc-restricted/0 needs a role the test caller lacks.
    private static void AddParksCatalog(IServiceCollection services)
    {
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphBuilder()
            .AddResource("res-parks", "parks")
            .AddStorageBinding("bind-parks", "res-parks", "public.parks", storageLayerId: 11)
            .AddService("svc-parks", "Parks")
            .AddPublication("pub-parks", "svc-parks", "res-parks", layerIndex: 0, storageBindingId: "bind-parks")
            .AddResource("res-restricted", "restricted", accessPolicy: new AccessPolicy { AllowedRoles = ["auditor"] })
            .AddStorageBinding("bind-restricted", "res-restricted", "public.restricted", storageLayerId: 12)
            .AddService("svc-restricted", "Restricted")
            .AddPublication("pub-restricted", "svc-restricted", "res-restricted", layerIndex: 0, storageBindingId: "bind-restricted")
            .BuildProvider());
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
    }

    private void ShouldBeValid(StudioPackageEnvelope envelope)
    {
        var validation = _studio.GetRequiredService<IStudioPackageValidator>().Validate(envelope);
        validation.Status.Should().NotBe(
            StudioPackageValidationStatus.Invalid,
            string.Join("; ", validation.Diagnostics.Select(diagnostic => $"{diagnostic.Code} at {diagnostic.Path}: {diagnostic.Message}")));
    }
}
