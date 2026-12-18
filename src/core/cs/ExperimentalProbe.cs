using System.Diagnostics.CodeAnalysis;

namespace Buckminster;

/// <summary>Test-only: the permanent probe of the experimental-feature gate, a member of core's Probe feature. A project sees it only by opting into <c>core/Probe</c> in its project.xml (ARCHITECTURE.md "Experimental features").</summary>
[Experimental(CoreFeatures.Probe)]
public static class ExperimentalProbe
{
    /// <summary><paramref name="value"/> doubled.</summary>
    public static int Twice(int value)
    {
        return value * 2;
    }
}
