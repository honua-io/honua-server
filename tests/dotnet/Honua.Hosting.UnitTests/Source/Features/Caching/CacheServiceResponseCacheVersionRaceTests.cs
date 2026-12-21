// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Caching;

[Protocol(TestProtocols.TestQuality)]
public sealed class CacheServiceResponseCacheVersionRaceTests
{
    private const string VersionPrefix = "response-version:";
    private const string CollectionNamespace = "query:ogc:collection:roads";
    private const string QueryKey = CollectionNamespace + ":items";

    [UnitTest]
    [Operation(Operations.Cache)]
    public async Task SetAsync_AfterAnInvalidationOverlappedARead_WritesUnderTheNewVersion()
    {
        var versions = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var staleRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateNextRead = true;
        var backend = Substitute.For<ICacheService>();
        backend.GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.ArgAt<string>(0);
                if (gateNextRead && key == VersionPrefix + CollectionNamespace)
                {
                    gateNextRead = false;
                    return staleRead.Task;
                }

                return Task.FromResult(versions.GetValueOrDefault(key));
            });
        backend.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                versions[call.ArgAt<string>(0)] = call.ArgAt<string>(1);
                return Task.CompletedTask;
            });
        var cache = new CacheServiceResponseCache(backend);

        var read = cache.GetAsync<CachedResponse>(QueryKey);
        await cache.RemoveByPatternAsync(CollectionNamespace + ":*");
        staleRead.SetResult(null);
        await read;
        await cache.SetAsync(QueryKey, new CachedResponse([1, 2, 3], "application/json"), TimeSpan.FromMinutes(5));

        var currentVersion = versions[VersionPrefix + CollectionNamespace];
        var storedKey = backend.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ICacheService.SetAsync) && call.GetArguments()[1] is CachedResponse)
            .Select(call => (string)call.GetArguments()[0]!)
            .Should().ContainSingle().Subject;
        storedKey.Should().Contain(currentVersion);
    }
}
