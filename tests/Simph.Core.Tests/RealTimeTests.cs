namespace Simph.Core.Tests;

/// <summary>
/// The tests that run the daemon's 1 kHz loop, or a socket, in real time. They go one
/// at a time and never beside another class: each daemon's loop spins a processor at
/// the highest priority, and a test that sleeps 800 ms expecting the platform still up
/// stretches on a busy machine (Fable's S9, 2026-12-07). Their checks of order and
/// timing read events.log where they can, rather than when the test thread looked.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealTimeTests
{
    public const string Name = "real time, one at a time";
}
