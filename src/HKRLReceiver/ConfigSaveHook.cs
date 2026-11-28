using System;

namespace HKRLReceiver
{
    /// <summary>
    /// Stops the game from rewriting <c>Hollow Knight_Data/Config.ini</c>.
    ///
    /// Every training instance is launched from a directory junction onto one installation,
    /// so all of them share that one file.  <c>Language</c>'s static constructor runs
    /// <c>DoSwitch</c> on each scene load, and <c>DoSwitch</c> calls
    /// <c>ConfigManager.SaveConfig()</c>; that method opens the INI, flushes it through
    /// <c>INIParser.Close()</c> and then writes it a second time with
    /// <c>File.WriteAllText</c>.  When two instances load a scene at the same moment -- which
    /// the sampler does deliberately, since resets run on per-instance threads -- one write
    /// hits <c>IOException: Sharing violation</c>, the static constructor of
    /// <c>Language.Language</c> rethrows it as <c>TypeInitializationException</c>, the scene
    /// load breaks and the process exits, taking the whole rollout with it.
    ///
    /// A training instance has nothing to persist.  The launcher writes the language
    /// configuration once before any process starts
    /// (<c>scripts/launch_live_instances.py</c>), no setting changed in a headless instance
    /// is ever read back, and the language itself only changes UI text.  So the save is made
    /// a no-op: the hook runs instead of the original and does not call it.
    ///
    /// The hook goes through the Modding API's MonoMod surface (<c>On.</c>), like
    /// <see cref="InputOverlayHook"/>: this install has no Harmony anywhere.
    /// </summary>
    internal static class ConfigSaveHook
    {
        private static bool _hooked;

        public static void Install()
        {
            if (_hooked) return;
            On.ConfigManager.SaveConfig += OnSaveConfig;
            _hooked = true;
        }

        public static void Uninstall()
        {
            if (!_hooked) return;
            On.ConfigManager.SaveConfig -= OnSaveConfig;
            _hooked = false;
        }

        private static void OnSaveConfig(On.ConfigManager.orig_SaveConfig orig)
        {
            // Deliberately does not call orig.  See the class comment: the file is shared by
            // every instance, and a concurrent write breaks Language's static constructor.
            // The launcher pre-writes it once, so nothing is lost.
        }
    }
}
