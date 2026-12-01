#if UNITY_EDITOR || KENSEI_DEBUG
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

// The editor windows (World Inspector, Systems, Profiler) list worlds through WorldRegistry.
[assembly: InternalsVisibleTo("KenseiECS.Editor")]

namespace KenseiECS {
    /// <summary>
    /// The worlds and root systems runners alive in the process, for the editor windows and other
    /// debug tools. Compiled only in the Unity editor or under KENSEI_DEBUG: a release player pays nothing.
    ///
    /// Worlds register themselves in their constructor and drop out in Destroy; a root runner
    /// registers itself when its Init completes. The registry holds weak references only, so a world
    /// (or runner) that nothing else references is still collected, and it drops out of the lists
    /// then, destroyed or not. Lists come in registration order (creation order for worlds).
    /// Thread-safe: worlds may be created on any thread.
    /// </summary>
    internal static class WorldRegistry {
        private const int MinPruneAt = 16;

        private static readonly object Lock = new object();
        private static readonly List<WeakReference<World>> Worlds = new List<WeakReference<World>>();
        private static readonly List<WeakReference<SystemsRunner>> Runners = new List<WeakReference<SystemsRunner>>();

        // Collected entries are swept when a list reaches this size, which then doubles from what
        // is left: a process that creates many worlds and never destroys them (tests, fuzzers)
        // pays amortized O(1) per world, not a scan of every world ever created.
        private static int _worldsPruneAt = MinPruneAt;
        private static int _runnersPruneAt = MinPruneAt;

        internal static void Register(World world) {
            lock (Lock) {
                if (Worlds.Count >= _worldsPruneAt) {
                    RemoveCollected(Worlds);
                    _worldsPruneAt = Math.Max(MinPruneAt, Worlds.Count * 2);
                }
                Worlds.Add(new WeakReference<World>(world));
            }
        }

        internal static void Unregister(World world) {
            lock (Lock) {
                for (int i = Worlds.Count - 1; i >= 0; i--) {
                    if (Worlds[i].TryGetTarget(out var registered) && registered == world) {
                        Worlds.RemoveAt(i);
                        break;
                    }
                }
                // The runners of the world go with it: they cannot run on a destroyed world.
                for (int i = Runners.Count - 1; i >= 0; i--) {
                    if (Runners[i].TryGetTarget(out var runner) && runner.World == world) {
                        Runners.RemoveAt(i);
                    }
                }
            }
        }

        /// <summary> Register a root runner (one not nested in another) once its Init has completed. Idempotent. </summary>
        internal static void RegisterRunner(SystemsRunner runner) {
            lock (Lock) {
                for (int i = 0; i < Runners.Count; i++) {
                    if (Runners[i].TryGetTarget(out var registered) && registered == runner) {
                        return;
                    }
                }
                if (Runners.Count >= _runnersPruneAt) {
                    RemoveCollected(Runners);
                    _runnersPruneAt = Math.Max(MinPruneAt, Runners.Count * 2);
                }
                Runners.Add(new WeakReference<SystemsRunner>(runner));
            }
        }

        /// <summary> Append the live (not destroyed, not collected) worlds to <paramref name="result"/>, oldest first. </summary>
        internal static void GetWorlds(List<World> result) {
            lock (Lock) {
                for (int i = 0; i < Worlds.Count; i++) {
                    if (Worlds[i].TryGetTarget(out var world) && !world.IsDestroyed) {
                        result.Add(world);
                    }
                }
            }
        }

        /// <summary>
        /// Append the registered root runners whose world is live to <paramref name="result"/>, in the
        /// order their first Init completed. A runner destroyed with Destroy() while its world lives on
        /// stays listed (not initialized) until the world is destroyed or the runner is collected.
        /// </summary>
        internal static void GetRunners(List<SystemsRunner> result) {
            lock (Lock) {
                for (int i = 0; i < Runners.Count; i++) {
                    if (Runners[i].TryGetTarget(out var runner) && runner.World != null && !runner.World.IsDestroyed) {
                        result.Add(runner);
                    }
                }
            }
        }

        private static void RemoveCollected<T>(List<WeakReference<T>> list) where T : class {
            list.RemoveAll(entry => !entry.TryGetTarget(out _));
        }
    }
}
#endif
