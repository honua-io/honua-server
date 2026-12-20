// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Resilience;

namespace Honua.Core.Tests.Features.Infrastructure.Resilience;

public sealed class HttpResiliencePoliciesTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void GetHttpPolicy_WithEquivalentOptions_ReusesCachedPolicy()
    {
        // Arrange
        var serviceType = $"test-service-{Guid.NewGuid():N}";
        var firstOptions = new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.FromMilliseconds(25),
            BackoffExponent = 1.5,
            JitterPercentage = 0.1,
            CircuitBreakerFailures = 4,
            CircuitBreakDuration = TimeSpan.FromSeconds(5)
        };
        var secondOptions = new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.FromMilliseconds(25),
            BackoffExponent = 1.5,
            JitterPercentage = 0.1,
            CircuitBreakerFailures = 4,
            CircuitBreakDuration = TimeSpan.FromSeconds(5)
        };

        // Act
        var first = HttpResiliencePolicies.GetHttpPolicy(serviceType, firstOptions);
        var second = HttpResiliencePolicies.GetHttpPolicy(serviceType, secondOptions);

        // Assert
        Assert.Same(first, second);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetDelay_WithOverflowingExponentOrBaseDelay_ClampsInsteadOfThrowing()
    {
        var overflowing = new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 3,
            BaseDelay = TimeSpan.FromSeconds(1),
            BackoffExponent = 2.0,
            JitterPercentage = 0.0
        };
        var delay = overflowing.GetDelay(2000);
        Assert.True(delay > TimeSpan.Zero && delay <= TimeSpan.FromDays(1));

        var infinite = new ResiliencePolicyOptions
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            BackoffExponent = double.PositiveInfinity,
            JitterPercentage = 0.0
        };
        Assert.Equal(TimeSpan.FromDays(1), infinite.GetDelay(1));

        var nan = new ResiliencePolicyOptions
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            BackoffExponent = double.NaN,
            JitterPercentage = 0.0
        };
        Assert.Equal(TimeSpan.Zero, nan.GetDelay(1));
    }
}
