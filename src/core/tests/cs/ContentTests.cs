using System;
using System.IO;
using NUnit.Framework;

namespace Buckminster.Tests;

// Content.Directory reads a process-wide runtime option, so each test starts from it unset and puts back whatever the process had.
[TestFixture]
public class ContentTests
{
    private const string Option = "Buckminster.ContentDirectory";
    private object? original;

    [SetUp]
    public void SetUp()
    {
        original = AppContext.GetData(Option);
        AppContext.SetData(Option, null);
    }

    [TearDown]
    public void TearDown()
    {
        AppContext.SetData(Option, original);
    }

    [Test]
    public void Directory_Unset_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => _ = Content.Directory);
    }

    [Test]
    public void Directory_Empty_Throws()
    {
        AppContext.SetData(Option, "");
        Assert.Throws<InvalidOperationException>(() => _ = Content.Directory);
    }

    [Test]
    public void Directory_Absolute_IsKept()
    {
        string absolute = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "game", "content"));
        AppContext.SetData(Option, absolute);
        Assert.That(Content.Directory, Is.EqualTo(absolute));
    }

    // An export's option is relative, so the content sits beside the executable wherever the game is unpacked.
    [Test]
    public void Directory_Relative_IsBesideTheExecutable()
    {
        AppContext.SetData(Option, "content");
        Assert.That(Content.Directory, Is.EqualTo(Path.Combine(AppContext.BaseDirectory, "content")));
    }
}
