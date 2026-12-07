using System;

using Simph.Core.Geometry;
using Simph.Core.Motion.Limits;

using Simph.Moog.Protocol;

namespace Simph.Motion
{
    /// <summary>
    /// The last check before a pose goes to the MBC: while the MBC is engaged, the
    /// command may not step further in one frame than any checked movement may
    /// (two frames of the axis's top speed, the step <see cref="MotionValidator"/>
    /// allows a command table). Today no path in <see cref="MotionService"/> makes
    /// such a step; this is there for the day a change to it does (architecture
    /// decision D9, Fable's S2, the developer's decision 6 of 2026-12-07).
    ///
    /// On a step too large it sends the last pose it let through instead, and
    /// keeps sending that pose until the MBC reports READY: nothing the
    /// service sends is trusted after that. The host then has the service
    /// disengage, and the MBC parks from where the platform is. Commands pass
    /// unchanged.
    ///
    /// It checks only once a pose has gone out while the MBC was known to be
    /// engaged. Before that the service may have to hold a platform it found up
    /// wherever the MBC reports it, a step from the neutral it sent before it
    /// knew; that first step is the service's to get right.
    /// </summary>
    public sealed class StepGuard
    {
        private readonly Pose6 _allowedStep;

        private Pose6 _lastSent;
        private bool _armed;
        private bool _holding;

        public StepGuard(Pose6 allowedStep)
        {
            foreach (var axis in Axes.All)
            {
                if (!(allowedStep[axis] > 0))
                    throw new ArgumentOutOfRangeException(nameof(allowedStep), allowedStep, $"the step allowed on {axis} must be above zero");
            }

            _allowedStep = allowedStep;
        }

        /// <summary>The step a command table may take in one frame: two frames of each axis's top speed.</summary>
        public static Pose6 AllowedStep(MotionEnvelope envelope, TimeSpan frame)
        {
            var step = Pose6.Zero;
            foreach (var axis in Axes.All)
                step = step.With(axis, 2.0 * envelope[axis].MaxSpeed * frame.TotalSeconds);
            return step;
        }

        /// <summary>True from a step too large until the MBC reports READY.</summary>
        public bool Holding => _holding;

        /// <param name="step">What the service would send.</param>
        /// <param name="machine">The state in the MBC's latest reply, however old; null before the first.</param>
        /// <param name="tripped">On the slot a step too large is caught, what it was; null otherwise.</param>
        /// <returns>What to send.</returns>
        public SendStep Pass(SendStep step, MachineState? machine, out string? tripped)
        {
            tripped = null;

            if (_holding)
            {
                // Held until the platform is down, not just until the MBC says it
                // has left ENGAGED: its reply is a frame behind its state.
                if (machine != MachineState.Ready) return new SendStep(step.Command, _lastSent);
                _holding = false;
            }

            if (machine != MachineState.Engaged)
            {
                // Rising, parking or parked: the MBC moves the platform itself, and
                // what is checked from here on starts again at the next ENGAGED.
                _armed = false;
                _lastSent = step.Pose;
                return step;
            }

            if (_armed && TooLarge(step.Pose - _lastSent, out string what))
            {
                _holding = true;
                tripped = $"the service's command stepped {what} in one frame while the MBC was engaged; " +
                          $"held at {_lastSent} instead, and the platform is parked from there";
                return new SendStep(step.Command, _lastSent);
            }

            _armed = true;
            _lastSent = step.Pose;
            return step;
        }

        private bool TooLarge(Pose6 step, out string what)
        {
            foreach (var axis in Axes.All)
            {
                double size = Math.Abs(step[axis]);

                // NaN fails every comparison, so it is asked for on its own.
                if (double.IsNaN(size) || size > _allowedStep[axis])
                {
                    what = $"{size:G4} {Axes.Unit(axis)} on {axis} (at most {_allowedStep[axis]:G4})";
                    return true;
                }
            }

            what = string.Empty;
            return false;
        }
    }
}
