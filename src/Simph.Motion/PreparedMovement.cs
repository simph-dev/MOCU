using System;

using Simph.Core.Geometry;
using Simph.Core.Motion;
using Simph.Core.Motion.Compensation;

namespace Simph.Motion
{
    /// <summary>A movement compensated and checked, waiting for its T0.</summary>
    public sealed class PreparedMovement
    {
        public PreparedMovement(int id, MotionPlan plan, CommandTable table, string warnings = "", PreparedMovement? stops = null)
        {
            Id = id;
            Plan = plan ?? throw new ArgumentNullException(nameof(plan));
            Table = table ?? throw new ArgumentNullException(nameof(table));
            Stops = stops;
            Warnings = warnings ?? string.Empty;
        }

        public int Id { get; }

        /// <summary>
        /// When this is a brake (<see cref="MovementBrake"/>): the movement under
        /// way that it stops, the same movement up to the brake point. Null otherwise.
        /// </summary>
        public PreparedMovement? Stops { get; }

        /// <summary>The movement as asked for; its T0 is not known yet.</summary>
        public MotionPlan Plan { get; }

        /// <summary>What is sent, frame by frame from T0.</summary>
        public CommandTable Table { get; }

        /// <summary>Where the platform is commanded to stay once the table has been sent.</summary>
        public Pose6 End => Table[Table.Count];

        /// <summary>The checks' warnings, separated by "; "; empty when there are none.</summary>
        public string Warnings { get; }
    }
}
