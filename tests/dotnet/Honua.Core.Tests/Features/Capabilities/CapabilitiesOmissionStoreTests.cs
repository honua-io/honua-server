// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Capabilities;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Core.Tests.Features.Capabilities;

public sealed class CapabilitiesOmissionStoreTests
{
    [UnitTest]
    public void SanitizeErrorClass_RejectsMessagesPathsAndWhitespace()
    {
        CapabilitiesOmissionSanitizer.SanitizeErrorClass("InvalidOperationException")
            .Should().Be("InvalidOperationException");
        CapabilitiesOmissionSanitizer.SanitizeErrorClass("System.IO.IOException")
            .Should().Be("System.IO.IOException");
        CapabilitiesOmissionSanitizer.SanitizeErrorClass("IOException: /etc/passwd")
            .Should().Be(CapabilitiesOmissionSanitizer.UnknownErrorClass);
        CapabilitiesOmissionSanitizer.SanitizeErrorClass("SELECT * FROM secrets")
            .Should().Be(CapabilitiesOmissionSanitizer.UnknownErrorClass);
        CapabilitiesOmissionSanitizer.SanitizeErrorClass("line1\nline2")
            .Should().Be(CapabilitiesOmissionSanitizer.UnknownErrorClass);
        CapabilitiesOmissionSanitizer.SanitizeErrorClass("   ")
            .Should().Be(CapabilitiesOmissionSanitizer.UnknownErrorClass);
        CapabilitiesOmissionSanitizer.SanitizeErrorClass(new string('A', 200))
            .Should().Be(CapabilitiesOmissionSanitizer.UnknownErrorClass);
    }

    [UnitTest]
    public async Task InMemoryStore_RecordListFilterAndExpire_EnforcesTtlAndKeyNormalization()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero));
        var store = new InMemoryCapabilitiesOmissionStore(
            Options.Create(new CapabilitiesOmissionStoreOptions
            {
                EntryTtl = TimeSpan.FromMinutes(5),
                MaxEntries = 10
            }),
            clock);

        await store.RecordAsync(new() { ResourceId = "res-a", Protocol = "WMS", Scope = "svc-1", ErrorClass = "IOException", ObservedAt = clock.GetUtcNow() });
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.RecordAsync(new() { ResourceId = "res-b", Protocol = "WFS", Scope = "svc-2", ErrorClass = "TimeoutException", ObservedAt = clock.GetUtcNow() });

        var all = await store.ListAsync(new CapabilitiesOmissionQuery());
        all.Select(static e => (e.ResourceId, e.Protocol, e.Scope, e.ErrorClass))
            .Should().Equal(("res-b", "wfs", "svc-2", "TimeoutException"), ("res-a", "wms", "svc-1", "IOException"));

        var filtered = await store.ListAsync(new CapabilitiesOmissionQuery { Protocol = "WMS", Scope = "svc-1" });
        filtered.Should().ContainSingle(e => e.ResourceId == "res-a");

        // Advance past res-a expiry while res-b remains active.
        clock.Advance(TimeSpan.FromMinutes(4));
        var afterFirstExpiry = await store.ListAsync(new CapabilitiesOmissionQuery());
        afterFirstExpiry.Select(static e => e.ResourceId).Should().Equal("res-b");

        // Advance past res-b expiry.
        clock.Advance(TimeSpan.FromMinutes(1));
        var afterAllExpired = await store.ListAsync(new CapabilitiesOmissionQuery());
        afterAllExpired.Should().BeEmpty();
    }

    [UnitTest]
    public async Task InMemoryStore_CapacityBound_EvictsExpiredThenOldest()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero));
        var store = new InMemoryCapabilitiesOmissionStore(
            Options.Create(new CapabilitiesOmissionStoreOptions
            {
                EntryTtl = TimeSpan.FromMinutes(10),
                MaxEntries = 2
            }),
            clock);

        await store.RecordAsync(new() { ResourceId = "res-1", Protocol = "wfs", Scope = "svc", ErrorClass = "IOException", ObservedAt = clock.GetUtcNow() });
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.RecordAsync(new() { ResourceId = "res-2", Protocol = "wfs", Scope = "svc", ErrorClass = "IOException", ObservedAt = clock.GetUtcNow() });
        clock.Advance(TimeSpan.FromMinutes(1));
        await store.RecordAsync(new() { ResourceId = "res-3", Protocol = "wfs", Scope = "svc", ErrorClass = "TimeoutException", ObservedAt = clock.GetUtcNow() });

        var entries = await store.ListAsync(new CapabilitiesOmissionQuery());
        entries.Select(static e => e.ResourceId).Should().Equal("res-3", "res-2");
    }

    [UnitTest]
    public async Task InMemoryStore_DuplicateKey_RefreshesWithNewerObservationAndIgnoresStaleWrite()
    {
        var start = new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var store = new InMemoryCapabilitiesOmissionStore(
            Options.Create(new CapabilitiesOmissionStoreOptions { EntryTtl = TimeSpan.FromMinutes(5) }),
            clock);

        await store.RecordAsync(new() { ResourceId = "res-1", Protocol = "wms", Scope = "svc", ErrorClass = "IOException", ObservedAt = start.AddMinutes(1) });
        await store.RecordAsync(new() { ResourceId = "res-1", Protocol = "wms", Scope = "svc", ErrorClass = "TimeoutException", ObservedAt = start });

        var afterStale = await store.ListAsync(new CapabilitiesOmissionQuery());
        afterStale.Should().ContainSingle();
        afterStale[0].ErrorClass.Should().Be("IOException");
        afterStale[0].ObservedAt.Should().Be(start.AddMinutes(1));

        await store.RecordAsync(new() { ResourceId = "res-1", Protocol = "wms", Scope = "svc", ErrorClass = "InvalidOperationException", ObservedAt = start.AddMinutes(2) });

        var afterRefresh = await store.ListAsync(new CapabilitiesOmissionQuery());
        afterRefresh.Should().ContainSingle();
        afterRefresh[0].ErrorClass.Should().Be("InvalidOperationException");
        afterRefresh[0].ObservedAt.Should().Be(start.AddMinutes(2));
        afterRefresh[0].ExpiresAt.Should().Be(start.AddMinutes(7));
    }

    [UnitTest]
    public void OptionsValidator_RejectsInvalidTtlOrMaxEntries()
    {
        var validator = new CapabilitiesOmissionStoreOptionsValidator();

        validator.Validate(null, new CapabilitiesOmissionStoreOptions { EntryTtl = TimeSpan.Zero }).Failed.Should().BeTrue();
        validator.Validate(null, new CapabilitiesOmissionStoreOptions { EntryTtl = TimeSpan.FromDays(8) }).Failed.Should().BeTrue();
        validator.Validate(null, new CapabilitiesOmissionStoreOptions { MaxEntries = 0 }).Failed.Should().BeTrue();
        validator.Validate(null, new CapabilitiesOmissionStoreOptions { MaxEntries = 100_001 }).Failed.Should().BeTrue();
        validator.Validate(null, new CapabilitiesOmissionStoreOptions()).Succeeded.Should().BeTrue();
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
