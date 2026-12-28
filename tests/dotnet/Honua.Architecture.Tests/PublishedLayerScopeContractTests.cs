// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Assets;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Query;
using Honua.Core.Features.Styling.Abstractions;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed class PublishedLayerScopeContractTests
{
    [Fact]
    public void EveryContractThatReadsRowsByStorageLayer_RequiresTheScope()
    {
        var contracts = new[] { typeof(IFeatureReader).Assembly, typeof(IDistinctFeatureReader).Assembly }
            .Distinct()
            .SelectMany(static assembly => assembly.GetTypes())
            .Where(static type => type.IsInterface && type.IsPublic)
            .ToArray();
        var namespaces = contracts.Where(RequiresScope).Select(static type => type.Namespace).ToHashSet(StringComparer.Ordinal);
        var unmarked = contracts
            .Where(type => namespaces.Contains(type.Namespace))
            .Where(static type => !type.IsDefined(typeof(RequiresPublishedLayerScopeAttribute)))
            .Except(KeepsNoFeatureRows)
            .SelectMany(static type => type.GetMethods())
            .Where(static method => method.GetParameters().Any(static parameter => parameter.Name is "layerId" or "targetLayerId" or "query"))
            .Where(static method => !method.IsDefined(typeof(RequiresPublishedLayerScopeAttribute)))
            .Select(static method => $"{method.DeclaringType!.Name}.{method.Name}")
            .Except(ReadsNoFeatureRows, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        string.Join(", ", unmarked).Should().BeEmpty("a contract that reads or edits rows of a storage layer must carry [RequiresPublishedLayerScope]");
    }

    private static bool RequiresScope(Type contract)
        => contract.IsDefined(typeof(RequiresPublishedLayerScopeAttribute))
            || contract.GetMethods().Any(static method => method.IsDefined(typeof(RequiresPublishedLayerScopeAttribute)));

    private static readonly Type[] KeepsNoFeatureRows =
    [
        typeof(IAlertAdminStore),
        typeof(IAlertRuleRepository),
        typeof(IAlertStateStore),
        typeof(IFeatureCacheManager),
        typeof(IGeoServicesStyleConverter),
        typeof(ILayerStyleCatalog),
        typeof(IRegisteredLayerStyleLookup),
        typeof(IRegisteredStylePolicyLookup),
        typeof(ISharedStyleConsumerIndex),
        typeof(IStyleCatalog),
    ];

    private static readonly string[] ReadsNoFeatureRows =
    [
        $"{nameof(IAssetProfileStore)}.{nameof(IAssetProfileStore.ListAsync)}",
        $"{nameof(IChangeTracker)}.{nameof(IChangeTracker.GetLayerGenerationAsync)}",
        $"{nameof(IChangeTracker)}.{nameof(IChangeTracker.HasLayerChangedSinceAsync)}",
        $"{nameof(ICountedFeatureStreamReader)}.{nameof(ICountedFeatureStreamReader.CanResolveEmptyPageFromCount)}",
        $"{nameof(ICountedFeatureStreamReader)}.{nameof(ICountedFeatureStreamReader.ReturnsExactEmptyPageTotal)}",
        $"{nameof(IQueryProcessor)}.{nameof(IQueryProcessor.BuildCacheKey)}",
        $"{nameof(IQueryProcessor)}.{nameof(IQueryProcessor.OptimizeQuery)}",
        $"{nameof(IQueryProcessor)}.{nameof(IQueryProcessor.ShouldUseStreaming)}",
        $"{nameof(IQueryProcessor)}.{nameof(IQueryProcessor.ToFeatureQuery)}",
        $"{nameof(IQueryProcessor)}.{nameof(IQueryProcessor.ValidateQuery)}",
        $"{nameof(IWorkTaskStore)}.{nameof(IWorkTaskStore.ListAsync)}",
        $"{nameof(IWorkTaskStore)}.{nameof(IWorkTaskStore.ListHistoryAsync)}",
    ];
}
