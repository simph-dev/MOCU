using System.Collections.Generic;

using Simph.Core.MotionProtocol;
using Simph.MotionLink;

using UnityEngine;

namespace Simph.App
{
    /// <summary>
    /// The composition root of Simph's side of the application (architecture D16): it
    /// owns what lives as long as the application, which so far is the link to the
    /// motion daemon. Put one in the first scene; it outlives scene loads, and a second
    /// one removes itself.
    ///
    /// Everything else reads the link from here once per frame: <see cref="Motion"/>
    /// for its state and to send requests, <see cref="MotionMessages"/> for what the
    /// daemon said during this frame. It runs before other scripts so that they see
    /// this frame's messages.
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(-1000)]
    public sealed class AppRoot : MonoBehaviour
    {
        [Tooltip("Drive the simulated MBC instead of the platform. A daemon that already runs and drives " +
                 "the other one is refused, and the bench panel says so.")]
        [SerializeField] private bool simulatedMbc = true;

        private readonly List<Message> _messages = new List<Message>();
        private string _lastProblem = string.Empty;

        public static AppRoot Instance { get; private set; }

        /// <summary>The link to the motion daemon; null before Awake and after the root is gone.</summary>
        public DaemonConnection Motion { get; private set; }

        /// <summary>What the daemon said during this frame, in order.</summary>
        public IReadOnlyList<Message> MotionMessages => _messages;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Debug.LogWarning("AppRoot: there is one already; this one removes itself.");
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);

            // Debug.Log may be called from the link's own thread; Unity allows it. A
            // daemon of the other machine is refused, rather than used with a warning
            // that has to be noticed (decision 7 of 2026-12-07).
            Motion = new DaemonConnection(MotionDaemonPaths.StartInfo(simulatedMbc), program: "Unity", log: Debug.Log,
                simulated: simulatedMbc);
        }

        private void Update()
        {
            _messages.Clear();
            Motion.Poll(_messages);

            // Said once when it appears: the daemon repeats it in every status.
            string problem = Motion.Status?.Problem ?? string.Empty;
            if (problem != _lastProblem)
            {
                if (problem.Length > 0) Debug.LogWarning($"Motion daemon: {problem}");
                _lastProblem = problem;
            }
        }

        private void OnDestroy()
        {
            if (Instance != this) return;

            Motion?.Dispose();
            Motion = null;
            Instance = null;

            // The daemon lives as long as the application. In the Editor that is the
            // Editor, whose menu stops it when it quits; leaving Play mode only closes
            // the link, and the daemon holds the platform 10 s, then parks.
            if (!Application.isEditor) DaemonInstance.RequestShutdown();
        }
    }
}
