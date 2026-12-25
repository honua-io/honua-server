// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Claims;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Geoprocessing;
using Honua.Scene.Grpc;
using Honua.Server.Features.Protocols.Grpc;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

// Reads request messages with the marshallers the services register, as the server does.
internal sealed class RegisteredRequestParser : ServiceBinderBase
{
    internal const int MaxMessageBytes = 16 * 1024 * 1024;

    private readonly Dictionary<string, object> _marshallers = new(StringComparer.Ordinal);

    private RegisteredRequestParser(EditLimits edits, ClaimsIdentity caller)
    {
        HonuaFeatureServiceBinding.BindService(this, null!);
        HonuaProcessServiceBinding.BindService(this, null!);
        HonuaElevationServiceBinding.BindService(this, null!);
        var services = new ServiceCollection();
        services.Configure<LimitsOptions>(limits => limits.Edits = edits);
        services.Configure<GrpcServiceOptions>(options => options.MaxReceiveMessageSize = MaxMessageBytes);
        _ = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = services.BuildServiceProvider(),
                User = new ClaimsPrincipal(caller),
            },
        };
        _ = Parse<Proto.ApplyEditsRequest>("ApplyEdits", GrpcWireMessages.Entry(3, []));
    }

    public static RegisteredRequestParser SignedIn(EditLimits? edits = null) => new(edits ?? new EditLimits(), new ClaimsIdentity("Test"));

    public static RegisteredRequestParser Anonymous() => new(new EditLimits(), new ClaimsIdentity());

    public TRequest Parse<TRequest>(string method, byte[] message)
        where TRequest : class
        => Parse<TRequest>(method, new ReadOnlySequence<byte>(message));

    public TRequest Parse<TRequest>(string method, ReadOnlySequence<byte> message)
        where TRequest : class
        => ((Marshaller<TRequest>)_marshallers[method]).ContextualDeserializer(new Payload(message));

    public override void AddMethod<TRequest, TResponse>(
        Method<TRequest, TResponse> method, UnaryServerMethod<TRequest, TResponse>? handler)
        => _marshallers.Add(method.Name, method.RequestMarshaller);

    public override void AddMethod<TRequest, TResponse>(
        Method<TRequest, TResponse> method, ServerStreamingServerMethod<TRequest, TResponse>? handler)
        => _marshallers.Add(method.Name, method.RequestMarshaller);

    private sealed class Payload(ReadOnlySequence<byte> message) : DeserializationContext
    {
        public override int PayloadLength => (int)message.Length;

        public override byte[] PayloadAsNewBuffer() => message.ToArray();

        public override ReadOnlySequence<byte> PayloadAsReadOnlySequence() => message;
    }
}
