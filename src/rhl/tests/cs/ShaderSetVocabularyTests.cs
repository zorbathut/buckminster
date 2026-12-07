using Buckminster.Rhl;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class ShaderSetVocabularyTests
{
    // Every blend mode a document may name has render state behind it (tools/lib/shaderset_test.py pins the names to the generator's).
    [Test]
    public void EveryBlendMode_HasABlendState()
    {
        foreach (string blend in ShaderSetDocument.Blends)
        {
            Assert.DoesNotThrow(() => ShaderSet.BlendState(blend), blend);
        }
    }
}
