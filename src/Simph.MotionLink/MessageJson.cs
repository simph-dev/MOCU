using System;
using System.Reflection;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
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
        /// 1 was the binary codec of 2026-11-29; 2 is JSON with Hello (2026-12-01).
        /// </summary>
        public const int Protocol = 2;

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

                case MovementDoneReport m:
                    json["movementId"] = m.MovementId;
                    json["completed"] = m.Completed;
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
                    // "machine" came after the first builds of protocol 2: absent reads as empty.
                    return new HelloMessage(Int(json, "protocol"), Text(json, "program"), Text(json, "build"),
                        json["machine"] == null ? string.Empty : Text(json, "machine"));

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
                        new LoopCounts(Int(loop, "slotsSent"), Int(loop, "slotsDropped"), Int(loop, "repliesReceived"),
                            DoubleOr(loop, "lateMaxUs", double.NaN)),
                        Text(json, "problem"));

                case MessageType.Prepared:
                    return new PreparedReply(Int(json, "movementId"));

                case MessageType.Started:
                    return new StartedReply(Int(json, "movementId"), new Timestamp(Long(json, "t0Ns")));

                case MessageType.Refused:
                    return new RefusedReply(Enum<MessageType>(json, "request"), Int(json, "movementId"), Text(json, "reason"));

                case MessageType.MovementDone:
                    return new MovementDoneReport(Int(json, "movementId"), Bool(json, "completed"),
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

        /// <summary>JSON has no NaN or infinity: "not measured" and "never" go as null.</summary>
        private static JToken Number(double value) =>
            double.IsNaN(value) || double.IsInfinity(value) ? JValue.CreateNull() : new JValue(value);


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

        /// <summary>Exact to the tick: TimeSpan.FromSeconds rounds to milliseconds on Unity's .NET Framework profile.</summary>
        private static TimeSpan Seconds(JObject json, string name) =>
            TimeSpan.FromTicks((long)Math.Round(Double(json, name) * TimeSpan.TicksPerSecond));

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
