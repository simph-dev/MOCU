using System;

using Simph.Core.Platform;

namespace Simph.Core.Motion.Limits
{
    /// <summary>
    /// How short and how long each leg may be, joint to joint. The limits per
    /// axis hold with the other axes at neutral only; a pose that combines them,
    /// such as far forward and low, can still ask a leg for more stroke than it
    /// has. The MBC clamps a leg at its software length limit, which would bend
    /// the movement without saying so, so such a movement is refused before it
    /// is sent.
    /// </summary>
    public sealed class LegLimits
    {
        public LegLimits(HexapodGeometry geometry, double shortestMetres, double longestMetres)
        {
            Geometry = geometry ?? throw new ArgumentNullException(nameof(geometry));

            if (!(shortestMetres > 0 && longestMetres > shortestMetres))
                throw new ArgumentOutOfRangeException(nameof(longestMetres), longestMetres,
                    $"Needs 0 < shortest < longest; got {shortestMetres} and {longestMetres}.");

            ShortestMetres = shortestMetres;
            LongestMetres = longestMetres;
        }

        /// <summary>Works out each leg's length.</summary>
        public HexapodGeometry Geometry { get; }

        public double ShortestMetres { get; }
        public double LongestMetres { get; }
    }
}
