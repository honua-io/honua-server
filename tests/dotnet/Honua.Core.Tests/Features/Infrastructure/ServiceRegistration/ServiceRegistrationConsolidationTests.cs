// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.ServiceRegistration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Tests.Features.Infrastructure.ServiceRegistration;

public class ServiceRegistrationConsolidationTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void ServiceRegistrationPatterns_AddSimpleCoreFeature_RegistersCorrectly()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddSimpleCoreFeature<ITestService, TestService>();

        // Assert
        var serviceProvider = services.BuildServiceProvider();
        var service = serviceProvider.GetService<ITestService>();

        Assert.NotNull(service);
        Assert.IsType<TestService>(service);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ServiceRegistrationPatterns_AddPerformanceOptimizedObjectPools_RegistersCorrectly()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddPerformanceOptimizedObjectPools();

        // Assert
        var serviceProvider = services.BuildServiceProvider();
        var stringBuilderPool = serviceProvider.GetService<Microsoft.Extensions.ObjectPool.ObjectPool<System.Text.StringBuilder>>();
        var dictionaryPool = serviceProvider.GetService<Microsoft.Extensions.ObjectPool.ObjectPool<Dictionary<string, object?>>>();

        Assert.NotNull(stringBuilderPool);
        Assert.NotNull(dictionaryPool);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ServiceRegistrationPatterns_StringBuilderPool_ClearsAndCapsCapacityOnReturn()
    {
        var services = new ServiceCollection();
        services.AddPerformanceOptimizedObjectPools();
        using var serviceProvider = services.BuildServiceProvider();
        var pool = serviceProvider.GetRequiredService<Microsoft.Extensions.ObjectPool.ObjectPool<System.Text.StringBuilder>>();

        var first = pool.Get();
        first.Append("tenant-sensitive-payload");
        pool.Return(first);

        var reused = pool.Get();
        Assert.Equal(0, reused.Length);

        reused.Append('x', 10_000);
        pool.Return(reused);

        var afterOversized = pool.Get();
        Assert.NotSame(reused, afterOversized);
        Assert.True(afterOversized.Capacity <= 4096);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void DictionaryPooledObjectPolicy_ClearsAndRejectsOversizedCapacity()
    {
        var policy = new DictionaryPooledObjectPolicy { MaximumRetainedCapacity = 32 };

        var small = policy.Create();
        small["k"] = "v";
        Assert.True(policy.Return(small));
        Assert.Empty(small);

        var oversized = policy.Create();
        for (var i = 0; i < 64; i++)
        {
            oversized[$"k{i}"] = i;
        }

        // Clearing before returning must not bypass the retained capacity check.
        oversized.Clear();
        Assert.False(policy.Return(oversized));
    }

    // Test interfaces and implementations
    public interface ITestService { }

    public class TestService : ITestService { }
}
