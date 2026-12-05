using System;
using System.Runtime.InteropServices;

namespace Simph.Motion
{
    /// <summary>
    /// Whether this process sits in a Windows job, and whether closing that job would
    /// kill it. Written to events.log at start: a daemon in a kill-on-close job dies with
    /// whoever holds the job (Unity Hub, a terminal) and then cannot bring the platform
    /// down by itself. <see cref="Simph.MotionLink.DaemonLauncher"/> starts it outside
    /// the starter's job; this line shows whether that worked.
    /// </summary>
    public static class ProcessJob
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint KillOnJobClose = 0x00002000;

        public static string Describe()
        {
            if (!IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out bool inJob)) return "job unknown: IsProcessInJob failed";
            if (!inJob) return "not in a job";

            // A null job handle asks about the job this process is in (the innermost one, if nested).
            int size = Marshal.SizeOf<ExtendedLimits>();
            if (!QueryInformationJobObject(IntPtr.Zero, JobObjectExtendedLimitInformation, out var limits, size, out _))
                return "in a job whose limits could not be read";

            return (limits.LimitFlags & KillOnJobClose) != 0
                ? "in a job that kills this process when the job closes"
                : "in a job that does not kill this process when it closes";
        }

        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION; only LimitFlags is read.
        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(IntPtr job, int informationClass, out ExtendedLimits information,
            int length, out int returnedLength);
    }
}
