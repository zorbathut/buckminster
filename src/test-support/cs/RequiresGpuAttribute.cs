using NUnit.Framework;

namespace Buckminster.Tests;

/// <summary>Marks a fixture whose tests need a WebGPU device. The Node wasm host has no WebGPU, so its runner excludes this category and reports how many it left out; the browser and native runs include it.</summary>
[System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresGpuAttribute : CategoryAttribute
{
    public const string Category = "RequiresGpu";

    public RequiresGpuAttribute() : base(Category)
    {
    }
}
