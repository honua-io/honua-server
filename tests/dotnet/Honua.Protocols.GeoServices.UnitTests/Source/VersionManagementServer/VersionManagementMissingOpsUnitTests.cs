// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Services;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.GeoServices.VersionManagementServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Protocols.GeoServices.UnitTests.Source.VersionManagementServer;

public sealed partial class VersionManagementMissingOpsUnitTests
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    [UnitTest]
    public void StripWithheldJsonFields_MalformedOrNonObjectJson_FailsClosed()
    {
        var method = typeof(VersionManagementServerEndpoints).GetMethod("StripWithheldJsonFields", PrivateStatic)!;
        var withheld = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "secret" };

        method.Invoke(null, ["{\"secret\":\"x\",\"name\":\"ok\"}", withheld])
            .Should().Be("{\"name\":\"ok\"}");
        method.Invoke(null, ["{not-valid-json", withheld]).Should().BeNull();
        method.Invoke(null, ["[1,2,3]", withheld]).Should().BeNull();
    }

    [UnitTest]
    public void TryResolveOwner_AuthenticatedWithoutNameOrSubject_ReturnsForbidden()
    {
        var method = typeof(VersionManagementServerEndpoints).GetMethod("TryResolveOwner", PrivateStatic)!;
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([], "Bearer")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        var result = ((string? Owner, IResult? Error))method.Invoke(null, [context])!;
        result.Owner.Should().BeNull();
        (result.Error as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task HandleJobStatus_ProtectedVersionNonOwner_ReturnsForbidden()
    {
        var versionId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Protected)]);

        var runner = Substitute.For<IVersionJobRunner>();
        runner.GetJobAsync(jobId, Arg.Any<CancellationToken>()).Returns(new VersionJob(
            jobId, "svc", versionId, VersionJobKind.Reconcile, VersionJobStatus.Succeeded,
            VersionReconcilePolicy.None, DateTimeOffset.UtcNow));

        var context = CreateContext(new TestRequest { User = "bob", Manager = manager });
        var validator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleJobStatus", PrivateStatic)!;
        var result = await (Task<IResult>)method.Invoke(
            null, ["svc", versionId.ToString(), jobId.ToString(), context, validator, manager, runner, CancellationToken.None])!;
        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task HandleReconcile_WithPostBlockedByDrift_ReportsCanPostFalse()
    {
        var versionId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Private)]);
        manager.GetActiveSessionsAsync(versionId, Arg.Any<CancellationToken>()).Returns([]);
        manager.ReconcileAsync(versionId, VersionReconcilePolicy.None, VersionConflictDetection.ByAttribute, Arg.Any<CancellationToken>())
            .Returns(new VersionReconcileResult(ImmutableArray<VersionReconcileConflict>.Empty, CanPost: true, NewCommonAncestorGeneration: 5));
        manager.PostAsync(versionId, Arg.Any<CancellationToken>())
            .Returns(new VersionPostResult(Posted: false, AppliedChanges: 0, ServerGeneration: 0, BlockedByConflicts: true));

        var context = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "withPost=true", IncludeCustomLayer = true });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleReconcile", PrivateStatic)!;
        var result = await (Task<IResult>)method.Invoke(
            null, ["svc", versionId.ToString(), context, manager, Substitute.For<IVersionJobRunner>(), CancellationToken.None])!;

        var body = await ExecuteResultAsync(context, result);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("posted").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("canPost").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    public async Task HandlePurgeLock_RecordsAdminAuditEvent()
    {
        var versionId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Private)]);
        manager.PurgeLockAsync(Arg.Any<VersionPurgeLockRequest>(), Arg.Any<CancellationToken>())
            .Returns(new VersionPurgeLockResult { PurgedSessionCount = 2, LockReleased = true, Moment = 42 });

        var auditLog = Substitute.For<IAuditLog>();
        var context = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "sessionOwner=bob", AuditLog = auditLog });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandlePurgeLock", PrivateStatic)!;
        var callType = typeof(VersionManagementServerEndpoints).GetNestedType("RouteVersionCall", BindingFlags.NonPublic)!;
        var call = Activator.CreateInstance(callType, ["svc", versionId.ToString(), context])!;
        var result = await (Task<IResult>)method.Invoke(null, [call, CancellationToken.None])!;

        var body = await ExecuteResultAsync(context, result);
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("purgedSessionCount").GetInt32().Should().Be(2);
        await auditLog.Received(1).RecordAsync(
            Arg.Is<AuditEvent>(e =>
                e.EventType == AuditEventType.AdminAction
                && e.Action == "versioning.purgeLock"
                && e.Actor == "alice"
                && e.Details.Contains("\"purgedSessionCount\":2")
                && e.Details.Contains("\"lockOwnerFilter\":\"bob\"")),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HandleReconcile_BlockedByAnotherUsersEditSession_Returns409()
    {
        var versionId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Public)]);
        manager.GetActiveSessionsAsync(versionId, Arg.Any<CancellationToken>()).Returns([
            new VersionSessionInfo
            {
                SessionId = Guid.NewGuid(),
                VersionId = versionId,
                Mode = VersionSessionMode.Edit,
                Owner = "bob",
                AcquiredAt = DateTimeOffset.UtcNow,
                LastHeartbeatAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                Moment = 7,
            },
        ]);

        var context = CreateFormContext(new TestRequest { User = "alice", Manager = manager, IncludeCustomLayer = true });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleReconcile", PrivateStatic)!;
        var result = await (Task<IResult>)method.Invoke(
            null, ["svc", versionId.ToString(), context, manager, Substitute.For<IVersionJobRunner>(), CancellationToken.None])!;

        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [UnitTest]
    public async Task HandleStartEditing_PublicVersion_ForbidsNonOwnerEditor()
    {
        var versionId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Public)]);

        var context = CreateFormContext(new TestRequest { User = "bob", Manager = manager });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleStartEditing", PrivateStatic)!;
        var result = await (Task<IResult>)method.Invoke(null, ["svc", versionId.ToString(), context, manager, CancellationToken.None])!;

        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await manager.DidNotReceiveWithAnyArgs().StartSessionAsync(default!, default);
    }

    [UnitTest]
    public async Task HandleCreate_AndList_UseCanonicalServiceIdAcrossNameAndIdRoutes()
    {
        var captured = new List<CreateVersionRequest>();
        var versionId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.CreateAsync(Arg.Do<CreateVersionRequest>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(call => MakeVersion(versionId, "alice", VersionAccess.Public) with { ServiceId = call.Arg<CreateVersionRequest>().ServiceId });
        manager.ListAsync(Arg.Any<CancellationToken>())
            .Returns(_ => captured.Select(r => MakeVersion(versionId, "alice", VersionAccess.Public) with { ServiceId = r.ServiceId }).ToArray());

        var createCtx = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "versionName=b1", ServiceId = "svc-id-1", ServiceName = "Parcels", IncludeCustomLayer = true });
        var create = typeof(VersionManagementServerEndpoints).GetMethod("HandleCreate", PrivateStatic)!;
        var createRes = await (Task<IResult>)create.Invoke(null, ["Parcels", createCtx, manager, CancellationToken.None])!;
        _ = await ExecuteResultAsync(createCtx, createRes);
        captured.Single().ServiceId.Should().Be("svc-id-1");

        var listCtx = CreateContext(new TestRequest { User = "alice", Manager = manager, ServiceId = "svc-id-1", ServiceName = "Parcels" });
        var validator = listCtx.RequestServices.GetRequiredService<IResourceValidator>();
        var list = typeof(VersionManagementServerEndpoints).GetMethod("HandleListVersions", PrivateStatic)!;
        var listRes = await (Task<IResult>)list.Invoke(null, ["svc-id-1", listCtx, validator, manager, CancellationToken.None])!;
        using var doc = JsonDocument.Parse(await ExecuteResultAsync(listCtx, listRes));
        doc.RootElement.GetProperty("versions").GetArrayLength().Should().Be(1);
    }

    [UnitTest]
    public async Task HandleCreate_ServiceWithoutLayers_IsRefused()
    {
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        var context = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "versionName=b1" });
        context.Request.Path = "/rest/services/svc/VersionManagementServer/create";
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleCreate", PrivateStatic)!;

        var result = await (Task<IResult>)method.Invoke(null, ["svc", context, manager, CancellationToken.None])!;

        using var doc = JsonDocument.Parse(await ExecuteResultAsync(context, result));
        var error = doc.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetRawText().Should().Contain("no feature layers");
        await manager.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    [UnitTest]
    public async Task HandleDelete_ServiceWithoutLayers_DeletesTheVersion()
    {
        var versionId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Private)]);
        manager.DeleteAsync(versionId, Arg.Any<CancellationToken>()).Returns(true);
        var context = CreateFormContext(new TestRequest { User = "alice", Manager = manager });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleDelete", PrivateStatic)!;

        var result = await (Task<IResult>)method.Invoke(null, ["svc", versionId.ToString(), context, manager, CancellationToken.None])!;

        using var doc = JsonDocument.Parse(await ExecuteResultAsync(context, result));
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        await manager.Received(1).DeleteAsync(versionId, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HandleDifferences_TranslatesPublicLayerAndObjectIds_AndScopesAuthorizedLayers()
    {
        var versionId = Guid.NewGuid();
        VersionDifferencesRequest? seen = null;
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Public)]);
        manager.GetDifferencesAsync(default, default)
            .ReturnsForAnyArgs(call =>
            {
                seen = call.Arg<VersionDifferencesRequest>();
                return SampleCustomDifferenceResult();
            });

        var context = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "layers=0", IncludeCustomLayer = true });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleDifferences", PrivateStatic)!;
        var callType = typeof(VersionManagementServerEndpoints).GetNestedType("RouteVersionCall", BindingFlags.NonPublic)!;
        var result = await (Task<IResult>)method.Invoke(null, [Activator.CreateInstance(callType, ["svc", versionId.ToString(), context])!, CancellationToken.None])!;

        using var doc = JsonDocument.Parse(await ExecuteResultAsync(context, result));
        seen!.Value.LayerIds.Should().BeEquivalentTo([99]);
        var item = doc.RootElement.GetProperty("differences")[0];
        item.GetProperty("layerId").GetInt32().Should().Be(0);
        item.GetProperty("objectId").GetInt64().Should().Be(5001);
    }
}
