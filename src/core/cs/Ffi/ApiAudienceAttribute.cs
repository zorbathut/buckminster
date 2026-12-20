using System;

namespace Buckminster.Ffi;

/// <summary>Marks the API audience beside games a type or member is for, by its name in <see cref="ApiAudiences"/>: a project's build hides it unless the project opts into that audience. Game-facing API, the default, carries none. See ARCHITECTURE.md "API audiences".</summary>
[ApiAudience(ApiAudiences.Binding)]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum | AttributeTargets.Delegate | AttributeTargets.Constructor | AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Event, Inherited = false, AllowMultiple = false)]
public sealed class ApiAudienceAttribute : Attribute
{
    /// <summary>Marks an item as for the audience <paramref name="name"/>, one of <see cref="ApiAudiences"/>.</summary>
    public ApiAudienceAttribute(string name)
    {
        Name = name;
    }

    /// <summary>The audience's name.</summary>
    public string Name { get; }
}
