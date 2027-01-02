// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Server.Features.Admin.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.RateLimiting;

public static class RateLimitingMiddlewareExtensions
{
    public static IServiceCollection AddRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<RateLimitingOptions>()
            .Bind(configuration.GetSection(RateLimitingOptions.SectionName))
            .ValidateOnStart();
        services.AddOptions<RateLimitThrottleOptions>()
            .Bind(configuration.GetSection(RateLimitThrottleOptions.SectionName))
            .ValidateOnStart();

        services.TryAddSingleton<IRateLimitPolicyStore, InMemoryRateLimitPolicyStore>();

        services.AddSingleton<IValidateOptions<RateLimitingOptions>>(
            new RateLimitingOptionsValidator());
        services.AddSingleton<IValidateOptions<RateLimitThrottleOptions>>(
            new RateLimitThrottleOptionsValidator());

        return services;
    }

    public static IApplicationBuilder UseRateLimiting(this IApplicationBuilder app)
        => app.UseRateLimitingMiddleware(requestThrottle: null);

    // Meters every request in the branch, typically one already known to carry an invalid credential.
    public static IApplicationBuilder UseInvalidCredentialThrottle(this IApplicationBuilder app)
        => app.UseRateLimitingMiddleware(EndpointThrottle.InvalidCredential);

    private static IApplicationBuilder UseRateLimitingMiddleware(this IApplicationBuilder app, EndpointThrottle? requestThrottle)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Resolve database-backed policies only after guarded startup has completed.
        // Lazy preserves one middleware instance for each pipeline branch.
        return app.Use(next =>
        {
            var middleware = new Lazy<RateLimitingMiddleware>(() =>
            {
                var services = app.ApplicationServices;
                return new RateLimitingMiddleware(
                    next,
                    new RateLimitingDependencies
                    {
                        PolicyStore = services.GetRequiredService<IRateLimitPolicyStore>(),
                        Options = services.GetRequiredService<IOptions<RateLimitingOptions>>(),
                        Throttles = services.GetRequiredService<IOptions<RateLimitThrottleOptions>>(),
                        RequestThrottle = requestThrottle,
                        Logger = services.GetRequiredService<ILogger<RateLimitingMiddleware>>(),
                        TimeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System,
                        PostgresCounterStore = services.GetService<PostgresRateLimitCounterStore>()
                    });
            });
            return context => middleware.Value.InvokeAsync(context);
        });
    }
}

internal sealed class RateLimitingOptionsValidator : IValidateOptions<RateLimitingOptions>
{
    public ValidateOptionsResult Validate(string? name, RateLimitingOptions options)
    {
        var errors = new List<string>();
        ValidateLimit(errors, nameof(options.GlobalRequestsPerMinute), (options.GlobalRequestsPerMinute, RateLimitingOptions.MaxGlobalRequestsPerMinute));
        ValidateLimit(errors, nameof(options.QueryRequestsPerMinute), (options.QueryRequestsPerMinute, RateLimitingOptions.MaxQueryRequestsPerMinute));
        ValidateLimit(errors, nameof(options.UploadRequestsPerMinute), (options.UploadRequestsPerMinute, RateLimitingOptions.MaxUploadRequestsPerMinute));
        ValidateLimit(errors, nameof(options.MetadataRequestsPerMinute), (options.MetadataRequestsPerMinute, RateLimitingOptions.MaxMetadataRequestsPerMinute));
        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }

    private static void ValidateLimit(List<string> errors, string name, (int Value, int Max) bounds)
    {
        if (bounds.Value <= 0)
        {
            errors.Add($"{name} must be greater than 0");
        }
        else if (bounds.Value > bounds.Max)
        {
            errors.Add($"{name} must not exceed {bounds.Max:N0}");
        }
    }
}
