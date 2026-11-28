using System;
using System.IO;
using System.Net;
using Newtonsoft.Json.Linq;

namespace HKRLReceiver
{
    /// <summary>
    /// The plugin's configuration.
    ///
    /// <para><b>Per-process selection.</b>  The game process chooses its configuration with
    /// the <c>HKRL_INSTANCE_CONFIG</c> environment variable, naming a JSON file.  Two
    /// processes launched with different values therefore load different instance ids and
    /// ports even though they share one installation and one Mods directory.  With the
    /// variable unset the legacy behaviour is unchanged: <c>HKRLReceiver.json</c> beside the
    /// plugin DLL.</para>
    ///
    /// <para><b>Shared file with HKRLEnvV2.</b>  The same per-instance JSON is read by the
    /// state producer: it uses <c>instance_id</c>, <c>state_file_name</c> and
    /// <c>discovery_file_name</c>; this receiver uses <c>instance_id</c>, <c>host</c>,
    /// <c>port</c>, <c>enabled</c> and <c>statue_catalog_file_name</c>.  Unknown keys are
    /// ignored by each side.</para>
    ///
    /// <para><b>Failure policy.</b>  When <c>HKRL_INSTANCE_CONFIG</c> is set, a missing or
    /// invalid file is fatal: the receiver does not start and never binds the default port.
    /// Falling back would let two processes fight over one endpoint.</para>
    /// </summary>
    public sealed class PluginConfig
    {
        /// <summary>The environment variable naming this process's config file.</summary>
        public const string EnvironmentVariable = "HKRL_INSTANCE_CONFIG";

        /// <summary>
        /// Optional base directory for this process's diagnostics files.  A per-instance
        /// config's <c>state_directory</c> wins; this environment variable is the fallback
        /// for a process launched without one.  Unset means persistentDataPath.
        /// </summary>
        public const string StateDirectoryEnvironmentVariable = "HKRL_STATE_DIR";

        /// <summary>Legacy single-instance catalogue name beside the plugin DLL.</summary>
        public const string DefaultStatueCatalogFileName = "hk_rl_statues.json";
        public const string DefaultDiagnosticsFileName = "hk_rl_receiver_diag.log";

        public string InstanceId = "hollow_knight_0";
        public string Host = "127.0.0.1";

        /// <summary>
        /// Optional absolute directory for the diagnostics files.  Null keeps the game's
        /// persistentDataPath.  Set by the per-instance config (<c>state_directory</c>) or
        /// <c>HKRL_STATE_DIR</c>; the launcher points it at the run directory so a run's
        /// logs live with the run instead of in the game's save folder.
        /// </summary>
        public string StateDirectory;
        public int Port = 9000;
        public bool Enabled = true;

        /// <summary>
        /// Per-instance statue catalogue name (beside the plugin DLL).  Resolved by
        /// <see cref="LoadEffective"/>; never a path.
        /// </summary>
        public string StatueCatalogFileName;

        /// <summary>
        /// Per-instance diagnostics file (append-only, shared with the state producer).
        /// Resolved by <see cref="LoadEffective"/>; never a path.
        /// </summary>
        public string DiagnosticsFileName;

        /// <summary>
        /// The receiver's own per-instance diagnostics file.  It is deliberately distinct
        /// from the producer's: two independent append writers on one file can overwrite
        /// each other's lines, and the shared ModLog is no better.
        /// </summary>
        public string ReceiverDiagnosticsFileName;

        /// <summary>
        /// Optional save slot to load automatically from the title screen.  0 is ``user.dat``;
        /// 1..4 are ``user1.dat``..``user4.dat``.  Null leaves the menu alone.
        /// </summary>
        public int? SaveSlot;

        /// <summary>Load <see cref="SaveSlot"/> from the title screen without user input.</summary>
        public bool AutoLoadSave;

        /// <summary>
        /// Wall-clock speed multiplier: <c>Time.timeScale</c> while the game is in gameplay.
        /// 1 (the default) leaves the game exactly as it was; 3 runs the fight three times
        /// as fast.  A headless instance wants this -- nobody is watching its frames -- and
        /// a rendered one normally does not.
        ///
        /// <para>The observer samples on <i>game</i> time (<c>StateObserver</c> accumulates
        /// <c>Time.deltaTime</c>), so speeding the game up keeps the observation density per
        /// second of fight and multiplies the lines written per second of wall clock.  Its
        /// <c>timestamp</c> is still the unscaled real clock, so the training side has to
        /// raise its decision rate by the same factor (<c>episode.game_speed</c>) to keep
        /// the policy deciding the same number of times per <i>game</i> second.  The
        /// launcher writes both from one value so they cannot drift.</para>
        /// </summary>
        public float TimeScale = 1f;

        /// <summary>Upper bound accepted for <see cref="TimeScale"/> (a sanity bound).</summary>
        public const float MaxTimeScale = 10f;

        /// <summary>Full path of the file actually loaded, or null for built-in defaults.</summary>
        public string ConfigPath;

        /// <summary>True when this configuration came from <see cref="EnvironmentVariable"/>.</summary>
        public bool IsPerInstance;

        public string Endpoint => Host + ":" + Port;

        /// <summary>Backward-compatible non-strict load (the old behaviour).</summary>
        public static PluginConfig Load(string path, Action<string> log = null)
        {
            return Load(path, log, false);
        }

        /// <summary>
        /// Read the legacy <c>HKRLReceiver.json</c>.  With <paramref name="strict"/> false a
        /// missing or malformed file falls back to the historical defaults (and says so);
        /// with it true the error is thrown, which is what per-process selection requires.
        /// </summary>
        public static PluginConfig Load(string path, Action<string> log, bool strict)
        {
            var config = new PluginConfig();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                if (strict)
                {
                    throw new PluginConfigException("receiver config '" + (path ?? "<none>")
                                                    + "' does not exist");
                }
                log?.Invoke("no config at " + (path ?? "<none>")
                            + "; using defaults " + config.Endpoint);
                return config;
            }

            try
            {
                JObject o = JObject.Parse(File.ReadAllText(path));
                if (o["instance_id"] != null) config.InstanceId = (string)o["instance_id"];
                if (o["host"] != null) config.Host = (string)o["host"];
                if (o["state_directory"] != null)
                {
                    config.StateDirectory =
                        NormalizeStateDirectory((string)o["state_directory"], path);
                }
                if (o["port"] != null) config.Port = (int)o["port"];
                if (o["enabled"] != null) config.Enabled = (bool)o["enabled"];
                if (o["statue_catalog_file_name"] != null)
                {
                    config.StatueCatalogFileName = (string)o["statue_catalog_file_name"];
                }
                if (o["diagnostics_file_name"] != null)
                {
                    config.DiagnosticsFileName = (string)o["diagnostics_file_name"];
                }
                if (o["receiver_diagnostics_file_name"] != null)
                {
                    config.ReceiverDiagnosticsFileName =
                        (string)o["receiver_diagnostics_file_name"];
                }
                if (o["save_slot"] != null)
                {
                    config.SaveSlot = (int)o["save_slot"];
                }
                if (o["auto_load_save"] != null)
                {
                    config.AutoLoadSave = (bool)o["auto_load_save"];
                }
                else if (config.SaveSlot.HasValue)
                {
                    config.AutoLoadSave = true;
                }
                if (o["time_scale"] != null)
                {
                    config.TimeScale = (float)o["time_scale"];
                }
            }
            catch (Exception ex)
            {
                if (strict)
                {
                    throw new PluginConfigException(
                        "receiver config '" + path + "' is not readable JSON: " + ex.Message, ex);
                }
                log?.Invoke("config read failed (" + ex.Message + "); using defaults "
                            + config.Endpoint);
                return config;
            }

            config.ConfigPath = SafeFullPath(path);
            if (strict)
            {
                config.Validate(path);
            }
            log?.Invoke("config loaded: instance '" + config.InstanceId + "' endpoint "
                        + config.Endpoint);
            return config;
        }

        /// <summary>
        /// Resolve this process's effective configuration.
        ///
        /// <para><c>HKRL_INSTANCE_CONFIG</c> (when non-empty) selects a per-instance file and
        /// is strict.  Otherwise the legacy file beside the plugin DLL is loaded with the
        /// historical permissive behaviour.</para>
        /// </summary>
        public static PluginConfig LoadEffective(string pluginDirectory, Action<string> log)
        {
            string selected = Environment.GetEnvironmentVariable(EnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(selected))
            {
                string path;
                try
                {
                    path = Path.GetFullPath(selected.Trim());
                }
                catch (Exception ex)
                {
                    throw new PluginConfigException(
                        EnvironmentVariable + "=" + selected
                        + " is not a valid path: " + ex.Message, ex);
                }

                PluginConfig config = Load(path, log, true);
                config.IsPerInstance = true;
                if (string.IsNullOrEmpty(config.StateDirectory))
                {
                    config.StateDirectory = StateDirectoryFromEnvironment();
                }
                if (string.IsNullOrEmpty(config.StatueCatalogFileName))
                {
                    // Per-instance default: never the shared legacy catalogue name.
                    config.StatueCatalogFileName = "hk_rl_statues_" + config.InstanceId + ".json";
                }
                if (string.IsNullOrEmpty(config.DiagnosticsFileName))
                {
                    config.DiagnosticsFileName = "hk_rl_diagnostics_" + config.InstanceId + ".log";
                }
                if (string.IsNullOrEmpty(config.ReceiverDiagnosticsFileName))
                {
                    config.ReceiverDiagnosticsFileName =
                        "hk_rl_receiver_diag_" + config.InstanceId + ".log";
                }
                config.Validate(path);
                log?.Invoke("per-instance config: '" + path + "' -> instance '"
                            + config.InstanceId + "', endpoint " + config.Endpoint
                            + ", statue catalogue '" + config.StatueCatalogFileName + "'");
                return config;
            }

            string legacyPath = Path.Combine(pluginDirectory, "HKRLReceiver.json");
            PluginConfig legacy = Load(legacyPath, log, false);
            legacy.ConfigPath = legacy.ConfigPath ?? SafeFullPath(legacyPath);
            if (string.IsNullOrEmpty(legacy.StateDirectory))
            {
                legacy.StateDirectory = StateDirectoryFromEnvironment();
            }
            if (string.IsNullOrEmpty(legacy.StatueCatalogFileName))
            {
                legacy.StatueCatalogFileName = DefaultStatueCatalogFileName;
            }
            else if (!PluginConfig.ValidateFileNameOrThrow(legacy.StatueCatalogFileName,
                                                     "statue_catalog_file_name", legacyPath))
            {
                legacy.StatueCatalogFileName = DefaultStatueCatalogFileName;
            }
            if (string.IsNullOrEmpty(legacy.DiagnosticsFileName))
            {
                legacy.DiagnosticsFileName = "hk_rl_diagnostics.log";
            }
            else if (!PluginConfig.ValidateFileNameOrThrow(legacy.DiagnosticsFileName,
                                                     "diagnostics_file_name", legacyPath))
            {
                legacy.DiagnosticsFileName = "hk_rl_diagnostics.log";
            }
            if (string.IsNullOrEmpty(legacy.ReceiverDiagnosticsFileName))
            {
                legacy.ReceiverDiagnosticsFileName = DefaultDiagnosticsFileName;
            }
            else if (!PluginConfig.ValidateFileNameOrThrow(legacy.ReceiverDiagnosticsFileName,
                                                     "receiver_diagnostics_file_name", legacyPath))
            {
                legacy.ReceiverDiagnosticsFileName = DefaultDiagnosticsFileName;
            }
            return legacy;
        }

        public void Validate(string source)
        {
            ValidateInstanceId(InstanceId, source);
            StateDirectory = NormalizeStateDirectory(StateDirectory, source);
            if (string.IsNullOrWhiteSpace(Host))
            {
                throw new PluginConfigException("host is empty in '" + source + "'");
            }
            IPAddress parsed;
            if (!IPAddress.TryParse(Host, out parsed))
            {
                throw new PluginConfigException("host '" + Host + "' in '" + source
                                                + "' is not an IP address");
            }
            if (Port < 0 || Port > 65535)
            {
                throw new PluginConfigException("port " + Port + " in '" + source
                                                + "' must be 0..65535");
            }
            if (float.IsNaN(TimeScale) || float.IsInfinity(TimeScale)
                || TimeScale <= 0f || TimeScale > MaxTimeScale)
            {
                throw new PluginConfigException("time_scale " + TimeScale + " in '" + source
                                                + "' must be > 0 and <= " + MaxTimeScale);
            }
            if (!string.IsNullOrEmpty(StatueCatalogFileName)
                && !ValidateFileNameOrThrow(StatueCatalogFileName,
                                            "statue_catalog_file_name", source))
            {
                throw new PluginConfigException(
                    "statue_catalog_file_name '" + StatueCatalogFileName + "' in '" + source
                    + "' must be a bare file name, not a path");
            }
            if (!string.IsNullOrEmpty(DiagnosticsFileName)
                && !ValidateFileNameOrThrow(DiagnosticsFileName,
                                            "diagnostics_file_name", source))
            {
                throw new PluginConfigException(
                    "diagnostics_file_name '" + DiagnosticsFileName + "' in '" + source
                    + "' must be a bare file name, not a path");
            }
            if (SaveSlot.HasValue && (SaveSlot.Value < 0 || SaveSlot.Value > 4))
            {
                throw new PluginConfigException(
                    "save_slot " + SaveSlot.Value + " in '" + source + "' must be 0..4");
            }
            if (AutoLoadSave && !SaveSlot.HasValue)
            {
                throw new PluginConfigException(
                    "auto_load_save is true in '" + source + "' but save_slot is not set");
            }
            if (!string.IsNullOrEmpty(ReceiverDiagnosticsFileName)
                && !ValidateFileNameOrThrow(ReceiverDiagnosticsFileName,
                                            "receiver_diagnostics_file_name", source))
            {
                throw new PluginConfigException(
                    "receiver_diagnostics_file_name '" + ReceiverDiagnosticsFileName
                    + "' in '" + source + "' must be a bare file name, not a path");
            }
        }

        public static void ValidateInstanceId(string value, string source)
        {
            if (string.IsNullOrEmpty(value))
            {
                throw new PluginConfigException("instance_id is empty in '" + source + "'");
            }
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                          || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.';
                if (!ok)
                {
                    throw new PluginConfigException(
                        "instance_id '" + value + "' in '" + source + "' contains '" + c
                        + "'; use only letters, digits, '_', '-' and '.'");
                }
            }
        }

        private static bool ValidateFileNameOrThrow(string value, string field, string source)
        {
            if (string.IsNullOrEmpty(value) || value == "." || value == "..")
            {
                return false;
            }
            if (Path.IsPathRooted(value) || Path.GetFileName(value) != value
                || value.IndexOf('/') >= 0 || value.IndexOf('\\') >= 0)
            {
                return false;
            }
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < value.Length; i++)
            {
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (value[i] == invalid[j])
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>The directory the diagnostics files are written to.</summary>
        public string ResolveOutputDirectory(string persistentDataPath)
        {
            return string.IsNullOrEmpty(StateDirectory) ? persistentDataPath : StateDirectory;
        }

        public string ResolveDiagnosticsPath(string persistentDataPath)
        {
            return string.IsNullOrEmpty(DiagnosticsFileName)
                ? null
                : Path.Combine(ResolveOutputDirectory(persistentDataPath), DiagnosticsFileName);
        }

        public string ResolveReceiverDiagnosticsPath(string persistentDataPath)
        {
            return string.IsNullOrEmpty(ReceiverDiagnosticsFileName)
                ? null
                : Path.Combine(ResolveOutputDirectory(persistentDataPath),
                               ReceiverDiagnosticsFileName);
        }

        private static string StateDirectoryFromEnvironment()
        {
            string value = Environment.GetEnvironmentVariable(
                StateDirectoryEnvironmentVariable);
            return string.IsNullOrWhiteSpace(value)
                ? null
                : NormalizeStateDirectory(value, StateDirectoryEnvironmentVariable);
        }

        /// <summary>
        /// Absolute directory, or null for "unset".  Relative paths are rejected: the game
        /// process runs from a per-instance junction, so they have no stable meaning.
        /// </summary>
        public static string NormalizeStateDirectory(string value, string source)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }
            string trimmed = value.Trim();
            if (!Path.IsPathRooted(trimmed))
            {
                throw new PluginConfigException(
                    "state_directory '" + trimmed + "' in '" + source
                    + "' must be an absolute path");
            }
            return Path.GetFullPath(trimmed);
        }

        private static string SafeFullPath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return path;
            }
        }
    }

    public sealed class PluginConfigException : Exception
    {
        public PluginConfigException(string message) : base(message) { }
        public PluginConfigException(string message, Exception inner)
            : base(message, inner) { }
    }
}
