using NUnit.Framework;

namespace Buckminster.Tests;

/// <summary>Marks a fixture or test that starts threads, managed or Rust. A single-threaded wasm build can start neither, so its runner excludes this category and reports how many it left out; native runs and the threaded web build include it. The runner asks the build rather than its host (RunnerInProcess). Not NUnit's [RequiresThread], which runs a test on a thread of its own.</summary>
[System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresMultithreadingAttribute : CategoryAttribute
{
    public const string Category = "RequiresMultithreading";

    public RequiresMultithreadingAttribute() : base(Category)
    {
    }
}
