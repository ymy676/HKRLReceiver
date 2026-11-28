using System;
using System.IO;
using System.Reflection;
using Modding;
using UnityEngine;

namespace HKRLReceiver
{
    /// <summary>
    /// Hollow Knight Modding API entry point.
    ///
    /// LOADER NOTE: this install ships the Hollow Knight Modding API -- the same loader the
    /// HKRLEnv_v2 reference mod targets -- and has no BepInEx (<c>BepInEx/core</c> and
    /// <c>0Harmony.dll</c> are absent from Managed).  This class is the only loader-specific
    /// code in the plugin.  A BepInEx <c>BaseUnityPlugin</c> that called
    /// <see cref="ReceiverPlugin.Start"/> from <c>Awake</c> and installed the same hook from
    /// <c>Update</c> would be a drop-in replacement.
    /// </summary>
    public class HKRLReceiverMod : Mod
    {
        private static readonly int ProcessId =
            System.Diagnostics.Process.GetCurrentProcess().Id;

        private ReceiverPlugin _plugin;
        private InstanceDiagnostics _diagnostics;

        public override string GetVersion() => "0.1.0";

        public override void Initialize()
        {
            PluginConfig config;
            try
            {
                config = PluginConfig.LoadEffective(PluginDirectory(), message => Log(message));
            }
            catch (Exception e)
            {
                // Per-process selection failed: do NOT fall back to a shared config or the
                // default port.  Two receivers on one endpoint would silently steal each
                // other's commands.
                Log("instance configuration rejected: " + e.Message
                    + " -- receiver NOT started");
                return;
            }

            Log("effective config: " + (config.ConfigPath ?? "<built-in defaults>")
                + " (pid " + ProcessId + ", instance '" + config.InstanceId + "', endpoint "
                + config.Endpoint + ", enabled=" + config.Enabled + ", statue catalogue '"
                + config.StatueCatalogFileName + "')");

            try
            {
                string outputDirectory = config.ResolveOutputDirectory(
                    Application.persistentDataPath);
                if (!string.Equals(outputDirectory, Application.persistentDataPath,
                                    StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(outputDirectory);
                }
                string diagnosticsPath = config.ResolveReceiverDiagnosticsPath(
                    Application.persistentDataPath);
                _diagnostics = new InstanceDiagnostics(diagnosticsPath, config.InstanceId,
                                                       message => Log(message));
                _diagnostics.Line("startup", "mod=HKRLReceiver config='"
                                  + (config.ConfigPath ?? "<built-in defaults>") + "'"
                                  + " endpoint=" + config.Endpoint
                                  + " enabled=" + config.Enabled
                                  + " persistentDataPath='" + Application.persistentDataPath + "'"
                                  + " outputDirectory='" + outputDirectory + "'"
                                  + " statue='" + config.StatueCatalogFileName + "'"
                                  + " diagnostics='" + diagnosticsPath + "'");
            }
            catch (Exception e)
            {
                Log("diagnostics log init failed: " + e.Message);
            }

            Action<string> log = message =>
            {
                Log(message);
                if (_diagnostics != null)
                {
                    _diagnostics.Line("receiver", message);
                }
            };

            if (!config.Enabled)
            {
                Log("receiver disabled by config; not listening");
                return;
            }

            try
            {
                _plugin = new ReceiverPlugin();
                _plugin.Start(config, log);
                InputOverlayHook.Install();
                // The install is shared by every instance through directory junctions, so
                // the game's own Config.ini write races across instances and can break
                // Language's static constructor mid scene load.  The launcher pre-writes
                // the file once; this keeps anything from rewriting it afterwards.
                ConfigSaveHook.Install();
            }
            catch (Exception e)
            {
                if (_diagnostics != null)
                {
                    _diagnostics.Line("receiver", "FAILED to start: " + e);
                }
                Log("receiver FAILED to start on " + config.Endpoint + " for instance '"
                    + config.InstanceId + "': " + e.Message);
                if (_plugin != null)
                {
                    try { _plugin.Stop(); } catch (Exception) { }
                    _plugin = null;
                }
                return;
            }

            Log("HKRLReceiver initialized; hooked InputHandler.Update and PlayMakerFSM.Update (MonoMod)"
                + "; ConfigManager.SaveConfig is a no-op (shared install)");
        }

        /// <summary>
        /// The folder this plugin was loaded from.  Shared with
        /// <see cref="ReceiverPlugin"/> so the statue catalogue lands beside
        /// <c>HKRLReceiver.json</c>.
        /// </summary>
        internal static string PluginDirectory() =>
            Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    }
}
