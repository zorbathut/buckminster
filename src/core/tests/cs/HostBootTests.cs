using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Host;
using NUnit.Framework;

namespace Buckminster.Tests;

// HostBoot's composition: what a host's platform contributes, what the usergame adds, and the no-code and headless cases.
[TestFixture]
public class HostBootTests
{
    private sealed class ModuleNamed : IModule
    {
        public ModuleNamed(string name)
        {
            Name = name;
        }

        public string Name { get; }

        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
        }

        public void Shutdown()
        {
        }

        public void PumpEvents()
        {
        }

        public void Tick(double dt)
        {
        }
    }

    private sealed class PlatformFake : IHostPlatform
    {
        public IReadOnlyList<IModule> Modules { get; } = new IModule[] { new ModuleNamed("platform-a"), new ModuleNamed("platform-b") };

        public IModule NoCodeModule(string projectName)
        {
            return new ModuleNamed($"no-code:{projectName}");
        }
    }

    private sealed class UsergameFake : IUsergame
    {
        public UsergameContext? Seen { get; private set; }

        public IEnumerable<IModule> Modules(UsergameContext context)
        {
            Seen = context;
            return new IModule[] { new ModuleNamed("game") };
        }
    }

    private static string[] Names(IReadOnlyList<IModule> modules)
    {
        return modules.Select(module => ((ModuleNamed)module).Name).ToArray();
    }

    private static readonly IModule[] PackageModules = { new ModuleNamed("package-a"), new ModuleNamed("package-b") };

    [Test]
    public void BootList_PlatformModulesThenThePackagesThenTheUsergames()
    {
        PlatformFake platform = new PlatformFake();
        UsergameFake usergame = new UsergameFake();
        IReadOnlyList<IModule> modules = HostBoot.BootList("proj", usergame, PackageModules, platform);
        Assert.That(Names(modules), Is.EqualTo(new[] { "platform-a", "platform-b", "package-a", "package-b", "game" }));
        Assert.That(usergame.Seen!.ProjectName, Is.EqualTo("proj"));
        Assert.That(usergame.Seen.HostModules, Is.EqualTo(platform.Modules));
        Assert.That(usergame.Seen.PackageModules, Is.EqualTo(PackageModules));
    }

    [Test]
    public void BootList_NoCode_RunsThePackagesThenThePlatformsNoCodeModule()
    {
        Assert.That(Names(HostBoot.BootList("proj", null, PackageModules, new PlatformFake())), Is.EqualTo(new[] { "platform-a", "platform-b", "package-a", "package-b", "no-code:proj" }));
    }

    // Headless has no platform, and so none of the platform seams package modules build on (a gamepad needs IPlatformGamepads): it boots none of them, as it boots no no-code module.
    [Test]
    public void BootList_Headless_HasOnlyTheUsergamesModules()
    {
        UsergameFake usergame = new UsergameFake();
        Assert.That(Names(HostBoot.BootList("proj", usergame, PackageModules, null)), Is.EqualTo(new[] { "game" }));
        Assert.That(usergame.Seen!.HostModules, Is.Empty);
        Assert.That(usergame.Seen.PackageModules, Is.Empty);
    }

    [Test]
    public void BootList_HeadlessNoCode_IsEmpty()
    {
        Assert.That(HostBoot.BootList("proj", null, PackageModules, null), Is.Empty);
    }
}
