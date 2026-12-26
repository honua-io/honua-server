// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using FluentAssertions;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Grpc.Net.Compression;
using Honua.Server.Features.Protocols.Grpc;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class GrpcServiceCollectionExtensionsTests
{
    [UnitTest]
    public void AddHonuaGrpc_ConfiguresCompressionAndMessageSizes()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Grpc:MaxReceiveMessageSize"] = "2097152",
                ["Grpc:MaxSendMessageSize"] = "4194304",
                ["Grpc:ResponseCompressionAlgorithm"] = "gzip"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value;

        options.MaxReceiveMessageSize.Should().Be(2 * 1024 * 1024);
        options.MaxSendMessageSize.Should().Be(4 * 1024 * 1024);
        options.ResponseCompressionAlgorithm.Should().Be("gzip");
    }

    [UnitTheory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    public void AddHonuaGrpc_CompressedMessage_StopsExpandingAtTheMessageLimit(string encoding)
    {
        const int limit = 100_000;
        var services = new ServiceCollection();
        services.AddHonuaGrpc(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Grpc:MaxReceiveMessageSize"] = $"{limit}" })
            .Build());
        using var provider = services.BuildServiceProvider();
        _ = new HttpContextAccessor { HttpContext = new DefaultHttpContext { RequestServices = provider } };
        var compression = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value.CompressionProviders
            .Single(candidate => candidate.EncodingName == encoding);

        Expand(compression, limit).Should().Be(limit);
        FluentActions.Invoking(() => Expand(compression, 50_000_000)).Should().Throw<RpcException>()
            .Which.StatusCode.Should().Be(StatusCode.ResourceExhausted);
    }

    private static long Expand(ICompressionProvider compression, int length)
    {
        var compressed = new MemoryStream();
        using (var stream = compression.CreateCompressionStream(compressed, CompressionLevel.Fastest))
        {
            stream.Write(new byte[length]);
        }

        using var source = compression.CreateDecompressionStream(new MemoryStream(compressed.ToArray()));
        var expanded = new MemoryStream();
        source.CopyTo(expanded);
        return expanded.Length;
    }

    [UnitTest]
    public void AddHonuaGrpc_UsesSaneDefaults_WhenConfigMissing()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value;

        options.MaxReceiveMessageSize.Should().Be(16 * 1024 * 1024);
        options.MaxSendMessageSize.Should().Be(16 * 1024 * 1024);
        options.ResponseCompressionAlgorithm.Should().Be("gzip");
    }

    [UnitTest]
    public void AddHonuaGrpc_EnableDetailedErrors_ConfiguredFromConfig()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Grpc:EnableDetailedErrors"] = "true"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value;

        options.EnableDetailedErrors.Should().BeTrue();
    }

    [UnitTest]
    public void AddHonuaGrpc_EnableDetailedErrors_DefaultsFalse()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value;

        options.EnableDetailedErrors.Should().BeFalse();
    }

    [UnitTest]
    public void AddHonuaGrpc_StreamBatchSize_ConfiguredFromConfig()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Grpc:StreamBatchSize"] = "500"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GrpcOptions>>().Value;

        options.StreamBatchSize.Should().Be(500);
    }

    [UnitTest]
    public void AddHonuaGrpc_StreamBatchSize_DefaultsTo1000()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GrpcOptions>>().Value;

        options.StreamBatchSize.Should().Be(1000);
    }

    [UnitTest]
    public void AddHonuaGrpc_RegistersExceptionInterceptorAndSpatialReferenceResolver()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration);

        services.Should().Contain(descriptor =>
            descriptor.ServiceType == typeof(GrpcExceptionInterceptor)
            && descriptor.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(descriptor =>
            descriptor.ServiceType == typeof(SpatialReferenceResolver)
            && descriptor.Lifetime == ServiceLifetime.Scoped);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value;

        options.Interceptors.Should().ContainSingle(interceptor => interceptor.Type == typeof(GrpcExceptionInterceptor));
    }

    [UnitTest]
    public void AddHonuaGrpc_OmitsGrpcReflection_OutsideDevelopment()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration, hostEnvironmentName: "Production");

        services.Should().NotContain(descriptor =>
            descriptor.ServiceType.FullName != null
            && descriptor.ServiceType.FullName.Contains("Grpc.Reflection", StringComparison.Ordinal));
    }

    [UnitTest]
    public void AddHonuaGrpc_RegistersGrpcReflection_InDevelopment()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddHonuaGrpc(configuration, hostEnvironmentName: "Development");

        services.Should().Contain(descriptor =>
            descriptor.ServiceType.FullName != null
            && descriptor.ServiceType.FullName.Contains("Grpc.Reflection", StringComparison.Ordinal));
    }
}
