namespace HKRLReceiver
{
    /// <summary>
    /// Runs the receiver once per frame on the Unity main thread.
    ///
    /// The hook goes through the Modding API's MonoMod surface -- the <c>On.</c> namespace
    /// generated into <c>MMHOOK_Assembly-CSharp.dll</c> -- rather than Harmony.  That is not
    /// a preference: <b>this install contains no Harmony at all</b> (no assembly here
    /// references <c>HarmonyLib</c>, and there is no <c>0Harmony.dll</c>), while every mod
    /// that ships with it hooks through MonoMod.  Using the native hook needs no extra DLL
    /// and matches the rest of the install.
    ///
    /// Two hooks, because the game reads its buttons in two different places and in two
    /// different orders within a frame:
    ///
    /// * <c>PlayMakerFSM.Update</c> (prefix, from <c>MMHOOK_PlayMaker.dll</c>) -- PlayMaker
    ///   updates before <c>InputHandler.Update</c> in this build, and the only gameplay
    ///   reader of the spell button is a PlayMaker action (<c>ListenForQuickCast</c>).
    ///   Draining the queue and committing the held buttons *before* the fsm's own update is
    ///   what makes <c>quickCast.WasPressed</c> visible to it.
    /// * <c>InputHandler.Update</c> (postfix) -- the hero reads jump/dash/attack directly
    ///   from its updated actions, so the commit has to be re-applied after the game's
    ///   input tick as well.  This hook no longer drains the queue (see
    ///   <see cref="ReceiverPlugin.OnGameUpdate"/>): a drain here would commit a new press
    ///   after the FSMs have read it, and InControl's next poll would consume the edge.
    ///
    /// Note: neither MMHOOK assembly exposes InControl types (<c>PlayerActionSet</c>,
    /// <c>TwoAxisInputControl</c>), which is why the movement vector is written from here
    /// rather than from a hook on InControl's own update -- see <see cref="UnityInputSink"/>.
    /// </summary>
    internal static class InputOverlayHook
    {
        private static bool _hooked;

        public static void Install()
        {
            if (_hooked) return;
            On.InputHandler.Update += OnInputHandlerUpdate;
            On.PlayMakerFSM.Update += OnPlayMakerFsmUpdate;
            _hooked = true;
        }

        public static void Uninstall()
        {
            if (!_hooked) return;
            On.InputHandler.Update -= OnInputHandlerUpdate;
            On.PlayMakerFSM.Update -= OnPlayMakerFsmUpdate;
            _hooked = false;
        }

        private static void OnInputHandlerUpdate(On.InputHandler.orig_Update orig, InputHandler self)
        {
            orig(self);

            ReceiverPlugin plugin = ReceiverPlugin.Active;
            if (plugin != null)
            {
                plugin.OnGameUpdate(self);
            }
        }

        /// <summary>
        /// Runs before every PlayMaker fsm update, so a button committed this frame is
        /// already in the game's input actions when <c>ListenForQuickCast</c> reads
        /// <c>quickCast.WasPressed</c>.  This is the hook that makes spells cast.
        /// </summary>
        private static void OnPlayMakerFsmUpdate(On.PlayMakerFSM.orig_Update orig, PlayMakerFSM self)
        {
            ReceiverPlugin plugin = ReceiverPlugin.Active;
            if (plugin != null)
            {
                plugin.BeforeFsmUpdate();
            }

            orig(self);
        }
    }
}
