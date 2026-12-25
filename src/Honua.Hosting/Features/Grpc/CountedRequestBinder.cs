// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Google.Protobuf.Reflection;
using Grpc.Core;
using ServiceDescriptor = Google.Protobuf.Reflection.ServiceDescriptor;

namespace Honua.Infrastructure.Grpc;

// Registers the methods of a service so that every request message is counted before it is parsed.
internal sealed class CountedRequestBinder(
    ServiceBinderBase binder,
    ServiceDescriptor service,
    Func<GrpcMessageLimits, GrpcEntryCounter> createCounter) : ServiceBinderBase
{
    public CountedRequestBinder(ServiceBinderBase binder, ServiceDescriptor service)
        : this(binder, service, static limits => new GrpcEntryCounter(limits))
    {
    }

    public override void AddMethod<TRequest, TResponse>(
        Method<TRequest, TResponse> method, UnaryServerMethod<TRequest, TResponse>? handler)
        => binder.AddMethod(WithCountedRequest(method), handler);

    public override void AddMethod<TRequest, TResponse>(
        Method<TRequest, TResponse> method, ClientStreamingServerMethod<TRequest, TResponse>? handler)
        => binder.AddMethod(WithCountedRequest(method), handler);

    public override void AddMethod<TRequest, TResponse>(
        Method<TRequest, TResponse> method, ServerStreamingServerMethod<TRequest, TResponse>? handler)
        => binder.AddMethod(WithCountedRequest(method), handler);

    public override void AddMethod<TRequest, TResponse>(
        Method<TRequest, TResponse> method, DuplexStreamingServerMethod<TRequest, TResponse>? handler)
        => binder.AddMethod(WithCountedRequest(method), handler);

    private Method<TRequest, TResponse> WithCountedRequest<TRequest, TResponse>(Method<TRequest, TResponse> method)
        where TRequest : class
        where TResponse : class
    {
        var requestType = service.FindMethodByName(method.Name).InputType;
        var parse = method.RequestMarshaller.ContextualDeserializer;
        var counted = new Marshaller<TRequest>(
            method.RequestMarshaller.ContextualSerializer,
            message =>
            {
                CountEntries(message, requestType);
                return parse(message);
            });
        return new Method<TRequest, TResponse>(
            method.Type, method.ServiceName, method.Name, counted, method.ResponseMarshaller);
    }

    private void CountEntries(DeserializationContext message, MessageDescriptor requestType)
    {
        var limits = GrpcMessageLimits.ForCurrentRequest();
        if (message.PayloadLength > limits.MaxMessageBytes)
        {
            throw MessageTooLarge(limits.MaxMessageBytes);
        }

        GrpcMessageScanner.Scan(message.PayloadAsReadOnlySequence(), requestType, createCounter(limits));
    }

    internal static RpcException MessageTooLarge(long limit)
        => new(new Status(
            StatusCode.ResourceExhausted,
            $"Received message exceeds the maximum message size of {limit.ToString(CultureInfo.InvariantCulture)} bytes."));
}
