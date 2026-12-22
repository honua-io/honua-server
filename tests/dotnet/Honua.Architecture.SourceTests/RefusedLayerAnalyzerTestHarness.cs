// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Architecture.Tests;

internal static class RefusedLayerAnalyzerTestHarness
{
    private static readonly MetadataReference[] CommonReferences = BuildCommonReferences();

    internal const string StubTypesSource = """
        using System;
        using System.Threading.Tasks;

        [AttributeUsage(AttributeTargets.Method)]
        public sealed class MapsResourceAccessDeniedAttribute : Attribute { }

        [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
        public sealed class ChecksFieldMaskAtCallerAttribute : Attribute { }

        public sealed class FakeResult : Microsoft.AspNetCore.Http.IResult { public Task ExecuteAsync(HttpContext ctx) => Task.CompletedTask; }
        public sealed class ODataBatchResponseItem { }
        public sealed class HttpResponse { public int StatusCode { get; set; } }
        public sealed class HttpContext { public HttpResponse Response { get; } = new(); }

        namespace Microsoft.AspNetCore.Http
        {
            public interface IResult { Task ExecuteAsync(HttpContext ctx); }
        }

        namespace Grpc.Core
        {
            public enum StatusCode { Internal = 13, PermissionDenied = 7 }
            public readonly struct Status
            {
                public Status(StatusCode statusCode, string detail) { StatusCode = statusCode; Detail = detail; }
                public StatusCode StatusCode { get; }
                public string Detail { get; }
            }
            public sealed class RpcException : System.Exception
            {
                public RpcException(Status status) : base(status.Detail) { }
                public RpcException(string msg) : base(msg) { }
            }
        }

        public static class Results
        {
            public static Microsoft.AspNetCore.Http.IResult StatusCode(int code) => new FakeResult();
            public static Microsoft.AspNetCore.Http.IResult Json(object body, int statusCode) => new FakeResult();
            public static Microsoft.AspNetCore.Http.IResult Ok(object body) => new FakeResult();
        }

        public static class FakeResultExtensions
        {
            public static Task ExecuteAsync(this Microsoft.AspNetCore.Http.IResult result, HttpContext ctx, int unused) => Task.CompletedTask;
        }

        namespace Honua.Infrastructure.Models
        {
            public static class StandardErrorHelpers
            {
                public static Microsoft.AspNetCore.Http.IResult CreateFromException(HttpContext ctx, System.Exception ex) => new FakeResult();
                public static Microsoft.AspNetCore.Http.IResult CreateQueryFailure(HttpContext ctx, System.Exception ex, string msg) => new FakeResult();
                public static Microsoft.AspNetCore.Http.IResult CreateReadFailure(HttpContext ctx, System.Exception ex, string msg) => new FakeResult();
            }

            public static class ExceptionMapper
            {
                public static (int StatusCode, string Detail) Map(System.Exception ex) => (500, "err");
                public static bool IsLayerSourceRefusal(System.Exception ex) => false;
            }
        }

        namespace Honua.Protocols.OData.Services
        {
            public static class ODataUtilityService
            {
                public static Microsoft.AspNetCore.Http.IResult CreateODataFailure(HttpContext ctx, System.Exception ex, string msg) => new FakeResult();
            }
        }

        namespace WrongMappers
        {
            public static class StandardErrorHelpers
            {
                public static Microsoft.AspNetCore.Http.IResult CreateFromException(HttpContext ctx, System.Exception ex) => new FakeResult();
            }
        }

        public interface IFieldMaskSource { Task ResolveAsync(); }
        public interface IFeatureReader { Task QueryAsync(); }
        public interface ISpatialAnalyticsReader { Task QueryAsync(); }
        public static class ProtocolEditGate { public static Task ApplyAsync() => Task.CompletedTask; }
        public static class OgcFeatureEditGate { public static Task PrepareAsync() => Task.CompletedTask; }
        public static class PrintingToolsRequestHandlers { public static Task BuildLegendEntriesAsync() => Task.CompletedTask; }

        public static class AccessPolicyHelpers
        {
            public static Task EvaluateResourceAccessAsync() => Task.CompletedTask;
            public static Task<bool> IsResourceAccessibleAsync() => Task.FromResult(true);
        }

        public static class CallerVisibleSchema
        {
            public static Task HideMaskedFieldsAsync() => Task.CompletedTask;
            public static Task HideMaskedFieldsUnlessRefusedAsync() => Task.CompletedTask;
        }

        public static class GeoServicesWithheldFields
        {
            public static Task HideMaskedFieldsAsync() => Task.CompletedTask;
        }

        namespace Honua.Core.Exceptions
        {
            public class ResourceAccessDeniedException : System.Exception { }
            public sealed class DerivedRefusalException : ResourceAccessDeniedException { }
        }

        namespace OtherExceptions
        {
            public class ResourceAccessDeniedException : System.Exception { }
        }
        """;

    internal sealed record AnalyzerRunRequest
    {
        public required string Source { get; init; }
        public string AssemblyName { get; init; } = "Honua.Server";
        public string FilePath { get; init; } = "/repo/src/Sample.cs";
        public IReadOnlyList<(string FilePath, string Source)> AdditionalFiles { get; init; } = [];
    }

    public static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(AnalyzerRunRequest request)
    {
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText(StubTypesSource, path: "/repo/src/Stubs.cs"),
            CSharpSyntaxTree.ParseText(request.Source, path: request.FilePath),
        };
        trees.AddRange(request.AdditionalFiles.Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.FilePath)));

        var compilation = CSharpCompilation.Create(
            request.AssemblyName,
            trees,
            CommonReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        return await compilation
            .WithAnalyzers([new RefusedLayerInvariantAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
    }

    private static MetadataReference[] BuildCommonReferences()
    {
        var assemblies = new[]
        {
            typeof(object).Assembly,
            typeof(Task).Assembly,
            typeof(ImmutableArray<>).Assembly,
            typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly,
        };

        var paths = assemblies
            .Select(a => a.Location)
            .Append(AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "System.Runtime").Location)
            .Append(AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "System.Collections").Location)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return paths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
    }
}
