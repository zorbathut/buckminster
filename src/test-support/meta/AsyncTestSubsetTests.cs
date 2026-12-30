using NUnit.Framework;

namespace Buckminster.Tests;

// Compiled into every test assembly of the engine's own (src/Directory.Build.props), so each checks its own async tests natively: the wasm runner runs async tests through an executor of its own, which models only AsyncTestSubset, and this keeps native from accepting an async test the wasm cells would refuse or mis-run.
[TestFixture]
public class AsyncTestSubsetTests
{
    [Test]
    public void AsyncTestsStayInsideTheSubset()
    {
        Assert.That(AsyncTestSubset.Violations(typeof(AsyncTestSubsetTests).Assembly), Is.Empty);
    }
}
