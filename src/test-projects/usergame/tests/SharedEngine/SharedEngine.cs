using System;
using NUnit.Framework;

[assembly: Buckminster.Tests.LogFailures]
[assembly: Parallelizable(ParallelScope.All)]

namespace Buckminster.Tests.SharedEngine;

// The suite's one engine. It is never shut down, since that needs every other thread to have stopped using it, which a test's leftover task might not have. It has no modules; a suite whose engine has some calls Engine.PumpEvents here until Engine.IsReady, which is what initializes them.
[SetUpFixture]
public class SharedEngine
{
    [OneTimeSetUp]
    public void Start()
    {
        Engine.Initialize(EngineScope.ConfigTest, LogFailures.Sink, Array.Empty<IModule>());
    }
}
