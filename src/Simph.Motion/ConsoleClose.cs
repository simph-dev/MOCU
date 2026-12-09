using System;
using System.Runtime.InteropServices;

namespace Simph.Motion
{
    /// <summary>
    /// Closing the console window, logging off and shutting Windows down ended the
    /// daemon at once, the stream with it, whether the platform was up or not:
    /// 38 ms after the window closed, nothing in events.log (measured 2026-12-08 with
    /// the simulated MBC; 23-56 ms on 2026-12-01). Fable's S8.
    ///
    /// Windows tells a console process of these as control events and ends it when
    /// the handler returns, or a few seconds after calling it. The handler asks for
    /// the same shutdown as the first Ctrl+C and waits for it within that time. A
    /// parked platform is done in milliseconds. One that is up gets as much of its
    /// park as fits; then the stream drops and the MBC parks it by itself after its
    /// timeout, as after a second Ctrl+C. Measured on the platform, chair empty
    /// (2026-12-10): from neutral, 213 of 220 mm down when the stream dropped; from
    /// 13 cm off neutral, back at neutral after 2.13 s and 125 mm down.
    /// </summary>
    internal static class ConsoleClose
    {
        private const uint CtrlCloseEvent = 2;
        private const uint CtrlLogoffEvent = 5;
        private const uint CtrlShutdownEvent = 6;

        // Windows ends the process 5 s after a close event, and by default 5 s into a
        // logoff or shutdown; the rest is for closing the logs.
        private static readonly TimeSpan ParkWait = TimeSpan.FromSeconds(4);

        private delegate bool HandlerRoutine(uint controlType);

        // Held here: Windows calls it long after Install returns, and a delegate the
        // garbage collector has taken crashes the process when called.
        private static HandlerRoutine? _handler;

        /// <returns>False if Windows did not take the handler.</returns>
        public static bool Install(MotionDaemon daemon)
        {
            _handler = controlType =>
            {
                string? what = controlType switch
                {
                    CtrlCloseEvent => "the console window closing",
                    CtrlLogoffEvent => "Windows logging off",
                    CtrlShutdownEvent => "Windows shutting down",
                    _ => null
                };

                // Ctrl+C and Ctrl+Break go on to Console.CancelKeyPress.
                if (what == null) return false;

                try
                {
                    daemon.RequestShutdown(what);
                    daemon.WaitUntilStopped(ParkWait);

                    // Closes the logs; the process ends when this handler returns.
                    daemon.Dispose();
                }
                catch (Exception)
                {
                    // On a thread of Windows' own, as the process ends: nothing to do
                    // here that the MBC's own timeout does not.
                }

                return true;
            };

            return SetConsoleCtrlHandler(_handler, true);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(HandlerRoutine handler, bool add);
    }
}
