using System.IO;

using Simph.MotionLink;

using UnityEngine;

namespace Simph.Unity
{
    /// <summary>
    /// Where the motion daemon is and where its runs go, for AppRoot and the Editor
    /// menu. Read on the main thread: Unity's paths are not to be asked elsewhere.
    /// </summary>
    public static class MotionDaemonPaths
    {
        /// <summary>The repository the Unity project sits in.</summary>
        public static string RepositoryRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));

        /// <summary>
        /// In the Editor, the Debug build in the repository's build folder: Windows
        /// Firewall already lets the MBC's replies reach this path, and a daemon at a
        /// new path asks again. Where a built application keeps it is not decided yet;
        /// StreamingAssets stands in.
        /// </summary>
        public static string ExePath => Application.isEditor
            ? Path.Combine(RepositoryRoot, "build", "Simph.Motion", "bin", "Debug", "net8.0", "win-x64", "Simph.Motion.exe")
            : Path.Combine(Application.streamingAssetsPath, "Simph.Motion", "Simph.Motion.exe");

        /// <summary>Each run's folder goes here: run.json, events.log and the telemetry.</summary>
        public static string LogsFolder => Application.isEditor
            ? Path.Combine(RepositoryRoot, "motion-logs")
            : Path.Combine(Application.persistentDataPath, "motion-logs");

        /// <summary>The command line Unity starts the daemon with; quiet, since it has no window to echo to.</summary>
        public static DaemonStartInfo StartInfo(bool simulatedMbc) =>
            new DaemonStartInfo(ExePath, $"{(simulatedMbc ? "--fake-mbc " : "")}--quiet --logs \"{LogsFolder}\"");
    }
}
