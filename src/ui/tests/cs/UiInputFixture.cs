using NUnit.Framework;

namespace Buckminster.Tests;

// The input fixtures' thin base: each test runs in an engine cycle, so a logged error fails it unless the test expects it.
public abstract class UiInputFixture
{
    protected EngineScope Scope { get; private set; } = null!;

    [SetUp]
    public void OpenScope()
    {
        Scope = new EngineScope();
    }

    [TearDown]
    public void CloseScope()
    {
        Scope.Dispose();
    }
}
