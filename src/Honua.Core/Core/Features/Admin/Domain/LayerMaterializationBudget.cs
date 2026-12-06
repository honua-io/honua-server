// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Domain;

// A background publish sizes its snapshot budget to its rows; everything else keeps the configured budget.
internal static class LayerMaterializationBudget
{
    private static readonly AsyncLocal<int?> CurrentSlot = new();

    public static int? CurrentSeconds => CurrentSlot.Value;

    public static IDisposable Begin(int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 1);
        var prior = CurrentSlot.Value;
        CurrentSlot.Value = seconds;
        return new Restore(prior);
    }

    private sealed class Restore(int? prior) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentSlot.Value = prior;
        }
    }
}
