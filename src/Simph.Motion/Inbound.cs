using Simph.Core.MotionProtocol;

namespace Simph.Motion
{
    /// <summary>Something from another thread for the loop to act on: the client, the return and brake preparers, a shutdown.</summary>
    public sealed class Inbound
    {
        public enum Kind { Connected, Disconnected, Request, Offer, Return, ReturnRefused, Brake, BrakeRefused, Shutdown }

        private Inbound(Kind what, Message? request = null, PreparedMovement? movement = null, string? reason = null)
        {
            What = what;
            Request = request;
            Movement = movement;
            Reason = reason;
        }

        public Kind What { get; }
        public Message? Request { get; }
        public PreparedMovement? Movement { get; }
        public string? Reason { get; }

        public static Inbound Connected() => new Inbound(Kind.Connected);
        public static Inbound Disconnected() => new Inbound(Kind.Disconnected);
        public static Inbound For(Message request) => new Inbound(Kind.Request, request: request);
        public static Inbound For(PreparedMovement movement) => new Inbound(Kind.Offer, movement: movement);
        public static Inbound ForReturn(PreparedMovement movement) => new Inbound(Kind.Return, movement: movement);
        public static Inbound ReturnNotPrepared(string reason) => new Inbound(Kind.ReturnRefused, reason: reason);
        public static Inbound ForBrake(PreparedMovement brake) => new Inbound(Kind.Brake, movement: brake);

        /// <param name="movement">The movement under way that was to be braked.</param>
        public static Inbound BrakeNotPrepared(PreparedMovement movement, string reason) =>
            new Inbound(Kind.BrakeRefused, movement: movement, reason: reason);

        public static Inbound Shutdown() => new Inbound(Kind.Shutdown);
    }
}
