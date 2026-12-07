using System;
using System.Linq;

using Simph.Core.Motion;
using Simph.Core.Motion.Compensation;
using Simph.Core.Motion.Limits;
using Simph.Core.MotionProtocol;
using Simph.Core.Platform;

namespace Simph.Motion
{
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
            // The plan first, on its own: a movement too long or out of bounds is
            // refused before the compensation, which costs time and memory in
            // proportion to its duration (Fable's M2, 2026-12-07).
            var planResult = _validator.Validate(plan);
            if (!planResult.Accepted)
            {
                reason = string.Join("; ", planResult.Rejections);
                return null;
            }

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
            return new PreparedMovement(id, plan, table, Warnings(result));
        }

        /// <summary>
        /// The validator explains why it warns: near a limit the MBC may not keep the
        /// shape asked for. Until 2026-12-07 these were dropped (Fable's S10).
        /// </summary>
        private static string Warnings(ValidationResult result) =>
            string.Join("; ", result.Issues.Where(issue => issue.Severity == IssueSeverity.Warning));
    }
}
