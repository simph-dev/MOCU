using System;

namespace Simph.Motion
{
    /// <summary>The times the service works to. The defaults are the lab's.</summary>
    public sealed class ServiceTimings
    {
        public ServiceTimings(
            TimeSpan? heartbeatTimeout = null, TimeSpan? lostClientHold = null,
            TimeSpan? engageLimit = null, TimeSpan? parkLimit = null,
            TimeSpan? minimumStartLead = null, TimeSpan? maximumStartLead = null,
            TimeSpan? staleReply = null, TimeSpan? noMachineAfter = null,
            TimeSpan? returnPrepareLimit = null)
        {
            ReturnPrepareLimit = returnPrepareLimit ?? TimeSpan.FromSeconds(1);
            HeartbeatTimeout = heartbeatTimeout ?? TimeSpan.FromMilliseconds(500);
            LostClientHold = lostClientHold ?? TimeSpan.FromSeconds(10);
            EngageLimit = engageLimit ?? TimeSpan.FromSeconds(30);
            ParkLimit = parkLimit ?? TimeSpan.FromSeconds(60);
            MinimumStartLead = minimumStartLead ?? TimeSpan.FromMilliseconds(20);
            MaximumStartLead = maximumStartLead ?? TimeSpan.FromSeconds(10);
            StaleReply = staleReply ?? TimeSpan.FromMilliseconds(100);
            NoMachineAfter = noMachineAfter ?? TimeSpan.FromSeconds(1);
        }

        /// <summary>Silence after which the client counts as lost (it sends every 100 ms).</summary>
        public TimeSpan HeartbeatTimeout { get; }

        /// <summary>
        /// How long the platform holds for a lost client to come back before it
        /// parks: long enough for Unity to restart a scene, short enough that a
        /// person is not left up in the air (the developer, 2026-11-29).
        /// </summary>
        public TimeSpan LostClientHold { get; }

        /// <summary>From Engage to ENGAGED; the machine takes 12.7 s.</summary>
        public TimeSpan EngageLimit { get; }

        /// <summary>From Disengage to READY. The MBC gives itself 40 s, so this must be longer.</summary>
        public TimeSpan ParkLimit { get; }

        /// <summary>
        /// How far ahead T0 must be when Start arrives: time for the reply to
        /// reach Unity before the movement begins.
        /// </summary>
        public TimeSpan MinimumStartLead { get; }

        public TimeSpan MaximumStartLead { get; }

        /// <summary>A reply older than this says nothing about the machine now; Engage and Start need a fresher one.</summary>
        public TimeSpan StaleReply { get; }

        /// <summary>Silence from the MBC after which the service reports NoMachine.</summary>
        public TimeSpan NoMachineAfter { get; }

        /// <summary>
        /// How long a park waits for its return to neutral to be prepared (tens of
        /// milliseconds as a rule) before it leaves the return to the MBC.
        /// </summary>
        public TimeSpan ReturnPrepareLimit { get; }
    }
}
