using System.ComponentModel;
using System.IO;

using Simph.MotionLink;

using UnityEditor;
using UnityEngine;

namespace Simph.Unity
{
    /// <summary>
    /// Editor menu for the motion daemon, until the Unity side of Simph starts it by
    /// itself: starts it the way Unity will (outside Unity's job, in a console window of
    /// its own), tells whether one runs, and asks it to stop. Starting the daemon does
    /// not move the platform: it engages only when a client asks it to. Stop, like
    /// Ctrl+C in its window, parks the platform if it is up and ends the daemon.
    /// </summary>
    internal static class MotionDaemonMenu
    {
        private static string RepositoryRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));

        // The Debug build in the repository's build folder: Windows Firewall already lets
        // the MBC's replies reach this path, and a daemon at a new path would ask again.
        private static string ExePath => Path.Combine(RepositoryRoot,
            "build", "Simph.Motion", "bin", "Debug", "net8.0", "win-x64", "Simph.Motion.exe");

        // Where the daemon's runs went when it was started by hand from the repository;
        // without it they would land next to the exe, in a folder a clean build deletes.
        private static string LogsFolder => Path.Combine(RepositoryRoot, "motion-logs");

        [MenuItem("Simph/Motion daemon/Start")]
        private static void StartForPlatform() => Start($"--logs \"{LogsFolder}\"");

        [MenuItem("Simph/Motion daemon/Start with simulated MBC")]
        private static void StartWithSimulatedMbc() => Start($"--fake-mbc --logs \"{LogsFolder}\"");

        [MenuItem("Simph/Motion daemon/Is it running?")]
        private static void Report() =>
            Debug.Log(DaemonInstance.IsRunning() ? "Motion daemon: running." : "Motion daemon: not running.");

        // Asks, does not kill: the daemon parks the platform first if it is up, as on
        // Ctrl+C in its window. Behind a dialog because the game in Play mode may be
        // using the platform at that moment.
        [MenuItem("Simph/Motion daemon/Stop")]
        private static void Stop()
        {
            if (!DaemonInstance.IsRunning())
            {
                Debug.Log("Motion daemon: not running.");
                return;
            }

            if (!EditorUtility.DisplayDialog("Stop the motion daemon?",
                    "If the platform is up, a movement under way finishes, the platform goes back to neutral " +
                    "and parks, and then the daemon exits.", "Stop", "Cancel"))
                return;

            if (DaemonInstance.RequestShutdown())
                Debug.Log("Motion daemon: asked to stop; it parks the platform first if it is up.");
            else
                Debug.LogWarning("Motion daemon: it runs but did not take the request (started as administrator, " +
                                 "or a build from before the request existed?). Press Ctrl+C in its window instead.");
        }

        private static void Start(string arguments)
        {
            if (DaemonInstance.IsRunning())
            {
                Debug.Log("Motion daemon: already running; not starting another.");
                return;
            }

            DaemonStart started;
            try
            {
                started = DaemonLauncher.Start(ExePath, arguments);
            }
            catch (FileNotFoundException)
            {
                Debug.LogError($"Motion daemon: no exe at {ExePath}. Build it first: dotnet build Simph.sln in the repository root.");
                return;
            }
            catch (Win32Exception failed)
            {
                Debug.LogError($"Motion daemon: Windows could not start {ExePath}: {failed.Message}");
                return;
            }

            if (started.LeftStartersJob)
                Debug.Log($"Motion daemon started: pid {started.ProcessId}, outside Unity's job; logs in {LogsFolder}.");
            else
                Debug.LogWarning($"Motion daemon started inside Unity's job (pid {started.ProcessId}): Windows did not let it " +
                                 "leave. If that job kills its processes on close, the daemon dies with Unity; the second " +
                                 "line of its events.log says whether it does.");
        }
    }
}
