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

public sealed class VersionManagementMissingOpsUnitTests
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

        var context = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "withPost=true" });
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

        var context = CreateFormContext(new TestRequest { User = "alice", Manager = manager });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleReconcile", PrivateStatic)!;
        var result = await (Task<IResult>)method.Invoke(
            null, ["svc", versionId.ToString(), context, manager, Substitute.For<IVersionJobRunner>(), CancellationToken.None])!;

        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [UnitTest]
    public async Task HandleStartEditing_PublicVersion_AllowsNonOwnerEditor()
    {
        var versionId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Public)]);
        manager.StartSessionAsync(Arg.Any<VersionSessionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new VersionSessionInfo
            {
                SessionId = sessionId,
                VersionId = versionId,
                Mode = VersionSessionMode.Edit,
                Owner = "bob",
                AcquiredAt = DateTimeOffset.UtcNow,
                LastHeartbeatAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
                Moment = 9,
            });

        var context = CreateFormContext(new TestRequest { User = "bob", Manager = manager });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleStartEditing", PrivateStatic)!;
        var result = await (Task<IResult>)method.Invoke(null, ["svc", versionId.ToString(), context, manager, CancellationToken.None])!;

        var body = await ExecuteResultAsync(context, result);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("moment").GetInt64().Should().Be(9);
        Guid.Parse(doc.RootElement.GetProperty("sessionId").GetString()!).Should().Be(sessionId);
    }

    [UnitTest]
    public async Task HandleCreate_AndList_UseCanonicalServiceIdAcrossNameAndIdRoutes()
    {
        var captured = new List<CreateVersionRequest>();
        var versionId = Guid.NewGuid();
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.CreateAsync(Arg.Do<CreateVersionRequest>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(call => MakeVersion(versionId, "alice", VersionAccess.Public, call.Arg<CreateVersionRequest>().ServiceId));
        manager.ListAsync(Arg.Any<CancellationToken>())
            .Returns(_ => captured.Select(r => MakeVersion(versionId, "alice", VersionAccess.Public, r.ServiceId)).ToArray());

        var createCtx = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "versionName=b1", ServiceId = "svc-id-1", ServiceName = "Parcels" });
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

    private static VersionDifferencesResult SampleCustomDifferenceResult() => new()
    {
        FromMoment = 1,
        ToMoment = 2,
        TotalCount = 1,
        ExceededTransferLimit = false,
        Differences =
        [
            new VersionDifferenceFeature
            {
                LayerId = 99,
                ObjectId = 7,
                DifferenceType = VersionDifferenceType.Insert,
                AttributesJson = "{\"parcel_id\":5001,\"name\":\"a\"}",
                BranchGeneration = 2,
            },
        ],
    };

    [UnitTest]
    public async Task HandleRestoreRows_TranslatesIds_AndMapsRlsDenialTo403()
    {
        var versionId = Guid.NewGuid();
        VersionRestoreRowsRequest? seen = null;
        var manager = Substitute.For<IVersionManager>();
        manager.SupportsVersioning.Returns(true);
        manager.ListAsync(Arg.Any<CancellationToken>()).Returns([MakeVersion(versionId, "alice", VersionAccess.Private)]);
        manager.RestoreRowsAsync(Arg.Do<VersionRestoreRowsRequest>(r => seen = r), Arg.Any<CancellationToken>())
            .Returns(new VersionRestoreRowsResult(1, 5, [new VersionRestoreRowOutcome { LayerId = 99, ObjectId = 5001, Restored = true, Reason = "removed_branch_insert" }]));

        var okCtx = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "rows=[{\"layerId\":0,\"objectId\":5001}]", IncludeCustomLayer = true });
        var method = typeof(VersionManagementServerEndpoints).GetMethod("HandleRestoreRows", PrivateStatic)!;
        var callType = typeof(VersionManagementServerEndpoints).GetNestedType("RouteVersionCall", BindingFlags.NonPublic)!;
        var okRes = await (Task<IResult>)method.Invoke(null, [Activator.CreateInstance(callType, ["svc", versionId.ToString(), okCtx])!, CancellationToken.None])!;
        var okBody = await ExecuteResultAsync(okCtx, okRes);
        okCtx.Response.StatusCode.Should().Be(StatusCodes.Status200OK, okBody);
        using var okDoc = JsonDocument.Parse(okBody);
        seen!.Value.Rows.Single().LayerId.Should().Be(99);
        seen.Value.PublicObjectIdFieldsByLayer![99].Should().Be("parcel_id");
        okDoc.RootElement.GetProperty("outcomes")[0].GetProperty("layerId").GetInt32().Should().Be(0);

        manager.RestoreRowsAsync(Arg.Any<VersionRestoreRowsRequest>(), Arg.Any<CancellationToken>())
            .Returns<VersionRestoreRowsResult>(_ => throw new ResourceAccessDeniedException());
        var denyCtx = CreateFormContext(new TestRequest { User = "alice", Manager = manager, FormBody = "rows=[{\"layerId\":0,\"objectId\":5001}]", IncludeCustomLayer = true });
        var denyRes = await (Task<IResult>)method.Invoke(null, [Activator.CreateInstance(callType, ["svc", versionId.ToString(), denyCtx])!, CancellationToken.None])!;
        (denyRes as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    private sealed class TestRequest
    {
        public required string User { get; init; }
        public required IVersionManager Manager { get; init; }
        public string FormBody { get; init; } = "";
        public IAuditLog? AuditLog { get; init; }
        public string Role { get; init; } = "editor";
        public string ServiceId { get; init; } = "svc";
        public string ServiceName { get; init; } = "svc";
        public bool IncludeCustomLayer { get; init; }
    }

    private static DefaultHttpContext CreateContext(TestRequest req)
    {
        var svc = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = req.ServiceId, Name = req.ServiceName },
            Protocols = [ServiceProtocols.FeatureServer],
            AccessPolicy = new AccessPolicy { AllowAnonymous = true, AllowAnonymousWrite = true },
        };
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceV2Async(req.ServiceId, ServiceProtocols.FeatureServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(svc));
        validator.ValidateServiceV2Async(req.ServiceName, ServiceProtocols.FeatureServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(svc));

        var graph = req.IncludeCustomLayer ? BuildCustomLayerGraph(svc) : new MetadataV2Graph { Services = [svc] };
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(Arg.Any<string>()).Returns(call =>
            new LicenseEntitlementDecision(call.Arg<string>(), true, HonuaEdition.Enterprise, LicenseValidationState.Valid, HonuaEdition.Pro, "test"));

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new RbacOptions()));
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(req.Manager);
        services.AddSingleton(validator);
        services.AddSingleton(license);
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        if (req.AuditLog is not null)
        {
            services.AddSingleton(req.AuditLog);
        }

        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, req.User), new Claim(ClaimTypes.Role, req.Role)], "Test")),
            Response = { Body = new MemoryStream() },
        };
    }

    private static MetadataV2Graph BuildCustomLayerGraph(MetadataV2Service svc)
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "parcel_id",
                    Type = MetadataV2FieldType.BigInteger,
                    SemanticRoles = ["id.primary"],
                },
            ],
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-1", Name = "bind-1" },
            ResourceId = "res-1",
            StorageType = MetadataV2StorageType.RelationalTable,
            StorageLayerId = 99,
        };
        var pub = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = svc.Metadata.Id,
            ResourceId = "res-1",
            LayerIndex = 0,
            PublicationType = MetadataV2LayerType.EsriFeatureLayer,
        };
        return new MetadataV2Graph { Services = [svc], Resources = [resource], StorageBindings = [binding], Publications = [pub] };
    }

    private static DefaultHttpContext CreateFormContext(TestRequest req)
    {
        var context = CreateContext(req);
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Form = new FormCollection(
            string.IsNullOrEmpty(req.FormBody)
                ? new Dictionary<string, StringValues>()
                : req.FormBody.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => new StringValues(p[1])));
        return context;
    }

    private static GdbVersion MakeVersion(Guid id, string owner, VersionAccess access, string? serviceId = null) => new()
    {
        VersionId = id,
        VersionName = "branch",
        Owner = owner,
        Access = access,
        State = VersionState.Active,
        CommonAncestorGeneration = 1,
        BranchGeneration = 3,
        CreatedAt = DateTimeOffset.UtcNow,
        ModifiedAt = DateTimeOffset.UtcNow,
        ServiceId = serviceId,
    };

    private static async Task<string> ExecuteResultAsync(DefaultHttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }
}
