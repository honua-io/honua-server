// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Immutable <see cref="IOptionsMonitor{TOptions}"/> stub that always returns the supplied options instance.
/// </summary>
public sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    where T : class
{
    private static readonly IDisposable NoopDisposable = new EmptyDisposable();

    public T CurrentValue { get; } = currentValue ?? throw new ArgumentNullException(nameof(currentValue));

    public T Get(string? name) => CurrentValue;

    public IDisposable OnChange(Action<T, string?> listener) => NoopDisposable;

    private sealed class EmptyDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
