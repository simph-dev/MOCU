namespace Simph.Core.Motion.Limits
{
    /// <summary>
    /// What one degree of freedom is allowed to do. Metres and radians, matching
    /// Pose6. A bound of negative or positive infinity means "not established" -
    /// the validator then leaves that bound unchecked rather than inventing one,
    /// because a guessed safety limit is worse than an absent one: it either
    /// rejects legitimate movements or passes dangerous ones, and nothing tells
    /// you which.
    /// </summary>
    public readonly struct AxisLimits
    {
        public double MinPosition { get; }
        public double MaxPosition { get; }
        public double MaxSpeed { get; }
        public double MaxAcceleration { get; }

        /// <exception cref="System.ArgumentOutOfRangeException">
        /// A speed or acceleration that is not above zero, or a minimum not below the
        /// maximum. A sign slipped into the hand-edited rig setup used to switch the
        /// check off without a word: against a negative limit every value is within
        /// it (Fable's S12, 2026-12-07).
        /// </exception>
        public AxisLimits(double minPosition, double maxPosition, double maxSpeed, double maxAcceleration)
        {
            // Written as !(x > 0) so that NaN is refused too.
            if (!(maxSpeed > 0))
                throw new System.ArgumentOutOfRangeException(nameof(maxSpeed), maxSpeed, "The speed limit must be above zero.");
            if (!(maxAcceleration > 0))
                throw new System.ArgumentOutOfRangeException(nameof(maxAcceleration), maxAcceleration, "The acceleration limit must be above zero.");
            if (!(minPosition < maxPosition))
                throw new System.ArgumentOutOfRangeException(nameof(maxPosition), maxPosition,
                    $"The minimum position {minPosition} must be below the maximum.");

            MinPosition = minPosition;
            MaxPosition = maxPosition;
            MaxSpeed = maxSpeed;
            MaxAcceleration = maxAcceleration;
        }

        public bool PositionKnown =>
            !double.IsInfinity(MinPosition) && !double.IsInfinity(MaxPosition);
    }
}
