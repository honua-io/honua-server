// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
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
            PublicationType = MetadataV2LayerType.Custom,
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

    private static GdbVersion MakeVersion(Guid id, string owner, VersionAccess access) => new()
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
    };

    private static async Task<string> ExecuteResultAsync(DefaultHttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }
}
