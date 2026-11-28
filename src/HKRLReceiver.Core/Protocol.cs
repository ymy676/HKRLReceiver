using System;

namespace HKRLReceiver.Core
{
    /// <summary>
    /// Wire-protocol constants.
    ///
    /// This is the game-side mirror of <c>hk_rl_env/action/protocol.py</c>.  The two must
    /// agree exactly: the Python side is the reference, and any change here is a protocol
    /// change that has to be made on both sides and bump <see cref="Version"/>.
    /// </summary>
    public static class Protocol
    {
        /// <summary>
        /// Bumped whenever the message layout changes incompatibly.  A receiver must reject
        /// a message whose version it does not implement rather than guessing at fields.
        /// Version 2 replaced the discrete <c>action_id</c>/<c>action_name</c> pair with the
        /// raw length-8 binary <c>action</c> vector.  Version 3 replaced the timed command
        /// (<c>duration_s</c>) with level-based button state: a set bit means "hold this
        /// button until a later command clears it".  Version 4 added the <c>reset</c> kind
        /// (abandon the current boss fight and start another) and the <c>progress</c>
        /// acknowledgement status, which a long-running reset uses to report its phases.
        /// Version 5 added <c>client_session_id</c> to every client-to-game message and
        /// echoes it on acknowledgements: request ids are unique only within a client
        /// session, so de-duplication is keyed by <c>(client_session_id, request_id)</c>
        /// and a restarted Python process may begin again at request id 1 without
        /// inheriting the previous process's results.  Version 6 added the ninth action
        /// slot, the <c>noop</c> mask (the eight key bits keep their indices;
        /// <c>action</c> is now length 9).
        /// </summary>
        public const int Version = 6;

        /// <summary>Number of binary action slots (one bit each).</summary>
        public const int ActionDim = 9;

        /// <summary>
        /// The explicit "do nothing" slot.  Setting it holds no button at all, whatever the
        /// other bits say: it is a mask, not a button.
        /// </summary>
        public const string Noop = "noop";

        /// <summary>
        /// Semantic action tokens, in bit order.  Matches
        /// <c>hk_rl_env.action.spec.ACTION_BUTTONS</c>.  Bit <c>i</c> of the <c>action</c>
        /// vector corresponds to <c>ButtonOrder[i]</c>.
        /// </summary>
        public static readonly string[] ButtonOrder =
        {
            "left", "right", "up", "down", "jump", "dash", "attack", "spell", Noop
        };

        /// <summary>
        /// Game-side input name each slot binds to by default (may be unbound).  The noop
        /// slot binds to nothing: when it is set no input is applied at all.
        /// </summary>
        public static readonly string[] DefaultInputs =
        {
            "a", "d", "w", "s", "jump", "dash", "attack", "spell", ""
        };
    }

    /// <summary>The <c>kind</c> field of a protocol message.</summary>
    public static class Kinds
    {
        public const string Action = "action";
        public const string Cancel = "cancel";
        public const string Release = "release";
        public const string Reset = "reset";
        public const string Ping = "ping";
        public const string Ack = "ack";
        public const string Error = "error";

        /// <summary>Every kind a client may send.  Used by tests to prove the two ends agree.</summary>
        public static readonly string[] Inbound =
        {
            Action, Cancel, Release, Reset, Ping,
        };

        /// <summary>Every kind this receiver may send.</summary>
        public static readonly string[] Outbound =
        {
            Ack, Error,
        };
    }

    /// <summary>The <c>status</c> field of an <c>ack</c>.</summary>
    public static class Statuses
    {
        public const string Received = "received";
        public const string Accepted = "accepted";

        /// <summary>
        /// A long-running command advanced to another phase; <c>detail</c> names it.  Not a
        /// claim of completion -- it refines "accepted" and is only ever sent for
        /// <c>reset</c>.
        /// </summary>
        public const string Progress = "progress";

        public const string Rejected = "rejected";
        public const string Completed = "completed";
        public const string Cancelled = "cancelled";
        public const string Error = "error";

        /// <summary>Every status this receiver may send.  Mirrors <c>AckStatus</c> in
        /// <c>hk_rl_env/action/protocol.py</c>; a test asserts the two lists match.</summary>
        public static readonly string[] All =
        {
            Received, Accepted, Progress, Rejected, Completed, Cancelled, Error,
        };
    }

    /// <summary>
    /// The phases a <c>reset</c> reports through <see cref="Statuses.Progress"/> acks, in
    /// order.  They are protocol constants rather than free strings because the Python end
    /// reports them in <c>info</c> and a test asserts the sequence; both ends must name the
    /// same phases.
    ///
    /// <para><see cref="Abandoning"/> and <see cref="WorkshopReady"/> belong to the return
    /// road only (the statue data is not known yet, or the game is already returning from a
    /// death).  The normal reset reports <see cref="Releasing"/> then
    /// <see cref="Entering"/> and loads the requested arena directly; a skipped phase is
    /// not an error, and no phase is ever reported for work that did not happen.</para>
    /// </summary>
    public static class ResetPhases
    {
        /// <summary>Every held button has been released.</summary>
        public const string Releasing = "releasing";

        /// <summary>The boss fight in progress is being ended (return to GG_Workshop).</summary>
        public const string Abandoning = "abandoning";

        /// <summary>In GG_Workshop and the knight can be moved again.</summary>
        public const string WorkshopReady = "workshop_ready";

        /// <summary>The target boss scene is being loaded.</summary>
        public const string Entering = "entering";

        /// <summary>
        /// The terminal phase: the new fight is live.  Sent as the <c>detail</c> of the
        /// completing <c>completed</c> ack, never as a progress ack.
        /// </summary>
        public const string FightLive = "fight_live";
    }

    /// <summary>
    /// A message was malformed, of the wrong version, or of an unknown kind.  Thrown by
    /// <see cref="MessageCodec.Decode"/>; a caller that receives foreign or corrupt data
    /// gets a typed error rather than a silently mis-applied command.
    /// </summary>
    public sealed class ProtocolException : Exception
    {
        public ProtocolException(string message) : base(message) { }
    }

    /// <summary>
    /// Derives the semantic button tokens from a raw binary vector, in bit order.
    /// The tokens -- not the vector -- are what the game side ultimately acts on.
    /// </summary>
    public static class Buttons
    {
        public static string[] FromVector(int[] action)
        {
            if (action == null || action.Length != Protocol.ActionDim)
            {
                throw new ProtocolException(
                    "action vector must have " + Protocol.ActionDim + " entries");
            }
            // The noop slot masks the rest: setting it holds nothing at all, whatever else
            // the vector says.  This is the same rule as hk_rl_env.action.spec.button_names.
            int noop = Array.IndexOf(Protocol.ButtonOrder, Protocol.Noop);
            if (noop >= 0 && action[noop] != 0) return new string[0];

            var tokens = new System.Collections.Generic.List<string>(Protocol.ActionDim);
            for (int i = 0; i < action.Length; i++)
            {
                if (action[i] != 0) tokens.Add(Protocol.ButtonOrder[i]);
            }
            return tokens.ToArray();
        }
    }
}
