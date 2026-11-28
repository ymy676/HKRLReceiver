using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HKRLReceiver.Core
{
    /// <summary>Base of every protocol message.  Only <c>Kind</c> is common to all.</summary>
    public abstract class ProtocolMessage
    {
        public string Kind;
        public int Version = Protocol.Version;
        public string InstanceId;

        /// <summary>
        /// Identifies the client process/session that issued the request.  Request ids are
        /// unique only within a session, so de-duplication uses the composite
        /// <c>(ClientSessionId, RequestId)</c>.  Echoed on an acknowledgement so the client
        /// can reject a result that belongs to another session.
        /// </summary>
        public string ClientSessionId;
    }

    /// <summary>
    /// Python -&gt; game: set the held button state to <see cref="Buttons"/>.  A set bit means
    /// "hold this button"; a clear bit means "release it".  The state persists until a later
    /// action replaces it or a <c>release</c> clears it.
    /// </summary>
    public sealed class ActionMessage : ProtocolMessage
    {
        public int RequestId;
        /// <summary>Raw length-8 binary vector.  <see cref="Buttons"/> is the authority.</summary>
        public int[] Action;
        public string[] Buttons = Array.Empty<string>();
        public string[] Inputs = Array.Empty<string>();
        public double ClientTs;

        public static ActionMessage FromJson(JObject o)
        {
            var m = new ActionMessage
            {
                Kind = Kinds.Action,
                InstanceId = MessageCodec.RequireString(o, "instance_id", "action"),
                ClientSessionId = MessageCodec.RequireString(o, "client_session_id", "action"),
                RequestId = MessageCodec.RequireInt(o, "request_id", "action", 1),
                Action = MessageCodec.RequireBinaryVector(o, "action", "action", Protocol.ActionDim),
                Buttons = MessageCodec.RequireStringList(o, "buttons", "action"),
                Inputs = MessageCodec.RequireStringList(o, "inputs", "action"),
                ClientTs = MessageCodec.OptionalFloat(o, "client_ts", "action") ?? 0.0,
            };
            // If the sender omitted the derived token list, recover it from the vector so a
            // minimal client that sends only `action` still works.
            if (m.Buttons.Length == 0 && m.Action != null)
                m.Buttons = HKRLReceiver.Core.Buttons.FromVector(m.Action);
            return m;
        }
    }

    /// <summary>Python -&gt; game: abandon a request and release its buttons.</summary>
    public sealed class CancelMessage : ProtocolMessage
    {
        public int RequestId;
        public string Reason = "";
        public double ClientTs;

        public static CancelMessage FromJson(JObject o)
        {
            return new CancelMessage
            {
                Kind = Kinds.Cancel,
                InstanceId = MessageCodec.RequireString(o, "instance_id", "cancel"),
                ClientSessionId = MessageCodec.RequireString(o, "client_session_id", "cancel"),
                RequestId = MessageCodec.RequireInt(o, "request_id", "cancel", 1),
                Reason = MessageCodec.RequireString(o, "reason", "cancel", true),
                ClientTs = MessageCodec.OptionalFloat(o, "client_ts", "cancel") ?? 0.0,
            };
        }
    }

    /// <summary>Python -&gt; game: release every held button.</summary>
    public sealed class ReleaseMessage : ProtocolMessage
    {
        public string Reason = "";
        public double ClientTs;

        public static ReleaseMessage FromJson(JObject o)
        {
            return new ReleaseMessage
            {
                Kind = Kinds.Release,
                InstanceId = MessageCodec.RequireString(o, "instance_id", "release"),
                ClientSessionId = MessageCodec.RequireString(o, "client_session_id", "release"),
                Reason = MessageCodec.RequireString(o, "reason", "release", true),
                ClientTs = MessageCodec.OptionalFloat(o, "client_ts", "release") ?? 0.0,
            };
        }
    }

    /// <summary>
    /// Python -&gt; game: end the current boss fight and start a named one.
    ///
    /// A reset is not an action: it changes the world rather than the buttons.  The
    /// receiver releases everything it holds, ends the fight in progress, walks the knight
    /// into <see cref="TargetScene"/> and acknowledges only once that fight is live,
    /// reporting its intermediate phases as <c>progress</c> acks.
    ///
    /// <see cref="TargetScene"/> is a Hollow Knight <b>scene name</b>
    /// (<c>GG_Radiance</c>), never a display name -- the game side resolves it against the
    /// statues it finds in <c>GG_Workshop</c>, so the vocabulary belongs to the game.
    /// <see cref="TargetLevel"/> is the Hall of Gods attunement tier (0, 1, 2) and becomes
    /// the fight's <c>BossLevel</c>.  <see cref="TimeoutMs"/> is this receiver's own budget
    /// for the whole sequence.
    /// </summary>
    public sealed class ResetMessage : ProtocolMessage
    {
        public int RequestId;
        public string TargetScene;
        public int TargetLevel;
        public int TimeoutMs = 20000;
        public double ClientTs;

        public static ResetMessage FromJson(JObject o)
        {
            int? level = MessageCodec.OptionalInt(o, "level", "reset");
            if (level.HasValue && level.Value < 0)
                throw new ProtocolException("reset.level must be >= 0, got " + level.Value);

            int? timeout = MessageCodec.OptionalInt(o, "timeout_ms", "reset");
            if (timeout.HasValue && timeout.Value <= 0)
                throw new ProtocolException("reset.timeout_ms must be > 0, got " + timeout.Value);

            return new ResetMessage
            {
                Kind = Kinds.Reset,
                InstanceId = MessageCodec.RequireString(o, "instance_id", "reset"),
                ClientSessionId = MessageCodec.RequireString(o, "client_session_id", "reset"),
                RequestId = MessageCodec.RequireInt(o, "request_id", "reset", 1),
                TargetScene = MessageCodec.RequireString(o, "scene", "reset"),
                TargetLevel = level ?? 0,
                TimeoutMs = timeout ?? 20000,
                ClientTs = MessageCodec.OptionalFloat(o, "client_ts", "reset") ?? 0.0,
            };
        }
    }

    /// <summary>Python -&gt; game: liveness check.</summary>
    public sealed class PingMessage : ProtocolMessage
    {
        public int RequestId;
        public double ClientTs;

        public static PingMessage FromJson(JObject o)
        {
            return new PingMessage
            {
                Kind = Kinds.Ping,
                InstanceId = MessageCodec.RequireString(o, "instance_id", "ping"),
                ClientSessionId = MessageCodec.RequireString(o, "client_session_id", "ping"),
                RequestId = MessageCodec.RequireInt(o, "request_id", "ping", 1),
                ClientTs = MessageCodec.OptionalFloat(o, "client_ts", "ping") ?? 0.0,
            };
        }
    }

    /// <summary>game -&gt; Python: the status of one request.</summary>
    public sealed class AckMessage : ProtocolMessage
    {
        public int RequestId;
        public string Status;
        public string Detail = "";
        public double ServerTs;
        public int? FrameId;

        public string ToJson()
        {
            var o = new JObject
            {
                ["kind"] = Kinds.Ack,
                ["version"] = Version,
                ["instance_id"] = InstanceId,
                ["client_session_id"] = ClientSessionId,
                ["request_id"] = RequestId,
                ["status"] = Status,
                ["detail"] = Detail ?? "",
                ["server_ts"] = ServerTs,
            };
            if (FrameId.HasValue) o["frame_id"] = FrameId.Value;
            return o.ToString(Formatting.None);
        }

        public static AckMessage FromJson(JObject o)
        {
            string status = MessageCodec.RequireString(o, "status", "ack");
            if (!MessageCodec.IsKnownStatus(status))
                throw new ProtocolException("ack.status '" + status + "' is not a known status");
            return new AckMessage
            {
                Kind = Kinds.Ack,
                InstanceId = MessageCodec.RequireString(o, "instance_id", "ack"),
                ClientSessionId = MessageCodec.RequireString(o, "client_session_id", "ack"),
                RequestId = MessageCodec.RequireInt(o, "request_id", "ack", 1),
                Status = status,
                Detail = MessageCodec.RequireString(o, "detail", "ack", true),
                ServerTs = MessageCodec.OptionalFloat(o, "server_ts", "ack") ?? 0.0,
                FrameId = MessageCodec.OptionalInt(o, "frame_id", "ack"),
            };
        }
    }

    /// <summary>game -&gt; Python: a request could not be handled.</summary>
    public sealed class ErrorMessage : ProtocolMessage
    {
        public string Code;
        public string Detail = "";
        public int? RequestId;
        public double ServerTs;

        public string ToJson()
        {
            var o = new JObject
            {
                ["kind"] = Kinds.Error,
                ["version"] = Version,
                ["instance_id"] = InstanceId,
                ["code"] = Code,
                ["detail"] = Detail ?? "",
                ["server_ts"] = ServerTs,
            };
            if (RequestId.HasValue) o["request_id"] = RequestId.Value;
            return o.ToString(Formatting.None);
        }
    }

    /// <summary>
    /// Encoding and validating protocol messages.  Validation mirrors
    /// <c>hk_rl_env/action/protocol.py</c> field for field; anything that fails raises
    /// <see cref="ProtocolException"/> and is never turned into a plausible value.
    /// </summary>
    public static class MessageCodec
    {
        private static readonly HashSet<string> KnownStatuses = new HashSet<string>(Statuses.All);

        public static bool IsKnownStatus(string status) => KnownStatuses.Contains(status);

        /// <summary>
        /// Parse and validate one protocol line.  Throws <see cref="ProtocolException"/> for
        /// anything malformed, of the wrong version, or of an unknown kind.
        /// </summary>
        public static ProtocolMessage Decode(string line)
        {
            if (line == null) throw new ProtocolException("message is null");
            string text = line.Trim();
            if (text.Length == 0) throw new ProtocolException("message is empty");

            JToken parsed;
            try
            {
                parsed = JToken.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new ProtocolException("message is not valid JSON: " + ex.Message);
            }

            JObject obj = AsObject(parsed, "message");
            string kind = RequireString(obj, "kind", "message");
            int version = RequireInt(obj, "version", "message");
            if (version != Protocol.Version)
            {
                throw new ProtocolException(
                    "message.version " + version + " is not supported (expected " + Protocol.Version + ")");
            }

            switch (kind)
            {
                case Kinds.Action: return ActionMessage.FromJson(obj);
                case Kinds.Cancel: return CancelMessage.FromJson(obj);
                case Kinds.Release: return ReleaseMessage.FromJson(obj);
                case Kinds.Reset: return ResetMessage.FromJson(obj);
                case Kinds.Ping: return PingMessage.FromJson(obj);
                case Kinds.Ack: return AckMessage.FromJson(obj);
                case Kinds.Error: return ErrorMessageFromJson(obj);
                default:
                    throw new ProtocolException("message.kind '" + kind + "' is not a known message kind");
            }
        }

        /// <summary>Best-effort instance id from a raw line, used to route an error reply
        /// when a message is otherwise rejected.  Never throws.</summary>
        public static string TryPeekInstanceId(string line)
        {
            try
            {
                var obj = JToken.Parse(line) as JObject;
                var token = obj?["instance_id"];
                return token != null && token.Type == JTokenType.String ? token.Value<string>() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- validation

        internal static JObject AsObject(JToken token, string where)
        {
            if (token == null || token.Type != JTokenType.Object)
                throw new ProtocolException(where + " must be a JSON object");
            return (JObject)token;
        }

        internal static string RequireString(JObject o, string key, string where, bool allowEmpty = false)
        {
            var token = o[key];
            if (token == null || token.Type != JTokenType.String)
                throw new ProtocolException(where + "." + key + " must be a string");
            string value = token.Value<string>();
            if (!allowEmpty && string.IsNullOrEmpty(value))
                throw new ProtocolException(where + "." + key + " must not be empty");
            return value;
        }

        internal static int RequireInt(JObject o, string key, string where, int? minimum = null)
        {
            var token = o[key];
            if (token == null || token.Type != JTokenType.Integer)
                throw new ProtocolException(where + "." + key + " must be an integer");
            long value = token.Value<long>();
            if (minimum.HasValue && value < minimum.Value)
                throw new ProtocolException(where + "." + key + " must be >= " + minimum.Value + ", got " + value);
            if (value < int.MinValue || value > int.MaxValue)
                throw new ProtocolException(where + "." + key + " is out of range");
            return (int)value;
        }

        internal static int? OptionalInt(JObject o, string key, string where)
        {
            var token = o[key];
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type != JTokenType.Integer)
                throw new ProtocolException(where + "." + key + " must be an integer when present");
            return (int)token.Value<long>();
        }

        internal static double? OptionalFloat(JObject o, string key, string where)
        {
            var token = o[key];
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type != JTokenType.Float && token.Type != JTokenType.Integer)
                throw new ProtocolException(where + "." + key + " must be a number");
            double value = token.Value<double>();
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new ProtocolException(where + "." + key + " must be finite");
            return value;
        }

        internal static string[] RequireStringList(JObject o, string key, string where)
        {
            var token = o[key];
            if (token == null || token.Type == JTokenType.Null) return Array.Empty<string>();
            if (token.Type != JTokenType.Array)
                throw new ProtocolException(where + "." + key + " must be a list of strings");
            var array = (JArray)token;
            var list = new string[array.Count];
            for (int i = 0; i < array.Count; i++)
            {
                if (array[i].Type != JTokenType.String)
                    throw new ProtocolException(where + "." + key + " entries must be strings");
                list[i] = array[i].Value<string>();
            }
            return list;
        }

        internal static int[] RequireBinaryVector(JObject o, string key, string where, int length)
        {
            var token = o[key];
            if (token == null || token.Type != JTokenType.Array)
                throw new ProtocolException(where + "." + key + " must be a list of 0/1");
            var array = (JArray)token;
            if (array.Count != length)
                throw new ProtocolException(
                    where + "." + key + " must have " + length + " entries, got " + array.Count);
            var vector = new int[length];
            for (int i = 0; i < length; i++)
            {
                var element = array[i];
                if (element.Type != JTokenType.Integer)
                    throw new ProtocolException(where + "." + key + "[" + i + "] must be 0 or 1");
                long bit = element.Value<long>();
                if (bit != 0 && bit != 1)
                    throw new ProtocolException(where + "." + key + "[" + i + "] must be 0 or 1");
                vector[i] = (int)bit;
            }
            return vector;
        }

        private static ErrorMessage ErrorMessageFromJson(JObject o)
        {
            return new ErrorMessage
            {
                Kind = Kinds.Error,
                InstanceId = RequireString(o, "instance_id", "error"),
                Code = RequireString(o, "code", "error"),
                Detail = RequireString(o, "detail", "error", true),
                RequestId = OptionalInt(o, "request_id", "error"),
                ServerTs = OptionalFloat(o, "server_ts", "error") ?? 0.0,
            };
        }
    }
}
