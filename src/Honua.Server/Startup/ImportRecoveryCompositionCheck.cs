// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Startup;

// Import recovery stands down in a host without import progress tracking. The server runs import jobs, so a
// missing progress store would leave interrupted imports unrecovered: the server refuses to start instead.
internal sealed class ImportRecoveryCompositionCheck(IServiceProviderIsService registrations) : IHostedService
{
    public const string MissingProgressStoreMessage =
        "The server runs import jobs but has no import progress store, so interrupted imports could not be recovered.";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (registrations.IsService(typeof(IImportJobService)) && !registrations.IsService(typeof(IUniversalProgressStore)))
        {
            throw new InvalidOperationException(MissingProgressStoreMessage);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
