// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Monitoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Caching;

[Trait("Tier", "Fast")]
[Trait("Category", "Unit")]
public sealed partial class OutputCacheKeyCoverageTests
{
    private const string Path = "/ogc/features/collections";

    public static TheoryData<string> RegisteredPolicies()
    {
        var data = new TheoryData<string>();
        foreach (var name in RegisteredPolicyNames())
        {
            data.Add(name);
        }

        return data;
    }

    private static readonly DistinctRequest[] DistinctRequests =
    [
        new(Path + "?f=json&extra=1", Path + "?f=json&extra=2"),
        new(Path + "?f=json&size=10&size=40", Path + "?f=json&size=40&size=10"),
        new(Path + "?f=json&token=", Path + "?f=json"),
        new(Path + "?F=json", Path + "?f=json"),
        new(Path + "?f=json&&", Path + "?f=json"),
        new(Path + "?f=json", Path + "?f=json", StoredCookie: "honua_cache_bypass=1"),
        new("/OGC/Features/Collections?f=json", Path + "?f=json"),
    ];

    [Theory]
    [MemberData(nameof(RegisteredPolicies))]
    public async Task RegisteredPolicy_NeverServesAnEntryStoredForADifferentRequest(string policyName)
    {
        await AssertCachesIdenticalRequestsAsync(policyName);
        foreach (var requests in DistinctRequests)
        {
            await AssertDistinctAsync(policyName, requests);
        }
    }

    [Fact]
    public void EveryCacheOutputPolicyNamedInSource_IsRegistered()
    {
        var registered = RegisteredPolicyNames().ToHashSet(StringComparer.Ordinal);
        var sourceRoot = System.IO.Path.Join(RepositoryRoot(), "src");
        var unregistered = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .SelectMany(file => NamedCacheOutput().Matches(File.ReadAllText(file)).Select(match => match.Groups["name"].Value))
            .Where(name => !registered.Contains(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        unregistered.Should().BeEmpty("a CacheOutput name with no registered policy silently caches nothing");
    }

    // Each policy must cache in this host, or the distinctness checks below prove nothing for it.
    private static readonly Dictionary<string, string> NotCachedInTestHost = new(StringComparer.Ordinal);

    private static async Task AssertCachesIdenticalRequestsAsync(string policyName)
    {
        if (NotCachedInTestHost.ContainsKey(policyName))
        {
            return;
        }

        using var host = await StartHostAsync(policyName);
        using var client = host.GetTestClient();

        var first = await GetAsync(client, Path + "?f=json", cookie: null);
        var second = await GetAsync(client, Path + "?f=json", cookie: null);

        first.Status.Should().Be(HttpStatusCode.OK);
        second.Body.Should().Be(first.Body, $"policy {policyName} must cache an identical anonymous request in this host");
    }

    private sealed record DistinctRequest(string Stored, string Later, string? StoredCookie = null);

    private static async Task AssertDistinctAsync(string policyName, DistinctRequest requests)
    {
        var (storedRequest, laterRequest, storedCookie) = requests;
        using var host = await StartHostAsync(policyName);
        using var client = host.GetTestClient();

        var stored = await GetAsync(client, storedRequest, storedCookie);
        var later = await GetAsync(client, laterRequest, cookie: null);

        if (stored.Status == HttpStatusCode.OK && later.Status == HttpStatusCode.OK)
        {
            later.Body.Should().NotBe(
                stored.Body,
                $"policy {policyName} must not answer '{laterRequest}' with the entry stored for '{storedRequest}' (cookie '{storedCookie}')");
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string requestUri, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static List<string> RegisteredPolicyNames()
    {
        var services = new ServiceCollection();
        ObservabilityServiceCollectionExtensions.ConfigureOutputCaching(services, new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<OutputCacheOptions>>().Value;
        var namedPolicies = (IDictionary<string, IOutputCachePolicy>)typeof(OutputCacheOptions)
            .GetProperty("NamedPolicies", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(options)!;
        return namedPolicies.Keys.Order(StringComparer.Ordinal).ToList();
    }

    private static Task<IHost> StartHostAsync(string policyName)
    {
        var invocations = 0;
        return new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()));
                ObservabilityServiceCollectionExtensions.ConfigureOutputCaching(services, new ConfigurationBuilder().Build());
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseOutputCache();
                app.UseEndpoints(endpoints => endpoints
                    .MapGet(Path, async (HttpContext context) =>
                    {
                        var invocation = Interlocked.Increment(ref invocations);
                        await context.Response.WriteAsync(string.Create(
                            CultureInfo.InvariantCulture,
                            $"{invocation}|{context.Request.Path}{context.Request.QueryString}|{context.Request.Headers.Cookie}"));
                    })
                    .CacheOutput(policyName));
            })).StartAsync();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(System.IO.Path.Join(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new FileNotFoundException("Unable to locate repository root.");
    }

    [GeneratedRegex(@"\.CacheOutput\(\s*""(?<name>[^""]+)""\s*\)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NamedCacheOutput();
}
