using System;
using System.Threading;

using Simph.MotionLink;

namespace Simph.Core.Tests;

/// <summary>
/// The one-daemon-per-machine lock, on real Windows mutexes. Each test uses a name of
/// its own in this session's namespace, so a daemon running on the machine is not
/// disturbed. A mutex belongs to a thread and the same thread may take it again, so
/// "another daemon" is played by another thread.
/// </summary>
public class DaemonInstanceTests
{
    private static string NewName() => @"Local\Simph.Motion.test-" + Guid.NewGuid().ToString("N");

    private static T OnOtherThread<T>(Func<T> work)
    {
        T result = default!;
        var thread = new Thread(() => result = work());
        thread.Start();
        thread.Join();
        return result;
    }

    [Fact]
    public void A_second_daemon_does_not_get_the_lock_while_the_first_holds_it()
    {
        string name = NewName();
        Assert.False(DaemonInstance.IsRunning(name));

        using (var first = DaemonInstance.TryAcquire(name))
        {
            Assert.NotNull(first);
            Assert.True(DaemonInstance.IsRunning(name));
            Assert.Null(OnOtherThread(() => DaemonInstance.TryAcquire(name)));
        }

        Assert.False(DaemonInstance.IsRunning(name));

        var next = OnOtherThread(() =>
        {
            var instance = DaemonInstance.TryAcquire(name);
            instance?.Dispose();
            return instance;
        });
        Assert.NotNull(next);
    }

    [Fact]
    public void Looking_whether_a_daemon_runs_does_not_take_the_lock()
    {
        string name = NewName();

        using var first = DaemonInstance.TryAcquire(name);
        Assert.True(DaemonInstance.IsRunning(name));
        Assert.True(DaemonInstance.IsRunning(name));
        Assert.Null(OnOtherThread(() => DaemonInstance.TryAcquire(name)));
    }

    [Fact]
    public void The_lock_of_a_daemon_that_ended_without_releasing_it_goes_to_the_next()
    {
        string name = NewName();

        // Taken on a thread that then ends without releasing it, as when a daemon is
        // killed; the handle stays open here, so Windows keeps the mutex, now abandoned.
        var killed = OnOtherThread(() => DaemonInstance.TryAcquire(name));
        Assert.NotNull(killed);
        Assert.True(DaemonInstance.IsRunning(name));

        var next = OnOtherThread(() =>
        {
            var instance = DaemonInstance.TryAcquire(name);
            instance?.Dispose();
            return instance;
        });
        Assert.NotNull(next);
    }

    [Fact]
    public void A_request_to_stop_reaches_the_daemon_that_holds_the_lock_and_no_one_else()
    {
        string name = NewName();
        Assert.False(DaemonInstance.RequestShutdown(name));

        using (var daemon = DaemonInstance.TryAcquire(name))
        {
            Assert.NotNull(daemon);
            Assert.False(daemon.ShutdownRequested.WaitOne(0));

            Assert.True(DaemonInstance.RequestShutdown(name));
            Assert.True(daemon.ShutdownRequested.WaitOne(0));
            Assert.True(daemon.ShutdownRequested.WaitOne(0));
        }

        Assert.False(DaemonInstance.RequestShutdown(name));
    }

    [Fact]
    public void A_request_to_stop_a_killed_daemon_does_not_stop_the_next_one()
    {
        string name = NewName();

        // The killed daemon's handles stay open here, so its stop event, once set, survives it.
        var killed = OnOtherThread(() => DaemonInstance.TryAcquire(name));
        Assert.NotNull(killed);
        Assert.True(DaemonInstance.RequestShutdown(name));
        Assert.True(killed.ShutdownRequested.WaitOne(0));

        bool nextAskedToStop = OnOtherThread(() =>
        {
            using var next = DaemonInstance.TryAcquire(name);
            Assert.NotNull(next);
            return next.ShutdownRequested.WaitOne(0);
        });
        Assert.False(nextAskedToStop);
    }
}
