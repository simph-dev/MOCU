using System;

using Simph.Core.Time;

namespace Simph.Motion
{
    /// <summary>
    /// Whether the client is there, from its connection and its messages, which
    /// include a heartbeat every 100 ms. Knows nothing of the platform: what a lost
    /// client means for it is <see cref="MotionService"/>'s business.
    /// </summary>
    public sealed class ClientWatch
    {
        private readonly TimeSpan _heartbeatTimeout;
        private Timestamp _lastHeard;

        public ClientWatch(TimeSpan heartbeatTimeout)
        {
            _heartbeatTimeout = heartbeatTimeout;
        }

        /// <summary>A client is connected and has been heard within the timeout.</summary>
        public bool Present { get; private set; }

        /// <summary>Notes a message from the client; true when this makes it present again.</summary>
        public bool Heard(Timestamp now)
        {
            _lastHeard = now;
            if (Present) return false;

            Present = true;
            return true;
        }

        /// <summary>The connection closed; true when this loses a client that was present.</summary>
        public bool Closed()
        {
            if (!Present) return false;

            Present = false;
            return true;
        }

        /// <summary>True in the slot a present client has been silent for longer than the timeout.</summary>
        public bool WentSilent(Timestamp now)
        {
            if (!Present || now - _lastHeard <= _heartbeatTimeout) return false;

            Present = false;
            return true;
        }
    }
}
