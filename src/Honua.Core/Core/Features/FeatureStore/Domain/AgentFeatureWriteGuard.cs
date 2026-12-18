// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;

namespace Honua.Core.Features.FeatureStore.Domain;

// Raised when an unapproved agent attempts to mutate feature data directly.
public sealed class AgentFeatureWriteApprovalRequiredException : ResourceAccessDeniedException
{
    public const string DefaultMessage =
        "Agent feature-data edits require human approval. Submit changes through an approved workflow instead of mutating feature data directly.";

    public override string Message => DefaultMessage;
}

// Ambient write guard preventing unapproved agent requests from mutating feature data.
// Stores only a primitive boolean state so ambient scopes never capture or retain an HTTP context.
public static class AgentFeatureWriteGuard
{
    private static readonly AsyncLocal<GuardState?> CurrentState = new();

    public static bool IsBlocked => CurrentState.Value?.IsBlocked == true;

    public static void EnsureAllowed()
    {
        if (IsBlocked)
        {
            throw new AgentFeatureWriteApprovalRequiredException();
        }
    }

    public static IDisposable Begin(bool isBlocked)
    {
        var previous = CurrentState.Value;
        CurrentState.Value = new GuardState(isBlocked);
        return new Releaser(previous);
    }

    public static void SetBlocked(bool isBlocked)
    {
        if (CurrentState.Value is { } state)
        {
            state.IsBlocked = isBlocked;
        }
    }

    private sealed class GuardState(bool initiallyBlocked)
    {
        private volatile bool _blocked = initiallyBlocked;

        public bool IsBlocked
        {
            get => _blocked;
            set => _blocked = value;
        }
    }

    private sealed class Releaser(GuardState? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            CurrentState.Value = previous;
            _disposed = true;
        }
    }
}
