using System;
using HKRLReceiver.Core;
using UnityEngine;

namespace HKRLReceiver
{
    /// <summary>
    /// The loader-neutral bootstrap: builds the sink, the engine and the TCP server, and
    /// pumps them once per frame.
    ///
    /// The loader-specific entry point (see <see cref="HKRLReceiverMod"/>) only calls
    /// <see cref="Start"/>; swapping to a BepInEx <c>BaseUnityPlugin</c> would call the same
    /// methods from <c>Awake</c>/<c>Update</c>.
    /// </summary>
    public sealed class ReceiverPlugin
    {
        /// <summary>The live plugin, or null when the receiver is not running.</summary>
        public static ReceiverPlugin Active { get; private set; }

        private UnityInputSink _sink;
        private ReceiverEngine _engine;
        private NdjsonServer _server;
        private ReceiverRunner _runner;
        private HKRLSceneReset _reset;
        private Action<string> _log = _ => { };

        // Game-speed enforcement (``time_scale`` in the per-instance config).
        private float _timeScale = 1f;
        private long _speedFrames;
        private long _speedCorrections;

        // Frame on which the socket queue was last drained (see BeforeFsmUpdate/OnGameUpdate).
        private int _pumpedFrame = -1;

        public bool IsRunning => _server != null && _server.IsRunning;
        public ReceiverEngine Engine => _engine;
        public int BoundPort => _server?.BoundPort ?? 0;

        public void Start(PluginConfig config, Action<string> log)
        {
            _log = log ?? (_ => { });

            if (config == null || !config.Enabled)
            {
                _log("receiver disabled by config");
                return;
            }

            _timeScale = config.TimeScale;
            _sink = new UnityInputSink();

            // The reset sequence spans scene loads, during which the hero -- and so the
            // InputHandler hook that normally drives this plugin -- does not exist.  It
            // needs an object of its own that survives those loads.
            _runner = ReceiverRunner.Create(this);
            // The catalogue is a per-run diagnostic artifact, so it belongs with the
            // run's other files -- not in the Mods folder, where every run used to leave
            // one more 12 KB file behind.
            _reset = new HKRLSceneReset(
                _runner, _sink, _log,
                config.ResolveOutputDirectory(Application.persistentDataPath),
                config.StatueCatalogFileName);

            // The engine sends acks through the server; the server feeds the engine.  The
            // lambda reads _server at call time, by which point it is assigned.
            _engine = new ReceiverEngine(
                config.InstanceId,
                _sink,
                line => _server.Send(line),
                () => Time.realtimeSinceStartup,
                () => Time.frameCount,
                _log,
                _reset);

            _server = new NdjsonServer(
                _engine,
                new ReceiverOptions
                {
                    InstanceId = config.InstanceId,
                    Host = config.Host,
                    Port = config.Port,
                },
                _log);

            _server.Start();
            Active = this;

            if (config.AutoLoadSave && config.SaveSlot.HasValue)
            {
                _runner.AutoLoadSave(config.SaveSlot.Value, _log);
            }
            _log("receiver active: instance '" + config.InstanceId + "' listening on "
                 + config.Endpoint + " (config '"
                 + (config.ConfigPath ?? "<built-in defaults>") + "', statue catalogue '"
                 + config.StatueCatalogFileName + "')");
            if (_timeScale != 1f)
            {
                _log("game speed: Time.timeScale target " + _timeScale
                     + " while in gameplay (the observer samples on game time and stamps "
                     + "frames on the real clock, so the training side must pace decisions "
                     + "at game_speed = " + _timeScale + ")");
            }
        }

        /// <summary>
        /// Hold <c>Time.timeScale</c> at the configured multiplier while the game is in
        /// gameplay.
        ///
        /// <para>Called every frame from <see cref="ReceiverRunner"/>'s <c>LateUpdate</c>:
        /// the runner is the one object that exists in every scene, and a value written late
        /// in the frame is the one Unity turns into the next frame's delta time, so nothing
        /// the game does earlier in the frame can win.</para>
        ///
        /// <para>The guard is the observer's own sampling condition -- a gameplay scene that
        /// is not paused -- so the speed-up is on exactly while state frames are being
        /// produced, and a pause menu or a scene transition keeps the time scale it chose.
        /// A game that resets the scale itself (a hitstop, a menu) is corrected on the next
        /// gameplay frame; the correction count is reported at shutdown.</para>
        /// </summary>
        internal void EnforceGameSpeed()
        {
            if (_engine == null) return;
            float target = _timeScale;
            if (target == 1f || target <= 0f) return;
            GameManager gm = GameManager.instance;
            if (gm == null || gm.isPaused || !gm.IsGameplayScene()) return;
            _speedFrames++;
            if (Time.timeScale != target)
            {
                _speedCorrections++;
                Time.timeScale = target;
            }
        }

        /// <summary>
        /// Called once per frame from the MonoMod hook on <c>InputHandler.Update</c>, i.e. on
        /// the Unity main thread.  Drains the socket thread's queue and overlays the held
        /// buttons onto the game's input actions.
        /// </summary>
        public void OnGameUpdate(InputHandler handler)
        {
            if (_engine == null || _sink == null) return;
            _sink.Bind(handler);

            // Fallback drain only: normally <see cref="BeforeFsmUpdate"/> has already
            // drained this frame before any reader ran.  Draining again here would apply a
            // new press *after* the PlayMaker reader, and InControl's next poll would turn
            // that edge into a plain "held" before any fsm could see it -- the bug this
            // hook order fixes.
            if (_pumpedFrame != Time.frameCount) Pump();
            else _sink.WriteOverlay();
        }

        /// <summary>
        /// Called before every PlayMaker fsm update, on the Unity main thread.
        ///
        /// The game's only gameplay reader of the spell button is a PlayMaker action
        /// (<c>ListenForQuickCast</c>, on <c>inputActions.quickCast.WasPressed</c>), and in this build
        /// PlayMaker updates before <c>InputHandler.Update</c>.  Committing from the
        /// InputHandler hook alone therefore lands after that read, and InControl's next poll
        /// consumes the edge -- spells never fired.  Draining and committing here puts the
        /// button state in place first.  Jump/dash/attack are unaffected: the hero reads them
        /// directly, later in the frame.
        /// </summary>
        public void BeforeFsmUpdate()
        {
            if (_engine == null || _sink == null) return;
            _engine.PumpMainThread();
            _pumpedFrame = Time.frameCount;
            _sink.WriteOverlay();
        }

        /// <summary>
        /// Drain the queue and write the overlay, without rebinding the handler.
        ///
        /// Also called by <see cref="ReceiverRunner"/> while the hero is absent, so the
        /// receiver keeps answering across a scene change instead of going quiet.
        /// </summary>
        public void Pump()
        {
            if (_engine == null || _sink == null) return;
            _engine.PumpMainThread();
            _sink.WriteOverlay();
        }

        public void Stop()
        {
            if (_timeScale != 1f)
            {
                // Leave the process as we found it: a later run (or a manual session) must
                // not inherit a sped-up clock.
                Time.timeScale = 1f;
                _log("game speed: restored Time.timeScale = 1 (held " + _speedFrames
                     + " gameplay frames, corrected " + _speedCorrections + " times)");
            }
            if (_sink != null)
            {
                _sink.ReleaseAll();
            }
            if (_server != null)
            {
                _server.Stop();
                _server = null;
            }
            if (_engine != null)
            {
                _log("receiver stopping: " + _engine.Diagnostics());
                _engine = null;
            }
            if (_runner != null)
            {
                UnityEngine.Object.Destroy(_runner.gameObject);
                _runner = null;
            }
            _reset = null;
            _sink = null;
            Active = null;
        }
    }
}
