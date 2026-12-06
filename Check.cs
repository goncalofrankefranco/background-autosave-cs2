// Optional in-game integration check. Build separately from the player mod.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using Game;
using Game.Assets;
using Game.Modding;
using Game.PSI.PdxSdk;
using Game.SceneFlow;
using Game.Settings;
using Game.Simulation;
using Game.UI.Menu;
using HarmonyLib;
using Unity.Entities;

namespace BackgroundAutosaveCheck
{
    public sealed class Check : IMod
    {
        static readonly string Marker = Path.Combine(Path.GetTempPath(), "BackgroundAutosave.run-once");
        static readonly string Result = Path.Combine(Path.GetTempPath(), "BackgroundAutosave.check.txt");
        static ILocalAssetDatabase scratch;

        public void OnLoad(UpdateSystem updateSystem)
        {
            if (!File.Exists(Marker)) return;
            File.Delete(Marker);
            File.WriteAllText(Result, "Waiting for main menu.\n");
            GameManager.instance.onGameLoadingComplete += Ready;
        }

        public void OnDispose() { GameManager.instance.onGameLoadingComplete -= Ready; }

        static bool UseScratch(ref ILocalAssetDatabase __result) { __result = scratch; return false; }
        static bool SkipPointer() { return false; }

        static async void Ready(Purpose purpose, GameMode mode)
        {
            if (mode != GameMode.MainMenu) return;
            var gm = GameManager.instance;
            gm.onGameLoadingComplete -= Ready;
            var hooks = new Harmony("local.cs2.backgroundautosave.check");
            var world = World.DefaultGameObjectInjectionWorld;
            var autosave = world.GetExistingSystemManaged<AutoSaveSystem>();
            bool wasEnabled = autosave.Enabled;
            try
            {
                await Task.Yield();
                while (gm.isGameLoading) await Task.Yield();
                var check = AccessTools.TypeByName("CS2MultiplayerMod.Game.ModsCheck");
                if (check != null)
                {
                    var supported = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>),
                        AccessTools.Method(check, "IsSupportedName"));
                    var localOnly = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>),
                        AccessTools.Method(check, "IsClientOnlyName"));
                    if (!supported("BackgroundAutosave") || !supported("BackgroundAutosave.dll") ||
                        supported("BackgroundAutosaveCheck") || localOnly("BackgroundAutosave"))
                        throw new Exception("Multiplayer compatibility registration failed.");
                }
                var source = AssetDatabase.user.GetAssets(default(SearchFilter<SaveGameMetadata>))
                    .Where(s => s.isValidSaveGame && !s.target.autoSave).OrderByDescending(s => s.target.population).First();
                // All test autosaves and retention queries go to an empty, disposable asset database.
                scratch = AssetDatabase.GetTransient();
                hooks.Patch(AccessTools.Method(typeof(AutoSaveSystem), "GetAutoSaveDatabaseTarget"),
                    prefix: new HarmonyMethod(typeof(Check), "UseScratch"));
                var skip = new HarmonyMethod(typeof(Check), "SkipPointer");
                hooks.Patch(AccessTools.PropertySetter(typeof(UserState), "lastSaveGameMetadata"), prefix: skip);
                hooks.Patch(AccessTools.Method(typeof(Launcher), "SaveLastSaveMetadata"), prefix: skip);
                autosave.Enabled = false;
                File.AppendAllText(Result, "Loading local city read-only.\n");
                if (!await gm.Load(GameMode.Game, Purpose.LoadGame, source)) throw new Exception("Source load failed.");
                var sim = world.GetExistingSystemManaged<SimulationSystem>();
                var menu = world.GetExistingSystemManaged<MenuUISystem>();
                var enabled = AccessTools.Field(AccessTools.TypeByName("BackgroundAutosave.Mod"), "enabled");
                if (!(bool)enabled.GetValue(null)) throw new Exception("The player mod is inactive.");
                sim.selectedSpeed = 1;
                await Measure(autosave, sim, "Warmup");
                enabled.SetValue(null, false);
                try { await Measure(autosave, sim, "Stock"); }
                finally { enabled.SetValue(null, true); }
                uint before = sim.frameIndex;
                await Measure(autosave, sim, "Background");
                uint after = sim.frameIndex;
                var saved = scratch.GetAssets(default(SearchFilter<SaveGameMetadata>))
                    .OrderByDescending(s => s.target.lastModified).First();
                string name = saved.target.cityName;
                if (!saved.target.autoSave || !saved.isValidSaveGame || after <= before)
                    throw new Exception("Autosave metadata or simulation progress check failed.");
                File.AppendAllText(Result, "Autosave committed. Simulation advanced " + (after - before) + " ticks.\n");
                if (!await gm.Load(GameMode.Game, Purpose.LoadGame, saved) || menu.GetSaveInfo(false).cityName != name)
                    throw new Exception("Reloaded city did not match.");
                // Load returns before the simulation's first LateUpdate clears the loading tracker.
                var resumed = Stopwatch.StartNew();
                uint restored = sim.frameIndex;
                if (restored < before || restored > after) throw new Exception("Restored tick outside capture interval.");
                while (sim.frameIndex == restored)
                {
                    if (resumed.Elapsed.TotalSeconds > 20) throw new Exception("Reloaded simulation did not resume.");
                    sim.selectedSpeed = 1;
                    await Task.Yield();
                }
                File.AppendAllText(Result, "PASS: native loader restored the captured tick and simulation resumed.\n");
            }
            catch (Exception ex) { File.AppendAllText(Result, "FAIL: " + ex + "\n"); }
            finally
            {
                try { if (gm.gameMode != GameMode.MainMenu) await gm.MainMenu(); }
                finally
                {
                    autosave.Enabled = wasEnabled;
                    hooks.UnpatchAll(hooks.Id);
                    if (scratch != null) { scratch.MarkForDeletion(); scratch.Dispose(); scratch = null; }
                }
            }
        }

        static async Task Measure(AutoSaveSystem autosave, SimulationSystem sim, string label)
        {
            var prior = scratch.GetAssets(default(SearchFilter<SaveGameMetadata>)).Select(s => s.id).ToArray();
            var clock = Stopwatch.StartNew();
            uint frame = sim.frameIndex;
            long previous = 0, longest = 0;
            var task = autosave.PerformAutoSave(GameManager.instance.settings.general);
            do
            {
                await Task.Yield();
                long now = clock.ElapsedMilliseconds;
                longest = Math.Max(longest, now - previous);
                previous = now;
            } while (!task.IsCompleted);
            await task;
            if (!scratch.GetAssets(default(SearchFilter<SaveGameMetadata>)).Any(s => !prior.Contains(s.id) && s.isValidSaveGame))
                throw new Exception(label + " did not commit a new save.");
            File.AppendAllText(Result, string.Format("{0}: {1} ms total, {2} ms longest main-loop sample, {3} simulation ticks.\n",
                label, clock.ElapsedMilliseconds, longest, sim.frameIndex - frame));
        }
    }
}
