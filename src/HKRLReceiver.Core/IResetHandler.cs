using System;

namespace HKRLReceiver.Core
{
    /// <summary>
    /// One reset, as the game side needs it: which scene to end up in, which Hall of Gods
    /// tier to fight, and how long the whole sequence may take.
    ///
    /// This is the engine's view of a <see cref="ResetMessage"/>, deliberately free of
    /// protocol concerns so the game implementation never has to parse JSON.
    /// </summary>
    public sealed class ResetRequest
    {
        /// <summary>The request id being acknowledged.  Carried so a handler can log it.</summary>
        public int RequestId;

        /// <summary>Hollow Knight scene name of the arena to enter, e.g. <c>GG_Radiance</c>.</summary>
        public string Scene;

        /// <summary>Hall of Gods attunement tier: 0, 1 or 2.</summary>
        public int Level;

        /// <summary>Budget for the whole sequence, in milliseconds.</summary>
        public int TimeoutMs;

        /// <summary><see cref="TimeoutMs"/> in seconds, as Unity's own timers use.</summary>
        public float TimeoutSeconds => TimeoutMs / 1000f;
    }

    /// <summary>
    /// The seam between the engine and the game's scene machinery -- the second such seam,
    /// alongside <see cref="IInputSink"/>.
    ///
    /// <see cref="IInputSink"/> covers buttons; this covers the world.  Keeping them apart
    /// means <c>HKRLReceiver.Core</c> stays buildable and testable with only the .NET SDK:
    /// the engine can be driven end to end with a fake handler and never touches Unity.
    ///
    /// <b>Threading.</b>  <see cref="BeginReset"/> is called on the Unity main thread, from
    /// the engine's per-frame pump -- never from the socket thread.  The callbacks are
    /// invoked on the main thread too, as the sequence progresses, and each one sends an
    /// ack through the same thread-safe path the pump already uses.
    ///
    /// <b>Contract.</b>  A handler must call exactly one of <c>onComplete</c> (possibly after
    /// any number of <c>onPhase</c> calls) or <c>onFailure</c>, exactly once, or the
    /// environment waits out its full timeout.  It must also finish before
    /// <see cref="TimeoutMs"/> elapses.
    /// </summary>
    public interface IResetHandler
    {
        /// <summary>
        /// True while a reset is in progress.  The engine refuses a second reset and refuses
        /// <c>action</c> messages while this is true, so no button is injected into a
        /// half-loaded scene.
        /// </summary>
        bool IsBusy { get; }

        /// <summary>
        /// Start the sequence.  Returns immediately; the work continues on the game's own
        /// update loop.
        /// </summary>
        /// <param name="request">What to do.</param>
        /// <param name="onPhase">Called as each phase is entered (see <see cref="ResetPhases"/>).</param>
        /// <param name="onComplete">Called once when the new fight is live.</param>
        /// <param name="onFailure">Called once with a failure code if the sequence cannot finish.</param>
        void BeginReset(
            ResetRequest request,
            Action<string> onPhase,
            Action onComplete,
            Action<string> onFailure);
    }
}
