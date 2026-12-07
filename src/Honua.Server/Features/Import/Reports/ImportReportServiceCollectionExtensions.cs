// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Import.Abstractions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Features.Import.Reports;

// Reports need the system database. A host without one imports without reports, and the report endpoints
// answer that reports are unavailable.
internal static class ImportReportServiceCollectionExtensions
{
    public static IServiceCollection AddImportReports(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IImportReportStore>(static provider =>
            provider.GetService<NpgsqlDataSource>() is null
                ? null!
                : new PostgresImportReportStore(provider.GetRequiredService<JobStoreDatabase>()));
        return services;
    }
}
