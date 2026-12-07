using System;
using System.Threading;

namespace Simph.MotionLink
{
    /// <summary>
    /// The machine-wide lock that lets one motion daemon run at a time. There is one
    /// MBC, one UDP port for it, one client port and one folder of logs, so a second
    /// daemon can only get in the way of the first: before this lock, a second one
    /// rewrote the first one's shared telemetry (a memory ring, since dropped) and then
    /// failed on the client port.
    /// The daemon takes the lock before it touches anything and holds it until it exits;
    /// Unity only looks whether it is held, to decide whether to start a daemon.
    ///
    /// The holder also keeps an event under the lock's name plus ".Shutdown", through
    /// which anyone on the machine can ask it to park and exit. The daemon outlives
    /// Unity on purpose, so Unity needs a way to end it that does not go through a
    /// client connection: the daemon takes one client at a time, and the one connected
    /// may be the game in Play mode, or hung.
    /// </summary>
    public sealed class DaemonInstance : IDisposable
    {
        /// <summary>
        /// Global, not per Windows session: the platform and the ports belong to the
        /// machine, so a daemon started from another session counts too.
        /// </summary>
        public const string LockName = @"Global\Simph.Motion";

        private readonly Mutex _lock;
        private readonly EventWaitHandle _shutdown;

        private DaemonInstance(Mutex held, string name)
        {
            _lock = held;
            _shutdown = new EventWaitHandle(false, EventResetMode.ManualReset, ShutdownEventName(name), out bool createdNew);

            // An event that already exists was kept open by whoever asked the previous
            // daemon to stop; that request was not meant for this one.
            if (!createdNew) _shutdown.Reset();
        }

        /// <summary>
        /// Signalled once something has asked this daemon to stop through
        /// <see cref="RequestShutdown"/>. Stays signalled: the request is not undone.
        /// </summary>
        public WaitHandle ShutdownRequested => _shutdown;

        /// <summary>
        /// Takes the lock for the calling thread, or returns null if another daemon holds it.
        /// Dispose it on the same thread: a mutex belongs to the thread that took it.
        /// </summary>
        public static DaemonInstance TryAcquire(string name = LockName)
        {
            var mutex = new Mutex(false, name);

            try
            {
                if (mutex.WaitOne(0)) return new DaemonInstance(mutex, name);
            }
            catch (AbandonedMutexException)
            {
                // The previous holder ended without releasing it (killed or crashed)
                // while someone else had the lock open; this thread holds it now.
                return new DaemonInstance(mutex, name);
            }

            mutex.Dispose();
            return null;
        }

        /// <summary>
        /// Asks the running daemon to do what the first Ctrl+C in its window does: park
        /// the platform if it is up (a movement under way finishes, then back to neutral),
        /// and exit once it is down. Returns at once, before the daemon has stopped; false
        /// if no daemon listens for the request (none runs, or one built before it existed).
        /// </summary>
        public static bool RequestShutdown(string name = LockName)
        {
            EventWaitHandle shutdown;
            try
            {
                if (!EventWaitHandle.TryOpenExisting(ShutdownEventName(name), out shutdown)) return false;
            }
            catch (UnauthorizedAccessException)
            {
                // A daemon started as administrator, asked by a process that is not.
                return false;
            }

            using (shutdown)
                shutdown.Set();

            return true;
        }

        private static string ShutdownEventName(string lockName) => lockName + ".Shutdown";

        /// <summary>
        /// True while a daemon process is alive. Only daemons keep the lock open, and
        /// Windows deletes it when the last of them exits, however it exits. This only
        /// looks: taking the lock to test it could make a daemon starting at that very
        /// moment think another one runs, and exit.
        /// </summary>
        public static bool IsRunning(string name = LockName)
        {
            Mutex mutex;
            try
            {
                if (!Mutex.TryOpenExisting(name, out mutex)) return false;
            }
            catch (UnauthorizedAccessException)
            {
                // The lock exists but belongs to a daemon started as administrator: it runs.
                return true;
            }

            mutex.Dispose();
            return true;
        }

        public void Dispose()
        {
            _shutdown.Dispose();
            _lock.ReleaseMutex();
            _lock.Dispose();
        }
    }
}
