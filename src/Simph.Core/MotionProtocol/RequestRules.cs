using System.Collections.Generic;

namespace Simph.Core.MotionProtocol
{
    /// <summary>
    /// Which requests the motion daemon takes in each of its states: the one place
    /// this is written down. The daemon refuses by it before it looks at anything
    /// else, and the control panel greys out its buttons by it.
    ///
    /// A request this table takes can still be refused for a reason of its own:
    /// Start for a movement that is not prepared or a T0 too close, Engage when the
    /// MBC's last word is not a fresh READY, Park when there is nothing up to park.
    /// Heartbeats are always taken.
    /// </summary>
    public static class RequestRules
    {
        private static readonly Dictionary<ServiceState, HashSet<MessageType>> Taken = new Dictionary<ServiceState, HashSet<MessageType>>
        {
            // The MBC is silent: nothing that starts motion. Stop and Park only make
            // things calmer, and a park asked for now is carried out when it answers.
            [ServiceState.NoMachine] = new HashSet<MessageType> { MessageType.Stop, MessageType.Park },

            // Prepare too: the first movement can be checked while the platform rises.
            [ServiceState.Ready] = new HashSet<MessageType> { MessageType.Engage, MessageType.Prepare },

            // Stop while rising brings the platform down, as Park does.
            [ServiceState.Engaging] = new HashSet<MessageType> { MessageType.Prepare, MessageType.Stop, MessageType.Park },

            [ServiceState.Holding] = new HashSet<MessageType> { MessageType.Prepare, MessageType.Start, MessageType.Stop, MessageType.Park },

            // Stop and Park brake the movement under way, or let it finish if that is
            // sooner; one whose T0 has not come is cancelled.
            [ServiceState.Moving] = new HashSet<MessageType> { MessageType.Prepare, MessageType.Stop, MessageType.Park },

            // A park is not stopped half way, and the MBC's own park after a fault
            // is not interfered with. A park that did not end is still a park: the
            // daemon goes on asking for it, and nothing else is taken until the MBC
            // is Ready.
            [ServiceState.Parking] = new HashSet<MessageType>(),
            [ServiceState.Fault] = new HashSet<MessageType>(),
            [ServiceState.NotParked] = new HashSet<MessageType>()
        };

        public static bool Accepts(ServiceState state, MessageType request)
        {
            if (request == MessageType.Heartbeat) return true;
            return Taken.TryGetValue(state, out var taken) && taken.Contains(request);
        }

        /// <summary>The words of the refusal for a request this state does not take.</summary>
        public static string Refusal(ServiceState state, MessageType request)
        {
            if (state == ServiceState.Parking && request == MessageType.Park) return "already parking";

            switch (state)
            {
                case ServiceState.NoMachine: return $"{request} is not taken while the MBC is silent";
                case ServiceState.Parking: return $"{request} is not taken while parking";
                case ServiceState.Fault: return $"{request} is not taken while the MBC is in a fault; wait for Ready";
                case ServiceState.NotParked: return $"{request} is not taken: the platform did not park; check the MBC";
                default: return $"{request} is not taken while {state}";
            }
        }
    }
}
