// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.OperationLineage;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class McpAgentTokenRegistryRaceTests
{
    [UnitTest]
    public void IsRecordedToken_TokenRefreshedBetweenExpiryCheckAndRemoval_KeepsFreshEntry()
    {
        const string token = "mcp-rotating-agent-token";
        var baseTime = DateTimeOffset.UtcNow;
        var clock = new CallbackClock(baseTime);
        var registry = new McpAgentTokenRegistry(clock);

        registry.RecordToken(token);

        var refreshed = false;
        clock.OnRead = now =>
        {
            if (refreshed || now < baseTime.AddHours(1))
            {
                return now;
            }

            refreshed = true;
            var later = baseTime.AddHours(1).AddSeconds(1);
            clock.Set(later);
            registry.RecordToken(token);
            return later;
        };

        clock.Set(baseTime.AddHours(1).AddMilliseconds(1));
        _ = registry.IsRecordedToken(token);

        Assert.True(registry.IsRecordedToken(token));
    }

    private sealed class CallbackClock(DateTimeOffset initial) : TimeProvider
    {
        private long _ticks = initial.UtcTicks;

        public Func<DateTimeOffset, DateTimeOffset>? OnRead { get; set; }

        public void Set(DateTimeOffset value) => Interlocked.Exchange(ref _ticks, value.UtcTicks);

        public override DateTimeOffset GetUtcNow()
        {
            var current = new DateTimeOffset(Interlocked.Read(ref _ticks), TimeSpan.Zero);
            var callback = OnRead;
            if (callback is null)
            {
                return current;
            }

            OnRead = null;
            var result = callback(current);
            OnRead = callback;
            return result;
        }
    }
}
