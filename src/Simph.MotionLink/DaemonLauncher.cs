using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Simph.MotionLink
{
    /// <summary>What <see cref="DaemonLauncher.Start"/> started.</summary>
    public sealed class DaemonStart
    {
        public DaemonStart(int processId, bool leftStartersJob)
        {
            ProcessId = processId;
            LeftStartersJob = leftStartersJob;
        }

        public int ProcessId { get; }

        /// <summary>
        /// False only when the starter runs in a Windows job that does not let processes
        /// leave it. The daemon is then in that job too, and a job set to kill on close
        /// takes it down with everything else in it.
        /// </summary>
        public bool LeftStartersJob { get; }
    }


    /// <summary>
    /// Starts the motion daemon so that it does not depend on the process that started it.
    ///
    /// Unity Editor runs inside a Windows job object it inherits from Unity Hub (seen on
    /// the lab machine, 2026-11-30), and a process started the usual way joins its
    /// parent's job. A job can be set to kill every process in it when it closes, and
    /// the daemon must outlive Unity to bring the platform down. So the daemon is created
    /// with CREATE_BREAKAWAY_FROM_JOB, and inheriting none of the starter's handles, so
    /// no socket or file the starter left inheritable stays open in it.
    ///
    /// Without a window (CREATE_NO_WINDOW): a daemon has no use for one, and a window
    /// can be closed. Closing it ended the daemon in 23 to 56 ms with nothing logged and
    /// the platform left up (measured 2026-12-01 with the simulated MBC), and the window
    /// opened in Windows Terminal, where its close button cannot be taken away. It is
    /// stopped through <see cref="DaemonInstance.RequestShutdown"/>, and leaves by itself
    /// when idle; its events.log says what it does.
    ///
    /// Windows only, like the rest of the rig.
    /// </summary>
    public static class DaemonLauncher
    {
        private const uint CreateNoWindow = 0x08000000;
        private const uint CreateBreakawayFromJob = 0x01000000;
        private const int ErrorAccessDenied = 5;

        /// <param name="exePath">Simph.Motion.exe; it runs in its own folder, where it finds its rig setup.</param>
        /// <param name="arguments">The daemon's command line after the exe, as typed in a console.</param>
        /// <exception cref="FileNotFoundException">No file at <paramref name="exePath"/>.</exception>
        /// <exception cref="Win32Exception">Windows could not start it.</exception>
        public static DaemonStart Start(string exePath, string arguments)
        {
            string fullPath = Path.GetFullPath(exePath);
            if (!File.Exists(fullPath)) throw new FileNotFoundException("No motion daemon at this path.", fullPath);

            string folder = Path.GetDirectoryName(fullPath);
            string commandLine = $"\"{fullPath}\" {arguments}";

            int error = Create(commandLine, folder, CreateNoWindow | CreateBreakawayFromJob, out int processId);
            if (error == 0) return new DaemonStart(processId, leftStartersJob: true);
            if (error != ErrorAccessDenied) throw new Win32Exception(error);

            // The starter's job does not allow leaving it. Starting the daemon inside it
            // is still better than not starting it; the caller is told, and the daemon
            // writes into its events.log whether its job would kill it.
            error = Create(commandLine, folder, CreateNoWindow, out processId);
            if (error == 0) return new DaemonStart(processId, leftStartersJob: false);
            throw new Win32Exception(error);
        }

        /// <returns>0 on success, otherwise the Windows error code.</returns>
        private static int Create(string commandLine, string folder, uint flags, out int processId)
        {
            var startup = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)) };

            // CreateProcessW may write into the command line, so it gets a buffer of its own.
            if (!CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, flags,
                    IntPtr.Zero, folder, ref startup, out var created))
            {
                processId = 0;
                return Marshal.GetLastWin32Error();
            }

            CloseHandle(created.Thread);
            CloseHandle(created.Process);
            processId = created.ProcessId;
            return 0;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int Size;
            public string Reserved;
            public string Desktop;
            public string Title;
            public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public short ShowWindow, Reserved2Size;
            public IntPtr Reserved2, StdInput, StdOutput, StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public int ProcessId;
            public int ThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
            IntPtr environment, string currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
