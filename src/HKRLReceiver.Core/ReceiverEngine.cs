using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace HKRLReceiver.Core
{
    internal enum RequestStage
    {
        Pending,
        Applied,
        Rejected,
        Cancelled,
    }

    internal sealed class TrackedRequest
    {
        public int RequestId;
        public RequestStage Stage;
        public string LastStatus;
    }

    /// <summary>
    /// The identity of one request: a request id is unique only within the client session
    /// that issued it.  Two Python processes both start at request id 1, so the session id
    /// is what keeps the second process's request from being mistaken for a retransmission
    /// of the first process's.
    /// </summary>
    internal readonly struct RequestKey : IEquatable<RequestKey>
    {
        public readonly string SessionId;
        public readonly int RequestId;

        public RequestKey(string sessionId, int requestId)
        {
            SessionId = sessionId ?? string.Empty;
            RequestId = requestId;
        }

        public bool Equals(RequestKey other) =>
            RequestId == other.RequestId &&
            string.Equals(SessionId, other.SessionId, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is RequestKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = StringComparer.Ordinal.GetHashCode(SessionId);
                return (hash * 397) ^ RequestId;
            }
        }
    }

    /// <summary>
    /// The receiver's logic, with no socket and no game attached.
    ///
    /// The button model is <b>level-based</b>: an action carries the complete set of buttons
    /// that should be down, and that state is held until the next action replaces it or a
    /// <c>release</c> clears it.  A set bit means "hold this button"; a clear bit means
    /// "release it".  There is no duration -- releasing a button is just omitting it from a
    /// later action's vector.
    ///
    /// It is split across two threads on purpose:
    ///
    /// * <see cref="OnInbound"/> runs on the <b>socket thread</b>.  It validates instance
    ///   ownership, de-duplicates request ids, emits the <c>received</c> acknowledgement and
    ///   queues the command.  It never touches the game.
    /// * <see cref="PumpMainThread"/> runs on the <b>Unity main thread</b> (the plugin calls
    ///   it from a MonoMod hook on <c>InputHandler.Update</c>).  It drains the queue, asks
    ///   the sink to set the held state, and emits <c>accepted</c>/<c>completed</c>.
    ///
    /// A <c>reset</c> is the one command that is neither instant nor purely about buttons:
    /// it ends the fight in progress and starts another, which takes seconds and several
    /// scene loads.  It runs on the main thread through an <see cref="IResetHandler"/>,
    /// reporting each phase as a <c>progress</c> ack and completing only when the new fight
    /// is live.  While one is in flight the engine refuses a second reset and refuses
    /// <c>action</c> messages, so no button is injected into a half-loaded scene.
    /// </summary>
    public sealed class ReceiverEngine
    {
        private readonly string _instanceId;
        private readonly IInputSink _sink;
        private readonly Action<string> _send;
        private readonly Func<double> _clock;
        private readonly Func<int?> _frameId;
        private readonly Action<string> _log;
        private readonly IResetHandler _resetHandler;

        public readonly ReceiverStats Stats = new ReceiverStats();

        private readonly object _gate = new object();
        private readonly Dictionary<RequestKey, TrackedRequest> _requests =
            new Dictionary<RequestKey, TrackedRequest>();
        private readonly ConcurrentQueue<ProtocolMessage> _pending = new ConcurrentQueue<ProtocolMessage>();

        /// <summary>The request whose button state is currently held, if any.</summary>
        private RequestKey? _currentRequestKey;

        /// <summary>The reset in flight, if any.  Guarded by <see cref="_gate"/>.</summary>
        private RequestKey? _resetRequestKey;

        public ReceiverEngine(
            string instanceId,
            IInputSink sink,
            Action<string> send,
            Func<double> clock = null,
            Func<int?> frameId = null,
            Action<string> log = null,
            IResetHandler resetHandler = null)
        {
            if (string.IsNullOrEmpty(instanceId))
                throw new ArgumentException("instance_id must be non-empty", nameof(instanceId));
            _instanceId = instanceId;
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _send = send ?? throw new ArgumentNullException(nameof(send));
            _clock = clock ?? (() => 0.0);
            _frameId = frameId;
            _log = log;
            _resetHandler = resetHandler;
        }

        public string InstanceId => _instanceId;

        /// <summary>True while a reset is in progress; actions are refused meanwhile.</summary>
        public bool IsResetting
        {
            get { lock (_gate) return _resetRequestKey.HasValue; }
        }

        // ------------------------------------------------------------------ socket thread

        /// <summary>
        /// Handle one already-decoded inbound message.  Foreign-instance messages are
        /// counted and dropped: this receiver only ever acts on its own instance's commands.
        /// </summary>
        public void OnInbound(ProtocolMessage message)
        {
            if (message == null)
            {
                Stats.ProtocolErrors++;
                return;
            }
            if (message.InstanceId != _instanceId)
            {
                Stats.ForeignMessages++;
                _log?.Invoke("discarding message for foreign instance '" + message.InstanceId +
                             "' (this receiver is '" + _instanceId + "')");
                return;
            }

            switch (message)
            {
                case ActionMessage action: OnAction(action); break;
                case CancelMessage cancel: _pending.Enqueue(cancel); break;
                case ReleaseMessage release: _pending.Enqueue(release); break;
                case ResetMessage reset: OnReset(reset); break;
                case PingMessage ping:
                    SendAck(ping.ClientSessionId, ping.RequestId, Statuses.Received, "pong");
                    break;
                default:
                    Stats.ProtocolErrors++;
                    _log?.Invoke("ignoring inbound message of kind '" + message.Kind + "'");
                    break;
            }
        }

        private void OnAction(ActionMessage action)
        {
            var key = new RequestKey(action.ClientSessionId, action.RequestId);
            string priorStatus = null;
            lock (_gate)
            {
                if (_requests.TryGetValue(key, out TrackedRequest existing))
                {
                    // A retransmission: never apply twice, just re-state where we are.
                    Stats.DuplicateCommands++;
                    priorStatus = existing.LastStatus;
                }
                else
                {
                    _requests[key] = new TrackedRequest
                    {
                        RequestId = action.RequestId,
                        Stage = RequestStage.Pending,
                        LastStatus = Statuses.Received,
                    };
                }
            }

            if (priorStatus != null)
            {
                _log?.Invoke("duplicate request " + action.RequestId + " from session '" +
                             action.ClientSessionId + "'; re-acking '" + priorStatus +
                             "' without re-applying");
                SendAck(action.ClientSessionId, action.RequestId, priorStatus, "duplicate");
                return;
            }

            Stats.Received++;
            SendAck(action.ClientSessionId, action.RequestId, Statuses.Received, "");
            _pending.Enqueue(action);
        }

        /// <summary>
        /// Admit a reset on the socket thread.
        ///
        /// The admission decision (duplicate? already resetting? supported at all?) is made
        /// here, under the lock, rather than on the main thread: two resets can arrive
        /// faster than the pump drains them, and a check that only ran on the main thread
        /// would let the second one through.  The work itself is queued.
        /// </summary>
        private void OnReset(ResetMessage reset)
        {
            var key = new RequestKey(reset.ClientSessionId, reset.RequestId);
            string refusal = null;
            string priorStatus = null;

            lock (_gate)
            {
                if (_requests.TryGetValue(key, out TrackedRequest existing))
                {
                    // A retransmission: never start a second sequence, just re-state where we are.
                    Stats.DuplicateCommands++;
                    priorStatus = existing.LastStatus;
                }
                else if (_resetHandler == null)
                {
                    refusal = "reset_unsupported";
                }
                else if (_resetRequestKey.HasValue || _resetHandler.IsBusy)
                {
                    refusal = "reset_in_progress";
                }
                else
                {
                    _resetRequestKey = key;
                    _requests[key] = new TrackedRequest
                    {
                        RequestId = reset.RequestId,
                        Stage = RequestStage.Pending,
                        LastStatus = Statuses.Received,
                    };
                }
            }

            if (priorStatus != null)
            {
                _log?.Invoke("duplicate request " + reset.RequestId + " from session '" +
                             reset.ClientSessionId + "'; re-acking '" + priorStatus +
                             "' without re-running the reset");
                SendAck(reset.ClientSessionId, reset.RequestId, priorStatus, "duplicate");
                return;
            }

            if (refusal != null)
            {
                Stats.Rejected++;
                Stats.ResetFailures++;
                SetStage(key, RequestStage.Rejected, Statuses.Rejected);
                SendAck(reset.ClientSessionId, reset.RequestId, Statuses.Rejected, refusal);
                return;
            }

            Stats.Received++;
            SendAck(reset.ClientSessionId, reset.RequestId, Statuses.Received, "");
            _pending.Enqueue(reset);
        }

        // ------------------------------------------------------------------ main thread

        /// <summary>
        /// Apply queued commands.  Called once per game frame.
        /// </summary>
        public void PumpMainThread()
        {
            // Losing control (cutscene, menu, death) means stop injecting and let go.  The
            // environment learns about it from the `rejected` acks its next actions get.
            if (!_sink.CanAcceptInput() && _currentRequestKey.HasValue)
            {
                _sink.ReleaseAll();
                _log?.Invoke("released held buttons: player lost control");
                _currentRequestKey = null;
            }

            while (_pending.TryDequeue(out ProtocolMessage message))
            {
                switch (message)
                {
                    case ActionMessage action: ApplyAction(action); break;
                    case CancelMessage cancel: DoCancel(cancel); break;
                    case ReleaseMessage release: DoRelease(release); break;
                    case ResetMessage reset: DoReset(reset); break;
                    default: break;
                }
            }
        }

        private void ApplyAction(ActionMessage action)
        {
            var key = new RequestKey(action.ClientSessionId, action.RequestId);

            // A reset is mid-flight: the world is being torn down and rebuilt, so injecting
            // buttons now would either be lost or fight the scene load.  Refusing is the
            // only honest answer -- the environment learns from the `rejected` ack.
            if (IsResetting)
            {
                Stats.Rejected++;
                SetStage(key, RequestStage.Rejected, Statuses.Rejected);
                SendAck(action.ClientSessionId, action.RequestId, Statuses.Rejected,
                        "reset_in_progress");
                return;
            }

            if (!_sink.CanAcceptInput())
            {
                Stats.Rejected++;
                SetStage(key, RequestStage.Rejected, Statuses.Rejected);
                SendAck(action.ClientSessionId, action.RequestId, Statuses.Rejected,
                        "unsafe_state: player has no control");
                return;
            }

            // The whole state is replaced: buttons set here are held, buttons omitted are
            // released.  That is what makes "1 means hold until 0 is sent" work.
            _sink.SetState(action.Buttons ?? Array.Empty<string>());
            _currentRequestKey = key;

            Stats.Accepted++;
            SetStage(key, RequestStage.Applied, Statuses.Accepted);
            SendAck(action.ClientSessionId, action.RequestId, Statuses.Accepted, "");

            // The command is complete once its state is applied.  The buttons stay held
            // after this -- `completed` means "applied", not "released".
            Stats.Completed++;
            SetStage(key, RequestStage.Applied, Statuses.Completed);
            SendAck(action.ClientSessionId, action.RequestId, Statuses.Completed, "");
        }

        private void DoCancel(CancelMessage cancel)
        {
            var key = new RequestKey(cancel.ClientSessionId, cancel.RequestId);
            bool known;
            lock (_gate) known = _requests.ContainsKey(key);

            if (!known)
            {
                Stats.UnknownCancels++;
                SendAck(cancel.ClientSessionId, cancel.RequestId, Statuses.Cancelled,
                        "unknown request");
                return;
            }

            if (_currentRequestKey.HasValue && _currentRequestKey.Value.Equals(key))
            {
                _sink.ReleaseAll();
                _currentRequestKey = null;
            }

            Stats.Cancelled++;
            SetStage(key, RequestStage.Cancelled, Statuses.Cancelled);
            SendAck(cancel.ClientSessionId, cancel.RequestId, Statuses.Cancelled,
                    cancel.Reason ?? "");
        }

        private void DoRelease(ReleaseMessage release)
        {
            // `release` is fire-and-forget: it produces no ack.
            _sink.ReleaseAll();
            _currentRequestKey = null;
            Stats.Releases++;
            _log?.Invoke("release all (" + (release.Reason ?? "") + ")");
        }

        /// <summary>
        /// Start the reset sequence.  Everything that follows happens through the handler's
        /// callbacks, so this returns immediately and the game keeps its own frame budget.
        /// </summary>
        private void DoReset(ResetMessage reset)
        {
            var key = new RequestKey(reset.ClientSessionId, reset.RequestId);

            // Releasing here as well as in the environment is deliberate: the level-based
            // model means a button left set would otherwise stay held for the whole scene
            // load, and a stuck direction would walk the knight off the statue.
            _sink.ReleaseAll();
            _currentRequestKey = null;

            var request = new ResetRequest
            {
                RequestId = reset.RequestId,
                Scene = reset.TargetScene,
                Level = reset.TargetLevel,
                TimeoutMs = reset.TimeoutMs,
            };

            Stats.Accepted++;
            SetStage(key, RequestStage.Pending, Statuses.Accepted);
            SendAck(reset.ClientSessionId, reset.RequestId, Statuses.Accepted, "");
            Stats.Resets++;
            _log?.Invoke("reset " + reset.RequestId + " from session '" + reset.ClientSessionId +
                         "': entering '" + reset.TargetScene + "' (level " + reset.TargetLevel +
                         ", budget " + reset.TimeoutMs + "ms)");

            try
            {
                _resetHandler.BeginReset(
                    request,
                    phase =>
                    {
                        Stats.Progress++;
                        SendAck(reset.ClientSessionId, reset.RequestId, Statuses.Progress, phase);
                    },
                    () => FinishReset(key, null),
                    reason => FinishReset(key, reason ?? "reset_failed"));
            }
            catch (Exception ex)
            {
                // A handler that throws must not leave the engine stuck "resetting": that
                // would refuse every later action forever.
                Stats.Errors++;
                Stats.ResetFailures++;
                SetStage(key, RequestStage.Rejected, Statuses.Rejected);
                SendAck(reset.ClientSessionId, reset.RequestId, Statuses.Rejected,
                        "reset_exception");
                ClearReset(key);
                _log?.Invoke("reset threw: " + ex.Message);
            }
        }

        /// <summary>Conclude an in-flight reset, success (``failure == null``) or failure.</summary>
        private void FinishReset(RequestKey key, string failure)
        {
            if (failure == null)
            {
                Stats.Completed++;
                SetStage(key, RequestStage.Applied, Statuses.Completed);
                // The completing detail is the phase the environment waited for, so it can
                // report *why* a reset succeeded without inferring it.
                SendAck(key.SessionId, key.RequestId, Statuses.Completed, ResetPhases.FightLive);
            }
            else
            {
                Stats.ResetFailures++;
                SetStage(key, RequestStage.Rejected, Statuses.Rejected);
                SendAck(key.SessionId, key.RequestId, Statuses.Rejected, failure);
            }
            ClearReset(key);
        }

        private void ClearReset(RequestKey key)
        {
            lock (_gate)
            {
                if (_resetRequestKey.HasValue && _resetRequestKey.Value.Equals(key))
                {
                    _resetRequestKey = null;
                }
            }
        }

        private void SetStage(RequestKey key, RequestStage stage, string status)
        {
            lock (_gate)
            {
                if (_requests.TryGetValue(key, out TrackedRequest tracked))
                {
                    tracked.Stage = stage;
                    tracked.LastStatus = status;
                }
            }
        }

        private void SendAck(string sessionId, int requestId, string status, string detail)
        {
            var ack = new AckMessage
            {
                InstanceId = _instanceId,
                ClientSessionId = sessionId,
                RequestId = requestId,
                Status = status,
                Detail = detail ?? "",
                ServerTs = _clock(),
                FrameId = _frameId?.Invoke(),
            };
            try
            {
                _send(ack.ToJson());
            }
            catch (Exception ex)
            {
                Stats.Errors++;
                _log?.Invoke("failed to send ack: " + ex.Message);
            }
        }

        /// <summary>Snapshot for logging / diagnostics.</summary>
        public string Diagnostics()
        {
            int tracked;
            RequestKey? resetting;
            RequestKey? held;
            lock (_gate)
            {
                tracked = _requests.Count;
                resetting = _resetRequestKey;
                held = _currentRequestKey;
            }
            var o = new JObject
            {
                ["instance_id"] = _instanceId,
                ["tracked_requests"] = tracked,
                ["queued"] = _pending.Count,
                ["held_request"] = held.HasValue
                    ? (JToken)new JValue(held.Value.RequestId)
                    : JValue.CreateNull(),
                ["resetting"] = resetting.HasValue
                    ? (JToken)new JValue(resetting.Value.RequestId)
                    : JValue.CreateNull(),
                ["stats"] = JObject.Parse(Stats.ToJson()),
            };
            return o.ToString(Newtonsoft.Json.Formatting.None);
        }
    }
}
