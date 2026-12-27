// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerH3TileFieldMaskTests
{
    private const int LayerId = 0;

    [UnitTest]
    public async Task HandleH3Tile_WhereReferencesMaskedField_ReturnsBadRequestAndDoesNotCallTileProvider()
    {
        var tileProvider = CreateTileProvider();
        var maskSource = CreateMaskSource("salary");
        var context = BuildContext(tileProvider, maskSource, where: "salary > 100000");

        var result = await InvokeHandleH3TileAsync(context);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await tileProvider.DidNotReceiveWithAnyArgs().GetH3MvtTileAsync(
            default, default, default, default, default, default, default!, default!, default);
    }

    [UnitTest]
    public async Task HandleH3Tile_WhereReferencesHiddenSchemaField_ReturnsBadRequestAndDoesNotCallTileProvider()
    {
        var tileProvider = CreateTileProvider();
        var context = BuildContext(tileProvider, maskSource: null, where: "secret_note = 'classified'");

        var result = await InvokeHandleH3TileAsync(context);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await tileProvider.DidNotReceiveWithAnyArgs().GetH3MvtTileAsync(
            default, default, default, default, default, default, default!, default!, default);
    }

    [UnitTest]
    public async Task HandleH3Tile_RefusedLayerByFieldMask_Returns403ProblemJsonAndDoesNotCallTileProvider()
    {
        var tileProvider = CreateTileProvider();
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());
        var context = BuildContext(tileProvider, maskSource, where: null);

        var result = await InvokeHandleH3TileAsync(context);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        context.Response.ContentType.Should().Contain("application/problem+json");
        await tileProvider.DidNotReceiveWithAnyArgs().GetH3MvtTileAsync(
            default, default, default, default, default, default, default!, default!, default);
    }

    [UnitTest]
    public async Task HandleH3Tile_VisibleWhereWithMaskedColumn_StampsEnforcedMaskedFieldsOnQuery()
    {
        FeatureQuery? captured = null;
        var tileProvider = Substitute.For<ITileProvider>();
        tileProvider.GetH3MvtTileAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Do<FeatureQuery?>(query => captured = query),
                Arg.Any<TileOptions>(), Arg.Any<TileLimits>(), Arg.Any<CancellationToken>())
            .Returns((byte[]?)[0x1A, 0x02, 0x28, 0x29]);
        var maskSource = CreateMaskSource("salary");
        var context = BuildContext(tileProvider, maskSource, where: "category = 'park'");

        var result = await InvokeHandleH3TileAsync(context);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        captured.Should().NotBeNull();
        captured!.Value.EnforcedMaskedFields.Should().NotBeNull();
        captured.Value.EnforcedMaskedFields!.Value.Should().Contain("salary").And.Contain("secret_note");
    }

    private static Task<IResult> InvokeHandleH3TileAsync(HttpContext context)
    {
        var method = typeof(FeatureServerEndpoints).GetMethod(
            "HandleH3Tile",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();
        return (Task<IResult>)method!.Invoke(null, [LayerId, 5, 16, 11, context, CancellationToken.None])!;
    }

    private static ITileProvider CreateTileProvider()
    {
        var provider = Substitute.For<ITileProvider>();
        provider.GetH3MvtTileAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(), Arg.Any<TileLimits>(), Arg.Any<CancellationToken>())
            .Returns((byte[]?)[0x1A, 0x02, 0x28, 0x29]);
        return provider;
    }

    private static IFieldMaskSource CreateMaskSource(params string[] fields)
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(fields));
        return maskSource;
    }

    private static DefaultHttpContext BuildContext(
        ITileProvider tileProvider,
        IFieldMaskSource? maskSource,
        string? where)
    {
        var services = BuildServices(tileProvider, maskSource);
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        context.Request.Path = $"/tiles/{LayerId}/h3/5/16/11.mvt";
        context.Request.QueryString = string.IsNullOrWhiteSpace(where)
            ? QueryString.Create("resolution", "5")
            : QueryString.Create(new Dictionary<string, string?> { ["resolution"] = "5", ["where"] = where });
        return context;
    }

    private static ServiceProvider BuildServices(ITileProvider tileProvider, IFieldMaskSource? maskSource)
    {
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(BuildSnapshot());

        var queryValidator = Substitute.For<ICommonQueryValidator>();
        queryValidator.ValidateAllowedParameters(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<IReadOnlySet<string>>())
            .Returns(ValidationResult.Success());

        var translator = Substitute.For<IFilterExpressionTranslator>();
        translator.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(new SqlFragment("1 = 1", []));

        var licenseProvider = Substitute.For<ILicenseStatusProvider>();
        licenseProvider.GetCurrentStatus().Returns(
            new LicenseStatus(HonuaEdition.Pro, IsValid: true, ExpiresAt: null, LicensedTo: "test"));

        var h3Checker = Substitute.For<IH3CapabilityChecker>();
        h3Checker.IsH3AvailableAsync(Arg.Any<CancellationToken>()).Returns(true);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(snapshotProvider);
        services.AddSingleton(queryValidator);
        services.AddSingleton<IFilterExpressionService>(new FilterExpressionService(translator));
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(Options.Create(new TileOptions()));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton(licenseProvider);
        services.AddSingleton(h3Checker);
        services.AddSingleton(tileProvider);
        if (maskSource is not null)
        {
            services.AddSingleton(maskSource);
        }

        return services.BuildServiceProvider();
    }

    private static MetadataV2GraphSnapshot BuildSnapshot()
    {
        var allowAnonymous = new AccessPolicy { AllowAnonymous = true };
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-1", "test-service", protocols: [ServiceProtocols.FeatureServer], accessPolicy: allowAnonymous)
            .AddResource(
                "res-1",
                "points",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "salary", Type = MetadataV2FieldType.Integer, Nullable = true },
                    new MetadataV2Field { Name = "secret_note", Type = MetadataV2FieldType.String, Nullable = true, Hidden = true }
                ],
                accessPolicy: allowAnonymous)
            .AddStorageBinding("bind-1", "res-1", "public.points", storageLayerId: LayerId)
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: LayerId, storageBindingId: "bind-1")
            .Build();
        return new MetadataV2GraphSnapshot(graph, "\"etag\"", DateTimeOffset.UtcNow);
    }
}
