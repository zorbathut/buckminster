using NUnit.Framework;

namespace Buckminster.Tests;

/// <summary>Marks a fixture whose tests need a browser page (the DOM), not just a wasm runtime. The Node wasm host has none, so its runner excludes this category as it does [RequiresGpu], and reports how many it left out.</summary>
[System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresBrowserAttribute : CategoryAttribute
{
    public const string Category = "RequiresBrowser";

    public RequiresBrowserAttribute() : base(Category)
    {
    }
}
