using System;
using System.Collections;
using UnityEngine;

namespace HKRLReceiver
{
    /// <summary>
    /// A persistent host for the receiver, and the reason it survives a scene change.
    ///
    /// The receiver's normal per-frame heartbeat is a MonoMod hook on
    /// <c>InputHandler.Update</c>.  <c>InputHandler</c> lives on the Knight, so the hook
    /// stops firing whenever the hero does not exist -- which is exactly what happens for
    /// the whole of a scene transition.  A reset spends most of its time in that state, so
    /// it cannot be driven from there.
    ///
    /// This component is created once, marked <c>DontDestroyOnLoad</c>, and does two jobs:
    ///
    /// * it hosts the reset coroutine (a coroutine runs off this object's own update, not
    ///   off the hook), and
    /// * while the hero is absent it drains the socket queue, so a command that arrives
    ///   mid-transition is handled rather than stranded in the queue.
    ///
    /// Whenever <c>InputHandler.Instance</c> exists the hook is authoritative and this
    /// deliberately does nothing: <see cref="UnityInputSink"/> depends on being written
    /// *after* InControl updates, which is an ordering only the hook can guarantee.
    /// </summary>
    internal sealed class ReceiverRunner : MonoBehaviour
    {
        private ReceiverPlugin _plugin;

        /// <summary>Create the runner, parented nowhere and surviving scene loads.</summary>
        public static ReceiverRunner Create(ReceiverPlugin plugin)
        {
            var go = new GameObject("HKRLReceiverRunner");
            UnityEngine.Object.DontDestroyOnLoad(go);
            ReceiverRunner runner = go.AddComponent<ReceiverRunner>();
            runner._plugin = plugin;
            return runner;
        }

        /// <summary>
        /// Load a save slot from the title screen using the game's own menu path
        /// (<c>GameManager.LoadGameFromUI</c>), with a direct
        /// <c>LoadGame</c> + <c>ContinueGame</c> fallback.  Runs on this persistent object's
        /// coroutine host, so neither keystrokes nor a menu UI interaction are needed.
        /// </summary>
        public void AutoLoadSave(int slot, Action<string> log)
        {
            StartCoroutine(AutoLoadSaveRoutine(slot, log));
        }

        private IEnumerator AutoLoadSaveRoutine(int slot, Action<string> log)
        {
            log?.Invoke("auto-load: waiting for the title screen (slot " + slot + ")");
            float deadline = Time.realtimeSinceStartup + 90f;
            while (Time.realtimeSinceStartup < deadline)
            {
                GameManager gm = GameManager.instance;
                if (gm != null && gm.ui != null && gm.inputHandler != null)
                {
                    break;
                }
                yield return null;
            }
            if (GameManager.instance == null)
            {
                log?.Invoke("auto-load: GameManager never appeared; not loading");
                yield break;
            }
            if (HeroController.instance != null && GameManager.instance.IsGameplayScene())
            {
                log?.Invoke("auto-load: already in gameplay; leaving the scene alone");
                yield break;
            }

            bool slotChecked = false;
            bool slotInUse = false;
            try
            {
                Platform.Current.IsSaveSlotInUse(slot, used =>
                {
                    slotInUse = used;
                    slotChecked = true;
                });
            }
            catch (Exception e)
            {
                log?.Invoke("auto-load: could not check save slot " + slot + ": " + e.Message);
            }
            float checkDeadline = Time.realtimeSinceStartup + 5f;
            while (!slotChecked && Time.realtimeSinceStartup < checkDeadline)
            {
                yield return null;
            }
            if (slotChecked && !slotInUse)
            {
                log?.Invoke("auto-load: save slot " + slot + " is empty; not loading");
                yield break;
            }

            // Let the title screen finish its own setup (camera/UI/audio) before starting
            // the transition the menu would normally start.
            yield return new WaitForSeconds(1f);

            bool started = false;
            try
            {
                GameManager.instance.LoadGameFromUI(slot);
                started = true;
                log?.Invoke("auto-load: GameManager.LoadGameFromUI(" + slot + ") started");
            }
            catch (Exception e)
            {
                log?.Invoke("auto-load: LoadGameFromUI failed (" + e.Message
                            + "); falling back to LoadGame + ContinueGame");
            }

            if (!started)
            {
                bool finished = false;
                bool loaded = false;
                try
                {
                    GameManager.instance.LoadGame(slot, didLoad =>
                    {
                        loaded = didLoad;
                        finished = true;
                    });
                }
                catch (Exception e)
                {
                    log?.Invoke("auto-load: LoadGame failed: " + e);
                    yield break;
                }
                float loadDeadline = Time.realtimeSinceStartup + 15f;
                while (!finished && Time.realtimeSinceStartup < loadDeadline)
                {
                    yield return null;
                }
                if (finished && loaded)
                {
                    GameManager.instance.ContinueGame();
                    log?.Invoke("auto-load: LoadGame(" + slot + ") loaded; ContinueGame started");
                }
                else
                {
                    log?.Invoke("auto-load: save slot " + slot + " did not load");
                    yield break;
                }
            }

            float gameplayDeadline = Time.realtimeSinceStartup + 90f;
            while (Time.realtimeSinceStartup < gameplayDeadline)
            {
                if (GameManager.instance != null && HeroController.instance != null
                    && GameManager.instance.IsGameplayScene())
                {
                    log?.Invoke("auto-load: gameplay reached in scene '"
                                + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name
                                + "'");
                    yield break;
                }
                yield return null;
            }
            log?.Invoke("auto-load: timed out waiting for gameplay after loading slot " + slot);
        }

        private void Update()
        {
            if (_plugin == null) return;
            // The hero is present, so the hook is running and doing this correctly.
            if (InputHandler.Instance != null) return;
            _plugin.Pump();
        }

        /// <summary>
        /// Hold the configured game speed.  Late in the frame, and outside the hero check:
        /// the multiplier has to be re-applied when the game resets it (a pause, a hitstop,
        /// a scene transition) even on frames where the input hook is authoritative.
        /// </summary>
        private void LateUpdate()
        {
            if (_plugin == null) return;
            _plugin.EnforceGameSpeed();
        }

        private void OnDestroy()
        {
            _plugin = null;
        }
    }
}
