using System;
using System.Collections.Generic;
using System.Reflection;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Simph.Core.Geometry;
using Simph.Core.Motion.Limits;
using Simph.Core.MotionProtocol;
using Simph.Core.Platform;
using Simph.Core.Time;

namespace Simph.MotionLink
{
    /// <summary>
    /// The messages between Unity and the motion daemon as JSON objects, one per
    /// line on the wire. Fields have names, with units in them, so a field added,
    /// dropped or moved on one side is an error or a default on the other, never a
    /// misreading; the same object goes into the daemon's events.log.
    ///
    /// Written field by field through JObject, with no reflection: what goes on the
    /// wire is what this file says. Newtonsoft.Json because Unity has it as a
    /// package and the .NET SDK as a NuGet package; Core stays free of it. Times
    /// are whole nanoseconds of the shared clock, read back exactly.
    /// </summary>
    public static class MessageJson
    {
        /// <summary>
        /// Raised whenever a message changes in a way the other side would misread.
        /// 1 was the binary codec of 2026-11-29; 2 is JSON with Hello (2026-12-01); 3
        /// (2026-12-07) says in MovementDone whether a movement was stopped and where it ended,
        /// carries the checks' warnings in Prepared, has the state NotParked, gives the
        /// status's loop counts as totals since the daemon began, says in the daemon's Hello
        /// whether it drives the simulated MBC, follows that Hello with Rig, and has Dropped.
        /// </summary>
        public const int Protocol = 3;

        public static string Encode(Message message) => ToJson(message).ToString(Formatting.None);

        /// <exception cref="FormatException">Not a message this protocol knows, with the reason.</exception>
        public static Message Decode(string line)
        {
            JObject json;

            try
            {
                json = JObject.Parse(line);
            }
            catch (JsonException bad)
            {
                throw new FormatException($"not a JSON object: {bad.Message}", bad);
            }

            return FromJson(json);
        }

        /// <summary>The version of the assembly that holds <paramref name="type"/>, for Hello.</summary>
        public static string BuildOf(Type type)
        {
            var assembly = type.Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            return informational?.InformationalVersion ?? assembly.GetName().Version?.ToString() ?? "unknown";
        }

        public static JObject ToJson(Message message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));

            var json = new JObject { ["type"] = message.Type.ToString() };

            switch (message)
            {
                case HelloMessage m:
                    json["protocol"] = m.Protocol;
                    json["program"] = m.Program;
                    json["build"] = m.Build;
                    json["machine"] = m.Machine;
                    json["simulated"] = m.Simulated;
                    break;

                case RigReport m:
                    json["name"] = m.Name;
                    json["neutral"] = Pose(m.Neutral);
                    json["envelope"] = Envelope(m.Envelope);
                    json["model"] = Model(m.Model);
                    json["calibrations"] = Calibrations(m.Calibrations);
                    json["runFolder"] = m.RunFolder;
                    json["originNs"] = m.Origin.Nanoseconds;
                    break;

                case EngageRequest _:
                case ParkRequest _:
                case StopRequest _:
                case Heartbeat _:
                    break;

                case PrepareRequest m:
                    json["movementId"] = m.MovementId;
                    json["from"] = Pose(m.From);
                    json["to"] = Pose(m.To);
                    json["durationSeconds"] = m.Duration.TotalSeconds;
                    json["profileSigmas"] = m.ProfileSigmas;
                    break;

                case StartRequest m:
                    json["movementId"] = m.MovementId;
                    json["t0Ns"] = m.T0.Nanoseconds;
                    break;

                case StatusReport m:
                    json["state"] = m.State.ToString();
                    json["machineStateCode"] = m.MachineStateCode;
                    json["pose"] = Pose(m.Pose);
                    json["reportedPose"] = m.ReportedPose.HasValue ? Pose(m.ReportedPose.Value) : JValue.CreateNull();
                    json["replyAgeMs"] = Number(m.ReplyAgeMilliseconds);
                    json["preparedMovementId"] = m.PreparedMovementId;
                    json["currentMovementId"] = m.CurrentMovementId;
                    json["detail"] = m.Detail;
                    json["atNs"] = m.At.Nanoseconds;
                    json["loop"] = new JObject
                    {
                        ["slotsSent"] = m.Loop.SlotsSent,
                        ["slotsDropped"] = m.Loop.SlotsDropped,
                        ["repliesReceived"] = m.Loop.RepliesReceived,
                        ["lateMaxUs"] = Number(m.Loop.LateMaxMicroseconds)
                    };
                    json["problem"] = m.Problem;
                    break;

                case PreparedReply m:
                    json["movementId"] = m.MovementId;
                    json["warnings"] = m.Warnings;
                    break;

                case StartedReply m:
                    json["movementId"] = m.MovementId;
                    json["t0Ns"] = m.T0.Nanoseconds;
                    break;

                case RefusedReply m:
                    json["request"] = m.Request.ToString();
                    json["movementId"] = m.MovementId;
                    json["reason"] = m.Reason;
                    break;

                case DroppedReply m:
                    json["movementId"] = m.MovementId;
                    json["reason"] = m.Reason;
                    break;

                case MovementDoneReport m:
                    json["movementId"] = m.MovementId;
                    json["completed"] = m.Completed;
                    json["stopped"] = m.Stopped;
                    json["endPose"] = Pose(m.EndPose);
                    json["platform10Ms"] = Number(m.Platform10Milliseconds);
                    json["platform50Ms"] = Number(m.Platform50Milliseconds);
                    json["platform90Ms"] = Number(m.Platform90Milliseconds);
                    json["bendMm"] = Number(m.BendMillimetres);
                    json["endErrorMm"] = Number(m.EndErrorMillimetres);
                    json["modelRmsMm"] = Number(m.ModelRmsMillimetres);
                    break;

                default:
                    throw new ArgumentException($"No JSON form for {message.GetType().Name}.", nameof(message));
            }

            return json;
        }

        /// <exception cref="FormatException">Not a message this protocol knows, with the reason.</exception>
        public static Message FromJson(JObject json)
        {
            var type = Enum<MessageType>(json, "type");

            switch (type)
            {
                case MessageType.Hello:
                    // Read leniently: a Hello of another protocol must still be read to
                    // say which protocol it is. "machine" came late in protocol 2,
                    // "simulated" in 3; absent, they read as empty and false.
                    return new HelloMessage(Int(json, "protocol"), Text(json, "program"), Text(json, "build"),
                        json["machine"] == null ? string.Empty : Text(json, "machine"),
                        json["simulated"] != null && Bool(json, "simulated"));

                case MessageType.Rig:
                    try
                    {
                        return new RigReport(Text(json, "name"), Pose(json, "neutral"), Envelope(Object(json, "envelope")),
                            Model(Object(json, "model")), Calibrations(json, "calibrations"), Text(json, "runFolder"),
                            new Timestamp(Long(json, "originNs")));
                    }
                    catch (ArgumentException bad)
                    {
                        // A limit or a model the Core types refuse: a zero speed limit, say.
                        throw new FormatException($"Rig: {bad.Message}", bad);
                    }

                case MessageType.Engage: return new EngageRequest();
                case MessageType.Park: return new ParkRequest();
                case MessageType.Stop: return new StopRequest();
                case MessageType.Heartbeat: return new Heartbeat();

                case MessageType.Prepare:
                    try
                    {
                        return new PrepareRequest(Int(json, "movementId"), Pose(json, "from"), Pose(json, "to"),
                            Seconds(json, "durationSeconds"), Double(json, "profileSigmas"));
                    }
                    catch (ArgumentOutOfRangeException bad)
                    {
                        throw new FormatException($"Prepare: {bad.Message}", bad);
                    }

                case MessageType.Start:
                    return new StartRequest(Int(json, "movementId"), new Timestamp(Long(json, "t0Ns")));

                case MessageType.Status:
                    var loop = Object(json, "loop");
                    return new StatusReport(Enum<ServiceState>(json, "state"), (byte)Int(json, "machineStateCode"),
                        Pose(json, "pose"), OptionalPose(json, "reportedPose"),
                        DoubleOr(json, "replyAgeMs", double.PositiveInfinity),
                        Int(json, "preparedMovementId"), Int(json, "currentMovementId"), Text(json, "detail"),
                        new Timestamp(Long(json, "atNs")),
                        new LoopCounts(Long(loop, "slotsSent"), Long(loop, "slotsDropped"), Long(loop, "repliesReceived"),
                            DoubleOr(loop, "lateMaxUs", double.NaN)),
                        Text(json, "problem"));

                case MessageType.Prepared:
                    return new PreparedReply(Int(json, "movementId"), Text(json, "warnings"));

                case MessageType.Started:
                    return new StartedReply(Int(json, "movementId"), new Timestamp(Long(json, "t0Ns")));

                case MessageType.Refused:
                    return new RefusedReply(Enum<MessageType>(json, "request"), Int(json, "movementId"), Text(json, "reason"));

                case MessageType.Dropped:
                    return new DroppedReply(Int(json, "movementId"), Text(json, "reason"));

                case MessageType.MovementDone:
                    return new MovementDoneReport(Int(json, "movementId"), Bool(json, "completed"),
                        Bool(json, "stopped"), Pose(json, "endPose"),
                        DoubleOr(json, "platform10Ms", double.NaN), DoubleOr(json, "platform50Ms", double.NaN),
                        DoubleOr(json, "platform90Ms", double.NaN), DoubleOr(json, "bendMm", double.NaN),
                        DoubleOr(json, "endErrorMm", double.NaN), DoubleOr(json, "modelRmsMm", double.NaN));

                default:
                    throw new FormatException($"no message of type {type}");
            }
        }


        // ------------------------------------------------------------- writing

        private static JObject Pose(Pose6 pose) => new JObject
        {
            ["surgeM"] = pose.Surge,
            ["swayM"] = pose.Sway,
            ["heaveM"] = pose.Heave,
            ["rollRad"] = pose.Roll,
            ["pitchRad"] = pose.Pitch,
            ["yawRad"] = pose.Yaw
        };

        /// <summary>JSON has no NaN or infinity: "not measured", "never" and "unchecked" go as null.</summary>
        private static JToken Number(double value) =>
            double.IsNaN(value) || double.IsInfinity(value) ? JValue.CreateNull() : new JValue(value);

        // Metres or radians, as the axis's name says, and per second, per second squared.
        private static JObject Envelope(MotionEnvelope envelope) => new JObject
        {
            ["surgeM"] = Limits(envelope[Axis.Surge]),
            ["swayM"] = Limits(envelope[Axis.Sway]),
            ["heaveM"] = Limits(envelope[Axis.Heave]),
            ["rollRad"] = Limits(envelope[Axis.Roll]),
            ["pitchRad"] = Limits(envelope[Axis.Pitch]),
            ["yawRad"] = Limits(envelope[Axis.Yaw]),
            ["legs"] = envelope.Legs == null
                ? (JToken)JValue.CreateNull()
                : new JObject
                {
                    ["shortestM"] = envelope.Legs.ShortestMetres,
                    ["longestM"] = envelope.Legs.LongestMetres,
                    ["geometry"] = Geometry(envelope.Legs.Geometry)
                },
            ["maxMovementSeconds"] = envelope.MaxDuration.HasValue
                ? (JToken)new JValue(envelope.MaxDuration.Value.TotalSeconds)
                : JValue.CreateNull()
        };

        private static JObject Limits(AxisLimits limits) => new JObject
        {
            ["min"] = Number(limits.MinPosition),
            ["max"] = Number(limits.MaxPosition),
            ["speedPerS"] = Number(limits.MaxSpeed),
            ["accelerationPerS2"] = Number(limits.MaxAcceleration)
        };

        private static JObject Model(PlatformModel model) => new JObject
        {
            ["filterAcceleration"] = new JObject
            {
                ["surgeMPerS2"] = model.FilterAcceleration.Surge,
                ["swayMPerS2"] = model.FilterAcceleration.Sway,
                ["heaveMPerS2"] = model.FilterAcceleration.Heave,
                ["rollRadPerS2"] = model.FilterAcceleration.Roll,
                ["pitchRadPerS2"] = model.FilterAcceleration.Pitch,
                ["yawRadPerS2"] = model.FilterAcceleration.Yaw
            },
            ["driveLagSeconds"] = model.DriveLag.TotalSeconds,
            ["driveDirectShare"] = model.DriveDirectShare,
            ["legGeometry"] = Geometry(model.LegGeometry),
            ["frameSeconds"] = model.Frame.TotalSeconds
        };

        private static JObject Geometry(HexapodGeometry geometry) => new JObject
        {
            ["baseRadialM"] = geometry.BaseRadialMetres,
            ["baseTransverseM"] = geometry.BaseTransverseMetres,
            ["platformRadialM"] = geometry.PlatformRadialMetres,
            ["platformTransverseM"] = geometry.PlatformTransverseMetres,
            ["settledJointSeparationM"] = geometry.SettledJointSeparationMetres
        };

        private static JArray Calibrations(IReadOnlyList<RigCalibration> calibrations)
        {
            var array = new JArray();
            foreach (var calibration in calibrations)
                array.Add(new JObject { ["kind"] = calibration.Kind, ["id"] = calibration.Id, ["sha256"] = calibration.ContentSha256 });
            return array;
        }


        // ------------------------------------------------------------- reading

        private static JToken Field(JObject json, string name)
        {
            var token = json[name];
            if (token == null) throw new FormatException($"{json["type"]} lacks \"{name}\"");
            return token;
        }

        private static T Read<T>(JObject json, string name, string kind)
        {
            var token = Field(json, name);

            try
            {
                return token.Value<T>();
            }
            catch (Exception bad) when (bad is FormatException || bad is InvalidCastException || bad is OverflowException)
            {
                throw new FormatException($"\"{name}\" is not {kind}: {token}", bad);
            }
        }

        private static int Int(JObject json, string name)
        {
            var token = Field(json, name);
            if (token.Type != JTokenType.Integer) throw new FormatException($"\"{name}\" is not a whole number: {token}");
            return Read<int>(json, name, "a whole number");
        }

        private static long Long(JObject json, string name)
        {
            var token = Field(json, name);
            if (token.Type != JTokenType.Integer) throw new FormatException($"\"{name}\" is not a whole number: {token}");
            return Read<long>(json, name, "a whole number");
        }

        private static double Double(JObject json, string name)
        {
            var token = Field(json, name);
            if (token.Type != JTokenType.Float && token.Type != JTokenType.Integer)
                throw new FormatException($"\"{name}\" is not a number: {token}");
            return Read<double>(json, name, "a number");
        }

        /// <summary>A number that may be null on the wire: not measured, or never.</summary>
        private static double DoubleOr(JObject json, string name, double whenNull) =>
            Field(json, name).Type == JTokenType.Null ? whenNull : Double(json, name);

        private static bool Bool(JObject json, string name)
        {
            var token = Field(json, name);
            if (token.Type != JTokenType.Boolean) throw new FormatException($"\"{name}\" is not true or false: {token}");
            return token.Value<bool>();
        }

        private static string Text(JObject json, string name)
        {
            var token = Field(json, name);
            if (token.Type != JTokenType.String) throw new FormatException($"\"{name}\" is not text: {token}");
            return token.Value<string>();
        }

        private static JObject Object(JObject json, string name)
        {
            if (!(Field(json, name) is JObject inner)) throw new FormatException($"\"{name}\" is not an object");
            return inner;
        }

        private static T Enum<T>(JObject json, string name) where T : struct
        {
            string text = Text(json, name);
            if (System.Enum.TryParse(text, false, out T value) && System.Enum.IsDefined(typeof(T), value)) return value;
            throw new FormatException($"\"{name}\" is not a known {typeof(T).Name}: {text}");
        }

        private static TimeSpan Seconds(JObject json, string name)
        {
            try
            {
                return Durations.FromSeconds(Double(json, name));
            }
            catch (ArgumentOutOfRangeException bad)
            {
                throw new FormatException($"\"{name}\" is not a duration: {bad.Message}", bad);
            }
        }

        private static MotionEnvelope Envelope(JObject json)
        {
            var legsToken = Field(json, "legs");
            LegLimits legs = null;
            if (legsToken.Type != JTokenType.Null)
            {
                var l = Object(json, "legs");
                legs = new LegLimits(Geometry(Object(l, "geometry")), Double(l, "shortestM"), Double(l, "longestM"));
            }

            var maxDuration = Field(json, "maxMovementSeconds").Type == JTokenType.Null
                ? (TimeSpan?)null
                : Seconds(json, "maxMovementSeconds");

            return new MotionEnvelope(
                roll: Limits(json, "rollRad"), pitch: Limits(json, "pitchRad"), yaw: Limits(json, "yawRad"),
                surge: Limits(json, "surgeM"), sway: Limits(json, "swayM"), heave: Limits(json, "heaveM"),
                legs: legs, maxDuration: maxDuration);
        }

        /// <summary>A null bound is one the lab has not set: unchecked, as the setup's own null.</summary>
        private static AxisLimits Limits(JObject json, string axis)
        {
            var limits = Object(json, axis);
            return new AxisLimits(
                DoubleOr(limits, "min", double.NegativeInfinity), DoubleOr(limits, "max", double.PositiveInfinity),
                DoubleOr(limits, "speedPerS", double.PositiveInfinity),
                DoubleOr(limits, "accelerationPerS2", double.PositiveInfinity));
        }

        private static PlatformModel Model(JObject json)
        {
            var a = Object(json, "filterAcceleration");
            var filterAcceleration = new Pose6(Double(a, "rollRadPerS2"), Double(a, "pitchRadPerS2"), Double(a, "yawRadPerS2"),
                Double(a, "surgeMPerS2"), Double(a, "swayMPerS2"), Double(a, "heaveMPerS2"));

            return new PlatformModel(filterAcceleration, Seconds(json, "driveLagSeconds"), Double(json, "driveDirectShare"),
                Geometry(Object(json, "legGeometry")), Seconds(json, "frameSeconds"));
        }

        private static HexapodGeometry Geometry(JObject json) => new HexapodGeometry(
            Double(json, "baseRadialM"), Double(json, "baseTransverseM"),
            Double(json, "platformRadialM"), Double(json, "platformTransverseM"),
            Double(json, "settledJointSeparationM"));

        private static IReadOnlyList<RigCalibration> Calibrations(JObject json, string name)
        {
            if (!(Field(json, name) is JArray array)) throw new FormatException($"\"{name}\" is not a list");

            var calibrations = new List<RigCalibration>();
            foreach (var item in array)
            {
                if (!(item is JObject c)) throw new FormatException($"an item of \"{name}\" is not an object: {item}");
                calibrations.Add(new RigCalibration(Text(c, "kind"), Text(c, "id"), Text(c, "sha256")));
            }

            return calibrations;
        }

        private static Pose6 Pose(JObject json, string name)
        {
            var pose = Object(json, name);
            return new Pose6(Double(pose, "rollRad"), Double(pose, "pitchRad"), Double(pose, "yawRad"),
                Double(pose, "surgeM"), Double(pose, "swayM"), Double(pose, "heaveM"));
        }

        private static Pose6? OptionalPose(JObject json, string name) =>
            Field(json, name).Type == JTokenType.Null ? (Pose6?)null : Pose(json, name);
    }
}
