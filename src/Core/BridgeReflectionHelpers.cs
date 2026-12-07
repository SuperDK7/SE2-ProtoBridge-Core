namespace SE2ProtoBridgeCore;

using System;
using System.Collections.Concurrent;
using System.Reflection;

/// <summary>
/// Inheritance-safe reflection helpers for Space Engineers 2 runtime definitions and components.
/// Always walks <see cref="Type.BaseType"/> with <see cref="BindingFlags.DeclaredOnly"/> so private
/// setters, auto-property backing fields (<c>&lt;Name&gt;k__BackingField</c>), and private fields
/// declared on base classes (e.g., <c>ProjectileWeaponBaseDefinition</c>) are resolved reliably.
/// </summary>
internal static class BridgeReflectionHelpers
{
    private const BindingFlags DeclaredInstanceFlags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private const BindingFlags NonPublicDeclaredInstanceFlags =
        BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly MethodInfo MemberwiseCloneMethod =
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new MissingMethodException(typeof(object).FullName, "MemberwiseClone");

    private static readonly ConcurrentDictionary<(Type Type, string MemberName), MemberAccessor?> MemberCache = new();
    private static readonly ConcurrentDictionary<(Type Type, string PropertyName), PropertyInfo?> PropertyCache = new();
    private static readonly ConcurrentDictionary<(Type Type, string FieldName), FieldInfo?> FieldCache = new();

    /// <summary>
    /// Creates a shallow CLR copy via <see cref="object.MemberwiseClone"/>.
    /// Prefer this over Keen's <c>Definition.DeepClone()</c>, which returns the shared singleton instance.
    /// </summary>
    public static T CloneViaMemberwise<T>(T source) where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        return (T)MemberwiseCloneMethod.Invoke(source, null)!;
    }

    public static object? GetMemberValue(object target, string memberName)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);

        if (TryGetMemberValue(target, memberName, out var value))
        {
            return value;
        }

        throw new MissingMemberException(target.GetType().FullName, memberName);
    }

    public static bool TryGetMemberValue(object target, string memberName, out object? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);

        var accessor = GetOrResolveAccessor(target.GetType(), memberName);
        if (accessor is not null && accessor.TryGet(target, out value))
        {
            return true;
        }

        value = null;
        return false;
    }

    public static void SetMemberValue(object target, string memberName, object? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);

        var accessor = GetOrResolveAccessor(target.GetType(), memberName);
        if (accessor is not null && accessor.TrySet(target, value))
        {
            return;
        }

        throw new MissingMemberException(target.GetType().FullName, memberName);
    }

    public static PropertyInfo? FindPropertyInHierarchy(Type type, string propertyName)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);

        return PropertyCache.GetOrAdd(
            (type, propertyName),
            static key =>
            {
                for (var cur = key.Type; cur is not null; cur = cur.BaseType)
                {
                    var prop = FindNonIndexedPropertyDeclared(cur, key.PropertyName);
                    if (prop is not null)
                    {
                        return prop;
                    }
                }

                return null;
            });
    }

    public static FieldInfo? FindFieldInHierarchy(Type type, string fieldName)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);

        return FieldCache.GetOrAdd(
            (type, fieldName),
            static key =>
            {
                for (var cur = key.Type; cur is not null; cur = cur.BaseType)
                {
                    var field = cur.GetField(key.FieldName, DeclaredInstanceFlags);
                    if (field is not null)
                    {
                        return field;
                    }
                }

                return null;
            });
    }

    private static PropertyInfo? FindNonIndexedPropertyDeclared(Type declaringType, string propertyName)
    {
        foreach (var prop in declaringType.GetProperties(DeclaredInstanceFlags))
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.Ordinal) &&
                prop.GetIndexParameters().Length == 0)
            {
                return prop;
            }
        }

        return null;
    }

    private static MemberAccessor? GetOrResolveAccessor(Type type, string memberName) =>
        MemberCache.GetOrAdd((type, memberName), static key => ResolveMemberAccessor(key.Type, key.MemberName));

    private static MemberAccessor? ResolveMemberAccessor(Type type, string memberName)
    {
        MethodInfo? getter = null;
        FieldInfo? getField = null;
        MethodInfo? setter = null;
        FieldInfo? setField = null;

        for (var cur = type; cur is not null; cur = cur.BaseType)
        {
            var prop = FindNonIndexedPropertyDeclared(cur, memberName);
            if (prop is not null)
            {
                if (getter is null && getField is null)
                {
                    var propGetter = prop.GetGetMethod(nonPublic: true);
                    if (propGetter is not null)
                    {
                        getter = propGetter;
                    }
                    else
                    {
                        var backing = cur.GetField($"<{memberName}>k__BackingField", NonPublicDeclaredInstanceFlags);
                        if (backing is not null)
                        {
                            getField = backing;
                        }
                    }
                }

                if (setter is null && setField is null)
                {
                    var propSetter = prop.GetSetMethod(nonPublic: true);
                    if (propSetter is not null)
                    {
                        setter = propSetter;
                    }
                    else
                    {
                        var backing = cur.GetField($"<{memberName}>k__BackingField", NonPublicDeclaredInstanceFlags);
                        if (backing is not null)
                        {
                            setField = backing;
                        }
                    }
                }
            }

            if ((getter is null && getField is null) || (setter is null && setField is null))
            {
                var field = cur.GetField(memberName, DeclaredInstanceFlags);
                if (field is not null)
                {
                    if (getter is null && getField is null)
                    {
                        getField = field;
                    }

                    if (setter is null && setField is null)
                    {
                        setField = field;
                    }
                }
            }

            if ((getter is not null || getField is not null) && (setter is not null || setField is not null))
            {
                break;
            }
        }

        if (getter is null && getField is null && setter is null && setField is null)
        {
            return null;
        }

        return new MemberAccessor(getter, getField, setter, setField);
    }

    private sealed class MemberAccessor(
        MethodInfo? getter,
        FieldInfo? getField,
        MethodInfo? setter,
        FieldInfo? setField)
    {
        public bool TryGet(object target, out object? value)
        {
            if (getter is not null)
            {
                value = getter.Invoke(target, null);
                return true;
            }

            if (getField is not null)
            {
                value = getField.GetValue(target);
                return true;
            }

            value = null;
            return false;
        }

        public bool TrySet(object target, object? value)
        {
            if (setter is not null)
            {
                setter.Invoke(target, [value]);
                return true;
            }

            if (setField is not null)
            {
                setField.SetValue(target, value);
                return true;
            }

            return false;
        }
    }
}
