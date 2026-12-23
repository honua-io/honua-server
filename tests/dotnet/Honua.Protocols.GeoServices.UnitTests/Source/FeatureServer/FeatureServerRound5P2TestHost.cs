// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

internal static class FeatureServerRound5P2TestHost
{
    public const string ServiceId = "test-service";
    public const int LayerId = 0;

    public static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "points" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Nullable = true }
            ]
        };

    public static Task<IResult> InvokeCoreHandlerAsync(
        string methodName,
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values)
    {
        var method = typeof(FeatureServerEndpoints).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)!;
        return (Task<IResult>)method.Invoke(null, [ServiceId, LayerId, values, context])!;
    }

    public static async Task<JsonDocument> ExecuteJsonAsync(IResult result, HttpContext context)
    {
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    public static DefaultHttpContext BuildHttpContext(
        IFeatureReader reader,
        HonuaEdition edition = HonuaEdition.Community,
        int maxH3CellsPerQuery = 1000)
    {
        var snapshot = BuildSnapshot();
        var services = BuildServiceProvider(new TestHostOptions
        {
            Snapshot = snapshot,
            Reader = reader,
            Edition = edition,
            MaxH3CellsPerQuery = maxH3CellsPerQuery
        });
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        context.Request.Path = $"/rest/services/{ServiceId}/FeatureServer/{LayerId}/query";
        return context;
    }

    private readonly record struct TestHostOptions
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required IFeatureReader Reader { get; init; }
        public required HonuaEdition Edition { get; init; }
        public required int MaxH3CellsPerQuery { get; init; }
    }

    private static MetadataV2GraphSnapshot BuildSnapshot()
    {
        var resource = CreateResource();
        var allowAnonymous = new AccessPolicy { AllowAnonymous = true };
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-1", ServiceId, protocols: ["FeatureServer"], accessPolicy: allowAnonymous)
            .AddResource("res-1", "points", fields: [.. resource.SchemaFields], accessPolicy: allowAnonymous)
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: LayerId)
            .Build();
        return new MetadataV2GraphSnapshot(graph, "\"etag\"", DateTimeOffset.UtcNow);
    }

    private static ServiceProvider BuildServiceProvider(TestHostOptions options)
    {
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(options.Snapshot);

        var resourceValidator = CreateResourceValidator(options.Snapshot);
        var licenseProvider = Substitute.For<ILicenseStatusProvider>();
        licenseProvider.GetCurrentStatus().Returns(
            new LicenseStatus(options.Edition, IsValid: true, ExpiresAt: null, LicensedTo: "test"));

        var h3Checker = Substitute.For<IH3CapabilityChecker>();
        h3Checker.IsH3AvailableAsync(Arg.Any<CancellationToken>()).Returns(true);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(snapshotProvider);
        services.AddSingleton(resourceValidator);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(licenseProvider);
        services.AddSingleton(h3Checker);
        services.AddSingleton(options.Reader);
        services.AddSingleton(Options.Create(new LimitsOptions
        {
            Query = new QueryLimits { MaxH3CellsPerQuery = options.MaxH3CellsPerQuery }
        }));
        return services.BuildServiceProvider();
    }

    private static IResourceValidator CreateResourceValidator(MetadataV2GraphSnapshot snapshot)
    {
        var triple = new MetadataV2ServiceLayerTriple(
            snapshot.Graph.Services[0],
            snapshot.Graph.Publications[0],
            snapshot.Graph.Resources[0])
        { Snapshot = snapshot };
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceLayerV2Async(ServiceId, LayerId, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple, snapshot));
        validator.ValidateServiceLayerV2Async(ServiceId, LayerId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple, snapshot));
        return validator;
    }
}
