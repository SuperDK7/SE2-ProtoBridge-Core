namespace SE2ProtoBridgeCore.Tests;

using System;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class FactAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class TheoryAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
internal sealed class InlineDataAttribute(params object?[]? data) : Attribute
{
    public object?[] Data { get; } = data ?? [null];
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
internal sealed class MemberDataAttribute(string memberName) : Attribute
{
    public string MemberName { get; } = memberName;
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class CollectionAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class CollectionDefinitionAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public bool DisableParallelization { get; set; }
}
