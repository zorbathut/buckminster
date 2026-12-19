using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Host;
using NUnit.Framework;

namespace Buckminster.Tests;

// HostBoot's composition: what a host's platform contributes, the package modules, what the usergame adds (its modules, then the module running its hooks), and the no-code case.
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
    }

    private sealed class UsergameFake : IUsergame
    {
        public UsergameContext? Seen { get; private set; }

        public IEnumerable<IModule> Compose(UsergameContext context)
        {
            Seen = context;
            return new IModule[] { new ModuleNamed("game") };
        }
    }

    // The usergame's own hooks ride on a module of core's, named here by its type.
    private static string[] Names(IReadOnlyList<IModule> modules)
    {
        return modules.Select(module => module is ModuleNamed named ? named.Name : module.GetType().Name).ToArray();
    }

    private static readonly IModule[] PackageModules = { new ModuleNamed("package-a"), new ModuleNamed("package-b") };

    [Test]
    public void BootList_PlatformModulesThenThePackagesThenTheUsergamesThenItsHooks()
    {
        PlatformFake platform = new PlatformFake();
        UsergameFake usergame = new UsergameFake();
        IReadOnlyList<IModule> modules = HostBoot.BootList("proj", usergame, PackageModules, platform);
        Assert.That(Names(modules), Is.EqualTo(new[] { "platform-a", "platform-b", "package-a", "package-b", "game", "ModuleUsergame" }));
        Assert.That(usergame.Seen!.ProjectName, Is.EqualTo("proj"));
        Assert.That(usergame.Seen.HostModules, Is.EqualTo(platform.Modules));
        Assert.That(usergame.Seen.PackageModules, Is.EqualTo(PackageModules));
    }

    [Test]
    public void BootList_NoCode_RunsThePlatformAndThePackages()
    {
        Assert.That(Names(HostBoot.BootList("proj", null, PackageModules, new PlatformFake())), Is.EqualTo(new[] { "platform-a", "platform-b", "package-a", "package-b" }));
    }
}
