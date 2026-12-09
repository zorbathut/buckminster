using NUnit.Framework;

namespace Buckminster.Tests;

/// <summary>Marks a test that holds only on CoreCLR, the desktop runtime: one counting allocations (<see cref="System.GC.GetAllocatedBytesForCurrentThread"/>), where Mono's wasm interpreter allocates in ways of its own (boxing in generic equality, closures it doesn't elide). The wasm runner excludes this category, as it does [RequiresGpu], and reports how many it left out.</summary>
[System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresCoreClrAttribute : CategoryAttribute
{
    public const string Category = "RequiresCoreClr";

    public RequiresCoreClrAttribute() : base(Category)
    {
    }
}
