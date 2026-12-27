// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class HonuaLayerSinkDirectSubmitTests
{
    private static readonly string[] ExpectedInputs =
        ["input", "layer", "targetSrid", "loadMode", "schema", "geometryColumn", "keyFields", "batchId"];

    private readonly BuiltInProcessCatalog _catalog = new();

    [UnitTest]
    public void Catalog_HonuaLayerSink_IsOgcCallableWithExpectedInputs()
    {
        var definition = _catalog.GetProcess(HonuaLayerSinkExecutor.HandledProcessId);

        definition.Should().NotBeNull();
        definition!.ExecutionKind.Should().Be(ProcessExecutionKind.Job);
        ProcessExecutionCapabilityCatalog.IsOgcCallable(definition).Should().BeTrue();
        ProcessExecutionEligibility.IsJobCallable(definition).Should().BeTrue();
        definition.Parameters.Select(static p => p.Name).Should().BeEquivalentTo(ExpectedInputs);
    }

    [UnitTest]
    public void DirectSubmitPlanValidator_HonuaLayerSink_IsAccepted()
    {
        var (violations, _) = DirectSubmitPlanValidator.Evaluate(
            SinkPlan(("input", "data:application/geo+json;base64,e30="), ("layer", "parcels")),
            _catalog);

        violations.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Authorizer_ExistingLayerDenied_RejectsBeforeAcceptingJob()
    {
        var authorizer = CreateAuthorizer(BuildScopeFactory(granted: [], existingRelation: "etl.parcels"));

        var act = () => authorizer.EnsureSinkDestinationsAuthorizedAsync(
            SinkPlan(("input", "data:application/geo+json;base64,e30="), ("schema", "etl"), ("layer", "parcels")),
            Principal("editor"),
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .WithMessage("*insert permission*");
    }

    [UnitTest]
    public async Task Authorizer_ExistingLayerGranted_AllowsSubmit()
    {
        var authorizer = CreateAuthorizer(BuildScopeFactory(granted: [AuthorizationOperation.Insert], existingRelation: "etl.parcels"));

        var act = () => authorizer.EnsureSinkDestinationsAuthorizedAsync(
            SinkPlan(("input", "data:application/geo+json;base64,e30="), ("schema", "etl"), ("layer", "parcels")),
            Principal("editor"),
            CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task Authorizer_NewTable_RequiresAdminRole()
    {
        var authorizer = CreateAuthorizer(BuildScopeFactory(granted: [], existingRelation: null));
        var plan = SinkPlan(("input", "data:application/geo+json;base64,e30="), ("schema", "etl"), ("layer", "new_layer"));

        var nonAdminAct = () => authorizer.EnsureSinkDestinationsAuthorizedAsync(plan, Principal("editor"), CancellationToken.None);
        await nonAdminAct.Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .WithMessage("*administrative role*");

        var adminAct = () => authorizer.EnsureSinkDestinationsAuthorizedAsync(plan, Principal("admin"), CancellationToken.None);
        await adminAct.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task Authorizer_UpsertWithoutKeyFields_RejectsWithValidationError()
    {
        var authorizer = CreateAuthorizer(
            BuildScopeFactory(granted: [AuthorizationOperation.Insert, AuthorizationOperation.Update], existingRelation: "etl.parcels"));

        var act = () => authorizer.EnsureSinkDestinationsAuthorizedAsync(
            SinkPlan(
                ("input", "data:application/geo+json;base64,e30="),
                ("schema", "etl"),
                ("layer", "parcels"),
                ("loadMode", "upsert")),
            Principal("editor"),
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*keyFields*");
    }

    [UnitTest]
    public async Task Authorizer_NoScopeFactory_FailsClosed()
    {
        var authorizer = CreateAuthorizer(scopeFactory: null);

        var act = () => authorizer.EnsureSinkDestinationsAuthorizedAsync(
            SinkPlan(("input", "data:application/geo+json;base64,e30="), ("layer", "parcels")),
            Principal("admin"),
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .WithMessage("*authorization scope*");
    }

    private static GeoprocessingJobAuthorizer CreateAuthorizer(IServiceScopeFactory? scopeFactory)
    {
        var httpAccessor = Substitute.For<IHttpContextAccessor>();
        var guard = new GeoprocessingLayerAccessGuard(httpAccessor, scopeFactory, NullLogger<GeoprocessingJobService>.Instance);
        return new GeoprocessingJobAuthorizer(
            Substitute.For<IOperatorAuthorizationEvaluator>(),
            Substitute.For<IOperatorApprovalEvaluator>(),
            Substitute.For<IOperatorScopeAuthorizer>(),
            Substitute.For<ILayerAccessAuthorizer>(),
            guard,
            httpAccessor,
            NullLogger<GeoprocessingJobService>.Instance);
    }

    private static IServiceScopeFactory BuildScopeFactory(AuthorizationOperation[] granted, string? existingRelation)
    {
        var builder = new TestMetadataV2GraphBuilder();
        if (existingRelation is not null)
        {
            builder.AddService("svc", "svc", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
                .AddResource("res", "parcels")
                .AddStorageBinding("bind", "res", existingRelation, storageLayerId: 42)
                .AddPublication("pub", "svc", "res", layerIndex: 0, storageBindingId: "bind");
        }

        var permissions = Substitute.For<IPermissionResolver>();
        permissions.AuthorizeAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<AuthorizationOperation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => granted.Contains(call.Arg<AuthorizationOperation>())
                ? PermissionDecision.Allow(new PermissionGrant { Service = "svc", Layer = "*", Operation = "write" })
                : PermissionDecision.NoMatch());

        var services = new ServiceCollection();
        services.AddOptions<RbacOptions>();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(builder.Build()));
        services.AddSingleton(permissions);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static AnalysisPlan SinkPlan(params (string Key, string Value)[] inputs)
        => new()
        {
            PlanId = "direct-sink",
            IntentId = "direct-sink",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "sink",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = HonuaLayerSinkExecutor.HandledProcessId,
                    Inputs = inputs.ToDictionary(static entry => entry.Key, static entry => entry.Value, StringComparer.Ordinal)
                }
            ]
        };

    private static ClaimsPrincipal Principal(string role)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, role), new Claim(ClaimTypes.Role, role)], "TestAuth"));
}
