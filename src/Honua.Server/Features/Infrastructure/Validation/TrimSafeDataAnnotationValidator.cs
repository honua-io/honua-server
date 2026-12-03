// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Honua.Server.Features.Infrastructure.Validation;

internal static class TrimSafeDataAnnotationValidator
{
    public static bool TryValidate<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRequest>(
        TRequest instance,
        ICollection<ValidationResult> results)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(results);

        var context = new ValidationContext(instance, typeof(TRequest).Name, serviceProvider: null, items: null);
        return TryValidate(instance, context, results);
    }

    public static bool TryValidate<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRequest>(
        TRequest instance,
        ValidationContext context,
        ICollection<ValidationResult> results)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(results);

        var initialCount = results.Count;
        var session = new ValidationSession(instance, context, results);
        var propertiesValid = ValidateProperties(typeof(TRequest), session);
        var typeValid = ValidateTypeAttributes(typeof(TRequest), session);
        if (propertiesValid && typeValid && instance is IValidatableObject validatable)
        {
            ValidateCustomObject(validatable, session);
        }

        return results.Count == initialCount;
    }

    private static bool ValidateProperties(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type type,
        ValidationSession session)
    {
        var initialCount = session.Results.Count;
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.CanRead && property.GetIndexParameters().Length == 0)
            {
                ValidateProperty(property, session);
            }
        }

        return session.Results.Count == initialCount;
    }

    private static void ValidateProperty(PropertyInfo property, ValidationSession session)
    {
        var attributes = property.GetCustomAttributes<ValidationAttribute>(inherit: true).ToArray();
        if (attributes.Length == 0)
        {
            return;
        }

        var displayName = property.GetCustomAttribute<DisplayAttribute>(inherit: true)?.GetName() ?? property.Name;
        var propertyContext = new ValidationContext(session.Instance, displayName, session.RootContext, session.RootContext.Items)
        {
            MemberName = property.Name
        };
        var value = property.GetValue(session.Instance);
        var propertySession = new ValidationSession(session.Instance, propertyContext, session.Results);

        if (!EvaluateAttributes(value, attributes.OfType<RequiredAttribute>(), propertySession))
        {
            return;
        }

        EvaluateAttributes(
            value,
            attributes.Where(static attribute => attribute is not RequiredAttribute),
            propertySession);
    }

    private static bool ValidateTypeAttributes(Type type, ValidationSession session)
    {
        var attributes = type.GetCustomAttributes<ValidationAttribute>(inherit: true);
        return EvaluateAttributes(session.Instance, attributes, session);
    }

    private static bool EvaluateAttributes(
        object? value,
        IEnumerable<ValidationAttribute> attributes,
        ValidationSession session)
    {
        var initialCount = session.Results.Count;
        foreach (var attribute in attributes)
        {
            var result = attribute.GetValidationResult(value, session.RootContext);
            if (result is not null && result != ValidationResult.Success)
            {
                session.Results.Add(result);
            }
        }

        return session.Results.Count == initialCount;
    }

    private static void ValidateCustomObject(IValidatableObject validatable, ValidationSession session)
    {
        foreach (var result in validatable.Validate(session.RootContext))
        {
            if (result is not null && result != ValidationResult.Success)
            {
                session.Results.Add(result);
            }
        }
    }

    private readonly record struct ValidationSession(
        object Instance,
        ValidationContext RootContext,
        ICollection<ValidationResult> Results);
}
