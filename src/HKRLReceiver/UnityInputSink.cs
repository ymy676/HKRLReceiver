using System;
using System.Collections.Generic;
using System.Reflection;
using GlobalEnums;
using HKRLReceiver.Core;
using InControl;
using UnityEngine;

namespace HKRLReceiver
{
    /// <summary>
    /// Writes the receiver's held-button state into the game's own input layer.
    ///
    /// It reuses the game's original input path: Hollow Knight's hero reads
    /// <c>InputHandler.inputActions</c> every frame, so we overlay the currently-held buttons
    /// onto exactly those actions and let the game's own state machine do the rest.  No game
    /// action method (jump/dash/attack) is called directly -- jump and dash have no public
    /// method to call anyway; they are driven by these same actions.
    ///
    /// The model is level-based: <see cref="SetState"/> replaces the whole held set, so a
    /// button that is not in the new set stops being forced down and InControl's own poll
    /// reports it released.
    ///
    /// Every method here runs on the Unity main thread.  The socket thread never touches it.
    /// </summary>
    public sealed class UnityInputSink : IInputSink
    {
        /// <summary>
        /// <c>TwoAxisInputControl.UpdateWithAxes</c>, resolved once.  It is <c>internal</c>, so
        /// it is reached by reflection; it is the game's own method, not a reimplementation.
        /// </summary>
        private static readonly MethodInfo MoveVectorUpdate = typeof(TwoAxisInputControl)
            .GetMethod("UpdateWithAxes", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly object _gate = new object();
        private string[] _held = Array.Empty<string>();
        private InputHandler _handler;

        public void Bind(InputHandler handler)
        {
            _handler = handler;
        }

        /// <summary>
        /// The live handler.  Unity overloads <c>==</c> so a destroyed component compares
        /// equal to null; <c>??</c> does not, and would keep writing through a handler
        /// whose GameObject is gone (to the actions a previous input module still holds).
        /// </summary>
        private static InputHandler ResolveHandler(InputHandler bound)
        {
            return bound != null ? bound : InputHandler.Instance;
        }

        public bool CanAcceptInput()
        {
            InputHandler handler = ResolveHandler(_handler);
            if (handler == null || handler.inputActions == null) return false;

            // `acceptingInput` alone is NOT a gameplay gate.  Hollow Knight sets it true
            // whenever UI input is wanted -- `InputHandler.StartUIInput`, called by the
            // title screen, the pause menu and every menu screen -- and
            // `InputModuleActionAdaptor` binds this very `inputActions` object to the
            // EventSystem's input module.  A state committed while the game is in a menu
            // therefore navigates the UI; that is how a training instance wandered into
            // Options and changed the shared language setting.
            //
            // The gate the game itself uses for gameplay is `gameState == PLAYING`:
            // `InputHandler.Update` only calls `PlayingInput()` under it.  Match it, and
            // require a live hero, because without one there is nothing to drive.
            GameManager gm = GameManager.instance;
            if (gm == null) return false;
            if (gm.gameState != GameState.PLAYING) return false;
            if (gm.isPaused) return false;
            // SilentInstance, not instance: the latter logs an error every call when
            // no hero exists, and this runs from every fsm hook.
            if (HeroController.SilentInstance == null) return false;

            return handler.acceptingInput;
        }

        public void SetState(IReadOnlyList<string> buttons)
        {
            lock (_gate) { _held = ToArray(buttons); }
        }

        public void ReleaseAll()
        {
            lock (_gate) { _held = Array.Empty<string>(); }
        }

        /// <summary>
        /// Called once per frame on the main thread, right after the engine pumps.
        ///
        /// It writes nothing unless <see cref="CanAcceptInput"/> is true.  The UI input
        /// module binds this same action set, so any commit made outside gameplay would
        /// drive the menus -- the language setting lives in those menus.
        /// </summary>
        public void WriteOverlay()
        {
            InputHandler handler = ResolveHandler(_handler);
            if (handler == null || handler.inputActions == null) return;

            // Never overlay buttons while the player does not have gameplay control.
            // Leaving the action set untouched is also what lets InControl's own poll
            // report the buttons released.
            if (!CanAcceptInput()) return;

            string[] pressed;
            lock (_gate)
            {
                if (_held.Length == 0) return;
                pressed = _held;
            }

            HeroActions actions = handler.inputActions;
            ulong tick = InputManager.CurrentTick;
            float dt = Time.deltaTime;

            foreach (string token in pressed)
            {
                // A thunk per button: the control type is inferred from the game's own
                // HeroActions members, so no InControl type name has to be spelled out here.
                //
                // CommitWithState applies the press immediately (thisState = nextState), so
                // the hero sees it this frame.  Releasing is simply not calling this: when the
                // button leaves the held set, InControl's own poll reports it up.
                Action<ulong, float> commit = Resolve(actions, token);
                if (commit != null) commit(tick, dt);
            }

            ApplyMoveVector(actions, pressed, tick, dt);
        }

        /// <summary>
        /// Push the direction values into <c>moveVector</c>.
        ///
        /// This is the fix for "move right does nothing".  The hero walks off
        /// <c>inputActions.moveVector</c>, and InControl derives that vector from
        /// <c>left</c>/<c>right</c>/<c>up</c>/<c>down</c> inside its own
        /// <c>PlayerActionSet.Update</c> -- which runs before this hook, so pressing the
        /// actions above is too late for the vector (though not for jump/attack, which the
        /// hero reads directly).  Recomputing it here, through the game's own update method,
        /// puts the value in place before the hero reads it.
        ///
        /// LIVE VERIFICATION PENDING: this depends on InControl updating before this hook;
        /// if movement ever inverts (a held direction not moving), that ordering is the cause.
        /// </summary>
        private static void ApplyMoveVector(HeroActions actions, string[] pressed, ulong tick, float dt)
        {
            if (MoveVectorUpdate == null) return;

            float x = (Has(pressed, "right") ? 1f : 0f) - (Has(pressed, "left") ? 1f : 0f);
            float y = (Has(pressed, "up") ? 1f : 0f) - (Has(pressed, "down") ? 1f : 0f);
            if (x == 0f && y == 0f) return;

            try
            {
                MoveVectorUpdate.Invoke(actions.moveVector, new object[] { x, y, tick, dt });
            }
            catch (Exception)
            {
                // Never let an input overlay failure escape into the game loop.
            }
        }

        private static bool Has(string[] tokens, string token) => Array.IndexOf(tokens, token) >= 0;

        private static Action<ulong, float> Resolve(HeroActions actions, string token)
        {
            switch (token)
            {
                case "left": return (t, d) => actions.left.CommitWithState(true, t, d);
                case "right": return (t, d) => actions.right.CommitWithState(true, t, d);
                case "up": return (t, d) => actions.up.CommitWithState(true, t, d);
                case "down": return (t, d) => actions.down.CommitWithState(true, t, d);
                case "jump": return (t, d) => actions.jump.CommitWithState(true, t, d);
                case "dash": return (t, d) => actions.dash.CommitWithState(true, t, d);
                case "attack": return (t, d) => actions.attack.CommitWithState(true, t, d);
                // Quick Cast, not "cast": `cast` is the shared focus/cast button, so holding
                // it heals instead of casting.  `quickCast` is the dedicated spell button --
                // the game's Spell Control fsm listens for it through ListenForQuickCast, so
                // a press casts a spell without starting a focus/heal.
                case "spell": return (t, d) => actions.quickCast.CommitWithState(true, t, d);
                default: return null;
            }
        }

        private static string[] ToArray(IReadOnlyList<string> buttons)
        {
            var array = new string[buttons.Count];
            for (int i = 0; i < buttons.Count; i++) array[i] = buttons[i];
            return array;
        }
    }
}
