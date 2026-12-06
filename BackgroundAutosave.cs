using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Colossal.Serialization.Entities;
using Game;
using Game.Assets;
using Game.Modding;
using Game.SceneFlow;
using Game.Serialization;
using Game.UI;
using HarmonyLib;

[assembly: AssemblyVersion("1.2.0.0")]

namespace BackgroundAutosave
{
    public sealed class Mod : IMod
    {
        // These private methods own native memory. On an unknown build leave the game in charge.
        internal const string SupportedModule = "8d0234a6-07bb-4e0d-bde1-220af708088f";
        static readonly ILog Log = LogManager.GetLogger("BackgroundAutosave");
        static readonly AsyncLocal<bool> Auto = new AsyncLocal<bool>();
        static Harmony patches;
        static Pending active;
        static bool enabled;
        static Action<WriteSystem, WriteBuffer, BufferFormat> writeOne;
        static Action<WriteSystem> finishWriter;
        HashSet<string> multiplayerNames;
        object multiplayerGate;
        bool addedMultiplayerName;
        const string ModName = "BackgroundAutosave";

        public void OnLoad(UpdateSystem updateSystem)
        {
            patches = new Harmony("local.cs2.backgroundautosave");
            // Local mods can load before Paradox playset assemblies. Retry when the menu is ready.
            GameManager.instance.onGameLoadingComplete += RegisterWithMultiplayer;
            RegisterWithMultiplayer(default(Purpose), default(GameMode));
            if (typeof(WriteSystem).Module.ModuleVersionId != new Guid(SupportedModule))
            {
                Log.Warn("Unrecognized Game.dll. Using the built-in autosave.");
                return;
            }
            try
            {
                writeOne = AccessTools.MethodDelegate<Action<WriteSystem, WriteBuffer, BufferFormat>>(
                    AccessTools.DeclaredMethod(typeof(WriteSystem), "WriteBuffer"));
                finishWriter = AccessTools.MethodDelegate<Action<WriteSystem>>(
                    AccessTools.DeclaredMethod(typeof(WriteSystem), "OnUpdate"), null, false);
                patches.PatchAll(typeof(Mod).Assembly);
                enabled = true;
                Log.Info("Background autosave ready.");
            }
            catch (Exception e)
            {
                OnDispose();
                Log.Error(e, "Could not enable background autosave.");
            }
        }

        void RegisterWithMultiplayer(Purpose purpose, GameMode mode)
        {
            if (multiplayerNames != null) return;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != "CS2MultiplayerMod") continue;
                var check = assembly.GetType("CS2MultiplayerMod.Game.ModsCheck");
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                var names = check?.GetField("SupportedNames", flags)?.GetValue(null) as HashSet<string>;
                var gate = check?.GetField("Gate", flags)?.GetValue(null);
                if (names == null || gate == null)
                {
                    Log.Warn("This multiplayer version has no recognized mod compatibility list.");
                    return;
                }
                lock (gate)
                {
                    addedMultiplayerName = names.Add(ModName);
                    multiplayerNames = names;
                    multiplayerGate = gate;
                }
                Log.Info("Registered BackgroundAutosave for multiplayer. Matching mod manifests are required.");
                try
                {
                    if (PeerTimeout.Install(patches, assembly))
                        Log.Info("Established multiplayer connections now tolerate 30 seconds of silence.");
                    else
                        Log.Warn("Unknown multiplayer build. Using its original connection timeout.");
                }
                catch (Exception e) { Log.Error(e, "Could not extend the multiplayer connection timeout."); }
                return;
            }
        }

        [HarmonyPatch(typeof(WriteSystem), "AddBuffer")]
        static class CaptureBuffers
        {
            static bool Prefix(WriteSystem __instance, BufferFormat format, ref WriteBuffer __result,
                List<ValueTuple<WriteBuffer, BufferFormat>> ___m_Buffers)
            {
                var pending = active;
                if (pending == null || pending.Writer != __instance || pending.Taken) return true;
                // Stock AddBuffer normally starts compression as soon as an earlier producer finishes.
                // Keep a bounded backlog instead, so those jobs do not compete with city capture.
                while (pending.Counted < ___m_Buffers.Count)
                {
                    var buffer = ___m_Buffers[pending.Counted].Item1;
                    if (!buffer.isCompleted) break;
                    buffer.CompleteDependencies();
                    pending.Bytes += buffer.buffer.Capacity;
                    pending.Counted++;
                }
                if (pending.Bytes >= 256L * 1024 * 1024)
                {
                    // Stock submits the complete prefix and removes it. One large producer can overshoot.
                    pending.Bytes = 0;
                    pending.Counted = 0;
                    return true;
                }
                __result = new WriteBuffer();
                ___m_Buffers.Add(new ValueTuple<WriteBuffer, BufferFormat>(__result, format));
                return false;
            }
        }

        public void OnDispose()
        {
            GameManager.instance.onGameLoadingComplete -= RegisterWithMultiplayer;
            if (addedMultiplayerName)
            {
                lock (multiplayerGate) multiplayerNames.Remove(ModName);
                addedMultiplayerName = false;
            }
            multiplayerNames = null;
            multiplayerGate = null;
            enabled = false;
            if (active == null) Unpatch();
        }

        static void Unpatch()
        {
            if (patches != null) patches.UnpatchAll(patches.Id);
            patches = null;
        }

        // Task-local scope survives the GPU await in Save. ECS updates use the writer identity below.
        [HarmonyPatch(typeof(GameManager), "Save", typeof(string), typeof(SaveInfo),
            typeof(ILocalAssetDatabase), typeof(ScreenCaptureHelper.AsyncRequest))]
        static class SaveScope
        {
            static bool Prefix(SaveInfo meta, out bool __state, ref Task<bool> __result)
            {
                __state = Auto.Value;
                // Stock and CS2MP use the shared save/load queue. A direct caller must not reuse our stream.
                if (active != null)
                {
                    __result = Task.FromException<bool>(new InvalidOperationException("An autosave is still writing."));
                    return false;
                }
                Auto.Value = enabled && meta != null && meta.autoSave;
                return true;
            }
            static void Finalizer(bool __state) { Auto.Value = __state; }
        }

        [HarmonyPatch(typeof(GameManager), "CleanupMemory")]
        static class Cleanup
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                return instructions.MethodReplacer(AccessTools.DeclaredMethod(typeof(GC), "Collect", Type.EmptyTypes),
                    AccessTools.DeclaredMethod(typeof(Cleanup), "Collect"));
            }
            static void Collect() { if (!Auto.Value) GC.Collect(); }
        }

        [HarmonyPatch(typeof(GameManager), "SaveSimulationData")]
        static class SaveTicket
        {
            static void Postfix(SaveGameSystem ___m_SerializationSystem, ref Task<string[]> __result)
            {
                if (!Auto.Value || active != null || SynchronizationContext.Current == null) return;
                var writer = ___m_SerializationSystem.World.GetExistingSystemManaged<WriteSystem>();
                if (writer == null) return;
                active = new Pending(writer);
                __result = Join(__result, active);
            }

            static async Task<string[]> Join(Task<string[]> capture, Pending pending)
            {
                try
                {
                    // Join both even on a capture failure. Save owns the transient database and stream.
                    try { return await capture; }
                    finally { await pending.Drain; }
                }
                finally
                {
                    active = null;
                    if (!enabled) Unpatch();
                }
            }
        }

        [HarmonyPatch(typeof(WriteSystem), "OnUpdate")]
        static class Handoff
        {
            static bool Prefix(WriteSystem __instance, List<ValueTuple<WriteBuffer, BufferFormat>> ___m_Buffers)
            {
                var pending = active;
                if (pending == null || pending.Writer != __instance || pending.Taken || ___m_Buffers.Count == 0)
                    return true;
                // Freeze every producer in the capture frame, including buffers contributed by other mods.
                try
                {
                    foreach (var entry in ___m_Buffers) entry.Item1.CompleteDependencies();
                }
                catch (Exception error)
                {
                    // The ECS dispatcher logs system exceptions and continues. Fault the save ticket too.
                    pending.Drain = Task.FromException(error);
                    return true;
                }
                pending.Taken = true;
                pending.Drain = pending.Flush(___m_Buffers);
                return false;
            }
        }

        sealed class Pending
        {
            internal readonly WriteSystem Writer;
            internal bool Taken;
            internal int Counted;
            internal long Bytes;
            internal Task Drain = Task.CompletedTask;

            internal Pending(WriteSystem writer) { Writer = writer; }

            internal async Task Flush(List<ValueTuple<WriteBuffer, BufferFormat>> buffers)
            {
                var elapsed = Stopwatch.StartNew();
                int frames = 0, next = 0, count = buffers.Count;
                try
                {
                    while (next < count)
                    {
                        // Yield to Unity. The existing ordered job chain can also contain early writes.
                        await Task.Yield();
                        frames++;
                        if (!Writer.writeDependency.IsCompleted) continue;
                        long started = Stopwatch.GetTimestamp();
                        long bytes = 0;
                        do
                        {
                            var entry = buffers[next++];
                            bytes += entry.Item1.buffer.Length;
                            writeOne(Writer, entry.Item1, entry.Item2);
                        } while (next < count && WithinSlice(bytes, started));
                    }
                }
                finally
                {
                    // Native WriteBuffer takes ownership of each submitted allocation. Never resubmit it.
                    try
                    {
                        for (int i = next; i < count; i++) buffers[i].Item1.Dispose();
                    }
                    finally
                    {
                        buffers.Clear();
                        finishWriter(Writer); // native stream close is ordered after all submitted jobs
                        while (!Writer.writeDependency.IsCompleted) await Task.Yield();
                        Writer.writeDependency.Complete();
                    }
                }
                Log.InfoFormat("Frozen buffers submitted: {0} across {1} frame updates ({2} ms elapsed).",
                    count, frames, elapsed.ElapsedMilliseconds);
            }
        }

        // ponytail: one large buffer can exceed a slice. Splitting it would change the save format.
        internal static bool WithinSlice(long bytes, long started)
        {
            return bytes < 16 * 1024 * 1024 && Stopwatch.GetTimestamp() - started < Stopwatch.Frequency / 500;
        }
    }

    internal static class PeerTimeout
    {
        internal static bool Install(Harmony harmony, Assembly multiplayer)
        {
            if (multiplayer.ManifestModule.ModuleVersionId != new Guid("7bd2e57c-f4e9-49db-9ab6-37af222741e5"))
                return false;
            var session = multiplayer.GetType("CS2MultiplayerMod.Core.Session.MultiplayerSession", true);
            harmony.Patch(AccessTools.DeclaredMethod(session, "ReapTimedOutPeers"),
                transpiler: new HarmonyMethod(typeof(PeerTimeout), nameof(ExtendEstablishedTimeout)));
            return true;
        }

        static IEnumerable<CodeInstruction> ExtendEstablishedTimeout(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var peer = original.Module.Assembly.GetType("CS2MultiplayerMod.Core.Session.Peer", true);
            var matcher = new CodeMatcher(instructions).MatchStartForward(
                new CodeMatch(OpCodes.Ldfld, AccessTools.DeclaredField(peer, "LastSeenUnixMs")),
                new CodeMatch(OpCodes.Sub), new CodeMatch(OpCodes.Stloc_S), new CodeMatch(OpCodes.Ldloc_S),
                new CodeMatch(OpCodes.Ldc_I4, 10000), new CodeMatch(OpCodes.Conv_I8), new CodeMatch(OpCodes.Ble));
            matcher.ThrowIfInvalid("Established-peer silence check was not found.").Advance(4).Operand = 30000;
            return matcher.InstructionEnumeration();
        }
    }
}
