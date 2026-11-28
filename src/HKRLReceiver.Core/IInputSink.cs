using System.Collections.Generic;

namespace HKRLReceiver.Core
{
    /// <summary>
    /// The single seam between the receiver and the game.
    ///
    /// Every method here is called on the Unity main thread, from the plugin's per-frame
    /// pump.  The socket thread never calls into it -- that is the whole point of the
    /// main-thread queue.  A production implementation writes to the game's input system;
    /// a test implementation just records what it was asked to do.
    ///
    /// The model is <b>level-based</b>: <see cref="SetState"/> carries the complete set of
    /// buttons that should be down, and the sink holds exactly that until the next call.
    /// There is no duration and no per-command timing -- releasing a button is simply
    /// omitting it from the next state.
    /// </summary>
    public interface IInputSink
    {
        /// <summary>
        /// True while the game will accept injected input -- i.e. the player currently has
        /// control and is not in a cutscene, menu or death animation.  When this is false
        /// the receiver stops injecting and releases anything it is holding.
        /// </summary>
        bool CanAcceptInput();

        /// <summary>
        /// Set the complete held-button state: every button in <paramref name="buttons"/> is
        /// held, and every button not in it is released.  Held until the next
        /// <see cref="SetState"/> or <see cref="ReleaseAll"/>.
        /// </summary>
        void SetState(IReadOnlyList<string> buttons);

        /// <summary>Release every held button.</summary>
        void ReleaseAll();
    }
}
