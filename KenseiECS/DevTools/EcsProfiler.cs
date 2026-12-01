#if KENSEI_DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace KenseiECS {
    /// <summary>
    /// Profiler event types for entity lifecycle tracking.
    /// </summary>
    public enum ProfileEventType {
        /// <summary> An entity was created. </summary>
        Created,
        /// <summary> An entity was destroyed. </summary>
        Destroyed,
        /// <summary> A component was added to an entity. </summary>
        ComponentAdded,
        /// <summary> A component was removed from an entity. </summary>
        ComponentRemoved,
        /// <summary>
        /// A storage array grew during play. Past the size a reserve stated for it
        /// (<see cref="World.ReserveEntities"/>, <see cref="ComponentPoolBase.Reserve"/>,
        /// <see cref="Filter.Reserve"/>), which means the reserve is too small for the peak: counted in
        /// <see cref="World.GrowthsAfterReserve"/> whether or not the profiler records. Or, once the
        /// world reserved its entity slots, an array that nothing reserved, described as "not reserved":
        /// a type whose count changes during play and was not reserved; not counted.
        /// <see cref="ProfileEvent.ComponentType"/> names the array and its sizes;
        /// <see cref="ProfileEvent.EntityIndex"/> is -1.
        /// </summary>
        StorageGrown
    }

    /// <summary>
    /// A single profiler event — captures what happened, when, and where.
    /// </summary>
    public struct ProfileEvent {
        /// <summary> World tick at which the event happened. </summary>
        public int Tick;
        /// <summary> What happened. </summary>
        public ProfileEventType Type;
        /// <summary> Index of the affected entity. </summary>
        public int EntityIndex;
        /// <summary> Entity generation; set for <see cref="ProfileEventType.Created"/> and <see cref="ProfileEventType.Destroyed"/> events. </summary>
        public int Generation;
        /// <summary>
        /// Component type name; set for <see cref="ProfileEventType.ComponentAdded"/> and <see cref="ProfileEventType.ComponentRemoved"/> events.
        /// For <see cref="ProfileEventType.StorageGrown"/> it describes the growth, for example "Position pool dense 64 -> 128 (reserved 64)".
        /// </summary>
        public string ComponentType;
        /// <summary> Milliseconds since <see cref="EcsProfiler.Enable"/>. </summary>
        public double TimestampMs;
        /// <summary> Call stack of the event when <see cref="EcsProfiler.CaptureStacks"/> is on; otherwise null. </summary>
        public string CallStack;

        /// <summary>
        /// The search of the Profiler window. A query of digits only is an entity index and matches
        /// events whose entity index contains it; any other query matches the component text,
        /// ignoring case. Events without an entity (<see cref="ProfileEventType.StorageGrown"/>,
        /// index -1) are therefore not listed when an entity index is typed, although "-1" and
        /// sizes such as "64 -> 128" contain digits; find them by text ("dense", a type name) or
        /// with the Grow type filter.
        /// </summary>
        public bool MatchesSearch(string text) {
            if (string.IsNullOrEmpty(text)) {
                return true;
            }
            if (IsDigits(text)) {
                return EntityIndex >= 0 && EntityIndex.ToString().Contains(text);
            }
            return ComponentType != null && ComponentType.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsDigits(string text) {
            for (int i = 0; i < text.Length; i++) {
                if (text[i] < '0' || text[i] > '9') {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Lightweight profiler for KenseiECS.
    /// Tracks entity creation, destruction, and component add/remove
    /// with timestamps and optional call stacks.
    ///
    /// Disabled by default — enable with EcsProfiler.Enable(world).
    /// Has runtime cost — use for debugging only.
    ///
    /// Usage:
    ///   EcsProfiler.Enable(world);
    ///   EcsProfiler.CaptureStacks = true; // opt-in, expensive
    ///   // ... gameplay ...
    ///   var events = EcsProfiler.GetEvents();
    ///   EcsProfiler.Disable();
    /// </summary>
    public static class EcsProfiler {
        // Allocated by Enable, at MaxEvents: a debug build that never records pays nothing for it
        // (10,000 events take about 400 KB, which the first CreateEntity of a process used to allocate).
        private static ProfileEvent[] _ringBuffer = Array.Empty<ProfileEvent>();
        private static int _maxEvents = 10000;
        private static int _head;
        private static int _count;
        private static readonly Stopwatch _stopwatch = new();
        private static readonly object _lock = new();
        private static World _world;
        private static bool _enabled;

        /// <summary> Maximum number of events to store. Must be positive. Oldest are discarded via ring buffer (O(1)). </summary>
        public static int MaxEvents {
            get => _maxEvents;
            set {
                if (value <= 0) {
                    throw new ArgumentOutOfRangeException(nameof(value), value, "MaxEvents must be positive");
                }

                if (value == _maxEvents) {
                    return;
                }

                lock (_lock) {
                    _maxEvents = value;
                    if (_ringBuffer.Length == 0) {
                        return;
                    }
                    var oldEvents = GetEventsInternal();
                    _ringBuffer = new ProfileEvent[value];
                    _head = 0;
                    _count = 0;

                    int start = Math.Max(0, oldEvents.Count - value);
                    for (int i = start; i < oldEvents.Count; i++) {
                        _ringBuffer[_count++] = oldEvents[i];
                    }
                }
            }
        }

        /// <summary> Whether the profiler is currently recording. </summary>
        public static bool IsEnabled => _enabled;

        /// <summary> The world being recorded (the one passed to <see cref="Enable"/>), or null while recording is stopped. For the Profiler window, which takes the entities' debug names from it. </summary>
        internal static World RecordedWorld => _world;

        /// <summary> Whether to capture call stacks (expensive — default false). </summary>
        public static bool CaptureStacks { get; set; }

        /// <summary>
        /// Start recording events for the given world.
        /// Events from other worlds are ignored.
        /// </summary>
        public static void Enable(World world) {
            if (_enabled) {
                Disable();
            }

            if (_ringBuffer.Length != _maxEvents) {
                lock (_lock) {
                    _ringBuffer = new ProfileEvent[_maxEvents];
                    _head = 0;
                    _count = 0;
                }
            }
            _world = world;
            _enabled = true;
            Clear();
            _stopwatch.Restart();
        }

        /// <summary> Stop recording and unhook from world. </summary>
        public static void Disable() {
            _enabled = false;
            _world = null;
            _stopwatch.Stop();
        }

#if UNITY_2019_3_OR_NEWER
        // Enter Play Mode without domain reload keeps statics alive: drop the
        // previous session's world and events before the new one starts.
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetOnPlayModeEnter() {
            Disable();
            Clear();
            CaptureStacks = false;
        }
#endif

        internal static void OnWorldDestroyed(World world) {
            if (_world == world) {
                Disable();
            }
        }

        /// <summary> Clear all recorded events. </summary>
        public static void Clear() {
            lock (_lock) {
                Array.Clear(_ringBuffer, 0, _ringBuffer.Length);
                _head = 0;
                _count = 0;
            }
        }

        /// <summary> Get all recorded events in chronological order. </summary>
        public static IReadOnlyList<ProfileEvent> GetEvents() {
            lock (_lock) {
                return GetEventsInternal();
            }
        }

        /// <summary> Get events for a specific entity index. </summary>
        public static List<ProfileEvent> GetEntityHistory(int entityIndex) {
            lock (_lock) {
                var result = new List<ProfileEvent>();
                var events = GetEventsInternal();
                for (int i = 0; i < events.Count; i++) {
                    if (events[i].EntityIndex == entityIndex) {
                        result.Add(events[i]);
                    }
                }
                return result;
            }
        }

        /// <summary> Get events filtered by type. </summary>
        public static List<ProfileEvent> GetEventsByType(ProfileEventType type) {
            lock (_lock) {
                var result = new List<ProfileEvent>();
                var events = GetEventsInternal();
                for (int i = 0; i < events.Count; i++) {
                    if (events[i].Type == type) {
                        result.Add(events[i]);
                    }
                }
                return result;
            }
        }

        /// <summary> Get events for a specific tick. </summary>
        public static List<ProfileEvent> GetEventsByTick(int tick) {
            lock (_lock) {
                var result = new List<ProfileEvent>();
                var events = GetEventsInternal();
                for (int i = 0; i < events.Count; i++) {
                    if (events[i].Tick == tick) {
                        result.Add(events[i]);
                    }
                }
                return result;
            }
        }

        // =================================================================
        // Internal — called by World / ComponentPool
        // =================================================================

        internal static void OnEntityCreated(World world, int tick, int entityIndex, int generation) {
            if (!_enabled || world != _world || world._suppressEvents) {
                return;
            }

            Record(new ProfileEvent {
                Tick = tick,
                Type = ProfileEventType.Created,
                EntityIndex = entityIndex,
                Generation = generation,
                TimestampMs = _stopwatch.Elapsed.TotalMilliseconds,
                CallStack = CaptureStacks ? CaptureStack() : null
            });
        }

        internal static void OnEntityDestroyed(World world, int tick, int entityIndex, int generation) {
            if (!_enabled || world != _world || world._suppressEvents) {
                return;
            }

            Record(new ProfileEvent {
                Tick = tick,
                Type = ProfileEventType.Destroyed,
                EntityIndex = entityIndex,
                Generation = generation,
                TimestampMs = _stopwatch.Elapsed.TotalMilliseconds,
                CallStack = CaptureStacks ? CaptureStack() : null
            });
        }

        internal static void OnComponentAdded(World world, int tick, int entityIndex, string componentType) {
            if (!_enabled || world != _world || world._suppressEvents) {
                return;
            }

            Record(new ProfileEvent {
                Tick = tick,
                Type = ProfileEventType.ComponentAdded,
                EntityIndex = entityIndex,
                ComponentType = componentType,
                TimestampMs = _stopwatch.Elapsed.TotalMilliseconds,
                CallStack = CaptureStacks ? CaptureStack() : null
            });
        }

        internal static void OnComponentRemoved(World world, int tick, int entityIndex, string componentType) {
            if (!_enabled || world != _world || world._suppressEvents) {
                return;
            }

            Record(new ProfileEvent {
                Tick = tick,
                Type = ProfileEventType.ComponentRemoved,
                EntityIndex = entityIndex,
                ComponentType = componentType,
                TimestampMs = _stopwatch.Elapsed.TotalMilliseconds,
                CallStack = CaptureStacks ? CaptureStack() : null
            });
        }

        // Whether events of this world are recorded now.
        internal static bool IsRecording(World world) {
            return _enabled && world == _world && !world._suppressEvents;
        }

        // Only reached when an array grows, which allocates anyway; the description string is built
        // only while this world is recorded. reserved is 0 for an array that nothing reserved.
        internal static void OnStorageGrown(World world, int tick, string owner, string array, int oldSize, int newSize, int reserved) {
            if (!_enabled || world != _world || world._suppressEvents) {
                return;
            }

            Record(new ProfileEvent {
                Tick = tick,
                Type = ProfileEventType.StorageGrown,
                EntityIndex = -1,
                ComponentType = reserved != 0
                    ? $"{owner} {array} {oldSize} -> {newSize} (reserved {reserved})"
                    : $"{owner} {array} {oldSize} -> {newSize} (not reserved)",
                TimestampMs = _stopwatch.Elapsed.TotalMilliseconds,
                CallStack = CaptureStacks ? CaptureStack() : null
            });
        }

        // =================================================================
        // Private
        // =================================================================

        private static void Record(ProfileEvent evt) {
            lock (_lock) {
                if (_count < _ringBuffer.Length) {
                    _ringBuffer[(_head + _count) % _ringBuffer.Length] = evt;
                    _count++;
                } else {
                    _ringBuffer[_head] = evt;
                    _head = (_head + 1) % _ringBuffer.Length;
                }
            }
        }

        private static List<ProfileEvent> GetEventsInternal() {
            var result = new List<ProfileEvent>(_count);
            for (int i = 0; i < _count; i++) {
                result.Add(_ringBuffer[(_head + i) % _ringBuffer.Length]);
            }
            return result;
        }

        private static string CaptureStack() {
            var trace = new StackTrace(3, true);
            return trace.ToString();
        }
    }
}
#endif
