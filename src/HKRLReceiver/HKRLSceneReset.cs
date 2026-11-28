using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HKRLReceiver.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace HKRLReceiver
{
    /// <summary>
    /// The game half of a reset: put the knight back at the start of the requested fight,
    /// whatever the previous episode was doing.
    ///
    /// Everything it does is the game's own mechanism, not a reimplementation:
    ///
    /// * starting a fight mirrors the statue's <see cref="BossChallengeUI.LoadBoss"/> *and*
    ///   the "Change Scene" state of the statue's own PlayMaker FSM -- the routine that
    ///   runs when a level is picked.  The load-bearing line is
    ///   <see cref="BossSceneController.SetupEvent"/>: the arena's controller reads it in
    ///   <c>Awake</c> to decide whether it is a pantheon sequence or a standalone practice
    ///   fight.  Leaving it unset is what makes the game try to treat the scene as part of
    ///   a sequence;
    /// * abandoning a fight is <see cref="BossSceneController.DoDreamReturn"/> -- the same
    ///   return path the pause menu's Exit and the knight's death use.
    ///
    /// <b>No round trip through the Hall of Gods.</b>  The statue was never what loaded the
    /// arena: <c>LoadBoss</c> hands the real load to PlayMaker scene data, and the receiver
    /// has always started the transition itself.  What the old sequence did was *return to
    /// <c>GG_Workshop</c> first*, only to find the statue there and load straight back out --
    /// one entire scene load and fade per episode that bought nothing, because the statue is
    /// where the scene names live, not where the fight is.
    ///
    /// The receiver now learns that statue data once, caches it, and afterwards goes from
    /// the arena it is in to the arena it wants.  Reloading the scene is still
    /// <see cref="GameManager.BeginSceneTransition"/>: the arena's own "Dream Entry" FSM
    /// does the arrival (full health, control, the GG transition) exactly as it does when
    /// the knight comes from the statue room.
    ///
    /// The old road is kept for the two cases where it is the right one:
    ///
    /// * the cache is cold -- the first reset of a process, which is in the Hall of Gods
    ///   anyway, because that is where the save loads; and
    /// * the game is already returning to the Hall of Gods (the knight died, or a boss
    ///   defeat started the return).  Fighting that return would fight the game, so the
    ///   receiver lets it finish and enters from the workshop.
    ///
    /// <b>Entry gate.</b>  <c>door_dreamEnter</c> is what the game's own
    /// <c>BossSequenceController</c> and every statue ("Change Scene") use for this
    /// dream-scene hop.  Each <c>entering</c> phase logs the active scene and every
    /// <see cref="TransitionPoint"/> in the arena by name, so the real gate name can be read
    /// off in one run if a live build ever moves it.
    ///
    /// The whole sequence is bounded by the command's own timeout; every wait checks it, so
    /// a game that will not cooperate produces a `rejected` ack rather than hanging the
    /// environment.
    /// </summary>
    internal sealed class HKRLSceneReset : IResetHandler
    {
        /// <summary>The Hall of Gods room; every statue, and therefore every arena's name,
        /// lives here.</summary>
        public const string WorkshopScene = "GG_Workshop";

        /// <summary>
        /// Legacy single-instance catalogue name beside <c>HKRLReceiver.json</c>.  A
        /// per-instance configuration supplies its own name, so two processes never write
        /// the same catalogue file.
        /// </summary>
        public const string StatueCatalogFileName = "hk_rl_statues.json";

        /// <summary>
        /// The dream-scene entry gate.  <c>BossSequenceController</c> uses this same name
        /// when it moves the knight from one Godhome arena to the next, and so does every
        /// statue's "Change Scene" state.
        /// </summary>
        private const string EntryGateName = "door_dreamEnter";

        /// <summary>
        /// The FSM event a statue's fight ends on, sent by
        /// <see cref="BossSceneController.DoDreamReturn"/> to return to the workshop.
        /// <c>LoadBoss</c> sets exactly this.
        /// </summary>
        private const string DreamReturnEvent = "DREAM RETURN";

        /// <summary>
        /// Upper bound on waiting for the knight's own hit reaction (or the game's own
        /// return) before acting.  It is an upper bound, not a fixed delay: a live, settled
        /// knight is acted on at once, and a knight that stays in a strange state cannot
        /// hold the reset open.
        /// </summary>
        private const float AutoReturnGraceSeconds = 0.75f;

        /// <summary>
        /// What a reset needs to know about one boss arena, learned once from the statue
        /// that names it and reused for every later reset.  <see cref="BossScene"/> is a
        /// ScriptableObject asset, so the reference survives leaving the workshop even
        /// though the statue does not.
        /// </summary>
        private static readonly Dictionary<string, BossTarget> Targets =
            new Dictionary<string, BossTarget>(StringComparer.Ordinal);

        /// <summary>
        /// <c>BossSceneController.doTransition</c> is private.  Turning it off suppresses the
        /// transition prefab and its GG TRANSITION events -- the white wipe every Godhome
        /// scene reload otherwise plays.  The arena still loads and still sets
        /// <c>HasTransitionedIn</c>; only the visual is skipped.
        /// </summary>
        private static readonly FieldInfo DoTransitionField =
            typeof(BossSceneController).GetField(
                "doTransition", BindingFlags.Instance | BindingFlags.NonPublic);

        private static void DisableBossSceneTransition(BossSceneController controller)
        {
            controller.doTransitionIn = false;
            controller.doTransitionOut = false;
            try
            {
                if (DoTransitionField != null)
                {
                    DoTransitionField.SetValue(controller, false);
                    return;
                }
            }
            catch (Exception)
            {
                // Fall through to the prefab-null fallback.
            }
            // If the private field ever changes name, the null prefab still stops the
            // instantiate; Start logs its own "no transition prefab" error, which is louder
            // than a silent white flash but does not stop the load.
            controller.transitionPrefab = null;
        }

        /// <summary>
        /// Hide the persistent camera-fade overlay.  The Godhome entry choreography still
        /// requests <c>FADE SCENE IN</c>; that FSM animates a full-screen renderer, and on a
        /// dream-scene reload it is the white wipe.  The fade is cosmetic for training (the
        /// agent reads state, not pixels), so disabling its renderers removes the flash
        /// without touching the load, the hero state, or the arena's own entry.
        /// </summary>
        private static void HideCameraFade()
        {
            try
            {
                GameCameras cameras = GameCameras.instance;
                if (cameras == null || cameras.cameraFadeFSM == null)
                {
                    return;
                }
                foreach (Renderer renderer in
                         cameras.cameraFadeFSM.GetComponentsInChildren<Renderer>(true))
                {
                    renderer.enabled = false;
                }
            }
            catch (Exception)
            {
                // A suppressed visual is never allowed to fail a reset.
            }
        }

        private readonly MonoBehaviour _host;
        private readonly IInputSink _sink;
        private readonly Action<string> _log;
        private readonly string _pluginDirectory;
        private readonly string _statueCatalogFileName;

        private bool _busy;

        /// <summary>Last catalogue written, so an episode does not rewrite an identical file.</summary>
        private static string _lastCatalog;

        public HKRLSceneReset(MonoBehaviour host, IInputSink sink, Action<string> log,
                              string pluginDirectory, string statueCatalogFileName = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _log = log ?? (_ => { });
            _pluginDirectory = pluginDirectory;
            _statueCatalogFileName = string.IsNullOrEmpty(statueCatalogFileName)
                ? StatueCatalogFileName
                : statueCatalogFileName;
        }

        public bool IsBusy => _busy;

        public void BeginReset(
            ResetRequest request,
            Action<string> onPhase,
            Action onComplete,
            Action<string> onFailure)
        {
            if (_busy)
            {
                onFailure("reset_in_progress");
                return;
            }
            if (_host == null || !_host.isActiveAndEnabled)
            {
                onFailure("receiver_not_running");
                return;
            }

            _busy = true;
            _host.StartCoroutine(Sequence(request, onPhase, onComplete, onFailure));
        }

        // ------------------------------------------------------------------ the sequence

        private IEnumerator Sequence(
            ResetRequest request,
            Action<string> onPhase,
            Action onComplete,
            Action<string> onFailure)
        {
            var outcome = new Outcome();
            float deadline = Time.realtimeSinceStartup + Mathf.Max(1f, request.TimeoutSeconds);

            try
            {
                onPhase(ResetPhases.Releasing);
                _sink.ReleaseAll();
                yield return null;

                BossTarget target = ResolveTarget(request);

                if (target == null || NeedsReturnToWorkshop())
                {
                    // One road for two cases: the statue data is not known yet (and the
                    // only place to read it is the room the statues stand in), or the game
                    // is already going there (a death).  A settled, alive knight in an
                    // arena never takes this road.
                    //
                    // The abandoning phase is reported only when there is a fight to end.
                    // A first reset that arrives in the Hall of Gods has nothing to
                    // abandon; it only has to read the statues that are standing there.
                    if (NeedsReturnToWorkshop() || BossSceneController.Instance != null)
                    {
                        onPhase(ResetPhases.Abandoning);
                        yield return AbandonFight(deadline, outcome);
                    }

                    if (outcome.Failure == null)
                    {
                        onPhase(ResetPhases.WorkshopReady);
                        yield return WaitForWorkshopReady(deadline, outcome);
                    }

                    if (outcome.Failure == null && target == null)
                    {
                        target = ResolveTarget(request);
                        if (target == null)
                        {
                            LogStatues();
                            outcome.Failure = "unknown_boss_scene:" + request.Scene;
                        }
                    }
                }
                else
                {
                    // Warm cache, and the game is not returning: wait out the hit reaction
                    // that may have ended the episode this frame (bounded), then load the
                    // target directly from the arena we are already standing in.
                    //
                    // The readiness gate is not decoration.  On the very first reset the
                    // save is still being loaded into the Hall of Gods, and the hero is not
                    // yet standing (isHeroInPosition is false until the entry choreography
                    // finishes).  Loading then would start a second transition before the
                    // first has handed the knight over; the arena would be entered without
                    // a settled hero and the game would fall back to the workshop.
                    yield return WaitUntilSettled(deadline);
                    yield return WaitUntil(
                        ReadyToLoad,
                        deadline,
                        outcome,
                        "hero_not_ready");
                }

                if (outcome.Failure == null)
                {
                    onPhase(ResetPhases.Entering);
                    yield return EnterFight(target, request, deadline, outcome);
                }
            }
            finally
            {
                _busy = false;
            }

            if (outcome.Failure != null)
            {
                _log("reset " + request.RequestId + " failed: " + outcome.Failure);
                onFailure(outcome.Failure);
                yield break;
            }

            // Belt and braces alongside the engine's own release: the new fight must start
            // with nothing held, whatever the last episode left behind.
            _sink.ReleaseAll();
            RestoreHud();
            HideCameraFade();
            _log("reset " + request.RequestId + ": fight live");
            onComplete();
        }

        /// <summary>
        /// Whether the game is already on its way back to the Hall of Gods, or the knight is
        /// dead and will never be usable without that return.
        ///
        /// <para>A running transition is the game's own return (death or boss defeat): it
        /// must finish, because issuing a second load into a half-loaded scene is dropped
        /// on the floor by <c>BeginSceneTransitionRoutine</c>.  A dead knight without one
        /// yet is left to the same path -- <see cref="AbandonFight"/> sends the same
        /// <c>DREAM RETURN</c> the death path does.</para>
        ///
        /// <para>A live knight, recoiling or not, is the damage-termination case: nothing
        /// will return on its own, and nothing needs to -- the arena can simply be
        /// reloaded.</para>
        /// </summary>
        private static bool NeedsReturnToWorkshop()
        {
            if (InTransition()) return true;
            return HeroIsDeadOrDying();
        }

        /// <summary>
        /// Whether the knight is dead, dying, or already gone.
        ///
        /// <para><c>cState.dead</c> alone is not enough: the producer's own
        /// <c>player_dead</c> is raised when <c>HeroController.OnDeath</c> fires, which is
        /// early in the death animation, while <c>cState.dead</c> is set later.  A reset
        /// arriving in that window must not reload the arena -- the death coroutine lives on
        /// the persistent hero and finishes its own return afterwards, which would take the
        /// knight to the workshop behind the reset's back.  Health reaching zero is the
        /// signal that cannot lag: it is what <c>OnDeath</c> itself keys on.</para>
        /// </summary>
        private static bool HeroIsDeadOrDying()
        {
            HeroController hero = HeroController.instance;
            if (hero == null) return true;
            if (hero.cState.dead || hero.cState.hazardDeath) return true;
            PlayerData data = GameManager.instance != null ? GameManager.instance.playerData : null;
            return data != null && data.GetInt("health") <= 0;
        }

        /// <summary>
        /// Whether the game is in a state where a scene load will land: no transition in
        /// flight, a live hero who has finished arriving in the current scene, and -- when
        /// the knight is in the Hall of Gods -- input accepted.  That last part is the same
        /// gate the old workshop wait used, for the same reason: the game is still loading
        /// the save when the first reset arrives, and a transition started underneath that
        /// load strands the arena without a settled knight.
        /// </summary>
        private static bool ReadyToLoad()
        {
            if (InTransition()) return false;
            if (HeroIsDeadOrDying()) return false;
            HeroController hero = HeroController.instance;
            if (!hero.isHeroInPosition) return false;
            if (ActiveSceneName() != WorkshopScene) return true;
            return InputHandler.Instance != null && InputHandler.Instance.acceptingInput;
        }

        /// <summary>
        /// Wait out the hit reaction before a scene load, so the new arena's intro does not
        /// inherit a recoil animation.  The recoil is short and the environment's own reset
        /// usually arrives after it; this is the case where it does not.  Bounded by the
        /// same short grace the return path uses -- the transition takes control of the
        /// knight anyway, so a stuck hero must not hold the reset open.
        /// </summary>
        private static IEnumerator WaitUntilSettled(float deadline)
        {
            float graceUntil = Mathf.Min(deadline, Time.realtimeSinceStartup + AutoReturnGraceSeconds);
            while (Time.realtimeSinceStartup < graceUntil)
            {
                HeroController hero = HeroController.instance;
                if (hero == null || !hero.cState.recoiling) yield break;
                yield return null;
            }
        }

        /// <summary>
        /// End the fight in progress and wait until the knight is standing in the workshop.
        /// Only used when the statue data must be read, or when the game is already
        /// returning; the normal reset never calls it.
        /// </summary>
        private IEnumerator AbandonFight(float deadline, Outcome outcome)
        {
            float graceUntil = Mathf.Min(deadline, Time.realtimeSinceStartup + AutoReturnGraceSeconds);
            while (BossSceneController.Instance != null
                   && Time.realtimeSinceStartup < graceUntil
                   && WaitBeforeForcingReturn())
            {
                yield return null;
            }

            if (BossSceneController.Instance != null)
            {
                _log("reset: ending the boss fight in progress");
                try
                {
                    BossSceneController.Instance.DoDreamReturn();
                }
                catch (Exception ex)
                {
                    _log("reset: DoDreamReturn threw: " + ex.Message);
                }
            }

            yield return WaitUntil(
                () => BossSceneController.Instance == null
                      && !InTransition()
                      && ActiveSceneName() == WorkshopScene,
                deadline,
                outcome,
                "not_in_" + WorkshopScene);
        }

        /// <summary>
        /// Whether the game is already leaving the arena, or the hero is still in the
        /// reaction to the hit that ended the episode.
        ///
        /// <para>A dead hero means the game's own death return is starting, and a running
        /// transition means one is in flight: forcing <c>DoDreamReturn</c> then would fight
        /// it.  A live, settled knight means nothing will ever return on its own -- that is
        /// the damage-termination case, and it is why the fallback no longer burns the whole
        /// grace every episode.  The hurt/recoil state is waited out because the return is
        /// sent into a hero that should already be back in control.</para>
        ///
        /// <para>The grace deadline still bounds all of this, so a hero that stays in a
        /// strange state cannot hold the reset open.</para>
        /// </summary>
        private static bool WaitBeforeForcingReturn()
        {
            if (InTransition()) return true;
            if (HeroIsDeadOrDying()) return true;
            HeroController hero = HeroController.instance;
            return hero != null && hero.cState.recoiling;
        }

        /// <summary>The knight is back in the workshop, alive and taking input.</summary>
        private IEnumerator WaitForWorkshopReady(float deadline, Outcome outcome)
        {
            yield return WaitUntil(
                () => ActiveSceneName() == WorkshopScene
                      && !InTransition()
                      && HeroController.instance != null
                      && !HeroController.instance.cState.dead
                      && InputHandler.Instance != null
                      && InputHandler.Instance.acceptingInput,
                deadline,
                outcome,
                "hero_not_ready");
        }

        /// <summary>
        /// Load the target arena, from wherever the knight is.
        ///
        /// The transition is the game's own: <c>BeginSceneTransition</c> with the gate the
        /// sequence controller and the statues use, and <c>PreventCameraFadeOut</c> as every
        /// dream/Godhome transition in the assembly sets it.  <c>BeginSceneTransitionRoutine</c>
        /// otherwise fades the camera out and depends on the *destination* scene fading it
        /// back in, so a hand-rolled transition can strand the screen black.  A boss arena
        /// has its own GG transition effect, so the arena owns the visual.
        /// </summary>
        private IEnumerator EnterFight(
            BossTarget target, ResetRequest request, float deadline, Outcome outcome)
        {
            int level = request.Level;
            string sceneName = target.SceneForLevel(level);
            if (string.IsNullOrEmpty(sceneName))
            {
                outcome.Failure = "boss_scene_has_no_tier:" + target.RequestedScene;
                yield break;
            }
            if (!Application.CanStreamedLevelBeLoaded(sceneName))
            {
                outcome.Failure = "scene_not_loadable:" + sceneName;
                yield break;
            }

            // Mirror the statue's own "Change Scene" state, in its order.  The statue
            // clears the soul vessel on the way in, so a fresh fight starts with an empty
            // one; the arena's "Dream Entry" FSM refills the masks itself.  Neither call is
            // required for the load to work, so a failure here must never fail a reset.
            try
            {
                HeroController hero = HeroController.instance;
                if (hero != null) hero.ClearMPSendEvents();
            }
            catch (Exception ex)
            {
                _log("reset: ClearMPSendEvents threw: " + ex.Message);
            }

            // The arena's "Dream Return" FSM reads these to decide where a finished fight
            // goes.  The statue's FSM sets them on the way in; a direct load has to too.
            GameManager.instance.playerData.SetString("dreamReturnScene", WorkshopScene);
            if (!string.IsNullOrEmpty(target.ReturnGate))
            {
                GameManager.instance.playerData.SetString("bossReturnEntryGate", target.ReturnGate);
            }
            StaticVariableList.SetValue("bossSceneToLoad", sceneName);
            if (target.BossScene != null)
            {
                BossStatueLoadManager.RecordBossScene(target.BossScene);
            }

            BossSceneController.SetupEvent = self =>
            {
                self.BossLevel = level;
                self.DreamReturnEvent = DreamReturnEvent;
                // Training reloads the same arena many times while a human or the eval
                // window watches; the Godhome transition is a white flash that adds no
                // game state.  Keep the load, drop the wipe.
                DisableBossSceneTransition(self);
                HideCameraFade();
                self.OnBossSceneComplete += () => self.DoDreamReturn();
            };

            // A reload of the scene the knight is already in keeps the *old* arena's
            // controller alive until its unload, and that one has already transitioned in.
            // Requiring a different instance is what makes "live" mean the new arena rather
            // than the one being replaced.
            BossSceneController previous = BossSceneController.Instance;
            string from = ActiveSceneName();
            _log("reset: entering '" + sceneName + "' (level " + level + ") from '" + from +
                 "'" + (from == WorkshopScene ? " via statue '" + target.StatueName + "'" : " directly"));

            GameManager.instance.BeginSceneTransition(new GameManager.SceneLoadInfo
            {
                SceneName = sceneName,
                EntryGateName = EntryGateName,
                EntryDelay = 0.0f,
                // Custom (-1) skips the Godhome loading visualization; the arena's own
                // transition prefab is disabled in SetupEvent above.  No white screen.
                Visualization = GameManager.SceneLoadVisualizations.Custom,
                PreventCameraFadeOut = true,
                WaitForSceneTransitionCameraFade = false,
                AlwaysUnloadUnusedAssets = true,
            });

            // "Live" means what the game means by it: the arena has transitioned in *and*
            // the hero has finished entering the scene.  HasTransitionedIn alone is set at
            // the end of BossSceneController.Start, before the hero's entering choreography
            // (which is where FadeSceneIn lives) has run -- so on it alone the fight can be
            // reported live while the screen is still fading.
            //
            // isHeroInPosition is the flag that cannot be stale: HeroController.LeaveScene
            // clears it at the start of every transition and the entry choreography sets it
            // again on arrival.  HasFinishedEnteringScene and acceptingInput on their own can
            // still hold last scene's values, which is exactly how a reload of the arena the
            // knight is already in could be mistaken for the new fight.
            yield return WaitUntil(
                () =>
                {
                    // The entry's FADE SCENE IN can enable the overlay again; keep the
                    // Godhome white wipe hidden for the whole entry, not just at its ends.
                    HideCameraFade();
                    return BossSceneController.Instance != null
                           && BossSceneController.Instance != previous
                           && BossSceneController.Instance.HasTransitionedIn
                           && HeroController.instance != null
                           && HeroController.instance.isHeroInPosition
                           && !HeroController.instance.cState.dead
                           && !InTransition()
                           && GameManager.instance.HasFinishedEnteringScene
                           && InputHandler.Instance != null
                           && InputHandler.Instance.acceptingInput;
                },
                deadline,
                outcome,
                "fight_never_started");

            // Whether that worked or not, say which gates the arena actually has.
            LogSceneGates();
        }

        /// <summary>
        /// Log the active scene and every <see cref="TransitionPoint"/> in it.
        ///
        /// <c>door_dreamEnter</c> is the gate name the game's own sequence controller and
        /// the statues use for this dream-scene hop, but the statue path that loads an
        /// arena is PlayMaker scene data, so it cannot be read off in general.  If a reset
        /// lands the knight somewhere unexpected, this is the line that says what the
        /// alternative was -- and the game logs its own "No entry point found with the name
        /// ..." error alongside.
        /// </summary>
        private void LogSceneGates()
        {
            string active = ActiveSceneName();
            _log("reset: in scene '" + active + "', expecting gate '" + EntryGateName + "'");
            var names = new List<string>();
            // The static list is only populated once a TransitionPoint has registered, so it
            // is legitimately null on a scene with none.
            List<TransitionPoint> gates = TransitionPoint.TransitionPoints;
            if (gates != null)
            {
                foreach (TransitionPoint gate in gates)
                {
                    if (gate == null) continue;
                    if (gate.gameObject.scene.name != active) continue;
                    names.Add(gate.name);
                }
            }
            names.Sort(StringComparer.Ordinal);
            _log("reset: gates in '" + active + "': " +
                 (names.Count > 0 ? string.Join(", ", names) : "(none)"));
        }

        // -------------------------------------------------------------------- helpers

        /// <summary>Poll <paramref name="ready"/> until it holds or the deadline passes.</summary>
        private static IEnumerator WaitUntil(
            Func<bool> ready, float deadline, Outcome outcome, string failure)
        {
            while (Time.realtimeSinceStartup < deadline)
            {
                if (ready()) yield break;
                yield return null;
            }
            if (!ready()) outcome.Failure = failure;
        }

        /// <summary>
        /// Ask the game's own HUD to come back in.
        ///
        /// The masks/soul readout is an FSM on <see cref="GameCameras.hudCanvas"/>: the
        /// statue's challenge UI sends "OUT" when it opens and "IN" when it closes.  A
        /// reset starts the arena scene directly, so that close never runs and the HUD
        /// stays hidden although the fight is live.  Sending the same "IN" the game's own
        /// UI sends restores it.  This is cosmetic: a failure here must never fail a reset.
        /// </summary>
        private void RestoreHud()
        {
            try
            {
                GameCameras cameras = GameCameras.instance;
                if (cameras == null || cameras.hudCanvas == null)
                {
                    _log("reset: HUD restore skipped (GameCameras unavailable)");
                    return;
                }
                if (cameras.hudCamera != null && !cameras.hudCamera.gameObject.activeSelf)
                {
                    cameras.hudCamera.gameObject.SetActive(true);
                }
                FSMUtility.SendEventToGameObject(cameras.hudCanvas, "IN");
                _log("reset: HUD restored");
            }
            catch (Exception e)
            {
                _log("reset: HUD restore failed: " + e.Message);
            }
        }

        /// <summary>
        /// Find the arena for <paramref name="request"/>: from the cache if it has been
        /// learned, otherwise from the statues -- which exist only in
        /// <see cref="WorkshopScene"/>.
        /// </summary>
        private BossTarget ResolveTarget(ResetRequest request)
        {
            if (string.IsNullOrEmpty(request.Scene)) return null;

            if (Targets.TryGetValue(request.Scene, out BossTarget cached))
            {
                return cached;
            }
            if (ActiveSceneName() != WorkshopScene) return null;

            WriteStatueCatalog();

            BossStatue statue = FindStatue(request.Scene, out bool dream);
            if (statue == null) return null;

            BossScene bossScene = dream ? statue.dreamBossScene : statue.bossScene;
            if (bossScene == null) return null;

            // A statue can carry both a regular and a dream version; because the request
            // named one of their scenes, say which one is wanted.  LoadBoss reads this back
            // through UsingDreamVersion.
            try
            {
                statue.SetDreamVersion(dream, useAltStatue: false, doAnim: false);
            }
            catch (Exception ex)
            {
                _log("reset: SetDreamVersion threw: " + ex.Message);
            }

            string gate = statue.dreamReturnGate != null ? statue.dreamReturnGate.name : null;
            var target = new BossTarget
            {
                RequestedScene = request.Scene,
                StatueName = statue.name,
                ReturnGate = gate,
                BossScene = bossScene,
                Tier1 = bossScene.Tier1Scene,
                Tier2 = bossScene.Tier2Scene,
                Tier3 = bossScene.Tier3Scene,
            };
            Targets[request.Scene] = target;
            _log("reset: resolved '" + request.Scene + "' via statue '" + statue.name +
                 "' (tiers: " + target.Tier1 + ", " + target.Tier2 + ", " + target.Tier3 +
                 "; return gate: " + (gate ?? "-") + ")");
            return target;
        }

        private static BossStatue FindStatue(string sceneName, out bool dream)
        {
            dream = false;
            if (string.IsNullOrEmpty(sceneName)) return null;

            foreach (BossStatue statue in UnityEngine.Object.FindObjectsOfType<BossStatue>())
            {
                if (statue == null) continue;
                if (statue.bossScene != null && statue.bossScene.sceneName == sceneName)
                {
                    dream = false;
                    return statue;
                }
                if (statue.dreamBossScene != null && statue.dreamBossScene.sceneName == sceneName)
                {
                    dream = true;
                    return statue;
                }
            }
            return null;
        }

        /// <summary>
        /// The name of the scene the game currently has active.
        ///
        /// Fully qualified on purpose: this assembly also references <c>Assembly-CSharp</c>,
        /// which declares its *own* global-namespace <c>SceneManager</c> (the game's area
        /// manager, <c>GameManager.sm</c>).  A global-namespace type beats one brought in by
        /// a <c>using</c>, so the unqualified name would silently bind to the wrong one.
        /// </summary>
        private static string ActiveSceneName()
        {
            return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        }

        private static bool InTransition()
        {
            GameManager gm = GameManager.instance;
            return gm != null && gm.IsInSceneTransition;
        }

        /// <summary>
        /// Log every statue in the room.  A failure to resolve a scene name is the likeliest
        /// reset failure and the hardest to guess at, so the answer is put in the log rather
        /// than left to a second run.
        /// </summary>
        private void LogStatues()
        {
            foreach (string line in DescribeStatues())
            {
                _log("reset: statue " + line);
            }
        }

        private static List<string> DescribeStatues()
        {
            var lines = new List<string>();
            foreach (BossStatue statue in UnityEngine.Object.FindObjectsOfType<BossStatue>())
            {
                if (statue == null) continue;
                string regular = statue.bossScene != null ? statue.bossScene.sceneName : null;
                string dream = statue.dreamBossScene != null ? statue.dreamBossScene.sceneName : null;
                lines.Add("'" + statue.name + "' regular=" + (regular ?? "-") +
                          " dream=" + (dream ?? "-"));
            }
            return lines;
        }

        /// <summary>
        /// Write the scene names of every statue to this instance's catalogue file beside
        /// the plugin.  Arena scene names are assets, not code, so this is the only honest way
        /// for anyone to learn what to put in a reset config -- and writing it costs
        /// nothing, because resolving a target has already put the knight in the room with
        /// them.
        /// </summary>
        private void WriteStatueCatalog()
        {
            if (string.IsNullOrEmpty(_pluginDirectory)) return;
            try
            {
                var bosses = new JArray();
                foreach (BossStatue statue in UnityEngine.Object.FindObjectsOfType<BossStatue>())
                {
                    if (statue == null) continue;
                    if (statue.bossScene != null)
                        bosses.Add(DescribeBossScene(statue, statue.bossScene, dream: false));
                    if (statue.dreamBossScene != null)
                        bosses.Add(DescribeBossScene(statue, statue.dreamBossScene, dream: true));
                }

                var payload = new JObject
                {
                    ["written_at"] = DateTime.UtcNow.ToString("o"),
                    ["scene"] = WorkshopScene,
                    ["bosses"] = bosses,
                };
                string json = payload.ToString(Formatting.Indented);
                if (json == _lastCatalog) return;

                string path = Path.Combine(_pluginDirectory, _statueCatalogFileName);
                File.WriteAllText(path, json);
                _lastCatalog = json;
                _log("reset: wrote " + bosses.Count + " boss entries to " + path);
            }
            catch (Exception ex)
            {
                _log("reset: could not write the statue catalogue: " + ex.Message);
            }
        }

        private static JObject DescribeBossScene(BossStatue statue, BossScene scene, bool dream)
        {
            var tiers = new JArray();
            string tier1 = scene.Tier1Scene;
            string tier2 = scene.Tier2Scene;
            string tier3 = scene.Tier3Scene;
            tiers.Add(tier1);
            if (tier2 != tier1) tiers.Add(tier2);
            if (tier3 != tier2 && tier3 != tier1) tiers.Add(tier3);

            BossStatue.Completion state = dream ? statue.DreamStatueState : statue.StatueState;
            return new JObject
            {
                ["statue"] = statue.name,
                ["version"] = dream ? "dream" : "regular",
                ["scene"] = scene.sceneName,
                ["tiers"] = tiers,
                ["return_gate"] = statue.dreamReturnGate != null ? statue.dreamReturnGate.name : null,
                ["name_key"] = dream ? statue.dreamBossDetails.nameKey : statue.bossDetails.nameKey,
                ["unlocked"] = state.isUnlocked,
                ["always_unlocked"] = dream ? statue.isAlwaysUnlockedDream : statue.isAlwaysUnlocked,
            };
        }

        /// <summary>
        /// What a reset needs to know about one arena: its tier scenes and where a finished
        /// fight returns to.  All of it comes from the statue in the Hall of Gods, once.
        /// </summary>
        private sealed class BossTarget
        {
            public string RequestedScene;
            public string StatueName;
            public string ReturnGate;
            public BossScene BossScene;
            public string Tier1;
            public string Tier2;
            public string Tier3;

            /// <summary>The scene to load for a Hall of Gods attunement tier.</summary>
            public string SceneForLevel(int level)
            {
                switch (level)
                {
                    case 0: return Tier1;
                    case 1: return Tier2;
                    case 2: return Tier3;
                    default: return RequestedScene;
                }
            }
        }

        /// <summary>Mutable failure slot shared between the sequence and its wait helpers.</summary>
        private sealed class Outcome
        {
            public string Failure;
        }
    }
}
