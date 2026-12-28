// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class EndpointBehaviorCoverageGuardTests
{
    private const string BaselineRelativePath = "tests/dotnet/Honua.Architecture.SourceTests/endpoint-behavior-baseline.txt";

    [ArchitectureTest]
    public void RegisteredEndpoints_HaveBehaviorAssertionsOrReviewedBaselineEntry()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var registered = EndpointBehaviorCoverageAnalyzer.CollectRegisteredEndpoints(repoRoot);
        registered.Should().NotBeEmpty("EndpointRegistry files must declare registered endpoints");

        var covered = EndpointBehaviorCoverageAnalyzer.CollectBehaviorCoveredEndpoints(
            ArchitectureTestHelpers.CombinePath(repoRoot, "tests", "dotnet"));
        var baseline = ReadBaseline(repoRoot);
        var (missing, stale) = EndpointBehaviorCoverageAnalyzer.EvaluateCoverage(registered, covered, baseline);

        stale.Should().BeEmpty(
            "remove endpoints that now have behavior assertions (or were removed) from "
            + BaselineRelativePath + ": " + string.Join("; ", stale));
        missing.Should().BeEmpty(
            "ADR-0011 requires every new registered endpoint to have an integration test that asserts "
            + "response behavior (decoded body, protocol header contract, or read-back state) rather than "
            + "status code alone. Missing behavior coverage: " + string.Join("; ", missing));
    }

    [ArchitectureTest]
    public void HasBehaviorAssertion_RejectsStatusCodeOnlyAndContentTypeOnlyTests()
    {
        const string source = """
            class SampleTests
            {
                [IntegrationTest]
                [Endpoint("GET /api/v1/widgets")]
                public async Task StatusOnly()
                {
                    var response = await _client.GetAsync("/api/v1/widgets");
                    response.StatusCode.Should().Be(HttpStatusCode.OK);
                    response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
                }
            }
            """;

        var covered = EndpointBehaviorCoverageAnalyzer.CollectBehaviorCoveredFromSources([("SampleTests.cs", source)]);

        covered.Should().BeEmpty();
    }

    [ArchitectureTest]
    public void HasBehaviorAssertion_AcceptsDecodedBodyAndReadBackTests()
    {
        const string source = """
            class SampleTests
            {
                [IntegrationTest]
                [Endpoint("GET /api/v1/widgets")]
                public async Task ReadsJsonBody()
                {
                    var response = await _client.GetAsync("/api/v1/widgets");
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    doc.RootElement.GetProperty("count").GetInt32().Should().Be(2);
                }

                [IntegrationTest]
                [Endpoint("DELETE /api/v1/widgets/{id}")]
                public async Task DeletesAndReadsBack()
                {
                    var deleted = await _client.DeleteAsync("/api/v1/widgets/1");
                    deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
                    var readBack = await _client.GetAsync("/api/v1/widgets/1");
                    readBack.StatusCode.Should().Be(HttpStatusCode.NotFound);
                }
            }
            """;

        var covered = EndpointBehaviorCoverageAnalyzer.CollectBehaviorCoveredFromSources([("SampleTests.cs", source)]);

        covered.Should().Contain([
            "GET /api/v1/widgets",
            "DELETE /api/v1/widgets/{id}",
        ]);
    }

    [ArchitectureTest]
    public void HasBehaviorAssertion_AcceptsSameTypeHelperDelegation()
    {
        const string source = """
            class SampleTests
            {
                [IntegrationTest]
                [Endpoint("POST /api/v1/widgets")]
                public async Task DelegatesToHelper()
                {
                    var created = await CreateWidgetAsync();
                    Assert.Equal("w-1", created.Id);
                }

                private async Task<Widget> CreateWidgetAsync()
                {
                    var response = await _client.PostAsJsonAsync("/api/v1/widgets", new { name = "w-1" });
                    return (await response.Content.ReadFromJsonAsync<Widget>())!;
                }
            }
            """;

        var covered = EndpointBehaviorCoverageAnalyzer.CollectBehaviorCoveredFromSources([("SampleTests.cs", source)]);

        covered.Should().Contain("POST /api/v1/widgets");
    }

    [ArchitectureTest]
    public void EvaluateCoverage_RejectsNewStatusOnlyEndpointAndStaleBaseline()
    {
        var registered = new[] { "GET /api/v1/widgets", "GET /api/v1/existing", "GET /api/v1/upgraded" };
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GET /api/v1/upgraded" };
        var baseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GET /api/v1/existing", "GET /api/v1/upgraded" };

        var (missing, stale) = EndpointBehaviorCoverageAnalyzer.EvaluateCoverage(registered, covered, baseline);

        missing.Should().Equal(["GET /api/v1/widgets"]);
        stale.Should().Equal(["GET /api/v1/upgraded"]);
    }

    private static HashSet<string> ReadBaseline(string repoRoot)
    {
        var path = Path.Join(repoRoot, BaselineRelativePath);
        if (!File.Exists(path))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return File.ReadAllLines(path)
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0 && !line.StartsWith('#'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
