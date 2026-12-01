#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;

namespace KenseiECS.Editor {
    /// <summary>
    /// The worlds (and root systems runners) the editor windows can show, and the dropdown that
    /// picks one. A world a MonoBehaviour provider exposes (IEcsWorldProvider, IEcsSystemsProvider;
    /// EcsBootstrap implements both) comes first, labelled with the provider's GameObject; then every
    /// other live world created in code, from WorldRegistry (worlds) and the root runners whose
    /// Init has completed (runners), oldest first; last, the worlds a previous play session left
    /// alive (see <see cref="IsFromPreviousSession"/>), labelled "(previous session)".
    ///
    /// The picker holds the worlds and runners it lists weakly, like WorldRegistry: listing a
    /// world in a window never keeps it alive.
    /// </summary>
    internal static class EcsWorldPicker {
        internal readonly struct Entry {
            public readonly World World;
            public readonly SystemsRunner Runner;
            public readonly string Label;
            /// <summary> The world was left alive by a play session that has ended. </summary>
            public readonly bool IsPrevious;

            public Entry(World world, SystemsRunner runner, string label, bool isPrevious = false) {
                World = world;
                Runner = runner;
                Label = label;
                IsPrevious = isPrevious;
            }
        }

        // What the dropdowns keep between two refreshes: weak references, so that the list of a
        // window does not keep a world (or a runner) alive that nothing else references.
        private readonly struct Cached {
            public readonly WeakReference<World> World;
            public readonly WeakReference<SystemsRunner> Runner;
            public readonly bool IsPrevious;

            public Cached(Entry entry) {
                World = new WeakReference<World>(entry.World);
                Runner = entry.Runner == null ? null : new WeakReference<SystemsRunner>(entry.Runner);
                IsPrevious = entry.IsPrevious;
            }

            public World LiveWorld() {
                return World.TryGetTarget(out var world) && IsLive(world) ? world : null;
            }

            public SystemsRunner LiveRunner() {
                return Runner != null && Runner.TryGetTarget(out var runner) && IsLive(runner) ? runner : null;
            }
        }

        internal const string PreviousSessionSuffix = " (previous session)";

        // The lists are rebuilt at most this often (FindObjectsByType walks every MonoBehaviour),
        // and only on a Layout event, so the Layout and Repaint of one frame see the same entries.
        private const double RefreshInterval = 0.5;

        // The dropdown is as wide as its widest label, between these bounds and never wider than
        // the room the toolbar has for it.
        private const float MinPopupWidth = 60f;
        private const float MaxPopupWidth = 420f;

        private static readonly List<Cached> WorldEntries = new List<Cached>();
        private static readonly List<Cached> RunnerEntries = new List<Cached>();
        // Scratch lists: filled and cleared within one call, so they hold nothing afterwards.
        private static readonly List<Entry> EntryBuffer = new List<Entry>();
        private static readonly List<World> WorldBuffer = new List<World>();
        private static readonly List<SystemsRunner> RunnerBuffer = new List<SystemsRunner>();
        private static GUIContent[] _worldLabels = new GUIContent[0];
        private static GUIContent[] _runnerLabels = new GUIContent[0];
        private static float _worldLabelsWidth;
        private static float _runnerLabelsWidth;
        private static double _worldsRefreshedAt = double.MinValue;
        private static double _runnersRefreshedAt = double.MinValue;
        private static readonly GUIContent TooltipContent = new GUIContent();

        // Worlds a finished play session left alive: nothing destroyed them and something (a static
        // field, an object that outlives the scene) still references them. Keyed weakly. With
        // domain reload on, the next Enter Play Mode unloads them with everything else; with it
        // off they live on, and the next session must not take one of them for its own world.
        private static ConditionalWeakTable<World, object> _previousSession = new ConditionalWeakTable<World, object>();
        // The worlds that were alive when play mode was entered: created in edit mode (an editor
        // tool, an Edit Mode test), so not left by the session.
        private static ConditionalWeakTable<World, object> _beforeSession = new ConditionalWeakTable<World, object>();
        private static readonly object Marker = new object();

        [InitializeOnLoadMethod]
        private static void HookPlayModeChanges() {
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        internal static void OnPlayModeChanged(PlayModeStateChange state) {
            switch (state) {
                case PlayModeStateChange.ExitingEditMode:
                    _beforeSession = new ConditionalWeakTable<World, object>();
                    WorldBuffer.Clear();
                    WorldRegistry.GetWorlds(WorldBuffer);
                    foreach (var world in WorldBuffer) {
                        _beforeSession.Add(world, Marker);
                    }
                    WorldBuffer.Clear();
                    break;
                case PlayModeStateChange.EnteredEditMode:
                    // The scene is unloaded by now: a bootstrap has destroyed its world in OnDestroy.
                    WorldBuffer.Clear();
                    WorldRegistry.GetWorlds(WorldBuffer);
                    foreach (var world in WorldBuffer) {
                        if (!_beforeSession.TryGetValue(world, out _) && !_previousSession.TryGetValue(world, out _)) {
                            _previousSession.Add(world, Marker);
                        }
                    }
                    WorldBuffer.Clear();
                    break;
            }
            // Whatever the lists hold belongs to the state that has just ended.
            WorldEntries.Clear();
            RunnerEntries.Clear();
            _worldLabels = new GUIContent[0];
            _runnerLabels = new GUIContent[0];
            _worldLabelsWidth = 0f;
            _runnerLabelsWidth = 0f;
            _worldsRefreshedAt = double.MinValue;
            _runnersRefreshedAt = double.MinValue;
        }

        internal static bool IsLive(World world) {
            return world != null && !world.IsDestroyed;
        }

        internal static bool IsLive(SystemsRunner runner) {
            return runner != null && IsLive(runner.World);
        }

        /// <summary>
        /// Whether a play session that has ended left the world alive: it was created in play mode,
        /// was not destroyed, and is still referenced after the session (by a static field, usually).
        /// </summary>
        internal static bool IsFromPreviousSession(World world) {
            return world != null && _previousSession.TryGetValue(world, out _);
        }

        /// <summary>
        /// Every live world: those of providers first, then those created in code, then those a
        /// previous play session left alive.
        /// </summary>
        internal static void CollectWorlds(List<Entry> result) {
            result.Clear();
            foreach (var mb in FindBehaviours()) {
                if (mb is IEcsWorldProvider provider) {
                    var world = provider.World;
                    if (IsLive(world) && IndexOfWorld(result, world) < 0) {
                        result.Add(new Entry(world, null, $"World {world.Id}: {ProviderName(mb)}"));
                    }
                }
            }
            SortById(result);
            WorldBuffer.Clear();
            WorldRegistry.GetWorlds(WorldBuffer);
            // A world a provider of the current scene exposes is listed above, whatever its age.
            for (int pass = 0; pass < 2; pass++) {
                bool previous = pass == 1;
                foreach (var world in WorldBuffer) {
                    if (IsFromPreviousSession(world) == previous && IndexOfWorld(result, world) < 0) {
                        result.Add(new Entry(world, null, previous ? $"World {world.Id}{PreviousSessionSuffix}" : $"World {world.Id}", previous));
                    }
                }
            }
            WorldBuffer.Clear();
        }

        /// <summary>
        /// Every live root runner: those of providers first, then those initialized in code, then
        /// those of the worlds a previous play session left alive.
        /// </summary>
        internal static void CollectRunners(List<Entry> result) {
            result.Clear();
            foreach (var mb in FindBehaviours()) {
                if (mb is IEcsSystemsProvider provider) {
                    var runner = provider.Systems;
                    if (IsLive(runner) && IndexOfRunner(result, runner) < 0) {
                        result.Add(new Entry(runner.World, runner, $"World {runner.World.Id}: {ProviderName(mb)}"));
                    }
                }
            }
            SortById(result);
            RunnerBuffer.Clear();
            WorldRegistry.GetRunners(RunnerBuffer);
            for (int pass = 0; pass < 2; pass++) {
                bool previous = pass == 1;
                foreach (var runner in RunnerBuffer) {
                    if (IsFromPreviousSession(runner.World) == previous && IndexOfRunner(result, runner) < 0) {
                        string label = $"World {runner.World.Id}: {EditorTypeNames.Of(runner.GetType())}";
                        // The number of a second runner of one world goes before the session mark.
                        label = Unique(result, label, previous ? PreviousSessionSuffix : "");
                        result.Add(new Entry(runner.World, runner, label, previous));
                    }
                }
            }
            RunnerBuffer.Clear();
        }

        /// <summary>
        /// The world the windows bind to when none is picked: the first of <see cref="CollectWorlds"/>
        /// that is not left from a previous play session. Such a world is never bound automatically
        /// (the session's own world may appear a moment later); it can be picked in the dropdown.
        /// </summary>
        internal static World FirstWorld() {
            RefreshWorlds(true);
            for (int i = 0; i < WorldEntries.Count; i++) {
                var world = WorldEntries[i].LiveWorld();
                if (world != null && !WorldEntries[i].IsPrevious) {
                    return world;
                }
            }
            return null;
        }

        /// <summary>
        /// The runner the Systems window binds to when none is picked: the first of
        /// <see cref="CollectRunners"/> whose world is not left from a previous play session.
        /// </summary>
        internal static SystemsRunner FirstRunner() {
            RefreshRunners(true);
            for (int i = 0; i < RunnerEntries.Count; i++) {
                var runner = RunnerEntries[i].LiveRunner();
                if (runner != null && !RunnerEntries[i].IsPrevious) {
                    return runner;
                }
            }
            return null;
        }

        /// <summary> Whether there is any live world to pick. </summary>
        internal static bool HasWorlds() {
            RefreshWorlds(false);
            for (int i = 0; i < WorldEntries.Count; i++) {
                if (WorldEntries[i].LiveWorld() != null) {
                    return true;
                }
            }
            return false;
        }

        /// <summary> Whether there is any live root runner to pick. </summary>
        internal static bool HasRunners() {
            RefreshRunners(false);
            for (int i = 0; i < RunnerEntries.Count; i++) {
                if (RunnerEntries[i].LiveRunner() != null) {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The width the worlds dropdown takes: that of its widest label, at most
        /// <paramref name="available"/>. Toolbars use it to decide what fits in a row.
        /// </summary>
        internal static float WorldPopupWidth(float available) {
            RefreshWorlds(false);
            return PopupWidth(_worldLabelsWidth, available);
        }

        /// <summary> The width the runners dropdown takes: see <see cref="WorldPopupWidth"/>. </summary>
        internal static float RunnerPopupWidth(float available) {
            RefreshRunners(false);
            return PopupWidth(_runnerLabelsWidth, available);
        }

        /// <summary>
        /// Dropdown of the live worlds, for a toolbar, as wide as its widest label but not wider than
        /// <paramref name="available"/>; the full label of the current entry is its tooltip.
        /// Returns the picked world, or <paramref name="current"/>.
        /// </summary>
        internal static World WorldPopup(World current, float available) {
            RefreshWorlds(false);
            int index = IndexOfWorld(WorldEntries, current);
            int picked = Popup(index, _worldLabels, PopupWidth(_worldLabelsWidth, available));
            if (picked == index || picked < 0 || picked >= WorldEntries.Count) {
                return current;
            }
            return WorldEntries[picked].LiveWorld() ?? current;
        }

        /// <summary>
        /// Dropdown of the live root runners, for a toolbar: see <see cref="WorldPopup"/>.
        /// Returns the picked runner, or <paramref name="current"/>.
        /// </summary>
        internal static SystemsRunner RunnerPopup(SystemsRunner current, float available) {
            RefreshRunners(false);
            int index = IndexOfRunner(RunnerEntries, current);
            int picked = Popup(index, _runnerLabels, PopupWidth(_runnerLabelsWidth, available));
            if (picked == index || picked < 0 || picked >= RunnerEntries.Count) {
                return current;
            }
            return RunnerEntries[picked].LiveRunner() ?? current;
        }

        private static float PopupWidth(float labelsWidth, float available) {
            float width = Mathf.Clamp(labelsWidth, MinPopupWidth, MaxPopupWidth);
            return Mathf.Max(MinPopupWidth, Mathf.Min(width, available));
        }

        private static int Popup(int index, GUIContent[] labels, float width) {
            int picked = EditorGUILayout.Popup(index, labels, EditorStyles.toolbarPopup, GUILayout.Width(width));
            // The dropdown cuts a label longer than itself: the tooltip always has the whole one.
            if (index >= 0 && index < labels.Length) {
                TooltipContent.text = string.Empty;
                TooltipContent.tooltip = labels[index].text.Replace('∕', '/');
                GUI.Label(GUILayoutUtility.GetLastRect(), TooltipContent, GUIStyle.none);
            }
            return picked;
        }

        private static void RefreshWorlds(bool force) {
            double now = EditorApplication.timeSinceStartup;
            if (!force && (!IsLayout() || now - _worldsRefreshedAt < RefreshInterval)) {
                return;
            }
            _worldsRefreshedAt = now;
            CollectWorlds(EntryBuffer);
            Cache(EntryBuffer, WorldEntries, out _worldLabels, out _worldLabelsWidth);
        }

        private static void RefreshRunners(bool force) {
            double now = EditorApplication.timeSinceStartup;
            if (!force && (!IsLayout() || now - _runnersRefreshedAt < RefreshInterval)) {
                return;
            }
            _runnersRefreshedAt = now;
            CollectRunners(EntryBuffer);
            Cache(EntryBuffer, RunnerEntries, out _runnerLabels, out _runnerLabelsWidth);
        }

        // Moves the collected entries into the weak cache and clears the strong list.
        private static void Cache(List<Entry> entries, List<Cached> cache, out GUIContent[] labels, out float labelsWidth) {
            cache.Clear();
            labels = new GUIContent[entries.Count];
            labelsWidth = 0f;
            // Outside OnGUI (an update callback) the editor styles cannot be measured: the width is
            // taken on the next refresh from OnGUI, half a second later at most.
            bool canMeasure = Event.current != null;
            for (int i = 0; i < entries.Count; i++) {
                cache.Add(new Cached(entries[i]));
                labels[i] = new GUIContent(entries[i].Label);
                if (canMeasure) {
                    labelsWidth = Mathf.Max(labelsWidth, EditorStyles.toolbarPopup.CalcSize(labels[i]).x);
                }
            }
            entries.Clear();
            if (!canMeasure) {
                // Not measured: refresh again from the next Layout.
                labelsWidth = MaxPopupWidth;
                _worldsRefreshedAt = ReferenceEquals(cache, WorldEntries) ? double.MinValue : _worldsRefreshedAt;
                _runnersRefreshedAt = ReferenceEquals(cache, RunnerEntries) ? double.MinValue : _runnersRefreshedAt;
            }
        }

        // Outside OnGUI (an update callback) there is no current event: refreshing there is safe too.
        private static bool IsLayout() {
            return Event.current == null || Event.current.type == EventType.Layout;
        }

        private static MonoBehaviour[] FindBehaviours() {
#if UNITY_2023_1_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType<MonoBehaviour>();
#endif
        }

        // A '/' in a popup item opens a submenu: names are shown with a look-alike instead.
        private static string ProviderName(MonoBehaviour mb) {
            return $"{mb.gameObject.name} ({EditorTypeNames.Of(mb.GetType())})".Replace('/', '∕');
        }

        private static string Unique(List<Entry> entries, string label, string suffix) {
            string candidate = label + suffix;
            for (int n = 2; ContainsLabel(entries, candidate); n++) {
                candidate = $"{label} #{n}{suffix}";
            }
            return candidate;
        }

        private static bool ContainsLabel(List<Entry> entries, string label) {
            for (int i = 0; i < entries.Count; i++) {
                if (entries[i].Label == label) {
                    return true;
                }
            }
            return false;
        }

        // Unity returns the providers in no particular order: by world id they keep their place.
        private static void SortById(List<Entry> entries) {
            entries.Sort((a, b) => a.World.Id.CompareTo(b.World.Id));
        }

        private static int IndexOfWorld(List<Entry> entries, World world) {
            for (int i = 0; world != null && i < entries.Count; i++) {
                if (entries[i].World == world) {
                    return i;
                }
            }
            return -1;
        }

        private static int IndexOfRunner(List<Entry> entries, SystemsRunner runner) {
            for (int i = 0; runner != null && i < entries.Count; i++) {
                if (entries[i].Runner == runner) {
                    return i;
                }
            }
            return -1;
        }

        private static int IndexOfWorld(List<Cached> entries, World world) {
            for (int i = 0; world != null && i < entries.Count; i++) {
                if (entries[i].World.TryGetTarget(out var listed) && listed == world) {
                    return i;
                }
            }
            return -1;
        }

        private static int IndexOfRunner(List<Cached> entries, SystemsRunner runner) {
            for (int i = 0; runner != null && i < entries.Count; i++) {
                if (entries[i].Runner != null && entries[i].Runner.TryGetTarget(out var listed) && listed == runner) {
                    return i;
                }
            }
            return -1;
        }
    }
}
#endif
