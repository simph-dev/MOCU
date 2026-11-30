using System;

using Simph.Core.Geometry;
using Simph.Core.Motion;
using Simph.Core.Motion.Compensation;
using Simph.Core.Motion.Limits;
using Simph.Core.MotionProtocol;
using Simph.Core.Platform;

namespace Simph.Motion
{
    /// <summary>A movement compensated and checked, waiting for its T0.</summary>
    public sealed class PreparedMovement
    {
        public PreparedMovement(int id, MotionPlan plan, CommandTable table)
        {
            Id = id;
            Plan = plan ?? throw new ArgumentNullException(nameof(plan));
            Table = table ?? throw new ArgumentNullException(nameof(table));
        }

        public int Id { get; }

        /// <summary>The movement as asked for; its T0 is not known yet.</summary>
        public MotionPlan Plan { get; }

        /// <summary>What is sent, frame by frame from T0.</summary>
        public CommandTable Table { get; }

        /// <summary>Where the platform is commanded to stay once the table has been sent.</summary>
        public Pose6 End => Table[Table.Count];
    }


    /// <summary>
    /// Builds the command table for a movement and checks every frame of it
    /// against the lab's limits. Takes tens of milliseconds for a long movement,
    /// so it runs on the connection's thread, never in the 1 kHz loop.
    /// </summary>
    public sealed class MovementPreparer
    {
        private readonly PlatformModel _model;
        private readonly MotionValidator _validator;

        public MovementPreparer(PlatformModel model, MotionEnvelope envelope)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
            _validator = new MotionValidator(envelope ?? throw new ArgumentNullException(nameof(envelope)));
        }

        /// <returns>The prepared movement, or null with <paramref name="reason"/> saying why not.</returns>
        public PreparedMovement? Prepare(PrepareRequest request, out string reason)
        {
            MotionPlan plan;

            try
            {
                plan = request.ToPlan();
            }
            catch (ArgumentException invalid)
            {
                // A duration of zero or a profile width out of range.
                reason = invalid.Message;
                return null;
            }

            return Prepare(request.MovementId, plan, out reason);
        }

        /// <summary>
        /// Prepares a plan the daemon made itself (the return to neutral before a
        /// park), through the same compensation and the same checks as the client's.
        /// </summary>
        public PreparedMovement? Prepare(int id, MotionPlan plan, out string reason)
        {
            CommandTable table;

            try
            {
                table = new CompensatedMotion(plan, _model).Table();
            }
            catch (Exception invalid) when (invalid is ArgumentException || invalid is ArithmeticException)
            {
                // Legs that no pose fits (HexapodGeometry's Newton does not
                // converge): refused, not crashed on.
                reason = invalid.Message;
                return null;
            }

            var result = _validator.Validate(table);

            if (!result.Accepted)
            {
                reason = string.Join("; ", result.Rejections);
                return null;
            }

            reason = string.Empty;
            return new PreparedMovement(id, plan, table);
        }
    }
}
