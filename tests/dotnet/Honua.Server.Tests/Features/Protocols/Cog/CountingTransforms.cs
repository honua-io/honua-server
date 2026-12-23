// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Cog;

// Counts batch transforms that reach the server's own transform service, whatever implements it.
public class CountingTransforms : DispatchProxy
{
    private ICoordinateTransformService _inner = null!;
    private Counter _counter = null!;

    public sealed class Counter
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Increment() => Interlocked.Increment(ref _calls);
    }

    public static Counter Decorate(IServiceCollection services)
    {
        var counter = new Counter();
        var registered = services.Last(static service => service.ServiceType == typeof(ICoordinateTransformService));
        services.Remove(registered);
        services.Add(ServiceDescriptor.Describe(
            typeof(ICoordinateTransformService),
            provider =>
            {
                var proxy = Create<ICoordinateTransformService, CountingTransforms>();
                var counting = (CountingTransforms)(object)proxy;
                counting._counter = counter;
                counting._inner = (ICoordinateTransformService)(registered.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!));
                return proxy;
            },
            registered.Lifetime));
        return counter;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(ICoordinateTransformService.TransformPointsAsync))
        {
            _counter.Increment();
        }

        return targetMethod.Invoke(_inner, args);
    }
}
