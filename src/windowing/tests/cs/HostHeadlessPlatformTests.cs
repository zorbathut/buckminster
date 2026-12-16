using System;
using System.Linq;
using Buckminster.Host;
using Buckminster.Os;
using NUnit.Framework;

namespace Buckminster.Tests;

// The headless platform as a host boots it: no windows, as ModuleWindow says.
[TestFixture]
public class HostHeadlessPlatformTests
{
    [Test]
    public void Boots_WithNoWindows_AndRefusesToCreateOne()
    {
        HostHeadlessPlatform platform = new HostHeadlessPlatform();
        using EngineScope scope = new EngineScope(modules: platform.Modules.ToArray());
        scope.IterateWithElapsed(0);
        ModuleWindow windows = Engine.Module<ModuleWindow>();
        Assert.That(windows.CanCreateWindows, Is.False);
        Assert.That(() => windows.CreateWindow("[headless test]", 10, 10, WindowSizeUnit.Physical), Throws.InvalidOperationException.With.Message.Contains("headless"));
    }
}
