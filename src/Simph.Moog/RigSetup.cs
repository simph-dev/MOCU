using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;

using Simph.Core.Geometry;
using Simph.Core.Motion.Limits;
using Simph.Core.Platform;

namespace Simph.Moog
{
    /// <summary>
    /// The lab's platform as described by config/rig-setup.json and the
    /// calibration files it names: where the MBC is, how the machine responds to
    /// a command, and what the lab allows it to do. Read field by field, so that
    /// a mistake in a file names the field.
    ///
    /// <para>The setup holds what is configured (copied from the MBC's files)
    /// and what is decided; the calibrations hold what was measured. A
    /// calibration records the MBC configuration it was measured with, and is
    /// refused when the setup's differs: a drive lag fitted through one ACC_LIM
    /// or one geometry does not describe the machine with another.</para>
    /// </summary>
    public sealed class RigSetup
    {
        private const double Degrees = Math.PI / 180.0;

        /// <summary>The calibration format this reader knows.</summary>
        private const int CalibrationSchemaVersion = 1;

        /// <summary>When the setup does not say: the developer's choice of 2026-12-05.</summary>
        public const double DefaultStopLogsBelowFreeGigabytes = 5.0;

        /// <summary>
        /// One command to the MBC per millisecond, its 1 kHz. The one place this is
        /// written for the daemon: the model, the command tables, the service's
        /// indexing of them and the loop all take it from <see cref="PlatformModel.Frame"/>.
        /// </summary>
        public static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(1);

        private RigSetup(string name, IPEndPoint host, IPEndPoint mbc, Pose6 neutral,
            PlatformModel model, MotionEnvelope envelope, IReadOnlyList<CalibrationFile> calibrations,
            double stopLogsBelowFreeGigabytes)
        {
            Name = name;
            Host = host;
            Mbc = mbc;
            Neutral = neutral;
            Model = model;
            Envelope = envelope;
            Calibrations = calibrations;
            StopLogsBelowFreeGigabytes = stopLogsBelowFreeGigabytes;
        }

        public string Name { get; }
        public IPEndPoint Host { get; }
        public IPEndPoint Mbc { get; }
        public Pose6 Neutral { get; }
        public PlatformModel Model { get; }
        public MotionEnvelope Envelope { get; }

        /// <summary>The calibration files read, in the order the setup names them.</summary>
        public IReadOnlyList<CalibrationFile> Calibrations { get; }

        /// <summary>
        /// The daemon stops writing its telemetry once the log drive has this much
        /// free space or less ("logs.stopBelowFreeGigabytes"; 5 when not given).
        /// </summary>
        public double StopLogsBelowFreeGigabytes { get; }

        /// <summary>
        /// Next to the executable; the build copies config/rig-setup.json there,
        /// and config/calibrations/ beside it.
        /// </summary>
        public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "rig-setup.json");

        /// <summary>"IP" or "IP:PORT", as the setup and the command lines write an address.</summary>
        public static IPEndPoint ParseEndPoint(string value, int defaultPort)
        {
            int colon = value.LastIndexOf(':');

            if (colon < 0)
                return new IPEndPoint(IPAddress.Parse(value), defaultPort);

            return new IPEndPoint(
                IPAddress.Parse(value.Substring(0, colon)),
                int.Parse(value.Substring(colon + 1), System.Globalization.CultureInfo.InvariantCulture));
        }

        public static RigSetup Load(string path)
        {
            string fullPath = Path.GetFullPath(path);
            return Parse(File.ReadAllText(fullPath), Path.GetDirectoryName(fullPath)!);
        }

        /// <param name="json">The setup's text.</param>
        /// <param name="directory">Where the calibration paths in it start from.</param>
        public static RigSetup Parse(string json, string directory)
        {
            // The setup is edited by hand and explained in comments; the
            // calibrations are plain JSON (see ReadCalibration).
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using var document = JsonDocument.Parse(json, options);
            var root = document.RootElement;

            string name = Text(root, "name");

            var configuration = Field(root, "mbcConfiguration");
            var filterAccelerationElement = Field(configuration, "filterAcceleration");
            var geometryElement = Field(configuration, "geometry");
            var filterAcceleration = ReadPose(filterAccelerationElement);
            var geometry = ReadGeometry(geometryElement);

            var calibrations = Field(root, "calibrations");
            var used = new List<CalibrationFile>();

            var (driveLagMilliseconds, driveDirectShare) = ReadCalibration(calibrations, "drive", directory, name, used, calibration =>
            {
                var measuredWith = Field(calibration, "measuredWith");
                RequireSame(Field(measuredWith, "filterAcceleration"), filterAccelerationElement, "filterAcceleration");
                RequireSame(Field(measuredWith, "geometry"), geometryElement, "geometry");

                var parameters = Field(calibration, "parameters");
                return (Number(parameters, "driveLagMilliseconds"), Number(parameters, "driveDirectShare"));
            });

            double? retractedJointLength = null;
            if (calibrations.TryGetProperty("legs", out _))
            {
                retractedJointLength = ReadCalibration(calibrations, "legs", directory, name, used, calibration =>
                {
                    RequireSame(Field(Field(calibration, "measuredWith"), "geometry"), geometryElement, "geometry");
                    return Number(Field(calibration, "parameters"), "retractedJointLengthMetres");
                });
            }

            var limits = Field(root, "safetyLimits");

            // Optional: a setup without it leaves the legs unchecked.
            LegLimits? legs = null;
            if (limits.TryGetProperty("legs", out var l))
            {
                if (retractedJointLength == null)
                    throw new FormatException("\"safetyLimits.legs\" needs a \"legs\" calibration: stroke is counted from the retracted leg length it measures.");

                double retracted = retractedJointLength.Value;
                legs = new LegLimits(geometry, retracted + Number(l, "minStroke"), retracted + Number(l, "maxStroke"));
            }

            var model = new PlatformModel(filterAcceleration, TimeSpan.FromMilliseconds(driveLagMilliseconds),
                driveDirectShare, geometry, Frame);

            // Optional, like the section it is in.
            double stopLogsBelow = DefaultStopLogsBelowFreeGigabytes;
            if (root.TryGetProperty("logs", out var logs) && logs.TryGetProperty("stopBelowFreeGigabytes", out _))
                stopLogsBelow = Number(logs, "stopBelowFreeGigabytes");

            return new RigSetup(
                name,
                ParseEndPoint(Text(root, "host"), 16386),
                ParseEndPoint(Text(root, "mbc"), 16384),
                ReadPose(Field(root, "neutral")),
                model,
                new MotionEnvelope(
                    roll: Rotation(limits, "roll"),
                    pitch: Rotation(limits, "pitch"),
                    yaw: Rotation(limits, "yaw"),
                    surge: Translation(limits, "surge"),
                    sway: Translation(limits, "sway"),
                    heave: Translation(limits, "heave"),
                    legs: legs,
                    maxDuration: MaxMovement(limits)),
                used,
                stopLogsBelow);
        }


        // ----------------------------------------------------------- calibrations

        /// <summary>
        /// Reads the calibration the setup names for this kind, checks that it is
        /// one (the format this reader knows, its kind, its id the same as its
        /// file name, the same machine), takes what this kind needs from it with
        /// <paramref name="read"/>, and adds it to <paramref name="used"/>. Any
        /// mistake in it is reported with the calibration's name. Parsed as plain
        /// JSON, without the setup's comments, so that Python's json module reads
        /// it too.
        /// </summary>
        private static T ReadCalibration<T>(JsonElement calibrations, string kind, string directory,
            string machine, List<CalibrationFile> used, Func<JsonElement, T> read)
        {
            string relative = Text(calibrations, kind);
            string path = Path.GetFullPath(Path.Combine(directory, relative));
            string fileId = Path.GetFileNameWithoutExtension(path);

            try
            {
                string text = File.ReadAllText(path);
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;

                double version = Number(root, "schemaVersion");
                if (version != CalibrationSchemaVersion)
                    throw new FormatException($"\"schemaVersion\" is {version}; this reader knows {CalibrationSchemaVersion}.");

                string id = Text(root, "id");
                if (id != fileId)
                    throw new FormatException($"\"id\" is \"{id}\", not the file's name: a calibration is named after its id.");

                string fileKind = Text(root, "kind");
                if (fileKind != kind)
                    throw new FormatException($"\"kind\" is \"{fileKind}\", but the setup names it as its \"{kind}\" calibration.");

                string fileMachine = Text(root, "machine");
                if (fileMachine != machine)
                    throw new FormatException($"\"machine\" is \"{fileMachine}\", the setup describes \"{machine}\".");

                T result = read(root);
                used.Add(new CalibrationFile(kind, id, path, CalibrationFile.Fingerprint(text)));
                return result;
            }
            catch (Exception exception) when (exception is IOException || exception is JsonException || exception is FormatException)
            {
                throw new FormatException($"calibration {relative}: {exception.Message}", exception);
            }
        }

        /// <summary>
        /// The calibration was measured with the configuration the setup has:
        /// the same names in both blocks, with the same values.
        /// </summary>
        private static void RequireSame(JsonElement measuredWith, JsonElement setup, string what)
        {
            const string remedy = "It does not describe this configuration: measure again, or restore the configuration.";

            foreach (var property in setup.EnumerateObject())
            {
                double inSetup = Number(setup, property.Name);

                if (!measuredWith.TryGetProperty(property.Name, out _))
                    throw new FormatException($"it does not say which {what}.{property.Name} it was measured with.");

                double inCalibration = Number(measuredWith, property.Name);

                // Exact: both are the same figure copied from the MBC's files.
                if (inCalibration != inSetup)
                    throw new FormatException(
                        $"it was measured with {what}.{property.Name} {inCalibration}, the setup has {inSetup}. {remedy}");
            }

            foreach (var property in measuredWith.EnumerateObject())
            {
                if (!setup.TryGetProperty(property.Name, out _))
                    throw new FormatException(
                        $"it was measured with {what}.{property.Name}, which the setup does not have. {remedy}");
            }
        }

        // ---------------------------------------------------------------- fields

        private static HexapodGeometry ReadGeometry(JsonElement g) => new HexapodGeometry(
            Number(g, "baseRadial"), Number(g, "baseTransverse"),
            Number(g, "platformRadial"), Number(g, "platformTransverse"),
            Number(g, "settledJointSeparation"));

        private static Pose6 ReadPose(JsonElement p) => new Pose6(
            roll: Number(p, "roll"), pitch: Number(p, "pitch"), yaw: Number(p, "yaw"),
            surge: Number(p, "surge"), sway: Number(p, "sway"), heave: Number(p, "heave"));

        /// <summary>A null bound means not established, and is left unchecked.</summary>
        private static AxisLimits Translation(JsonElement limits, string axis)
        {
            var a = Field(limits, axis);
            return Checked(axis, () => new AxisLimits(
                Bound(a, "min", double.NegativeInfinity), Bound(a, "max", double.PositiveInfinity),
                Number(a, "speed"), Number(a, "acceleration")));
        }

        private static AxisLimits Rotation(JsonElement limits, string axis)
        {
            var a = Field(limits, axis);
            return Checked(axis, () => new AxisLimits(
                Bound(a, "minDegrees", double.NegativeInfinity) * Degrees, Bound(a, "maxDegrees", double.PositiveInfinity) * Degrees,
                Number(a, "speedDegrees") * Degrees, Number(a, "acceleration")));
        }

        /// <summary>A limit that makes no sense (a negative speed, min above max) refused with its axis named.</summary>
        private static AxisLimits Checked(string axis, Func<AxisLimits> read)
        {
            try
            {
                return read();
            }
            catch (ArgumentOutOfRangeException wrong)
            {
                throw new FormatException($"\"safetyLimits.{axis}\": {wrong.Message}", wrong);
            }
        }

        /// <summary>"maxMovementSeconds": required, since a movement with no ceiling cannot be stopped in time.</summary>
        private static TimeSpan MaxMovement(JsonElement limits)
        {
            double seconds = Number(limits, "maxMovementSeconds");
            if (!(seconds > 0))
                throw new FormatException($"\"safetyLimits.maxMovementSeconds\" must be above zero, not {seconds}.");

            return TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));
        }

        private static JsonElement Field(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var value)
                ? value
                : throw new FormatException($"\"{name}\" is missing.");

        private static double Number(JsonElement parent, string name)
        {
            var value = Field(parent, name);
            return value.ValueKind == JsonValueKind.Number
                ? value.GetDouble()
                : throw new FormatException($"\"{name}\" must be a number.");
        }

        private static double Bound(JsonElement parent, string name, double open)
        {
            var value = Field(parent, name);
            return value.ValueKind == JsonValueKind.Null ? open : Number(parent, name);
        }

        private static string Text(JsonElement parent, string name)
        {
            var value = Field(parent, name);
            return value.ValueKind == JsonValueKind.String
                ? value.GetString()!
                : throw new FormatException($"\"{name}\" must be text.");
        }
    }
}
