// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using Grpc.AspNetCore.Server;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Infrastructure.Grpc;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed class GrpcOptions
{
    internal const int DefaultMessageSize = 16 * 1024 * 1024;

    public int StreamBatchSize { get; set; } = 1000;

    public int MaxSendMessageSize { get; set; } = DefaultMessageSize;
}

internal static class GrpcServiceCollectionExtensions
{
    public static IServiceCollection AddHonuaGrpc(
        this IServiceCollection services,
        IConfiguration configuration,
        string? hostEnvironmentName = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var maxReceiveMessageSize = configuration.GetValue<int?>("Grpc:MaxReceiveMessageSize")
            ?? GrpcOptions.DefaultMessageSize;
        var maxSendMessageSize = configuration.GetValue<int?>("Grpc:MaxSendMessageSize")
            ?? GrpcOptions.DefaultMessageSize;
        var responseCompressionAlgorithm = configuration.GetValue<string>("Grpc:ResponseCompressionAlgorithm");
        if (string.IsNullOrWhiteSpace(responseCompressionAlgorithm))
        {
            responseCompressionAlgorithm = "gzip";
        }

        var enableDetailedErrors = configuration.GetValue<bool?>("Grpc:EnableDetailedErrors") ?? false;

        services.AddGrpc(options =>
        {
            options.EnableDetailedErrors = enableDetailedErrors;
            options.MaxReceiveMessageSize = maxReceiveMessageSize;
            options.MaxSendMessageSize = maxSendMessageSize;
            options.Interceptors.Add<GrpcExceptionInterceptor>();

            // Enable wire-level compression negotiation for gRPC calls.
            options.ResponseCompressionAlgorithm = responseCompressionAlgorithm;
            options.ResponseCompressionLevel = CompressionLevel.Fastest;
        });

        services.AddHttpContextAccessor();
        services.PostConfigure<GrpcServiceOptions>(BoundDecompressedMessages);

        services.Configure<GrpcOptions>(options =>
        {
            options.StreamBatchSize = configuration.GetValue<int?>("Grpc:StreamBatchSize") ?? 1000;
            options.MaxSendMessageSize = maxSendMessageSize;
        });

        services.TryAddSingleton<GrpcExceptionInterceptor>();
        services.TryAddSingleton<AttachmentDownloadLinks>();
        services.TryAddSingleton<IFeatureEditHooks>(NoOpFeatureEditHooks.Instance);
        services.TryAddSingleton<GrpcApplyEditsReceipts>(sp => new GrpcApplyEditsReceipts(ResolveEditReceipts(sp)));
        services.TryAddSingleton<GrpcServiceEditsReceipts>(sp => new GrpcServiceEditsReceipts(ResolveEditReceipts(sp)));
#if !HONUA_EXCLUDE_GEOSERVICES
        services.TryAddScoped<SpatialReferenceResolver>();
#endif

        services.AddGrpcHealthChecks();
        if (IsDevelopmentEnvironment(configuration, hostEnvironmentName))
        {
            services.AddGrpcReflection();
        }

        return services;
    }

    private static void BoundDecompressedMessages(GrpcServiceOptions options)
    {
        for (var index = 0; index < options.CompressionProviders.Count; index++)
        {
            options.CompressionProviders[index] = new BoundedDecompressionProvider(options.CompressionProviders[index]);
        }
    }

    private static bool IsDevelopmentEnvironment(IConfiguration configuration, string? hostEnvironmentName)
    {
        var environmentName = hostEnvironmentName
            ?? configuration[HostDefaults.EnvironmentKey]
            ?? configuration["ASPNETCORE_ENVIRONMENT"]
            ?? configuration["DOTNET_ENVIRONMENT"]
            ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");

        return string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);
    }

    private static PostgresFeatureEditIdempotencyReceipts? ResolveEditReceipts(IServiceProvider services)
        => services.GetService<NpgsqlDataSource>() is { } dataSource
            ? new PostgresFeatureEditIdempotencyReceipts(
                dataSource, services.GetService<PostgresSchemaConfiguration>()?.MetadataSchema)
            : null;
}
