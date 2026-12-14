// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Geocoding.Features.Geocoding;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geocoding.Features.Geocoding.Providers;
using Honua.Geocoding.Features.Geocoding.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Core.Tests.Features.Geocoding;

// Regression tests for Geocoding Batch 5 audit fixes (FEAT-06, FEAT-10 Part 1).
public sealed class AuditFixGeocodingBatch5Tests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task BatchGeocodeAsync_PrimarySmallBatchCap_FailsOverToLargerCapSecondary_FEAT06()
    {
        var primary = new StubBatchProvider(
            "providerA",
            new GeocodeProviderCapabilities(SupportsBatch: true) { MaxBatchSize = 10 });
        var secondary = new StubBatchProvider(
            "providerB",
            new GeocodeProviderCapabilities(SupportsBatch: true) { MaxBatchSize = 100 });

        var config = new GeocodingConfiguration
        {
            DefaultProvider = "providerA",
            EnableFailover = true,
            MaxFailoverAttempts = 2
        };
        var registry = new GeocodeProviderRegistry(
            new EmptyServiceProvider(),
            [primary, secondary],
            Options.Create(config));
        var limitEnforcer = new GeocodeLimitEnforcer(Options.Create(config));
        var coordinator = new GeocodeCoordinatorService(
            registry,
            Options.Create(config),
            limitEnforcer,
            NullLogger<GeocodeCoordinatorService>.Instance);

        var queries = Enumerable.Range(1, 25).Select(i => $"{i} Main St").ToArray();
        var result = await coordinator.BatchGeocodeAsync(
            new BatchGeocodeRequest(queries),
            providerName: null,
            allowFailover: true,
            CancellationToken.None);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal("providerB", result.ProviderName);
        Assert.Equal(0, primary.BatchCallCount);
        Assert.Equal(1, secondary.BatchCallCount);
        Assert.Equal(25, result.Data!.Count);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void LocalPostgisGeocodeProvider_ScoreMatch_EmptyNormalizedQueryReturnsZero_FEAT10()
    {
        var scoreMethod = typeof(LocalPostgisGeocodeProvider).GetMethod(
            "ScoreMatch",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(scoreMethod);

        var emptyScore = (double)scoreMethod!.Invoke(null, ["", "123 main st"])!;
        Assert.Equal(0.0, emptyScore);

        var exactScore = (double)scoreMethod.Invoke(null, ["123 main st", "123 main st"])!;
        Assert.Equal(100.0, exactScore);

        var prefixScore = (double)scoreMethod.Invoke(null, ["123 main", "123 main st"])!;
        Assert.Equal(90.0, prefixScore);
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class StubBatchProvider(string name, GeocodeProviderCapabilities capabilities) : IGeocodeProvider
    {
        public string Name => name;

        public GeocodeProviderCapabilities Capabilities => capabilities;

        public int BatchCallCount { get; private set; }

        public Task<IReadOnlyList<GeocodeCandidate>> ForwardGeocodeAsync(
            ForwardGeocodeRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GeocodeCandidate>>([]);

        public Task<ReverseGeocodeMatch?> ReverseGeocodeAsync(
            ReverseGeocodeRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<ReverseGeocodeMatch?>(null);

        public Task<IReadOnlyList<GeocodeSuggestion>> SuggestAsync(
            SuggestGeocodeRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GeocodeSuggestion>>([]);

        public Task<IReadOnlyList<GeocodeCandidate>> BatchGeocodeAsync(
            BatchGeocodeRequest request,
            CancellationToken cancellationToken = default)
        {
            BatchCallCount++;
            IReadOnlyList<GeocodeCandidate> matches = request.Queries
                .Select(q => new GeocodeCandidate(q, -122.4, 37.8, 95.0, new Dictionary<string, string?>()))
                .ToArray();
            return Task.FromResult(matches);
        }

        public Task<GeocodeProviderHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new GeocodeProviderHealth(Name, true, LastChecked: DateTime.UtcNow));
    }
}
