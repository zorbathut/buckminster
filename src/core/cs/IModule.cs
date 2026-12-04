using System;

namespace Buckminster;

// An engine module: initializes in dependency order, pumps and ticks in registration order, shuts down in reverse init order. Composition is compile-time via the boot list (PLAN.md); there is no dynamic loading. The globals are ambient statics, so hooks take no engine parameter.
public interface IModule
{
    // The modules this one needs initialized first, each named by a type exactly one boot-listed module is (its concrete type, a base type, or an interface it implements, as Engine.Module<T> resolves them); none or several is a boot error.
    Type[] Dependencies { get; }

    void Initialize();

    // Called only for modules whose Initialize completed. Process exit without Shutdown leaves cleanup to the OS.
    void Shutdown();

    // Called only after this module's Initialize has completed. The platform pump rides here, so events flow while the sim is paused. Not a default interface method, matching Tick and staying convertible to a future #[buckminster_trait] vtable.
    void PumpEvents();

    void Tick(double dt);
}
