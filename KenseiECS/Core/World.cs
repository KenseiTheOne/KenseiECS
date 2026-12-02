using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
#if ENABLE_IL2CPP
using Unity.IL2CPP.CompilerServices;
#endif

namespace KenseiECS {
    /// <summary>
    /// World — ECS entry point.
    /// Owns entity lifecycle, component pools, and filter registry.
    ///
    /// Filters are updated reactively: when a component is added or removed,
    /// World checks all filters that depend on that component type
    /// and adds/removes the entity as needed.
    ///
    /// Not thread-safe. All access to a World, its pools and filters must happen
    /// on one thread (or be externally synchronized).
    /// </summary>
#if KENSEI_DEBUG
    [DebuggerTypeProxy(typeof(WorldDebugView))]
#endif
#if ENABLE_IL2CPP
    [Il2CppSetOption(Option.NullChecks, false)]
    [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
#endif
    public class World {
        private static int _nextWorldId;

        // --- World identity ---
        /// <summary> Unique world ID. </summary>
        public readonly int Id;

        // --- Config ---
        private readonly WorldConfig _config;

        // Highest entity count passed to ReserveEntities (or the obsolete Reserve): the world's own
        // per-entity arrays cover it, and so does the sparse side of every reserved pool and filter,
        // which follows it when it grows. Unreserved pools and filters never read it.
        private int _reservedEntities;

        // The obsolete Reserve(entities, components) sizes every pool and filter, the ones created
        // later included: its highest arguments. 0 while it was never called.
        private int _everyPoolEntities;
        private int _everyPoolComponents;

#if KENSEI_DEBUG
        // Storage growths in a dimension that Reserve covered (see GrowthsAfterReserve),
        // and the first of them (see FirstGrowthAfterReserve).
        private int _growthsAfterReserve;
        private StorageGrowth _firstGrowthAfterReserve;
#endif

        // --- Entity storage ---
        internal int[] _generations;       // _generations[index] = current slot generation
        internal bool[] _alive;            // _alive[index] = true if entity is alive
        internal int[] _componentCounts;   // _componentCounts[index] = number of components on entity
        // Multi-word bitmask: _componentMasks[wordIndex][entityIndex]
        // Tracks which component types each entity has, for O(1) filter matching.
        internal ulong[][] _componentMasks;
        private int _maskWordCount;
        // Per slot, the mask words from 1 on that may hold a component of the entity: bit w for word
        // w (1 to 62), bit 63 for every word from 63 on. An Add sets the bit of its word when the word
        // was zero, so a clear bit means a zero word; only releasing the slot and Clear reset it (a
        // word emptied by Remove keeps its bit). DestroyEntity and CopyEntity read word 0 and then only
        // the words whose bit is set. Null while the world has a single mask word.
        internal ulong[] _usedWords;
        // Set when an interrupted destroy (a throwing listener or AutoReset) released a slot with bits
        // still set: their components stay orphaned in the pools. Removing an orphan later lowers the
        // count of the entity that took the slot without clearing a bit of it, so the count no longer
        // bounds the entity's bits and DestroyEntity reads every word instead of stopping at the
        // count. Clear, which empties the pools, resets it.
        private bool _orphans;

        // Snapshot save: a slot may hold components that are no entity's (see _orphans).
        internal bool HasOrphans => _orphans;
        private int[] _freeIndices;        // free slot stack
        private int _freeCount;
        internal int _nextIndex;           // next unused index
        private int _aliveCount;

        // --- Component storage ---
        // Indexed by ComponentType<T>.Index for O(1) access
        internal ComponentPoolBase[] _pools;

        // --- Filter registry ---
        private readonly List<Filter> _allFilters = new();

        // --- Owning groups ---
        private readonly List<Group> _groups = new();

        // typeIndex → filters constrained by this type, split by constraint kind.
        // Adding T can only make an entity enter Inc/Any filters and leave Exc
        // filters; removing T only the reverse. So half of the updates skip the
        // mask test entirely. One entry per type (null when no filter mentions
        // it) keeps a structural change on an unfiltered type at a single branch.
        private sealed class TypeFilters {
            public Filter[] Include = Array.Empty<Filter>();
            public Filter[] Exclude = Array.Empty<Filter>();
            public Filter[] Any = Array.Empty<Filter>();
            // How many of these filters have IFilterListener subscribers (a filter listed twice counts
            // twice): while 0, adding the type runs no filter listener.
            public int Listening;
        }

        private TypeFilters[] _filtersByType;

        // Pools with typed listeners plus filters with listeners (each counted once, however many it
        // has). While it is 0 and no world listener is dispatched to, an Add runs no callback at all:
        // CreateEntity then has no listener to keep the new entity's state for (see _unannounced).
        private int _listening;

        // ComponentPool.AddListener/RemoveListener: the pool got its first typed listener (+1) or lost
        // its last one (-1).
        internal void OnPoolListening(int delta) {
            _listening += delta;
        }

        // Pools of types with AutoCopy, the one user code a copy runs besides the listeners: while it
        // and _listening are 0 and no world listener is dispatched to, CopyEntity runs no user code.
        private int _autoCopyPools;

        // ComponentPool constructor, for a type that implements IAutoCopy.
        internal void OnAutoCopyPool() {
            _autoCopyPools++;
        }

        // --- World event listeners ---
        // Copy-on-write: dispatch iterates the array it captured, so a listener
        // that subscribes or unsubscribes mid-dispatch never shifts the loop.
        private IWorldEventListener[] _eventListeners = Array.Empty<IWorldEventListener>();

        // Warmup and snapshot restore run the full Add/Remove machinery;
        // listeners and the profiler must not observe it.
        internal bool _suppressEvents;

        // _eventListeners.Length > 0 && !_suppressEvents, kept in sync so the
        // structural hot path tests one bool.
        private bool _dispatch;

        // World listener notifications in progress, innermost last (BeginNotify, TellWorld).
        // Allocated with the first world listener; indexed again after every callback, since a nested
        // notification may grow it.
        private struct NotifyFrame {
            // The entity: slot and generation.
            public int Slot;
            public int Generation;
            // The component type, or LifecycleKey for OnEntityCreated/OnEntityDestroyed.
            public int Key;
            // NotifyAdded, NotifyRemoved, NotifyCreated or NotifyDestroyed.
            public int Kind;
            // Position in the listeners being told of the one being told; -1 before the first.
            public int Told;
            // Position of the last listener to be told; -2 while NotifiedListeners has not chosen them.
            public int Last;
            // The listener array when the change happened (the notification began), once a listener
            // subscribed or unsubscribed since (AddEventListener and RemoveEventListener set it); null
            // while _eventListeners is still that array.
            public IWorldEventListener[] Base;
            // The listeners being told when they are not simply Base (NotifiedListeners: some of the base
            // unsubscribed, or the notification is nested in one whose listeners changed); null
            // while they are.
            public IWorldEventListener[] Listeners;
        }

        private NotifyFrame[] _notify;
        private int _notifyDepth;

        // The notification begun last is not written to _notify at once: while nothing looks for it, it is
        // kept in fields (unposted). Two notifications can be: the pending one, whose listeners are
        // told from the _pending fields (TellPending), and below it a held one, none of whose
        // listeners was told yet (the creation of an entity while its components are added; an Add or
        // Remove inside which another notification began while its filters were updated).
        // They stand for the frames _notify would hold above the ones it has: the held one (Told -1,
        // Last not chosen, -2), then the pending one (its slot, generation, key and kind, the position
        // of the listener being told, -1 before the first; Last is the last listener of
        // _eventListeners once the first listener was told, -2 before), both without Base and
        // Listeners. PostUnposted writes exactly those frames.
        // The rule that keeps this unobservable: whatever reads the notifications in progress, changes
        // the listeners or the dispatch, begins a notification inside one whose listeners are being
        // told, or changes what an unposted notification is about without beginning a notification of
        // the same slot and key (which finds it: NotifyOpen, TakePending), posts first. So while a
        // notification is still unposted, nothing of that kind happened since it began: its change
        // still holds, the world listeners are the ones subscribed when it began, and no notification
        // of its slot and key is nested in it. Its listeners are then told without a look at the
        // world between them.
        // The places that post: BeginNotify and BeginHeld (a notification begun inside one whose
        // listeners are being told, or when two are unposted already), NotifyOpen and TakePending
        // through their callers (a change of the same slot and key), KeepNotifiedArray and
        // SuppressEvents (listeners, dispatch), FinishRemovalsOfNextSlot (the slot is handed to a new
        // entity), AbandonWorkInProgress (Clear, the restore of a snapshot), ReleaseSlot after an
        // interrupted destroy, which takes components off an entity without a notification, the
        // handlers of an Add or Remove that an exception left (before TakePending, if its filter update
        // threw: the notification it is nested in is still held), and NotifyEntityDestroyed for an
        // entity that is not announced, which begins no notification of its own. (None is unposted
        // about such an entity being alive: its creation began none or was cut, and its components go
        // through Remove.)
        private const int UnpostedPending = 1;
        private const int UnpostedHeld = 2;

        // UnpostedPending, UnpostedHeld, both or 0.
        private int _unposted;
        private int _pendingSlot;
        private int _pendingGeneration;
        private int _pendingKey;
        private int _pendingKind;
        private int _pendingTold;
        private int _heldSlot;
        private int _heldGeneration;
        private int _heldKey;
        private int _heldKind;

        // The entities world listeners have not been told of (no OnEntityCreated) that a destroy can
        // find: their destroy is told to no world listener either (NotifyEntityDestroyed). Two kinds:
        // - In progress: the entity a CreateEntity or CopyEntity begun without world listeners is making
        //   (CreateEntityObserved, CopyEntityObserved; one begun with world listeners is a notification of
        //   its own, see CreateEntityNotifying). _unannounced is the innermost one, Generation 0 (no entity
        //   has it) when there is none; the ones it is nested in (a listener of a component of an entity
        //   being made creates another) are in _unannouncedOuter[0, _unannouncedDepth), allocated only
        //   when such a creation nests in another. A creation saves the innermost entry and the depth
        //   when it begins and puts them back when it ends, normally or through its handler (an exception
        //   that a listener catches leaves nothing behind), so an entry is there exactly while its
        //   creation runs: NextTick or SystemsRunner.Run called by a listener in the middle of creations
        //   keeps them.
        // - Cut: the entity of a creation an exception left before it was announced (CutCreation), alive
        //   with what it got: it gets neither OnEntityCreated nor OnEntityDestroyed until the next NextTick
        //   outside a runner or the end of the outermost SystemsRunner.Run (ForgetCut), and is an entity
        //   like any other from then on. In _cut[0, _cutCount).
        // Clear and the restore of a snapshot (AbandonWorkInProgress) empty every entry (DropUnannounced):
        // the entities are gone, and a snapshot brings generations back, so that afterwards an entity
        // world listeners are told about can have the handle of one recorded here. The depth is kept: a
        // creation still running puts back the depth it began at when it ends, and the entries below it
        // are read again. An emptied entry stays empty: when such a creation ends, its own entry (the
        // innermost one then, the creations nested in it having put it back) is empty, so it announces
        // nothing (its handle may name a restored entity now) and puts back no entry it saved.
        private Entity _unannounced;
        private Entity[] _unannouncedOuter;
        private int _unannouncedDepth;
        private Entity[] _cut;
        private int _cutCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void BeginUnannounced(Entity entity, Entity outer) {
            if (outer.Generation != 0) {
                PushUnannounced(outer);
            }
            _unannounced = entity;
        }

        // Ends the creation BeginUnannounced began (outer, outerDepth: what it found then). True when its
        // entry is still there, no Clear or snapshot restore having emptied it; the entry of the creation
        // it is nested in then comes back.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool EndUnannounced(Entity outer, int outerDepth) {
            bool kept = _unannounced.Generation != 0;
            _unannounced = kept ? outer : default;
            _unannouncedDepth = outerDepth;
            return kept;
        }

        // The creation of the entity was cut by an exception before world listeners were told of it.
        // Entries of entities no longer alive are dropped on the way: the list holds no more entries
        // than there are such entities alive.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void CutCreation(Entity entity) {
            if (IsDestroyed || !IsAlive(entity)) {
                return;
            }
            int count = 0;
            for (int i = 0; i < _cutCount; i++) {
                if (IsAlive(_cut[i])) {
                    _cut[count++] = _cut[i];
                }
            }
            if (_cut == null || count == _cut.Length) {
                Array.Resize(ref _cut, Math.Max(4, count * 2));
            }
            _cut[count++] = entity;
            _cutCount = count;
        }

        // NextTick outside a runner and the end of the outermost SystemsRunner.Run: the entities of cut
        // creations are announced entities from now on. The creations in progress keep their entries.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ForgetCut() {
            _cutCount = 0;
        }

        private void DropUnannounced() {
            _unannounced = default;
            if (_unannouncedDepth != 0) {
                Array.Clear(_unannouncedOuter, 0, _unannouncedDepth);
            }
            _cutCount = 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void PushUnannounced(Entity outer) {
            if (_unannouncedOuter == null || _unannouncedDepth == _unannouncedOuter.Length) {
                Array.Resize(ref _unannouncedOuter, Math.Max(4, _unannouncedDepth * 2));
            }
            _unannouncedOuter[_unannouncedDepth++] = outer;
        }

        // The entity of the slot is one world listeners have not been told of (see _unannounced).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool Unannounced(int entityIndex) {
            int generation = _generations[entityIndex];
            if (_unannounced.Index == entityIndex && _unannounced.Generation == generation) {
                return true;
            }
            for (int i = 0; i < _unannouncedDepth; i++) {
                if (_unannouncedOuter[i].Index == entityIndex && _unannouncedOuter[i].Generation == generation) {
                    return true;
                }
            }
            for (int i = 0; i < _cutCount; i++) {
                if (_cut[i].Index == entityIndex && _cut[i].Generation == generation) {
                    return true;
                }
            }
            return false;
        }

        // Clear and the restore of a snapshot (WorldSerializer.Load, into a world without entities): the
        // entities that the operations still running are about are gone, and a snapshot may give their
        // handles to restored entities, which world listeners are told nothing about. So nothing still
        // running goes on with them: every notification in progress is over (no listener of it is told
        // any more, and none is taken for the one a later notification is nested in), every creation in
        // progress announces nothing (DropUnannounced), a DestroyEntity in progress stops (_clears), and so
        // does a CopyEntity.
        internal void AbandonWorkInProgress() {
            // What is unposted is written to _notify first (see _unposted), and ended there.
            if (_unposted != 0) {
                PostUnposted();
            }
            var frames = _notify;
            for (int f = 0; f < _notifyDepth; f++) {
                // No entity has generation 0: the frame matches no entity, and its change never holds.
                frames[f].Generation = 0;
                frames[f].Last = -1;
            }
            DropUnannounced();
            _clears++;
            _releases++;
        }

        private const int LifecycleKey = -1;
        private const int NotifyAdded = 0;
        private const int NotifyRemoved = 1;
        private const int NotifyCreated = 2;
        private const int NotifyDestroyed = 3;

        // Incremented by Clear and by the restore of a snapshot (AbandonWorkInProgress): a DestroyEntity
        // or CopyEntity that a listener interrupted with either stops (the slot is no longer the entity's).
        private int _clears;

        // --- Deferred listener removals (WorldListenerExtensions.UnsubscribeLater) ---
        // Nesting depth of SystemsRunner.Run on this world: the queued removals are applied when the
        // outermost Run returns, where no system is iterating a listener list.
        private int _runDepth;
        private readonly List<IPendingUnsubscribes> _pendingUnsubscribes = new();
        private bool _hasPendingUnsubscribes;

        // Incremented whenever a slot is released (DestroyEntity), by Clear and by the restore of a
        // snapshot (AbandonWorkInProgress): CopyEntity checks the copy and the source only after it changed.
        private int _releases;

        // Snapshot load: unchanged while no entity was destroyed and the world was not cleared.
        internal int Releases => _releases;

        // ComponentPool.CopyTo around an AutoCopy (see CopyTargetHolds).
        internal int Clears => _clears;

        // --- Tick counter ---
        private int _tick;

        // Monotonic counter behind change tracking: every Add or Modify on a
        // tracking pool takes the next value, so "changed since I last ran" is
        // exact regardless of system order within a frame.
        // After int.MaxValue it starts again at 1 (_changeVersionWrapped), so 0 and below never name a
        // write. From then on two values are compared by their age, the number of writes since each
        // (ChangedAfterWrap), which needs every stored version to stay younger than one turn of the
        // counter: at the wrap and every ChangeVersionAgingPeriod writes after it, the versions stored
        // in the tracking pools that are older than ChangeVersionAgeLimit are given exactly that age
        // (AgeChangeVersions). Until the first wrap nothing is aged and versions compare as plain ints.
        private int _changeVersion;
        private bool _changeVersionWrapped;
        // 1 once a thread has begun the aging pass of the first wrap (FirstWrap).
        private int _changeVersionWrapGate;

        internal const int ChangeVersionAgingPeriod = 1 << 29;
        internal const int ChangeVersionAgeLimit = 1 << 30;
        // No stored version is older than ChangeVersionAgeLimit + ChangeVersionAgingPeriod once the
        // counter has started again (the aging keeps them so). A stored version whose age comes out
        // larger is ahead of the counter: Modify and MarkChanged in a ParallelRunner job increment the
        // counter without synchronization, so a worker that read it late can store a value lower than
        // versions other workers already handed out. Such a version is the newest (StoredChangeVersionAge).
        internal const int ChangeVersionLeadLimit = ChangeVersionAgeLimit + ChangeVersionAgingPeriod + (1 << 28);

        /// <summary>
        /// Current change version. Capture it at the end of a system's Run and pass it to
        /// pool.ChangedSince next time to see only components modified since then.
        /// </summary>
        /// <remarks>
        /// The counter advances with every Add, Modify and MarkChanged on a tracking pool. After
        /// <c>int.MaxValue</c> of them it starts again at 1, and <c>ChangedSince</c> keeps working across
        /// that: compare versions with it, not with <c>&gt;</c>. Once the counter has started again, a
        /// bookmark is exact for the next 2^30 (about a billion) such writes; against an older one a
        /// component written before it can be reported as changed, and a bookmark older than
        /// <c>int.MaxValue</c> writes means nothing. 0, the value of a world that tracked no write yet,
        /// always stands for "everything changed since".
        /// </remarks>
        public int ChangeVersion => _changeVersion;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int NextChangeVersion() {
            int version = unchecked(_changeVersion + 1);
            if ((version & (ChangeVersionAgingPeriod - 1)) == 0) {
                version = AgeChangeVersions(version);
            }
            _changeVersion = version;
            return version;
        }

        // The counter reached a multiple of ChangeVersionAgingPeriod, or passed int.MaxValue (the
        // increment made it negative) and starts again at 1. At the wrap the ages are still plain
        // differences; afterwards a stored version left alone for a whole turn would look new again,
        // so the old ones are aged here before a period can take one that far.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int AgeChangeVersions(int version) {
            if (version < 0) {
                if (!Volatile.Read(ref _changeVersionWrapped)) {
                    FirstWrap();
                } else {
                    AgeStoredChangeVersions(int.MaxValue, false);
                }
                return 1;
            }
            if (_changeVersionWrapped) {
                AgeStoredChangeVersions(version, false);
            }
            return version;
        }

        // The first wrap of the counter. The versions stored before it may be of any age, so they are aged
        // by their plain difference to int.MaxValue (afterwards the aging keeps every stored version
        // young, and a version that looks older than that is ahead of the counter). A version of the new
        // turn, which starts again at 1, would look ancient to that pass: in a ParallelRunner job several
        // workers may reach the wrap at once, so one of them ages and the others wait for it before they
        // store a version of the new turn. Once per world, after two billion writes.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FirstWrap() {
            if (Interlocked.CompareExchange(ref _changeVersionWrapGate, 1, 0) == 0) {
                try {
                    AgeStoredChangeVersions(int.MaxValue, true);
                } finally {
                    // Also if the pass threw: the waiting workers go on (no version is lost to the wait).
                    Volatile.Write(ref _changeVersionWrapped, true);
                }
                return;
            }
            var spin = new SpinWait();
            while (!Volatile.Read(ref _changeVersionWrapped)) {
                spin.SpinOnce();
            }
        }

        // wrap: the first wrap of the counter; the versions stored before it may be of any age then.
        private void AgeStoredChangeVersions(int current, bool wrap) {
            var pools = _pools;
            for (int i = 0; i < pools.Length; i++) {
                pools[i]?.AgeChangeVersions(current, wrap);
            }
        }

        // The counter has started again at least once: plain comparison no longer orders versions.
        internal bool ChangeVersionWrapped => _changeVersionWrapped;

        // Number of writes between a version and the counter value `current`, on the ring 1..int.MaxValue.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ChangeVersionAge(int current, int version) {
            int age = current - version;
            return age < 0 ? age + int.MaxValue : age;
        }

        // The age of a version stored in a tracking pool once the counter has started again: a version
        // ahead of the counter (see ChangeVersionLeadLimit) is the newest, age 0.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int StoredChangeVersionAge(int current, int version) {
            int age = ChangeVersionAge(current, version);
            return age > ChangeVersionLeadLimit ? 0 : age;
        }

        // ChangedSince once the counter has started again: the component's version is younger than the
        // bookmark. A bookmark of 0 or below was never the value of a write: everything changed since.
        internal bool ChangedAfterWrap(int changed, int version) {
            if (version <= 0) {
                return true;
            }
            int current = _changeVersion;
            return StoredChangeVersionAge(current, changed) < ChangeVersionAge(current, version);
        }

#if KENSEI_DEBUG
        // Slots whose DestroyEntity is running, innermost last. Listeners legitimately operate
        // on a dying entity (dead flag set, generation unchanged), so handle validation accepts
        // these slots, and only these: a stale handle stays rejected while another entity dies.
        private int[] _dying = new int[4];
        private int _dyingCount;

        private readonly Dictionary<int, string> _names = new();
#endif

        /// <summary>
        /// Attach a debug name to an entity, shown by the inspector and profiler.
        /// Does nothing unless KenseiECS is compiled with KENSEI_DEBUG.
        /// </summary>
        /// <remarks>
        /// The call itself is never removed, so its arguments are always evaluated:
        /// <c>world.SetName(world.CreateEntity(...), "Player")</c> creates the entity in every
        /// configuration. It is deliberately not <c>[Conditional]</c>, which would drop the
        /// arguments with the call and silently skip their side effects without the define.
        /// A name built per call (string interpolation at spawn) is still built in release;
        /// wrap such a call in <c>#if KENSEI_DEBUG</c> if that allocation matters.
        /// </remarks>
        public void SetName(Entity entity, string name) {
#if KENSEI_DEBUG
            if (!IsAlive(entity)) {
                throw new InvalidOperationException(
                    $"SetName on dead entity Entity({entity.Index}, gen {entity.Generation})");
            }
            if (name == null) {
                _names.Remove(entity.Index);
            } else {
                _names[entity.Index] = name;
            }
#endif
        }

        /// <summary> Debug name of an entity, or null. Always null unless KENSEI_DEBUG is defined. </summary>
        public string GetName(Entity entity) {
#if KENSEI_DEBUG
            return IsAlive(entity) && _names.TryGetValue(entity.Index, out var name) ? name : null;
#else
            return null;
#endif
        }

        /// <summary> Number of currently alive entities. </summary>
        public int EntityCount => _aliveCount;
        /// <summary> True after <see cref="Destroy"/> has been called. </summary>
        public bool IsDestroyed => _alive == null;

        /// <summary> Current tick number. Starts at 0, incremented by NextTick(). First run = tick 1. </summary>
        public int Tick => _tick;

        /// <summary>
        /// Advance the tick counter. Call once per frame before systems run. Outside a
        /// <see cref="SystemsRunner.Run(World)"/> it also applies the listener removals queued by
        /// <see cref="WorldListenerExtensions.UnsubscribeLater{T}"/>, for a world whose systems are not
        /// driven by a runner.
        /// </summary>
        public void NextTick() {
            _tick++;
            if (_runDepth == 0) {
                ForgetCut();
                ApplyPendingUnsubscribes();
#if KENSEI_DEBUG
                ReleaseIterationGuards(true);
#endif
            }
        }

        // SystemsRunner.Run brackets its work with these. A system can run another runner's Run
        // inside its own, so only the outermost one applies the deferred removals.
        internal void EnterRun() {
            _runDepth++;
        }

        internal void ExitRun() {
            if (--_runDepth == 0) {
                ForgetCut();
                ApplyPendingUnsubscribes();
#if KENSEI_DEBUG
                ReleaseIterationGuards(true);
#endif
            }
        }

        // ExitRun while a system's exception is on its way out of Run: a listener Equals that throws while
        // the queue is applied must not replace that exception, so its own is dropped here.
        internal void ExitRunAfterFailure() {
            if (--_runDepth == 0) {
                ForgetCut();
                try {
                    ApplyPendingUnsubscribes();
                } catch {
                    // The system's exception is the one Run reports.
                }
#if KENSEI_DEBUG
                // Released without a report: the system's exception is the one Run reports.
                ReleaseIterationGuards(false);
#endif
            }
        }

#if KENSEI_DEBUG
        // NextTick outside a Run and the end of the outermost SystemsRunner.Run: no foreach over a filter
        // can be running here (unless one is wrapped around the call itself), so an iteration a filter
        // still counts belongs to an enumerator driven by hand (GetEnumerator, MoveNext) that was never
        // disposed. Its guard would stay held for good and check every later removal against a cursor
        // nobody moves. The guards are released, then reported.
        private void ReleaseIterationGuards(bool report) {
            if (IsDestroyed) {
                return;
            }
            System.Text.StringBuilder held = null;
            for (int i = 0; i < _allFilters.Count; i++) {
                var filter = _allFilters[i];
                int count = filter.ReleaseIterationGuard();
                if (count != 0 && report) {
                    held ??= new System.Text.StringBuilder();
                    held.Append(held.Length == 0 ? "" : ", ").Append(filter.ToString())
                        .Append(count == 1 ? "" : " (" + count + " enumerators)");
                }
            }
            if (held != null) {
                throw new InvalidOperationException(
                    "An iteration over " + held + " was never ended: Filter.GetEnumerator was called and the enumerator was not disposed " +
                    "(drive it with foreach, or call Dispose when done, also after break), or a loop over the filter is still running around " +
                    "this World.NextTick or SystemsRunner.Run. The removal-during-iteration guard of the filter has been released.");
            }
        }
#endif

        private void ApplyPendingUnsubscribes() {
            if (!_hasPendingUnsubscribes || IsDestroyed) {
                return;
            }
            for (int i = 0; i < _pendingUnsubscribes.Count; i++) {
                _pendingUnsubscribes[i].Apply(this);
            }
            // After the loop: if an Equals threw, the queues not reached yet go at the next Run.
            _hasPendingUnsubscribes = false;
        }

        // The removal queue of listener type T, created on first use; marks the world as having
        // removals to apply at the end of the outermost Run.
        internal PendingUnsubscribes<T> UnsubscribeQueue<T>() where T : class {
            _hasPendingUnsubscribes = true;
            for (int i = 0; i < _pendingUnsubscribes.Count; i++) {
                if (_pendingUnsubscribes[i] is PendingUnsubscribes<T> found) {
                    return found;
                }
            }
            var created = new PendingUnsubscribes<T>();
            _pendingUnsubscribes.Add(created);
            return created;
        }

        /// <summary> Register a world event listener. </summary>
        public void AddEventListener(IWorldEventListener listener) {
            if (_notify == null) {
                GrowNotify();
            }
            var old = _eventListeners;
            var grown = new IWorldEventListener[old.Length + 1];
            Array.Copy(old, grown, old.Length);
            grown[old.Length] = listener;
            KeepNotifiedArray(old);
            _eventListeners = grown;
            RefreshDispatch();
        }

        /// <summary> Unregister a world event listener. </summary>
        public void RemoveEventListener(IWorldEventListener listener) {
            var old = _eventListeners;
            int idx = Array.IndexOf(old, listener);
            if (idx < 0) {
                return;
            }

            var shrunk = new IWorldEventListener[old.Length - 1];
            Array.Copy(old, 0, shrunk, 0, idx);
            Array.Copy(old, idx + 1, shrunk, idx, old.Length - idx - 1);
            KeepNotifiedArray(old);
            _eventListeners = shrunk;
            RefreshDispatch();
        }

        // The listener array is about to be replaced: the notifications in progress keep the array
        // they began with (NotifyFrame.Base).
        private void KeepNotifiedArray(IWorldEventListener[] current) {
            if (_unposted != 0) {
                PostUnposted();
            }
            for (int f = 0; f < _notifyDepth; f++) {
                if (_notify[f].Base == null) {
                    _notify[f].Base = current;
                }
            }
        }

        internal void SuppressEvents(bool suppress) {
            // The dispatch changes: an unposted notification no longer knows that every change is told.
            if (_unposted != 0) {
                PostUnposted();
            }
            _suppressEvents = suppress;
            RefreshDispatch();
        }

        private void RefreshDispatch() {
            _dispatch = _eventListeners.Length > 0 && !_suppressEvents;
        }

        // =====================================================================
        // Enumeration — safe, zero-allocation iteration for debug/editor tools
        // =====================================================================

        /// <summary> Enumerate all alive entities. Zero-allocation. </summary>
        public AliveEntityEnumerable AliveEntities => new(this);

        /// <summary> Enumerate all registered (non-null) component pools. Zero-allocation. </summary>
        public ActivePoolEnumerable ActivePools => new(this);

        /// <summary> Zero-allocation enumerable over alive entities, returned by <see cref="AliveEntities"/>. </summary>
        public readonly struct AliveEntityEnumerable {
            private readonly World _world;

            internal AliveEntityEnumerable(World world) {
                _world = world;
            }

            /// <summary> Returns the enumerator; used by <c>foreach</c>. </summary>
            public Enumerator GetEnumerator() {
                return new Enumerator(_world);
            }

            /// <summary> Struct enumerator — no allocation. </summary>
            public struct Enumerator {
                private readonly World _world;
                private readonly int _snapshotCount;
                private int _index;

                internal Enumerator(World world) {
                    _world = world;
                    _snapshotCount = world._nextIndex;
                    _index = -1;
                }

                /// <summary> Entity at the current position. </summary>
                public Entity Current => _world.GetEntity(_index);

                /// <summary> Advance to the next alive entity. Returns false when no more remain. </summary>
                public bool MoveNext() {
                    while (++_index < _snapshotCount) {
                        if (_world._alive[_index]) {
                            return true;
                        }
                    }
                    return false;
                }
            }
        }

        /// <summary> Zero-allocation enumerable over registered component pools, returned by <see cref="ActivePools"/>. </summary>
        public readonly struct ActivePoolEnumerable {
            private readonly World _world;

            internal ActivePoolEnumerable(World world) {
                _world = world;
            }

            /// <summary> Returns the enumerator; used by <c>foreach</c>. </summary>
            public Enumerator GetEnumerator() {
                return new Enumerator(_world);
            }

            /// <summary> Struct enumerator — no allocation. </summary>
            public struct Enumerator {
                private readonly World _world;
                private int _index;

                internal Enumerator(World world) {
                    _world = world;
                    _index = -1;
                }

                /// <summary> Pool at the current position. </summary>
                public ComponentPoolBase Current => _world._pools[_index];

                /// <summary> Advance to the next non-null pool. Returns false when no more remain. </summary>
                public bool MoveNext() {
                    var pools = _world._pools;
                    while (++_index < pools.Length) {
                        if (pools[_index] != null) {
                            return true;
                        }
                    }
                    return false;
                }
            }
        }

        /// <summary> Create a world with <see cref="WorldConfig.Default"/> settings. </summary>
        public World() : this(WorldConfig.Default()) { }

        /// <summary> Create a world with the given capacities. Non-positive values fall back to <see cref="WorldConfig.Default"/>. </summary>
        public World(WorldConfig config) {
            var defaults = WorldConfig.Default();
            if (config.InitialEntityCapacity <= 0) config.InitialEntityCapacity = defaults.InitialEntityCapacity;
            if (config.InitialPoolSparseCapacity <= 0) config.InitialPoolSparseCapacity = defaults.InitialPoolSparseCapacity;
            if (config.InitialPoolDenseCapacity <= 0) config.InitialPoolDenseCapacity = defaults.InitialPoolDenseCapacity;
            if (config.InitialPoolCount <= 0) config.InitialPoolCount = defaults.InitialPoolCount;
            _config = config;
            Id = Interlocked.Increment(ref _nextWorldId) - 1;
            _generations = new int[_config.InitialEntityCapacity];
            Array.Fill(_generations, 1);
            _alive = new bool[_config.InitialEntityCapacity];
            _componentCounts = new int[_config.InitialEntityCapacity];
            _maskWordCount = 1;
            _componentMasks = new ulong[1][];
            _componentMasks[0] = new ulong[_config.InitialEntityCapacity];
            _freeIndices = new int[Math.Max(16, _config.InitialEntityCapacity / 4)];
            _freeCount = 0;
            _pools = new ComponentPoolBase[_config.InitialPoolCount];
            _filtersByType = new TypeFilters[_config.InitialPoolCount];
            _nextIndex = 0;
            _aliveCount = 0;
#if UNITY_EDITOR || KENSEI_DEBUG
            WorldRegistry.Register(this);
#endif
        }

        // =====================================================================
        // Entity lifecycle
        // =====================================================================

        /// <summary>
        /// Reset the world to a clean state.
        /// All entities destroyed, all pools and filters emptied.
        /// Pools, filters, and their registrations are preserved —
        /// only data is cleared. No reallocation needed on next use.
        /// Does not fire world events. Called by a listener, it ends what is still running about the
        /// entities it removes: a CreateEntity or CopyEntity in progress announces nothing and copies
        /// nothing more, a DestroyEntity stops, and the world listeners not told yet of a change in
        /// progress are not told of it (<see cref="WorldSerializer.Load"/> does the same).
        /// </summary>
        /// <exception cref="ObjectDisposedException"> When the world was destroyed. </exception>
        public void Clear() {
            if (IsDestroyed) {
                throw new ObjectDisposedException(nameof(World), "World.Clear after World.Destroy: a destroyed world has nothing to clear");
            }
            // Clear tells no listener: nothing still running tells them more of the entities it removes.
            AbandonWorkInProgress();
            // Increment generations for ALL used slots to invalidate stale handles.
            // Both alive and dead slots need incrementing — a dead slot's stale reference
            // could otherwise collide with a new entity created after Clear().
            for (int i = 0; i < _nextIndex; i++) {
                _generations[i]++;
                if (_generations[i] == 0) _generations[i] = 1;
            }

            Array.Clear(_alive, 0, _nextIndex);
            Array.Clear(_componentCounts, 0, _nextIndex);
            for (int w = 0; w < _maskWordCount; w++) {
                Array.Clear(_componentMasks[w], 0, _nextIndex);
            }
            if (_usedWords != null) {
                Array.Clear(_usedWords, 0, _nextIndex);
            }
            _freeCount = 0;
            _nextIndex = 0;
            _aliveCount = 0;
            _keptSlots?.Clear();
            _tick = 0;
#if KENSEI_DEBUG
            _names.Clear();
#endif

            // An AutoReset that throws does not leave the world half cleared: every pool, filter and
            // group is still cleared, then the first exception leaves.
            Exception failed = null;
            for (int i = 0; i < _pools.Length; i++) {
                var pool = _pools[i];
                if (pool == null) {
                    continue;
                }
                try {
                    pool.Clear();
                } catch (Exception e) {
                    failed ??= e;
                }
            }
            _orphans = false;

            for (int i = 0; i < _allFilters.Count; i++) {
                _allFilters[i].Clear();
            }

            for (int i = 0; i < _groups.Count; i++) {
                _groups[i].Clear();
            }

            // Every entity is gone, so queued listener removals have nothing left to remove.
            for (int i = 0; i < _pendingUnsubscribes.Count; i++) {
                _pendingUnsubscribes[i].Clear();
            }
            _hasPendingUnsubscribes = false;

            if (failed != null) {
                ExceptionDispatchInfo.Capture(failed).Throw();
            }
        }

        /// <summary>
        /// Fully destroy the world. Nulls all internal references so GC can collect.
        /// World instance should not be used after this call. Calling it again is a no-op;
        /// <see cref="Clear"/>, <see cref="ReserveEntities"/>, every Reserve and filter creation throw
        /// <see cref="ObjectDisposedException"/>, and so do CreateEntity and Pool under KENSEI_DEBUG.
        /// In release CreateEntity and Pool are not checked: NullReferenceException on Mono and .NET, and
        /// on IL2CPP, where World has no null checks, a crash of the player.
        /// If an AutoReset throws while the components are cleared, the world is destroyed all the
        /// same (<see cref="IsDestroyed"/> is true, a second call is a no-op), then the first such
        /// exception is rethrown.
        /// </summary>
        public void Destroy() {
            if (IsDestroyed) {
                return;
            }
            try {
                // Clear finishes before it rethrows what an AutoReset threw.
                Clear();
            } finally {
                Release();
            }
        }

        // The end of Destroy, also when Clear threw: the world drops out of the debug tools and lets go
        // of its storage. Nothing here runs user code.
        private void Release() {
#if KENSEI_DEBUG
            EcsProfiler.OnWorldDestroyed(this);
#endif
#if UNITY_EDITOR || KENSEI_DEBUG
            WorldRegistry.Unregister(this);
#endif
            _eventListeners = Array.Empty<IWorldEventListener>();
            _dispatch = false;
            _generations = null;
            _alive = null;
            _componentCounts = null;
            _componentMasks = null;
            _usedWords = null;
            _freeIndices = null;
            _pools = null;
            _allFilters.Clear();
            _filtersByType = null;
            // Groups reference their pools: kept, they would hold every owned pool's arrays
            // for as long as the destroyed world object is reachable.
            _groups.Clear();
        }

        // =====================================================================
        // Warmup
        // =====================================================================

        /// <summary>
        /// Pre-touch pools and filters to trigger JIT compilation and memory allocation.
        /// Creates a temporary entity, adds a default component of every registered type
        /// (exercises Add paths, component masks, and filter insertion), then destroys it
        /// (exercises Remove paths and filter removal).
        /// Existing entities and their data are not touched. World event listeners
        /// and the profiler do not observe the temporary entity, but typed pool listeners
        /// (IComponentListener) and filter listeners (IFilterListener) do: they get
        /// OnAdded/OnEntityAdded and then OnRemoved/OnEntityRemoved for it, with default
        /// component values. If a listener destroys the temporary entity (a rule that destroys
        /// entities with no health fires on the default value), the remaining types go to a new
        /// temporary entity, never to the freed slot or to an entity the listener created in it.
        /// A type a listener already added to the temporary entity is skipped. If a listener
        /// throws, the temporary entity is still destroyed.
        /// The EventBuffer list pool is not filled (the added components are default,
        /// without lists): use <see cref="EventBuffer{T}.Prewarm"/> for that, and
        /// <see cref="ReserveEntities"/> and <see cref="ComponentPoolBase.Reserve"/> to size storage for the peak.
        /// Call once before gameplay starts (e.g. during loading screen).
        /// </summary>
        public void Warmup() {
            SuppressEvents(true);
            var dummy = Entity.Null;
            try {
                dummy = CreateEntityInternal();

                for (int i = 0; i < _pools.Length; i++) {
                    var pool = _pools[i];
                    if (pool == null) {
                        continue;
                    }
                    // Checked by handle: a listener may have destroyed the temporary entity and
                    // created another one in its slot, which must not get the remaining types.
                    if (!IsAlive(dummy)) {
                        dummy = CreateEntityInternal();
                    } else if (pool.Has(dummy.Index)) {
                        continue;
                    }
                    pool.AddDefault(dummy.Index);
                }
            } finally {
                try {
                    DestroyEntity(dummy);
                } finally {
                    SuppressEvents(false);
                }
            }
        }

        // =====================================================================
        // Capacity
        // =====================================================================

        /// <summary>
        /// Reserve the world's own per-entity storage for <paramref name="entities"/> entity slots
        /// (indices 0 to entities - 1): generations, alive flags, component counts, every mask word (and,
        /// with more than one mask word, the summary of the words in use) and the free-slot list,
        /// sized exactly, so that up to <paramref name="entities"/> entities alive at once never grow
        /// them. Pools and filters are not touched, except the reserved ones: a pool
        /// reserved with <see cref="ComponentPoolBase.Reserve"/> and a filter with a reserve
        /// (<see cref="KenseiECS.Filter.ReservedCount"/> above 0) cover the reserved slots with their
        /// sparse (entity-indexed) side, extended here and by every later call. A filter's reserve taken
        /// from its types is capped at the slots, so it moves with them and its dense array can grow (a
        /// <see cref="KenseiECS.Filter.Entities"/> span taken before is then invalid). No array shrinks; a
        /// repeated call only raises <see cref="ReservedEntities"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The world, the hot pools and the hot filters, nothing else: with this call and
        /// <c>Pool&lt;T&gt;().Reserve(count)</c> for every component type whose count changes during
        /// play, creating and destroying entities (at most <paramref name="entities"/> alive at once),
        /// adding and removing those components (at most their reserve each) and entering and leaving the
        /// filters made of them allocates nothing. A filter whose Inc types are all reserved is reserved
        /// by them (see <see cref="KenseiECS.Filter.ReservedCount"/>), a filter created later included, so
        /// the filters systems create in Init need nothing. A pool or filter that was not reserved keeps
        /// its size and grows on demand. Creating a pool, a filter or a type in a new block of 64 type
        /// indices (one mask word per slot) allocates too: let the systems create them at load.
        /// </para>
        /// <para>
        /// The cost is the world's per-entity arrays (about 13 bytes plus 8 bytes per 64 component types
        /// per slot, and 8 more once a type index of 64 or above is in use) and 4 bytes per slot for each
        /// reserved pool and filter.
        /// The obsolete <see cref="Reserve(int, int)"/> charged every pool and filter for the slots instead, singletons
        /// and the ones created later included.
        /// </para>
        /// <para>
        /// Under KENSEI_DEBUG a later growth of the world's slots or free-slot list past the reserve, or of
        /// a reserved pool's or filter's arrays past theirs, is counted in <see cref="GrowthsAfterReserve"/>
        /// and, while <c>EcsProfiler</c> records this world, logged as a
        /// <c>ProfileEventType.StorageGrown</c> event. While the profiler records, the growth of a pool or
        /// filter that nothing reserved is logged too, marked "not reserved", and not counted: that is how
        /// a forgotten hot type shows.
        /// </para>
        /// <para>
        /// Everything is allocated before it replaces the old storage, and <see cref="ReservedEntities"/>
        /// is raised last: if an allocation fails (<see cref="OutOfMemoryException"/>), the world stays
        /// consistent and usable, some arrays possibly grown, and reserves made afterwards do not try the
        /// failed size.
        /// </para>
        /// <para>Call it at load time, like <see cref="Warmup"/>; it allocates.</para>
        /// </remarks>
        /// <param name="entities"> Number of entity slots to have room for. 0 does nothing. </param>
        /// <exception cref="ArgumentOutOfRangeException"> When <paramref name="entities"/> is negative. </exception>
        /// <exception cref="ObjectDisposedException"> When the world was destroyed. </exception>
        /// <exception cref="OutOfMemoryException">
        /// When an array cannot be allocated; the world stays usable, see the remarks.
        /// </exception>
        public void ReserveEntities(int entities) {
            if (IsDestroyed) {
                throw new ObjectDisposedException(nameof(World), "World.ReserveEntities after World.Destroy: a destroyed world has no storage to grow");
            }
            if (entities < 0) {
                throw new ArgumentOutOfRangeException(nameof(entities), entities, "Must not be negative");
            }
            // Exact size: the call states the need, doubling would overshoot it.
            if (entities > _generations.Length) {
                ResizeEntityStorage(entities);
            }
            // Every slot may be free at once: destroying all reserved entities
            // must not resize the free list.
            if (entities > _freeIndices.Length) {
                Array.Resize(ref _freeIndices, entities);
            }

            // Only the reserved pools and filters follow the slots; every other one keeps its size.
            var pools = _pools;
            for (int i = 0; i < pools.Length; i++) {
                var pool = pools[i];
                if (pool != null && pool.ReservedComponents != 0) {
                    pool.ReserveSparse(entities);
                }
            }
            // A bound from the types moves with the slot count that caps it.
            int slots = entities > _reservedEntities ? entities : _reservedEntities;
            for (int i = 0; i < _allFilters.Count; i++) {
                DeriveReserve(_allFilters[i], slots);
            }

            // Raised only now: a pool or filter reserved later sizes its sparse side from it.
            if (entities > _reservedEntities) {
                _reservedEntities = entities;
            }
        }

        /// <summary>
        /// Entity slots reserved so far: the highest value passed to <see cref="ReserveEntities"/> (or to
        /// the obsolete <see cref="Reserve(int, int)"/>), 0 while nothing was reserved. The world's
        /// per-entity arrays and the sparse side of every reserved pool and filter cover this many slots.
        /// </summary>
        public int ReservedEntities => _reservedEntities;

        /// <summary>
        /// Obsolete: grows the world's storage and every pool and filter, including the ones created
        /// later. Entity side: <paramref name="entities"/> entity slots (as <see cref="ReserveEntities"/>),
        /// and the sparse arrays of every pool and filter cover them. Component side: the dense arrays of
        /// every pool and filter hold at least <paramref name="components"/> entries. Never shrinks.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every pool pays: about 4 bytes × <paramref name="entities"/> and <paramref name="components"/>
        /// slots of its type, singletons and rarely used types included, and so does every pool and filter
        /// created later (1000 types at 50,000 entities: about 200 MB of pool sparse arrays). Use
        /// <see cref="ReserveEntities"/> for the world and <see cref="ComponentPoolBase.Reserve"/> for the
        /// types whose count changes during play; filters over reserved types follow.
        /// </para>
        /// <para>
        /// It does not reserve the pools (<see cref="ComponentPoolBase.ReservedComponents"/> stays 0), so
        /// a later <see cref="ReserveEntities"/> does not extend them. Under KENSEI_DEBUG growth past
        /// either argument is counted in <see cref="GrowthsAfterReserve"/> for every pool and filter.
        /// Allocation failures leave the world consistent, as with <see cref="ReserveEntities"/>.
        /// </para>
        /// <para>Removed in 3.0.</para>
        /// </remarks>
        /// <param name="entities"> Number of entity slots to have room for. </param>
        /// <param name="components">
        /// Dense capacity for every pool and filter of this world. 0 leaves the dense arrays as they are.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException"> When an argument is negative. </exception>
        /// <exception cref="ObjectDisposedException"> When the world was destroyed. </exception>
        /// <exception cref="OutOfMemoryException">
        /// When an array cannot be allocated, also for a size no array can have (<c>int.MaxValue</c>
        /// components with a filter in the world); the world stays usable, see the remarks.
        /// </exception>
        [Obsolete("World.Reserve sizes every pool and filter, singletons and the ones created later included (about 4 bytes x entities and `components` slots per type). " +
            "Use ReserveEntities(entities) for the world and Pool<T>().Reserve(count) for the types whose count changes during play; filters over reserved types follow. " +
            "Removed in 3.0.")]
        public void Reserve(int entities, int components = 0) {
            if (IsDestroyed) {
                throw new ObjectDisposedException(nameof(World), "World.Reserve after World.Destroy: a destroyed world has no storage to grow");
            }
            if (entities < 0) {
                throw new ArgumentOutOfRangeException(nameof(entities), entities, "Must not be negative");
            }
            if (components < 0) {
                throw new ArgumentOutOfRangeException(nameof(components), components, "Must not be negative");
            }
            // Each step allocates what it needs before it replaces anything, so an
            // OutOfMemoryException leaves every array consistent with its neighbours.
            if (entities > _generations.Length) {
                GrowEntityCapacity(entities - 1);
            }
            if (entities > _freeIndices.Length) {
                Array.Resize(ref _freeIndices, entities);
            }

            var pools = _pools;
            for (int i = 0; i < pools.Length; i++) {
                if (pools[i] != null) {
                    pools[i].ReserveSparse(entities);
                    pools[i].ReserveDense(components);
                }
            }
            for (int i = 0; i < _allFilters.Count; i++) {
                _allFilters[i].ReserveSparse(entities);
                _allFilters[i].ReserveDense(components);
            }
            // The slot count caps the reserve filters take from their types, as in ReserveEntities.
            int slots = entities > _reservedEntities ? entities : _reservedEntities;
            for (int i = 0; i < _allFilters.Count; i++) {
                DeriveReserve(_allFilters[i], slots);
            }

            // Recorded only now: pools and filters created later are sized from these, and after a
            // failed Reserve each of them would try (and fail) to allocate the reserve again.
            if (entities > _reservedEntities) {
                _reservedEntities = entities;
            }
            if (entities > _everyPoolEntities) {
                _everyPoolEntities = entities;
            }
            if (components > _everyPoolComponents) {
                _everyPoolComponents = components;
            }
        }

        // ComponentPoolBase.Reserve changed the pool's reserve (or took it back after a failure): the
        // filters over its type take their reserve from the types again (DerivedFilterReserve).
        internal void OnPoolReserved(ComponentPoolBase pool) {
            var table = _filtersByType;
            int typeIndex = pool.TypeIndex;
            if (table == null || (uint)typeIndex >= (uint)table.Length) {
                return;
            }
            var typeFilters = table[typeIndex];
            if (typeFilters == null) {
                return;
            }
            ReserveFromTypes(typeFilters.Include);
            ReserveFromTypes(typeFilters.Any);
        }

        private void ReserveFromTypes(Filter[] filters) {
            for (int i = 0; i < filters.Length; i++) {
                DeriveReserve(filters[i], _reservedEntities);
            }
        }

        // The one place a filter's reserve from its types is set: from the reserves of its types now,
        // capped at entitySlots, so the result does not depend on the order of the Reserve calls.
        private void DeriveReserve(Filter filter, int entitySlots) {
            filter.SetDerivedReserve(DerivedFilterReserve(filter, entitySlots), entitySlots);
        }

        // The reserve a filter takes from the reserves of its component types. An entity in the filter has
        // every Inc type, so with all of them reserved the filter never holds more than the smallest of
        // their reserves; it has at least one Any type, so with all of those reserved it never holds more
        // than their sum. 0 while an Inc type (or, without Inc types, an Any type) is not reserved: entering
        // the filter then involves a type that may grow anyway, and the filter grows on demand too.
        // When entity slots are reserved, no filter holds more entities than there are slots: the bound
        // is capped at entitySlots (0: no cap).
        internal int DerivedFilterReserve(Filter filter, int entitySlots) {
            long bound;
            var include = filter.IncludedTypeIndices;
            if (include.Length > 0) {
                bound = long.MaxValue;
                for (int i = 0; i < include.Length; i++) {
                    int reserved = ReservedComponentsOf(include[i]);
                    if (reserved == 0) {
                        return 0;
                    }
                    if (reserved < bound) {
                        bound = reserved;
                    }
                }
                long anyBound = AnyReserveSum(filter.AnyTypeIndices);
                if (anyBound != 0 && anyBound < bound) {
                    bound = anyBound;
                }
            } else {
                bound = AnyReserveSum(filter.AnyTypeIndices);
            }
            if (entitySlots > 0 && bound > entitySlots) {
                bound = entitySlots;
            }
            return bound > int.MaxValue ? int.MaxValue : (int)bound;
        }

        // Sum of the reserves of the Any types, 0 when there are none or one of them is not reserved.
        private long AnyReserveSum(int[] any) {
            long sum = 0;
            for (int i = 0; i < any.Length; i++) {
                int reserved = ReservedComponentsOf(any[i]);
                if (reserved == 0) {
                    return 0;
                }
                sum += reserved;
            }
            return sum;
        }

        private int ReservedComponentsOf(int typeIndex) {
            var pools = _pools;
            return (uint)typeIndex < (uint)pools.Length && pools[typeIndex] != null
                ? pools[typeIndex].ReservedComponents
                : 0;
        }

        /// <summary>
        /// Number of times a storage array grew past the size a reserve stated for it: the world's
        /// entity slots or free-slot list past <see cref="ReservedEntities"/>; a reserved pool's dense
        /// arrays past its <see cref="ComponentPoolBase.ReservedComponents"/> and its sparse array past
        /// <see cref="ReservedEntities"/> (once entity slots were reserved); a reserved filter's dense
        /// array past its <see cref="KenseiECS.Filter.ReservedCount"/> and its sparse pages past
        /// <see cref="ReservedEntities"/>; with the obsolete <see cref="Reserve(int, int)"/>, every pool
        /// and filter in the dimensions it was given. A pool or filter that nothing reserved grows on
        /// demand and is not counted. Non-zero means a reserve is too small for the peak, and that frame
        /// allocated. Always 0 unless KenseiECS is compiled with KENSEI_DEBUG.
        /// </summary>
        public int GrowthsAfterReserve {
            get {
#if KENSEI_DEBUG
                return _growthsAfterReserve;
#else
                return 0;
#endif
            }
        }

        /// <summary>
        /// The first growth counted by <see cref="GrowthsAfterReserve"/>: which array of which pool,
        /// filter or world outgrew its reserve, its sizes and the tick — the place to look when the
        /// count is not 0, without recording the world in <c>EcsProfiler</c>. Later growths do not
        /// replace it, and <see cref="Clear"/> resets neither it nor the count. Recording it allocates nothing beyond the
        /// owner's name (a pool's type name or a filter's description, built once per pool or filter).
        /// Empty (<see cref="StorageGrowth.IsEmpty"/>) while nothing outgrew a reserve, and always
        /// unless KenseiECS is compiled with KENSEI_DEBUG.
        /// </summary>
        public StorageGrowth FirstGrowthAfterReserve {
            get {
#if KENSEI_DEBUG
                return _firstGrowthAfterReserve;
#else
                return default;
#endif
            }
        }

#if KENSEI_DEBUG
        // Sizes the obsolete Reserve gave every pool and filter: their growth past them is counted.
        internal int EveryPoolEntities => _everyPoolEntities;
        internal int EveryPoolComponents => _everyPoolComponents;

        // A pool or filter that nothing reserved grew: logged (not counted) while the profiler records
        // this world after its entity slots were reserved, so a hot type that was forgotten shows in the
        // Grow filter. Checked before the owner's name is built: off, it costs nothing.
        internal bool LogsUnreservedGrowth => _reservedEntities != 0 && EcsProfiler.IsRecording(this);

        // Called by organic (non-Reserve) growth of an array a reserve covered; reserved is the size it
        // stated. owner and array are constants or the cached name of the pool or filter, so the counter
        // itself allocates nothing.
        internal void OnStorageGrown(string owner, string array, int oldSize, int newSize, int reserved) {
            if (_growthsAfterReserve == 0) {
                _firstGrowthAfterReserve = new StorageGrowth(owner, array, oldSize, newSize, reserved, _tick);
            }
            _growthsAfterReserve++;
            EcsProfiler.OnStorageGrown(this, _tick, owner, array, oldSize, newSize, reserved);
        }

        internal void OnUnreservedGrowth(string owner, string array, int oldSize, int newSize) {
            EcsProfiler.OnStorageGrown(this, _tick, owner, array, oldSize, newSize, 0);
        }

        // World slots and the free-slot list: counted once entity slots were reserved.
        private void OnEntityStorageGrown(string array, int oldSize, int newSize) {
            if (_reservedEntities != 0) {
                OnStorageGrown(nameof(World), array, oldSize, newSize, _reservedEntities);
            }
        }

        // Debug-only guard for operations that would otherwise fail with a NullReferenceException
        // on a destroyed world (on IL2CPP, without null checks here, with a crash).
        private void ThrowIfDestroyed(string operation) {
            if (IsDestroyed) {
                throw new ObjectDisposedException(nameof(World), $"World.{operation} after World.Destroy");
            }
        }
#endif

        // Snapshot restore: claim a specific slot with a specific generation.
        // Only valid on an empty world; FinishRestore rebuilds the free list.
        internal void RestoreEntity(int index, int generation) {
            if (index >= _generations.Length) {
                GrowEntityCapacity(index);
            }
            if (_alive[index]) {
                throw new InvalidOperationException($"Snapshot restores entity slot {index} twice");
            }

            _generations[index] = generation;
            _alive[index] = true;
            _componentCounts[index] = 0;
            _aliveCount++;
            if (index >= _nextIndex) {
                _nextIndex = index + 1;
            }
        }

        // Slots kept off the free list until Clear (ReleaseSlot of an interrupted destroy with orphans,
        // and a snapshot restore of such a slot). Null until the first.
        private List<int> _keptSlots;

        private void KeepSlot(int slot) {
            (_keptSlots ??= new List<int>()).Add(slot);
        }

        internal int KeptSlotCount => _keptSlots?.Count ?? 0;

        internal int KeptSlotAt(int position) {
            return _keptSlots[position];
        }

        // Snapshot save: the free-slot list, bottom to top (CreateEntity takes the top one first).
        internal int FreeSlotCount => _freeCount;

        internal int FreeSlotAt(int position) {
            return _freeIndices[position];
        }

        // Snapshot restore (version 2): a slot that held no entity in the saved world. `generation` is
        // its generation there; `savedFree` tells whether it was below the saved world's high-water
        // mark (a free slot: its next entity gets generation + 1) or above it (a slot a Clear left
        // with a raised generation: its next entity gets that generation). `savedMark` and `ownMark`
        // are the high-water marks of the saved world and of this one before the restore.
        // The world loaded into may have a past of its own in the slot, as after a Clear before a
        // rollback: the handles of entities that lived there after the snapshot was taken may still be
        // kept by a view or a system. Of the generations the two worlds would give the next entity in
        // the slot the later one is kept, so a handle that is dead in either world stays dead. A slot
        // this world never used takes the saved generation as it is, and the next entity there gets
        // the handle it would have got in the saved world.
        internal void RestoreFreeSlot(int index, int generation, bool savedFree, int savedMark, int ownMark) {
            if (index >= _generations.Length) {
                GrowEntityCapacity(index);
            }
            if (_alive[index]) {
                throw new InvalidOperationException($"Snapshot restores entity slot {index} twice");
            }
            int next = savedFree ? NextGeneration(generation) : generation;
            int own = _generations[index];
            if (index < ownMark) {
                // A free slot of this world.
                next = LaterGeneration(next, NextGeneration(own));
            } else if (own != 1) {
                // Above this world's mark, raised by a Clear.
                next = LaterGeneration(next, own);
            }
            // Below the high-water mark of the restored world the slot is free: its next entity gets one
            // more than the stored generation.
            bool free = index < savedMark || index < ownMark;
            _generations[index] = free ? PreviousGeneration(next) : next;
        }

        // The generation the next entity in a free slot gets: one more, skipping 0, as in
        // CreateEntityInternal.
        private static int NextGeneration(int generation) {
            generation = unchecked(generation + 1);
            return generation == 0 ? 1 : generation;
        }

        private static int PreviousGeneration(int generation) {
            generation = unchecked(generation - 1);
            return generation == 0 ? -1 : generation;
        }

        // The later of two generations of one slot. Generations count up past int.MaxValue into the
        // negative numbers, so "later" is the sign of the difference, as for sequence numbers.
        private static int LaterGeneration(int a, int b) {
            return unchecked(a - b) >= 0 ? a : b;
        }

        // savedMark is the saved world's high-water mark (0 in a version 1 snapshot, which does not
        // store it): the slots below it that hold no entity are free here as they were there.
        // savedFreeList holds them in the order of the saved world's free-slot list, bottom to top
        // (none for version 1), and `listed` marks them: the entities created after Load take the
        // slots, and get the handles, they would have got in the saved world. Every other slot without
        // an entity below the new high-water mark (this world's own free slots above the saved mark;
        // all of them for version 1) goes below those, lowest on top: they are taken in ascending
        // order once the saved list runs out, as the saved world would take new slots.
        // The kept slots (kept, keptCount: the saved world kept them off its free list until Clear) are
        // kept off here too, marked in `listed` as well.
        internal void FinishRestore(int tick, int savedMark, int[] savedFreeList, int savedFreeCount, bool[] listed,
            int[] kept, int keptCount) {
            if (savedMark > _nextIndex) {
                if (savedMark > _generations.Length) {
                    GrowEntityCapacity(savedMark - 1);
                }
                _nextIndex = savedMark;
            }
            _freeCount = 0;
            if (_freeIndices.Length < _nextIndex) {
                _freeIndices = new int[Math.Max(_freeIndices.Length * 2, _nextIndex)];
            }
            for (int i = _nextIndex - 1; i >= 0; i--) {
                if (!_alive[i] && (i >= listed.Length || !listed[i])) {
                    _freeIndices[_freeCount++] = i;
                }
            }
            for (int i = 0; i < savedFreeCount; i++) {
                _freeIndices[_freeCount++] = savedFreeList[i];
            }
            // This world's own kept slots hold no orphans (Load refuses those): they are free above.
            _keptSlots?.Clear();
            for (int i = 0; i < keptCount; i++) {
                KeepSlot(kept[i]);
            }
            _tick = tick;
        }

        // Allocate a live slot with no components. Callers must add at least one
        // component before dispatching OnEntityCreated.
        // Inlined into its callers: left to the JIT it is a call in CreateEntity, unless something
        // else about the caller (a handler, for one) happens to change its mind.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Entity CreateEntityInternal() {
#if KENSEI_DEBUG
            if (_alive == null) {
                ThrowIfDestroyed("CreateEntity");
            }
#endif
            int index;
            int generation;

            if (_freeCount > 0) {
                index = _freeIndices[--_freeCount];
                // Generation changes when a slot is reused, not when it is freed:
                // GetEntity on a dead slot then yields the dead entity's own handle
                // instead of forging the handle of whatever lives there next.
                generation = _generations[index] + 1;
                if (generation == 0) {
                    generation = 1;
                }
                _generations[index] = generation;
            } else {
                index = _nextIndex;
                if (index >= _generations.Length) {
#if KENSEI_DEBUG
                    OnEntityStorageGrown("entity slots", _generations.Length, Math.Max(_generations.Length * 2, index + 1));
#endif
                    GrowEntityCapacity(index);
                }
                generation = _generations[index];
                // Claimed only once the slot exists: on a destroyed world the access above throws
                // first, and _nextIndex stays 0, so IsAlive and DestroyEntity keep returning
                // false and doing nothing instead of reading the nulled arrays.
                _nextIndex = index + 1;
            }

            // Neither the mask words nor the component count are zeroed here: a free slot's
            // are guaranteed zero by DestroyEntity (every removal clears its bit, a completed
            // drain leaves the count at zero, and an interrupted destroy clears both when it
            // releases the slot), by Clear, and by fresh allocation of new slots/words.
            _alive[index] = true;
            _aliveCount++;

            var entity = new Entity(index, generation);
#if KENSEI_DEBUG
            EcsProfiler.OnEntityCreated(this, _tick, index, generation);
#endif
            return entity;
        }

        /// <summary>
        /// Create an entity with one initial component.
        /// OnEntityCreated fires after the component is added, so listeners never
        /// observe an entity without components. If a listener of the component destroys
        /// the entity, OnEntityCreated does not fire and the returned handle is dead; neither
        /// does OnEntityDestroyed for it, which would tell world listeners of an entity they never
        /// heard of.
        /// </summary>
        public Entity CreateEntity<T>(T component) where T : struct, IComponent {
            if (_dispatch) {
                return CreateEntityNotifying(component);
            }
            var entity = CreateEntityInternal();
            if (_listening != 0) {
                return CreateEntityObserved(entity, component);
            }
            // No typed listener and no filter listener in this world, and nothing is dispatched to
            // world listeners: the Add runs no callback, so nothing can destroy the entity or
            // subscribe a listener before it returns, and there is no one to send OnEntityCreated to.
            // No handler here (it costs 4% of this call on Mono): if the Add throws, which without
            // callbacks only storage that cannot grow makes it do, the entity is not recorded as cut
            // (CutCreation) the way CreateEntityObserved records it.
            Add(entity, component);
            return entity;
        }

        // CreateEntity without world listeners, in a world with typed or filter listeners: one of
        // them may run during the Add.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private Entity CreateEntityObserved<T>(Entity entity, T component) where T : struct, IComponent {
            // The entity is not announced yet (see _unannounced), until OnEntityCreated.
            var outer = _unannounced;
            int outerDepth = _unannouncedDepth;
            BeginUnannounced(entity, outer);
            try {
                Add(entity, component);
            } catch {
                // Never announced: it stays so until the next NextTick (see _unannounced).
                if (EndUnannounced(outer, outerDepth)) {
                    CutCreation(entity);
                }
                throw;
            }
            // A listener of the component may have subscribed the first world listener. A Clear or a
            // snapshot restored since ended the creation: nothing is announced.
            if (EndUnannounced(outer, outerDepth)) {
                DispatchEntityCreated(entity);
            }
            return entity;
        }

        // CreateEntityInternal while world listeners may be notified. When the slot it hands out next
        // is one whose old entity world listeners are still being told lost a component (a listener
        // destroyed the entity during that removal and now creates another: a replacement), those
        // listeners are told first (FinishRemovalsOfSlot): the removal holds, the old entity is gone,
        // and they hear it before the new entity's events on the same index. The slot is handed out
        // as it would be without listeners: a listener never changes which slot or handle an entity
        // gets. Only the paths that dispatch pay for the check: without world listeners no
        // notification is open.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Entity CreateEntityNotified() {
            FinishRemovalsOfNextSlot();
            return CreateEntityInternal();
        }

        // The test for a notification in progress is inlined into the callers: without one (the usual
        // case) there is nothing to finish and no call.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FinishRemovalsOfNextSlot() {
            if ((_notifyDepth | _unposted) != 0) {
                FinishOpenRemovalsOfNextSlot();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FinishOpenRemovalsOfNextSlot() {
            // An unposted removal may be one of the slot handed out next: it is looked for in _notify.
            int unposted = _unposted;
            if (((unposted & UnpostedPending) != 0 && _pendingKind == NotifyRemoved)
                || ((unposted & UnpostedHeld) != 0 && _heldKind == NotifyRemoved)) {
                PostUnposted();
            }
            int free;
            while (_notifyDepth != 0 && (free = _freeCount) > 0 && RemovalOpen(_freeIndices[free - 1])) {
                FinishRemovalsOfSlot(_freeIndices[free - 1]);
            }
        }

        // CreateEntity with world listeners: the creation is a notification of its own from the start
        // (BeginHeld), so a DestroyEntity of the new entity by a listener of its component, before
        // OnEntityCreated, tells no world listener of it (see TellWorld).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private Entity CreateEntityNotifying<T>(T component) where T : struct, IComponent {
            var entity = CreateEntityNotified();
            int depth = BeginHeld(entity.Index, entity.Generation, LifecycleKey, NotifyCreated);
            try {
                Add(entity, component);
                FinishCreated(entity, depth);
            } catch {
                // An exception out of the Add leaves the entity never announced, until the next NextTick
                // (see _unannounced).
                if (CreationUntold(depth)) {
                    CutCreation(entity);
                }
                EndNotify(depth);
                throw;
            }
            EndNotify(depth);
            return entity;
        }

        // In the handler of CreateEntityNotifying, for its creation (notification `depth`): no world
        // listener was told OnEntityCreated (the exception left the Add), and no Clear or snapshot
        // restore ended the creation (AbandonWorkInProgress). The notifications begun inside it have
        // ended (their callers end them in handlers too), so what is still unposted is the creation:
        // held while the component is added, pending once its listeners are told.
        private bool CreationUntold(int depth) {
            int unposted = _unposted;
            if (unposted != 0) {
                return unposted == UnpostedHeld;
            }
            ref var frame = ref _notify[depth];
            return frame.Generation != 0 && frame.Told < 0;
        }

        // OnEntityCreated of an entity whose creation is notification `depth` (-1: none was begun,
        // there were no world listeners then). While the creation is still unposted nothing has
        // destroyed the entity or changed the dispatch (see _unposted), so neither is read.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FinishCreated(Entity entity, int depth) {
            if (depth < 0) {
                DispatchEntityCreated(entity);
            } else if (_unposted == UnpostedHeld && _notifyDepth == 0) {
                // The usual case, written out: the creation is still held and no other notification
                // is in progress, so it is nested in none. It becomes the pending one (as TakePending
                // makes it) and every listener is told.
                _pendingSlot = entity.Index;
                _pendingGeneration = entity.Generation;
                _pendingKey = LifecycleKey;
                _pendingKind = NotifyCreated;
                _pendingTold = -1;
                _unposted = UnpostedPending;
                TellPending(depth, entity.Index, entity.Generation, LifecycleKey, NotifyCreated);
            } else if (_unposted != 0 || (_dispatch && IsAlive(entity))) {
                NotifyLifecycle(depth, entity.Index, entity.Generation, NotifyCreated, false);
            }
        }

        /// <summary>
        /// Destroy an entity. O(number of component types on the entity).
        /// Removes all components and returns the slot to the free list; the slot's
        /// generation changes when it is reused.
        /// Also called automatically when the last component is removed.
        /// Listeners of a component removed here see the components not removed yet
        /// (Has, Get). A listener that calls <see cref="Clear"/> ends the destroy: Clear has
        /// already removed everything and released the slot.
        /// If a listener or AutoReset throws, the slot is still released, but
        /// components not yet removed stay orphaned in their pools; the slot leaves
        /// every filter and group and is not reused until <see cref="Clear"/>, which
        /// removes the orphans.
        /// </summary>
        public void DestroyEntity(Entity entity) {
            if (!IsAlive(entity)) {
                return;
            }

            DestroyEntityInternal(entity.Index);
        }

        private void DestroyEntityInternal(int idx) {
            // Dead before anything else — listeners can call DestroyEntity or Remove
            // on this entity re-entrantly, and the IsAlive check turns that into a no-op.
            _alive[idx] = false;
            // A listener may call Clear, which resets the slot (and may hand it to an entity
            // the listener creates next): from then on nothing here is this entity's.
            int clears = _clears;

#if KENSEI_DEBUG
            if (_dyingCount == _dying.Length) {
                Array.Resize(ref _dying, _dyingCount * 2);
            }
            _dying[_dyingCount++] = idx;
            EcsProfiler.OnEntityDestroyed(this, _tick, idx, _generations[idx]);
#endif
            // The entity is destroyed whatever throws: when a world listener of the destroy throws, its
            // components are still removed, and when a removal throws (a listener, AutoReset), the slot
            // is still released. Written with handlers that rethrow, not as finally blocks: the JIT
            // calls a finally as a function on the way out without an exception, twice per destroy here.
            try {
                DispatchEntityDestroyed(idx);
            } catch {
                // An exception of the removals replaces the listener's, as it does leaving a finally.
                DrainAndRelease(idx, clears);
                throw;
            }
            try {
                if (_clears == clears) {
                    DrainComponents(idx, clears);
                }
            } catch {
                EndDestroy(idx, clears, false);
                throw;
            }
            EndDestroy(idx, clears, true);
        }

        // The removals and the release of DestroyEntityInternal, for its handler.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DrainAndRelease(int idx, int clears) {
            try {
                if (_clears == clears) {
                    DrainComponents(idx, clears);
                }
            } catch {
                EndDestroy(idx, clears, false);
                throw;
            }
            EndDestroy(idx, clears, true);
        }

        // drained: the removals completed (or a Clear made them moot); see ReleaseSlot.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EndDestroy(int idx, int clears, bool drained) {
            if (_clears == clears) {
                ReleaseSlot(idx, drained);
            }
#if KENSEI_DEBUG
            // Nested destroys finish first, so this one is on top.
            _dyingCount--;
#endif
        }

        // Listeners may re-add components mid-removal. OnComponentAdded bumps the
        // count unconditionally and OnComponentRemoved leaves it alone for a dead
        // entity, so a non-zero count after a pass means "something was re-added":
        // one int read instead of re-scanning every mask word. The mask is not cleared
        // ahead of the removals: each one clears its own bit, so the listeners of a
        // removed component still see the others (Has), and OnComponentRemoved keeps the
        // dying entity out of filters those components would let it into.
        //
        // A pass stops as soon as it has met as many bits as the count it started from, when
        // nothing was added meanwhile (the count is still 0): no bit is left in the words after.
        // The count is never below the number of set bits: it equals it while the entity is alive,
        // an Add raises both, and a removal from the dying entity lowers only the bits. So the
        // bits met, all set when the pass started (nothing was added), are every bit there was,
        // and each was removed (a bit set again means an Add, which the count shows). A component
        // removed by a listener before its bit is reached keeps the pass from stopping early, and
        // it reads every word as before. An auto-destroy (count 0) reads no word at all.
        // The one exception is an orphan (_orphans): a component an interrupted destroy left in its
        // pool without a bit. Its removal lowers the count of the entity that took the slot, so the
        // count no longer bounds the bits, and every pass reads every word until Clear.
        // After word 0 the pass reads only the words whose bit is set in _usedWords (NextUsedWord),
        // a clear bit meaning a zero word. The mask arrays and the word count are read once and
        // again only after a word whose removals ran user code (a listener may grow them), and so
        // is the summary, before each next word: an empty word costs the load of its array and of
        // the slot's bits. The loop is bounded by _maskWordCount, not by the outer array's length:
        // an EnsureMaskWords that ran out of memory may leave words past the count unallocated.
        private void DrainComponents(int idx, int clears) {
#if KENSEI_DEBUG
            int cleanupPasses = 0;
#endif
            do {
#if KENSEI_DEBUG
                if (++cleanupPasses > 1000) {
                    throw new InvalidOperationException(
                        $"DestroyEntity({idx}) cannot finish: a listener keeps re-adding components to the dying entity on every removal pass");
                }
#endif
                int remaining = _componentCounts[idx];
                _componentCounts[idx] = 0;
                if (_orphans) {
                    // The count does not bound the bits: no early stop in this pass.
                    remaining = int.MaxValue;
                } else if (remaining == 0) {
                    // No bit is set (the count is never below them), and none was added.
                    return;
                }
                var masks = _componentMasks;
                int words = _maskWordCount;
                for (int w = 0; w < words; w = NextUsedWord(idx, w)) {
                    ulong mask = masks[w][idx];
                    if (mask == 0) {
                        continue;
                    }
                    do {
                        if (_clears != clears) {
                            // A listener of the last removal called Clear: the slot is not this
                            // entity's any more, an entity the listener created may hold it.
                            return;
                        }
                        int bit = TrailingZeroCount(mask);
                        _pools[(w << 6) | bit].Remove(idx);
                        mask &= mask - 1;
                        remaining--;
                    } while (mask != 0);
                    if (remaining <= 0 && _componentCounts[idx] == 0) {
                        // Every bit the pass started with is gone and none was added. After a
                        // Clear (count reset) nothing is removed any more either way.
                        return;
                    }
                    masks = _componentMasks;
                    words = _maskWordCount;
                }
                // After a Clear the count is another entity's (or 0): no further pass.
            } while (_componentCounts[idx] != 0 && _clears == clears);
        }

        // The next mask word after w that may hold a component of the slot's entity, int.MaxValue when
        // none does. Read from _usedWords every time: user code between two calls may have added a
        // component in a new word (or created _usedWords, growing the world past one word). Without
        // _usedWords, and from word 63 on (one bit stands for all of them), every word is next.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int NextUsedWord(int idx, int w) {
            var usedWords = _usedWords;
            if (usedWords == null || w >= 63) {
                return w + 1;
            }
            ulong above = usedWords[idx] >> (w + 1);
            return above != 0 ? w + 1 + TrailingZeroCount(above) : int.MaxValue;
        }

        // A completed drain leaves every mask word and the count zero; only an interrupted one
        // (a throwing listener or AutoReset) needs the slot scrubbed here.
        private void ReleaseSlot(int idx, bool drained) {
#if KENSEI_DEBUG
            _names.Remove(idx);
#endif
            bool orphaned = false;
            if (!drained) {
                _componentCounts[idx] = 0;
                for (int w = 0; w < _maskWordCount; w++) {
                    ref ulong word = ref _componentMasks[w][idx];
                    if (word != 0) {
                        // The components of these bits stay in their pools: see _orphans.
                        orphaned = true;
                        word = 0;
                    }
                }
                if (orphaned) {
                    _orphans = true;
                    LeaveFiltersAndGroups(idx);
                    // The bits went without a notification: an unposted one of this slot can no longer
                    // take its change for granted.
                    if (_unposted != 0) {
                        PostUnposted();
                    }
                }
            }
            var usedWords = _usedWords;
            if (usedWords != null) {
                usedWords[idx] = 0;
            }
            _aliveCount--;
            _releases++;
            if (orphaned) {
                // The slot does not go back to the free list until Clear: a new entity in it would meet
                // the orphans (an Add of one of their types throws "already has", and a pool's Has,
                // which an owning group checks, would see them as the new entity's).
                KeepSlot(idx);
                return;
            }

            int free = _freeCount;
            var freeIndices = _freeIndices;
            if (free == freeIndices.Length) {
                freeIndices = GrowFreeIndices();
            }
            freeIndices[free] = idx;
            _freeCount = free + 1;
        }

        // The released slot of an interrupted destroy whose components stay orphaned in their pools: it
        // has no entity and no bit, so it leaves every filter it is still in and every owning group
        // (a group would otherwise count it as a member while every owned component is there),
        // without notifying anyone, as SettleAfterListenerThrew settles filters. Only on that path.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LeaveFiltersAndGroups(int idx) {
            for (int i = 0; i < _allFilters.Count; i++) {
                var filter = _allFilters[i];
                if (filter.Contains(idx)) {
                    filter.SetMemberQuietly(idx, false);
                }
            }
            for (int i = 0; i < _groups.Count; i++) {
                _groups[i].OnRemoving(idx);
            }
        }

        // Out of ReleaseSlot: on IL2CPP the Array.Resize call would add a metadata initialization
        // check to every DestroyEntity.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int[] GrowFreeIndices() {
#if KENSEI_DEBUG
            OnEntityStorageGrown("free-slot list", _freeIndices.Length, _freeIndices.Length * 2);
#endif
            Array.Resize(ref _freeIndices, _freeIndices.Length * 2);
            return _freeIndices;
        }

        /// <summary> Check if entity is alive. O(1). </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsAlive(Entity entity) {
            int idx = entity.Index;
            return idx < _nextIndex
                && _alive[idx]
                && _generations[idx] == entity.Generation;
        }

        /// <summary>
        /// Get the Entity handle for a slot index.
        /// For a dead slot this returns the handle of the entity that last lived
        /// there (IsAlive is false for it). An int index from a filter is only
        /// valid until the end of the current iteration — once the slot is reused
        /// the same int names a different entity.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Entity GetEntity(int entityIndex) {
            return new Entity(entityIndex, _generations[entityIndex]);
        }

        /// <summary> Handle for a slot index if that slot currently holds an alive entity. Safe for any index. </summary>
        public bool TryGetEntity(int entityIndex, out Entity entity) {
            if ((uint)entityIndex < (uint)_nextIndex && _alive[entityIndex]) {
                entity = new Entity(entityIndex, _generations[entityIndex]);
                return true;
            }
            entity = Entity.Null;
            return false;
        }

        /// <summary>
        /// Copy an entity — creates a new entity with copies of all components.
        /// Returns the new entity. OnEntityCreated fires after all components are copied.
        /// If a listener of a copied component destroys the copy, copying stops, OnEntityCreated
        /// does not fire and the returned handle is dead (the slot may already hold an entity the
        /// listener created). If a listener destroys the source, copying stops there and the copy
        /// keeps what it got. A source with no components left (inside the removal of its last
        /// component: an IWorldEventListener.OnComponentRemoved or an IFilterListener.OnEntityRemoved
        /// of it, which runs before the auto-destroy) is not copied: CopyEntity returns Entity.Null
        /// and creates nothing, in every build. If an AutoCopy or a listener of a copied component
        /// throws, the copy is destroyed (world listeners hear nothing of it) and the exception is rethrown.
        /// </summary>
        public Entity CopyEntity(Entity source) {
            // The world listeners still to be told of a removal of the slot handed out next are told first
            // (see CreateEntityNotified): one of them may destroy the source, which is checked after them.
            if (_dispatch) {
                FinishRemovalsOfNextSlot();
            }
            if (!IsAlive(source)) {
#if KENSEI_DEBUG
                throw new InvalidOperationException(
                    $"CopyEntity on dead entity Entity({source.Index}, gen {source.Generation})");
#else
                return Entity.Null;
#endif
            }

            // A copy without components would be an entity that no filter sees and nothing destroys.
            if (_componentCounts[source.Index] == 0) {
                return Entity.Null;
            }

            // With world listeners the copy is a notification from the start, as in CreateEntity.
            // No user code ran since the removals were finished: the next slot has none left.
            if (_dispatch) {
                return CopyEntityNotifying(source);
            }
            var copy = CreateEntityInternal();
            if ((_listening | _autoCopyPools) != 0) {
                return CopyEntityObserved(source, copy);
            }
            int clears = _clears;
            // No typed or filter listener and no AutoCopy in this world, and nothing is dispatched to
            // world listeners: the copy runs no user code, so nothing can destroy an entity or
            // subscribe a listener before it is done, and there is no one to send OnEntityCreated to
            // (see CreateEntity). The loop over the components stays in this method, as it was
            // before the copy had a handler. If a component cannot be stored (storage that cannot
            // grow), the copy is left as CopyEntityObserved leaves it: not announced, destroyed.
            try {
                CopyEachComponent(source, copy, clears);
            } catch {
                var outer = _unannounced;
                int outerDepth = _unannouncedDepth;
                BeginUnannounced(copy, outer);
                DestroyFailedCopy(copy, clears);
                EndUnannounced(outer, outerDepth);
                throw;
            }
            return copy;
        }

        // CopyEntity without world listeners, in a world with typed or filter listeners or AutoCopy:
        // one of them may run while the components are copied.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private Entity CopyEntityObserved(Entity source, Entity copy) {
            int clears = _clears;
            var outer = _unannounced;
            int outerDepth = _unannouncedDepth;
            BeginUnannounced(copy, outer);
            try {
                CopyEachComponent(source, copy, clears);
            } catch {
                // Destroyed while it is still unannounced: world listeners hear nothing of it.
                DestroyFailedCopy(copy, clears);
                EndUnannounced(outer, outerDepth);
                throw;
            }
            // A listener of a copied component may have subscribed the first world listener. A Clear or
            // a snapshot restored since ended the copy: nothing is announced.
            if (EndUnannounced(outer, outerDepth)) {
                DispatchEntityCreated(copy);
            }
            return copy;
        }

        // CopyEntity with world listeners: the copy is a notification from the start, as in CreateEntity.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private Entity CopyEntityNotifying(Entity source) {
            var copy = CreateEntityInternal();
            int clears = _clears;
            int depth = BeginHeld(copy.Index, copy.Generation, LifecycleKey, NotifyCreated);
            try {
                // When AutoCopy or a listener throws, the copy is destroyed before the exception
                // leaves, inside its own creation: it is never announced to world listeners.
                try {
                    CopyEachComponent(source, copy, clears);
                } catch {
                    DestroyFailedCopy(copy, clears);
                    throw;
                }
                FinishCreated(copy, depth);
            } catch {
                EndNotify(depth);
                throw;
            }
            EndNotify(depth);
            return copy;
        }

        // The copy of a CopyEntity whose AutoCopy or listener threw, destroyed before the exception
        // leaves (the handlers around CopyEachComponent): the caller never gets its handle, so a copy
        // left with some components, or none, would be an entity nothing can reach (with none, one
        // that no filter sees and nothing destroys). Destroyed inside its own creation, it is never
        // announced to world listeners. Not after a Clear or a snapshot restore (clears: _clears when the
        // copy began): the handle may name a restored entity then.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DestroyFailedCopy(Entity copy, int clears) {
            if (_clears != clears || !IsAlive(copy)) {
                return;
            }
            try {
                DestroyEntityInternal(copy.Index);
            } catch {
                // The exception of the copy is the one CopyEntity reports.
            }
        }

        // The components of CopyEntity, until a listener destroys the copy or the source, clears the world
        // or restores a snapshot (clears: _clears when the copy began; after a restore both handles may
        // name restored entities).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CopyEachComponent(Entity source, Entity copy, int clears) {
            int srcIdx = source.Index;
            int dstIdx = copy.Index;

            int releases = _releases;
            // Word 0 and the words whose bit is set in _usedWords, as in DrainComponents; the mask
            // arrays and the word count are re-read only after a word whose copies ran user code (a
            // listener may grow them). Bounded by _maskWordCount, as in DrainComponents.
            var masks = _componentMasks;
            int words = _maskWordCount;
            for (int w = 0; w < words; w = NextUsedWord(srcIdx, w)) {
                ulong mask = masks[w][srcIdx];
                if (mask == 0) {
                    continue;
                }
                do {
                    // A listener of a copied component destroyed an entity: if it was the copy or the
                    // source (by handle: an entity it created may have taken the freed slot), stop.
                    if (_releases != releases) {
                        if (!CopyGoesOn(source, copy, clears)) {
                            return;
                        }
                        releases = _releases;
                    }
                    int bit = TrailingZeroCount(mask);
                    _pools[(w << 6) | bit].CopyTo(srcIdx, dstIdx);
                    mask &= mask - 1;
                } while (mask != 0);
                masks = _componentMasks;
                words = _maskWordCount;
            }
        }

        // A CopyEntity (clears: _clears when it began) goes on after user code ran: no Clear or snapshot
        // restore since, and the copy and the source alive (by handle: an entity a listener created may
        // have taken a freed slot).
        internal bool CopyGoesOn(Entity source, Entity copy, int clears) {
            return CopyTargetHolds(copy, clears) && IsAlive(source);
        }

        // The copy of a CopyEntity (clears: _clears when it began) can still take a component.
        internal bool CopyTargetHolds(Entity copy, int clears) {
            return _clears == clears && IsAlive(copy);
        }

        /// <summary>
        /// Append the type indices of all components on the entity to result.
        /// Returns the number of components. Resolve names via ComponentType.TypeOf.
        /// </summary>
        public int GetComponentTypes(Entity entity, List<int> result) {
#if KENSEI_DEBUG
            if (!IsAlive(entity)) {
                throw new InvalidOperationException(
                    $"GetComponentTypes on dead entity Entity({entity.Index}, gen {entity.Generation})");
            }
#endif
            int idx = entity.Index;
            int added = 0;
            for (int w = 0; w < _maskWordCount; w++) {
                ulong mask = _componentMasks[w][idx];
                while (mask != 0) {
                    int bit = TrailingZeroCount(mask);
                    result.Add((w << 6) | bit);
                    added++;
                    mask &= mask - 1;
                }
            }
            return added;
        }

        /// <summary> Number of components on the entity. O(1). </summary>
        public int GetComponentCount(Entity entity) {
#if KENSEI_DEBUG
            if (!IsAlive(entity)) {
                throw new InvalidOperationException(
                    $"GetComponentCount on dead entity Entity({entity.Index}, gen {entity.Generation})");
            }
#endif
            return _componentCounts[entity.Index];
        }

        // =====================================================================
        // Component access
        // =====================================================================

        /// <summary> Get (or lazily create) a typed component pool. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ComponentPool<T> Pool<T>() where T : struct, IComponent {
            int typeIdx = ComponentType<T>.Index;
            var pools = _pools;
#if KENSEI_DEBUG
            if (pools == null) {
                ThrowIfDestroyed("Pool");
            }
#endif
            if ((uint)typeIdx < (uint)pools.Length && pools[typeIdx] is ComponentPool<T> pool) {
                return pool;
            }

            return CreatePool<T>(typeIdx);
        }

        /// <summary> Untyped pool for a type index, or null if no component of that type was ever added. </summary>
        public ComponentPoolBase GetPool(int typeIndex) {
            var pools = _pools;
            return (uint)typeIndex < (uint)pools.Length ? pools[typeIndex] : null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ComponentPool<T> CreatePool<T>(int typeIdx) where T : struct, IComponent {
            EnsurePoolCapacity(typeIdx);
            EnsureMaskCapacity(typeIdx);

            // A new pool is not reserved: only the obsolete Reserve sizes every pool, the later ones too.
            int sparseCapacity = Math.Max(_config.InitialPoolSparseCapacity, _everyPoolEntities);
            int denseCapacity = Math.Max(_config.InitialPoolDenseCapacity, _everyPoolComponents);
            var pool = new ComponentPool<T>(this, sparseCapacity, denseCapacity);
            _pools[typeIdx] = pool;
            return pool;
        }

        /// <summary> Add a component to an entity. Throws if the entity already has it. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref T Add<T>(Entity entity, T component) where T : struct, IComponent {
#if KENSEI_DEBUG
            ValidateHandle<T>(entity, "Add");
#endif
            return ref Pool<T>().Add(entity.Index, component);
        }

        /// <summary>
        /// Get a component by ref.
        /// The ref is valid until the next Add or Remove of the same component type on any entity
        /// (Add may grow the pool, Remove swaps another component into the freed slot).
        /// When the type belongs to an owning group, an Add or Remove of any of the group's
        /// types invalidates it too. Changes to other component types do not affect it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref T Get<T>(Entity entity) where T : struct, IComponent {
#if KENSEI_DEBUG
            ValidateHandle<T>(entity, "Get");
#endif
            return ref Pool<T>().Get(entity.Index);
        }

        /// <summary> Check if entity has a component. Does not create the pool. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Has<T>(Entity entity) where T : struct, IComponent {
#if KENSEI_DEBUG
            ValidateHandle<T>(entity, "Has");
#endif
            int typeIdx = ComponentType<T>.Index;
            int word = typeIdx >> 6;
            if (word >= _maskWordCount) {
                return false;
            }

            ulong[] maskWord = _componentMasks[word];
            if ((uint)entity.Index >= (uint)maskWord.Length) {
                return false;
            }

            return (maskWord[entity.Index] & (1UL << (typeIdx & 63))) != 0;
        }

        // A live entity has the component (snapshot save: not a dying entity's, not an orphan).
        internal bool HoldsComponent(int entityIndex, int typeIndex) {
            return (uint)entityIndex < (uint)_nextIndex && _alive[entityIndex] && HasComponentBit(entityIndex, typeIndex);
        }

        // The slot's mask has the type's bit: the world counts the component as its entity's.
        internal bool HasComponentBit(int entityIndex, int typeIndex) {
            int word = typeIndex >> 6;
            return word < _maskWordCount && (_componentMasks[word][entityIndex] & (1UL << (typeIndex & 63))) != 0;
        }

        /// <summary>
        /// Remove a component from an entity. No-op if the entity does not have it;
        /// does not create the pool. Auto-destroys the entity if it was the last component.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Remove<T>(Entity entity) where T : struct, IComponent {
#if KENSEI_DEBUG
            ValidateHandle<T>(entity, "Remove");
#endif
            int typeIdx = ComponentType<T>.Index;
            var pools = _pools;
#if KENSEI_DEBUG
            if (pools == null) {
                ThrowIfDestroyed("Pool");
            }
#endif
            if ((uint)typeIdx < (uint)pools.Length && pools[typeIdx] is ComponentPool<T> pool) {
                pool.Remove(entity.Index);
            }
        }

        // =====================================================================
        // Owning groups
        // =====================================================================

        /// <summary> Number of registered owning groups. </summary>
        public int GroupCount => _groups.Count;

        /// <summary> Registered group by position, for tooling. </summary>
        public Group GetGroup(int index) {
            return _groups[index];
        }

        /// <summary>
        /// Owning group over two component types. Their pools' dense arrays are kept
        /// aligned so members can be iterated through Data1/Data2 without lookups.
        /// Each pool can belong to one group only; calling again with the same types
        /// returns the existing group.
        /// </summary>
        public Group<T1, T2> Group<T1, T2>()
            where T1 : struct, IComponent
            where T2 : struct, IComponent {
            var p1 = Pool<T1>();
            var p2 = Pool<T2>();
            var pools = new ComponentPoolBase[] { p1, p2 };
            if (FindGroup(pools) is Group<T1, T2> existing) {
                return existing;
            }
            return RegisterGroup(new Group<T1, T2>(p1, p2), pools);
        }

        /// <summary>
        /// Owning group over three component types. Their pools' dense arrays are kept
        /// aligned so members can be iterated through Data1..Data3 without lookups.
        /// Each pool can belong to one group only; calling again with the same types
        /// returns the existing group.
        /// </summary>
        public Group<T1, T2, T3> Group<T1, T2, T3>()
            where T1 : struct, IComponent
            where T2 : struct, IComponent
            where T3 : struct, IComponent {
            var p1 = Pool<T1>();
            var p2 = Pool<T2>();
            var p3 = Pool<T3>();
            var pools = new ComponentPoolBase[] { p1, p2, p3 };
            if (FindGroup(pools) is Group<T1, T2, T3> existing) {
                return existing;
            }
            return RegisterGroup(new Group<T1, T2, T3>(p1, p2, p3), pools);
        }

        /// <summary>
        /// Owning group over four component types. Their pools' dense arrays are kept
        /// aligned so members can be iterated through Data1..Data4 without lookups.
        /// Each pool can belong to one group only; calling again with the same types
        /// returns the existing group.
        /// </summary>
        public Group<T1, T2, T3, T4> Group<T1, T2, T3, T4>()
            where T1 : struct, IComponent
            where T2 : struct, IComponent
            where T3 : struct, IComponent
            where T4 : struct, IComponent {
            var p1 = Pool<T1>();
            var p2 = Pool<T2>();
            var p3 = Pool<T3>();
            var p4 = Pool<T4>();
            var pools = new ComponentPoolBase[] { p1, p2, p3, p4 };
            if (FindGroup(pools) is Group<T1, T2, T3, T4> existing) {
                return existing;
            }
            return RegisterGroup(new Group<T1, T2, T3, T4>(p1, p2, p3, p4), pools);
        }

        private Group FindGroup(ComponentPoolBase[] pools) {
            for (int i = 0; i < _groups.Count; i++) {
                if (_groups[i].OwnsExactly(pools)) {
                    return _groups[i];
                }
            }
            return null;
        }

        private TGroup RegisterGroup<TGroup>(TGroup group, ComponentPoolBase[] pools) where TGroup : Group {
            for (int i = 0; i < pools.Length; i++) {
                if (pools[i]._ownerGroup != null) {
                    throw new InvalidOperationException(
                        $"Pool<{pools[i].ComponentType.Name}> is already owned by another group — a component type can belong to one owning group only");
                }
                for (int j = 0; j < i; j++) {
                    if (pools[j] == pools[i]) {
                        throw new InvalidOperationException(
                            $"Group lists {pools[i].ComponentType.Name} twice");
                    }
                }
            }

            for (int i = 0; i < pools.Length; i++) {
                pools[i].SetOwnerGroup(group);
            }
            _groups.Add(group);
            group.Populate();
            return group;
        }

        // =====================================================================
        // Singletons — a component type that exists on exactly one entity
        // =====================================================================

        /// <summary> True when exactly one entity has a component of type T. </summary>
        public bool HasSingleton<T>() where T : struct, IComponent {
            int typeIdx = ComponentType<T>.Index;
            var pools = _pools;
            return (uint)typeIdx < (uint)pools.Length && pools[typeIdx] is ComponentPool<T> pool && pool.Count == 1;
        }

        /// <summary> The only component of type T. Throws unless exactly one entity has it. </summary>
        public ref T GetSingleton<T>() where T : struct, IComponent {
            var pool = Pool<T>();
            if (pool.Count != 1) {
                ThrowNotSingleton<T>(pool.Count);
            }
            return ref pool.RawData[0];
        }

        /// <summary> The entity holding the only component of type T. Throws unless exactly one entity has it. </summary>
        public Entity GetSingletonEntity<T>() where T : struct, IComponent {
            var pool = Pool<T>();
            if (pool.Count != 1) {
                ThrowNotSingleton<T>(pool.Count);
            }
            return GetEntity(pool.RawEntities[0]);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNotSingleton<T>(int count) {
            throw new InvalidOperationException(
                $"Singleton<{typeof(T).Name}> requires exactly one entity with the component, found {count}");
        }

#if KENSEI_DEBUG
        internal void ValidateHandle<T>(Entity entity, string operation) where T : struct, IComponent {
            int idx = entity.Index;
            if (idx >= 0 && idx < _nextIndex && _generations[idx] == entity.Generation) {
                // A dead slot with a matching generation is either mid-destroy
                // (listeners legitimately touch the dying entity) or a stale handle
                // whose slot has not been reused yet.
                if (_alive[idx] || IsDying(idx)) {
                    return;
                }
            }

            throw new InvalidOperationException(
                $"{operation}<{typeof(T).Name}> on dead entity Entity({idx}, gen {entity.Generation})");
        }

        // Pool int-API guard: an int index carries no generation, so the only
        // thing that can be checked is that the slot is alive (or dying).
        internal bool IsSlotAcceptingComponents(int entityIndex) {
            return (uint)entityIndex < (uint)_nextIndex
                && (_alive[entityIndex] || IsDying(entityIndex));
        }

        // The listener extensions' guard: a live entity, or one whose own DestroyEntity is running (its
        // listeners may unsubscribe from it then, as ValidateHandle lets them touch it).
        internal bool IsAliveOrDying(Entity entity) {
            int idx = entity.Index;
            return idx >= 0 && idx < _nextIndex && _generations[idx] == entity.Generation
                && (_alive[idx] || IsDying(idx));
        }

        // The slot's own DestroyEntity is running (not merely some entity's).
        private bool IsDying(int entityIndex) {
            for (int i = _dyingCount - 1; i >= 0; i--) {
                if (_dying[i] == entityIndex) {
                    return true;
                }
            }
            return false;
        }
#endif

        // =====================================================================
        // Filter API
        // =====================================================================

        /// <summary> Number of registered filters. </summary>
        public int FilterCount => _allFilters.Count;

        /// <summary> Registered filter by position, for tooling. </summary>
        public Filter GetFilter(int index) {
            return _allFilters[index];
        }

        /// <summary> Start building a new filter. Build filters in Init, not per frame. </summary>
        public FilterBuilder Filter() {
            return new FilterBuilder(this);
        }

        /// <summary> Filter from a static spec: world.Filter&lt;Inc&lt;Position, Velocity&gt;&gt;(). </summary>
        public Filter Filter<TSpec>()
            where TSpec : struct, IFilterSpec {
            var builder = new FilterBuilder(this);
            default(TSpec).Apply(builder);
            return builder.End();
        }

        /// <summary> Filter from two static specs: world.Filter&lt;Inc&lt;Position&gt;, Exc&lt;Frozen&gt;&gt;(). </summary>
        public Filter Filter<TSpec1, TSpec2>()
            where TSpec1 : struct, IFilterSpec
            where TSpec2 : struct, IFilterSpec {
            var builder = new FilterBuilder(this);
            default(TSpec1).Apply(builder);
            default(TSpec2).Apply(builder);
            return builder.End();
        }

        /// <summary> Filter from three static specs: world.Filter&lt;Inc&lt;A&gt;, Exc&lt;B&gt;, Any&lt;C, D&gt;&gt;(). </summary>
        public Filter Filter<TSpec1, TSpec2, TSpec3>()
            where TSpec1 : struct, IFilterSpec
            where TSpec2 : struct, IFilterSpec
            where TSpec3 : struct, IFilterSpec {
            var builder = new FilterBuilder(this);
            default(TSpec1).Apply(builder);
            default(TSpec2).Apply(builder);
            default(TSpec3).Apply(builder);
            return builder.End();
        }

        /// <summary>
        /// Register a filter. If identical constraints already exist, returns existing filter.
        /// Populates the filter with all currently matching entities.
        /// </summary>
        internal Filter RegisterFilter(int[] includes, int[] excludes, int[] any) {
            if (IsDestroyed) {
                throw new ObjectDisposedException(nameof(World), "World.Filter after World.Destroy");
            }
            foreach (var existing in _allFilters) {
                if (ArraysEqual(existing.IncludedTypeIndices, includes)
                    && ArraysEqual(existing.ExcludedTypeIndices, excludes)
                    && ArraysEqual(existing.AnyTypeIndices, any)) {
                    return existing;
                }
            }

            var filter = new Filter(includes, excludes, any,
                Math.Max(_config.InitialPoolDenseCapacity, _everyPoolComponents));
            filter._world = this;
            if (_everyPoolEntities > 0) {
                filter.ReserveSparse(_everyPoolEntities);
            }
            // A filter over reserved types is reserved by them from the start, so populating it and
            // the play that follows do not grow it. Sized before it is registered: if the allocation
            // fails, the world never sees a filter that was not populated.
            DeriveReserve(filter, _reservedEntities);
            _allFilters.Add(filter);

            // Pre-allocate mask words for every word this filter constrains,
            // so EntityMatchesFilter never has to bounds-check against
            // _maskWordCount — an unregistered type's word just reads zeros.
            EnsureMaskWords(filter.IncludeMask.Length);

            foreach (int typeIdx in includes) {
                Append(ref TypeFiltersFor(typeIdx).Include, filter);
            }

            foreach (int typeIdx in excludes) {
                Append(ref TypeFiltersFor(typeIdx).Exclude, filter);
            }

            foreach (int typeIdx in any) {
                Append(ref TypeFiltersFor(typeIdx).Any, filter);
            }

            PopulateFilter(filter);

            return filter;
        }

        // Filter.AddListener/RemoveListener: the filter got its first listener (+1) or lost its last
        // one (-1). Every type it constrains counts it, so adding one of them takes the notifying path.
        internal void OnFilterListening(Filter filter, int delta) {
            _listening += delta;
            if (_filtersByType == null) {
                // Destroyed world: no structural change happens any more.
                return;
            }
            CountListening(filter.IncludedTypeIndices, delta);
            CountListening(filter.ExcludedTypeIndices, delta);
            CountListening(filter.AnyTypeIndices, delta);
        }

        private void CountListening(int[] types, int delta) {
            for (int i = 0; i < types.Length; i++) {
                TypeFiltersFor(types[i]).Listening += delta;
            }
        }

        private TypeFilters TypeFiltersFor(int typeIndex) {
            if (typeIndex >= _filtersByType.Length) {
                Array.Resize(ref _filtersByType, Math.Max(_filtersByType.Length * 2, typeIndex + 1));
            }
            return _filtersByType[typeIndex] ??= new TypeFilters();
        }

        private static void Append(ref Filter[] filters, Filter filter) {
            Array.Resize(ref filters, filters.Length + 1);
            filters[filters.Length - 1] = filter;
        }

        // =====================================================================
        // Filter notifications — called by ComponentPool on Add/Remove
        // =====================================================================

        // OnComponentAdded results: no filter or world listener ran, so the component is where the
        // pool stored it; listeners ran and the entity still has it (it may have moved in the dense
        // arrays); or a listener removed it again or destroyed the entity, whose slot may hold
        // another entity now.
        internal const int AddedQuietly = 0;
        internal const int AddedKept = 1;
        internal const int AddedLost = 2;

        /// <summary>
        /// Called by ComponentPool after a component is added.
        /// Increments component count and updates relevant filters.
        /// Returns <see cref="AddedQuietly"/>, <see cref="AddedKept"/> or <see cref="AddedLost"/>.
        /// </summary>
        // Inlined into the pool's Add: a type no filter mentions (the common event or tag type without
        // a filter of its own, with no world listener) costs the count, the mask bit and one table
        // read, without a call. Types with filters continue in OnComponentAddedFiltered.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int OnComponentAdded(int entityIndex, int typeIndex) {
            _componentCounts[entityIndex]++;
            int word = typeIndex >> 6;
            ref ulong bits = ref _componentMasks[word][entityIndex];
            ulong before = bits;
            bits = before | (1UL << (typeIndex & 63));
            if (before == 0 && word != 0) {
                // The word was empty: from now on DestroyEntity and CopyEntity read it. A world with a
                // second mask word has _usedWords (EnsureMaskWords made both).
                _usedWords[entityIndex] |= 1UL << (word < 63 ? word : 63);
            }

            var table = _filtersByType;
            if ((uint)typeIndex < (uint)table.Length) {
                var typeFilters = table[typeIndex];
                if (typeFilters != null) {
                    return OnComponentAddedFiltered(typeFilters, entityIndex, typeIndex);
                }
            }

            if (!_dispatch) {
                return AddedQuietly;
            }
            return OnComponentAddedNotifying(null, entityIndex, typeIndex);
        }

        // OnComponentAdded for a type that filters mention. No filter of this type has listeners and
        // nothing is dispatched: no user code runs here, so the filters are updated without
        // re-checks and the component stays put.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int OnComponentAddedFiltered(TypeFilters typeFilters, int entityIndex, int typeIndex) {
            if (!_dispatch && typeFilters.Listening == 0) {
                UpdateFiltersOnAddQuietly(typeFilters, entityIndex);
                return AddedQuietly;
            }
            return OnComponentAddedNotifying(typeFilters, entityIndex, typeIndex);
        }

        // No user code runs here (no filter listener, AddEntity/RemoveEntity call none), so the mask
        // arrays cannot be replaced during the loops: they are read once instead of once per filter.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateFiltersOnAddQuietly(TypeFilters typeFilters, int entityIndex) {
            var masks = _componentMasks;
            var include = typeFilters.Include;
            for (int i = 0; i < include.Length; i++) {
                var filter = include[i];
                if (EntityMatchesFilter(masks, filter, entityIndex)) {
                    filter.AddEntity(entityIndex);
                }
            }

            var exclude = typeFilters.Exclude;
            for (int i = 0; i < exclude.Length; i++) {
                exclude[i].RemoveEntity(entityIndex);
            }

            var any = typeFilters.Any;
            for (int i = 0; i < any.Length; i++) {
                var filter = any[i];
                if (EntityMatchesFilter(masks, filter, entityIndex)) {
                    filter.AddEntity(entityIndex);
                }
            }
        }

        // OnComponentAdded when filter or world listeners may run.
        // With world listeners the Add is a notification of the slot and the type from the start
        // (BeginNotify), before the filters are updated: a filter listener that removes the
        // component again, or destroys the entity, tells no world listener of that removal (none has
        // heard of the Add yet), and the world listeners then hear of neither.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int OnComponentAddedNotifying(TypeFilters typeFilters, int entityIndex, int typeIndex) {
            // Read before any listener runs: a listener may destroy the entity and let a new one
            // take the slot, which only the generation tells apart.
            int generation = _generations[entityIndex];
            if (!_dispatch) {
                bool ran = typeFilters != null && UpdateFiltersOnAdd(typeFilters, entityIndex, typeIndex, generation);
                if (ran && !StillHas(entityIndex, typeIndex, generation)) {
                    return AddedLost;
                }
                // A world listener that a filter listener subscribed meanwhile is not told of this
                // Add: it happened before the listener subscribed (see TellWorld).
                return ran ? AddedKept : AddedQuietly;
            }

            var listeners = _eventListeners;
            if (listeners.Length == 1 && (typeFilters == null || typeFilters.Listening == 0)
                && !NotifyOpen(entityIndex, typeIndex, generation)) {
                // One world listener, no filter listener of the type and no notification of the
                // entity's component in progress: nothing runs before the listener, and a change
                // nested in its call has nothing to be limited to (it has heard of this one), so no
                // notification is kept (see TellWorld).
                if (typeFilters != null) {
                    UpdateFiltersOnAddQuietly(typeFilters, entityIndex);
                }
                listeners[0].OnComponentAdded(entityIndex, typeIndex);
                return StillHas(entityIndex, typeIndex, generation) ? AddedKept : AddedLost;
            }

            int depth = BeginNotify(entityIndex, generation, typeIndex, NotifyAdded);
            // Still unposted after the last listener: nothing removed the component (see _unposted).
            bool kept;
            try {
                bool ran = typeFilters != null && UpdateFiltersOnAdd(typeFilters, entityIndex, typeIndex, generation);
                if (TakePending(entityIndex, generation, typeIndex, NotifyAdded)) {
                    // Nothing reached for the notification while the filters were updated, and it is
                    // not nested in one of the same entity and type: every listener is told.
                    TellPending(depth, entityIndex, generation, typeIndex, NotifyAdded);
                } else if (_dispatch) {
                    // (A filter listener may have unsubscribed every world listener.)
                    bool settled = !ran;
                    var told = NotifiedListeners(depth, entityIndex, generation, typeIndex, NotifyAdded, ref settled, out int first, out int last);
                    TellWorld(told, first, last, depth, entityIndex, generation, typeIndex, NotifyAdded, settled);
                }
                kept = _unposted != 0;
            } catch {
                EndNotify(depth);
                // An exception out of the filter update leaves before TakePending, which posts a held
                // notification of the same entity and type that this one is nested in (the change this
                // one undoes). A listener that catches the exception lets that one go on: posted here,
                // it looks at the world before it tells anyone (see _unposted).
                if (_unposted != 0) {
                    PostUnposted();
                }
                throw;
            }
            EndNotify(depth);
            return kept || StillHas(entityIndex, typeIndex, generation) ? AddedKept : AddedLost;
        }

        // A filter or world listener threw in the middle of an Add or Remove on the slot's entity (called
        // by the dispatch that caught the exception, before it lets it go on; under KENSEI_DEBUG also
        // by a filter about to report a removal that breaks a running loop, see
        // Filter.ReportRemovalDuringIteration). The pool, the mask and the
        // count already hold the change; the filters the update had not reached do not, and an entity
        // that lost its last component is still alive. Both are settled here from the state of the slot,
        // without notifying anyone: the exception ends the notifications of that change, and the world
        // it leaves is consistent. No handler sits in the Add and Remove paths themselves; the price is
        // a pass over every filter of the world, paid only when a listener throws.
        // A live entity is in exactly the filters it matches. A slot whose entity is being destroyed
        // (or was, by the listener) only leaves the filters it no longer matches and enters none, as in
        // UpdateFiltersOfDying; it leaves the others as the destroy removes its components.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void SettleAfterListenerThrew(int entityIndex) {
            if (IsDestroyed) {
                // The listener destroyed the world before it threw.
                return;
            }
            bool alive = _alive[entityIndex];
            for (int i = 0; i < _allFilters.Count; i++) {
                var filter = _allFilters[i];
                bool matches = EntityMatchesFilter(filter, entityIndex);
                if (matches != filter.Contains(entityIndex) && (alive || !matches)) {
                    filter.SetMemberQuietly(entityIndex, matches);
                }
            }
            // The auto-destroy of a Remove that took the last component. It is a change of its own and
            // reports OnEntityDestroyed. A world listener that throws there as well does not replace
            // the exception on its way out, the first one: the entity is destroyed all the same
            // (DestroyEntityInternal releases the slot in a finally), and its exception is dropped.
            if (alive && _componentCounts[entityIndex] == 0) {
                try {
                    DestroyEntityInternal(entityIndex);
                } catch {
                    // The exception that brought the world here is the one reported.
                }
            }
        }

        // Adding T moves the entity into Inc/Any filters of T and out of its Exc filters. A filter
        // listener may remove T again, directly or by destroying the entity (whose slot a new entity
        // may then take): the nested Remove already put the entity back into the Exc filters and
        // updated the rest, so the update stops there. Only a filter whose listeners ran can cause
        // that (AddEntity/RemoveEntity return true then), so only then is the entity re-checked.
        // Returns true when a filter listener ran.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool UpdateFiltersOnAdd(TypeFilters typeFilters, int entityIndex, int typeIndex, int generation) {
            bool ran = false;
            var include = typeFilters.Include;
            for (int i = 0; i < include.Length; i++) {
                var filter = include[i];
                if (EntityMatchesFilter(filter, entityIndex) && filter.AddEntity(entityIndex)) {
                    ran = true;
                    if (!StillHas(entityIndex, typeIndex, generation)) {
                        return true;
                    }
                }
            }

            var exclude = typeFilters.Exclude;
            for (int i = 0; i < exclude.Length; i++) {
                if (exclude[i].RemoveEntity(entityIndex)) {
                    ran = true;
                    if (!StillHas(entityIndex, typeIndex, generation)) {
                        return true;
                    }
                }
            }

            var any = typeFilters.Any;
            for (int i = 0; i < any.Length; i++) {
                var filter = any[i];
                if (EntityMatchesFilter(filter, entityIndex) && filter.AddEntity(entityIndex)) {
                    ran = true;
                }
            }
            return ran;
        }

        // The entity that got the component (same generation) still has it. The mask arrays are
        // re-read: a listener may have grown them.
        private bool StillHas(int entityIndex, int typeIndex, int generation) {
            return _generations[entityIndex] == generation
                && (_componentMasks[typeIndex >> 6][entityIndex] & (1UL << (typeIndex & 63))) != 0;
        }

        /// <summary>
        /// Called by ComponentPool after a component is removed.
        /// Decrements component count, updates filters,
        /// and auto-destroys the entity if no components remain.
        /// Listeners observe the entity while it is still alive; when the removed
        /// component was the last one, auto-destroy follows the dispatch.
        /// </summary>
        // Inlined into the pool's Remove: for a type no filter mentions, with no world listener, no
        // user code runs between the decrement and the auto-destroy check, so the count it decremented
        // decides without reading the count and the alive flag again. Types with filters continue in
        // OnComponentRemovedFiltered.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void OnComponentRemoved(int entityIndex, int typeIndex) {
            if (_dispatch) {
                OnComponentRemovedNotifying(entityIndex, typeIndex);
                return;
            }

            var table = _filtersByType;
            if ((uint)typeIndex < (uint)table.Length) {
                var typeFilters = table[typeIndex];
                if (typeFilters != null) {
                    OnComponentRemovedFiltered(typeFilters, entityIndex, typeIndex);
                    return;
                }
            }

            _componentMasks[typeIndex >> 6][entityIndex] &= ~(1UL << (typeIndex & 63));
            // A dying entity (DestroyEntity removes its components one by one) keeps its count.
            if (_alive[entityIndex] && --_componentCounts[entityIndex] == 0) {
                DestroyEntityInternal(entityIndex);
            }
        }

        // True when removing a component of this type runs no callback in the world: no world listener
        // and no filter of the type with listeners (the auto-destroy then dispatches nothing either).
        internal bool RemovesQuietly(int typeIndex) {
            if (_dispatch) {
                return false;
            }
            var table = _filtersByType;
            if ((uint)typeIndex < (uint)table.Length) {
                var typeFilters = table[typeIndex];
                if (typeFilters != null && typeFilters.Listening != 0) {
                    return false;
                }
            }
            return true;
        }

        // OnComponentRemoved without world listeners, for a type that filters mention.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OnComponentRemovedFiltered(TypeFilters typeFilters, int entityIndex, int typeIndex) {
            // A dying entity (DestroyEntity removes its components one by one) keeps its count.
            bool alive = _alive[entityIndex];
            int count = 0;
            if (alive) {
                count = --_componentCounts[entityIndex];
            }
            _componentMasks[typeIndex >> 6][entityIndex] &= ~(1UL << (typeIndex & 63));

            if (typeFilters.Listening == 0) {
                // No filter listener can run: nothing changes the entity between the decrement and
                // the auto-destroy check.
                if (alive) {
                    UpdateFiltersOnRemoveQuietly(typeFilters, entityIndex);
                    if (count == 0) {
                        DestroyEntityInternal(entityIndex);
                    }
                } else {
                    UpdateFiltersOfDying(typeFilters, entityIndex, typeIndex);
                }
                return;
            }

            // A world listener that a filter listener subscribes meanwhile is not told of this removal:
            // it happened before the listener subscribed (see TellWorld).
            if (alive) {
                UpdateFiltersOnRemove(typeFilters, entityIndex, typeIndex);
            } else {
                UpdateFiltersOfDying(typeFilters, entityIndex, typeIndex);
            }

            // A filter listener may have changed the entity (re-added components, destroyed it) or
            // handed the slot to a new entity: read again.
            if (_componentCounts[entityIndex] == 0 && _alive[entityIndex]) {
                DestroyEntityInternal(entityIndex);
            }
        }


        // OnComponentRemoved when world listeners are dispatched to. As in OnComponentAddedNotifying
        // the removal is a notification from the start, before the filters are updated: a filter
        // listener that adds the component back tells no world listener of that Add, and the world
        // listeners then hear of neither.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OnComponentRemovedNotifying(int entityIndex, int typeIndex) {
            bool alive = _alive[entityIndex];
            if (alive) {
                _componentCounts[entityIndex]--;
            }
            _componentMasks[typeIndex >> 6][entityIndex] &= ~(1UL << (typeIndex & 63));

            var table = _filtersByType;
            TypeFilters typeFilters = null;
            if ((uint)typeIndex < (uint)table.Length) {
                typeFilters = table[typeIndex];
            }

            // Without filter listeners no user code runs before the world listeners.
            bool quiet = typeFilters == null || typeFilters.Listening == 0;
            var listeners = _eventListeners;
            int generation = _generations[entityIndex];
            if (quiet && listeners.Length == 1 && !NotifyOpen(entityIndex, typeIndex, generation)) {
                // As in OnComponentAddedNotifying: one world listener, nothing to keep.
                if (typeFilters != null) {
                    if (alive) {
                        UpdateFiltersOnRemoveQuietly(typeFilters, entityIndex);
                    } else {
                        UpdateFiltersOfDying(typeFilters, entityIndex, typeIndex);
                    }
                }
                try {
                    listeners[0].OnComponentRemoved(entityIndex, typeIndex);
                } catch {
                    SettleAfterListenerThrew(entityIndex);
                    throw;
                }
                if (_componentCounts[entityIndex] == 0 && _alive[entityIndex]) {
                    DestroyEntityInternal(entityIndex);
                }
                return;
            }

            int depth = BeginNotify(entityIndex, generation, typeIndex, NotifyRemoved);
            // Set once the listeners are being told: an exception from then on is a listener's.
            bool telling = false;
            try {
                if (typeFilters != null) {
                    if (alive) {
                        UpdateFiltersOnRemove(typeFilters, entityIndex, typeIndex);
                    } else {
                        UpdateFiltersOfDying(typeFilters, entityIndex, typeIndex);
                    }
                }
                // Still unposted, and not nested in a notification of the same entity and type: every
                // listener is told (TellPending). Otherwise the listeners are chosen as before.
                bool pending = TakePending(entityIndex, generation, typeIndex, NotifyRemoved);
                IWorldEventListener[] told = null;
                int first = 0;
                int last = -1;
                bool settled = quiet;
                // (A filter listener may have unsubscribed every world listener.)
                if (!pending && _dispatch) {
                    told = NotifiedListeners(depth, entityIndex, generation, typeIndex, NotifyRemoved, ref settled, out first, out last);
                }
                telling = true;
                if (pending) {
                    TellPending(depth, entityIndex, generation, typeIndex, NotifyRemoved);
                } else if (told != null) {
                    TellWorld(told, first, last, depth, entityIndex, generation, typeIndex, NotifyRemoved, settled);
                }
            } catch {
                EndNotify(depth);
                // As in OnComponentAddedNotifying: the held notification this one is nested in.
                if (_unposted != 0) {
                    PostUnposted();
                }
                if (telling) {
                    // A listener of the removal threw: the removal is finished before the exception
                    // goes on (see TellWorld). (A filter listener that threw has settled it already.)
                    SettleAfterListenerThrew(entityIndex);
                }
                throw;
            }
            EndNotify(depth);

            if (_componentCounts[entityIndex] == 0 && _alive[entityIndex]) {
                DestroyEntityInternal(entityIndex);
            }
        }

        // OnComponentRemoved for an entity whose DestroyEntity is removing its components: the
        // components not removed yet are still in the mask, so it leaves filters as they go and
        // enters none (they would let it into Exc filters of this type). Not inlined on IL2CPP, where
        // a second copy of the filter loops in OnComponentRemoved slows the Remove of live entities
        // with filter listeners (about 5%); the .NET JIT handles the inlined copy better than the call.
#if ENABLE_IL2CPP
        [MethodImpl(MethodImplOptions.NoInlining)]
#else
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
#endif
        private void UpdateFiltersOfDying(TypeFilters typeFilters, int entityIndex, int typeIndex) {
            var include = typeFilters.Include;
            for (int i = 0; i < include.Length; i++) {
                if (include[i].RemoveEntity(entityIndex)
                    && (_componentMasks[typeIndex >> 6][entityIndex] & (1UL << (typeIndex & 63))) != 0) {
                    break;
                }
            }

            var any = typeFilters.Any;
            for (int i = 0; i < any.Length; i++) {
                any[i].RemoveEntity(entityIndex);
            }
        }

        // UpdateFiltersOnRemove when no filter of the type has listeners: no user code runs, so the
        // entity cannot get the component back during the loops (no mask check after RemoveEntity) and
        // the mask arrays are read once instead of once per filter.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateFiltersOnRemoveQuietly(TypeFilters typeFilters, int entityIndex) {
            var include = typeFilters.Include;
            for (int i = 0; i < include.Length; i++) {
                include[i].RemoveEntity(entityIndex);
            }

            var masks = _componentMasks;
            var exclude = typeFilters.Exclude;
            for (int i = 0; i < exclude.Length; i++) {
                var filter = exclude[i];
                if (EntityMatchesFilter(masks, filter, entityIndex)) {
                    filter.AddEntity(entityIndex);
                }
            }

            var any = typeFilters.Any;
            for (int i = 0; i < any.Length; i++) {
                var filter = any[i];
                if (EntityMatchesFilter(masks, filter, entityIndex)) {
                    filter.AddEntity(entityIndex);
                } else {
                    filter.RemoveEntity(entityIndex);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateFiltersOnRemove(TypeFilters typeFilters, int entityIndex, int typeIndex) {
            // A filter listener (OnEntityRemoved) may add the component back; that
            // nested Add already put the entity into every matching filter, so the
            // remaining Inc filters must keep it. Only a filter whose listeners ran
            // (RemoveEntity returns true) runs user code, so the mask is checked after
            // those alone, re-read each time: the listener may also grow the mask arrays.
            var include = typeFilters.Include;
            for (int i = 0; i < include.Length; i++) {
                if (include[i].RemoveEntity(entityIndex)
                    && (_componentMasks[typeIndex >> 6][entityIndex] & (1UL << (typeIndex & 63))) != 0) {
                    break;
                }
            }

            var exclude = typeFilters.Exclude;
            for (int i = 0; i < exclude.Length; i++) {
                var filter = exclude[i];
                if (EntityMatchesFilter(filter, entityIndex)) {
                    filter.AddEntity(entityIndex);
                }
            }

            var any = typeFilters.Any;
            for (int i = 0; i < any.Length; i++) {
                UpdateFilterForEntity(any[i], entityIndex);
            }
        }

        // =====================================================================
        // Private
        // =====================================================================

        // Not for an entity a listener of its components destroyed while it was being made: it never
        // existed for world listeners, and its slot may hold another entity already.
        // The _dispatch test is inlined into the callers (CreateEntity, CopyEntity, DestroyEntity), so a
        // world without listeners pays no call for it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DispatchEntityCreated(Entity entity) {
            if (_dispatch) {
                NotifyEntityCreated(entity);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void NotifyEntityCreated(Entity entity) {
            if (!IsAlive(entity)) {
                return;
            }
            var listeners = _eventListeners;
            if (listeners.Length == 1 && !NotifyOpen(entity.Index, LifecycleKey, entity.Generation)) {
                // One listener and no notification of the entity in progress: nothing to keep (see
                // TellWorld).
                listeners[0].OnEntityCreated(entity.Index);
                return;
            }
            int depth = BeginNotify(entity.Index, entity.Generation, LifecycleKey, NotifyCreated);
            try {
                NotifyLifecycle(depth, entity.Index, entity.Generation, NotifyCreated, true);
            } catch {
                EndNotify(depth);
                throw;
            }
            EndNotify(depth);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DispatchEntityDestroyed(int entityIndex) {
            if (_dispatch) {
                NotifyEntityDestroyed(entityIndex);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void NotifyEntityDestroyed(int entityIndex) {
            if ((_unannounced.Generation | _cutCount) != 0 && Unannounced(entityIndex)) {
                // Destroyed while CreateEntity or CopyEntity made it, with no world listener when it began,
                // or after an exception cut its creation: a listener subscribed since never heard of the
                // entity (no OnEntityCreated follows), so it is not told of its destroy either.
                // No notification of the destroy begins: what is unposted is posted, as for any change
                // that begins none (see _unposted).
                if (_unposted != 0) {
                    PostUnposted();
                }
                return;
            }
            var listeners = _eventListeners;
            int generation = _generations[entityIndex];
            if (listeners.Length == 1 && !NotifyOpen(entityIndex, LifecycleKey, generation)) {
                // One listener and no notification of the entity in progress (its creation, for one):
                // nothing to keep (see TellWorld).
                listeners[0].OnEntityDestroyed(entityIndex);
                return;
            }
            int depth = BeginNotify(entityIndex, generation, LifecycleKey, NotifyDestroyed);
            try {
                NotifyLifecycle(depth, entityIndex, generation, NotifyDestroyed, true);
            } catch {
                EndNotify(depth);
                throw;
            }
            EndNotify(depth);
        }

        // Starts a world listener notification about the slot's entity (generation: the slot's current
        // one, which every caller has read already) and the key (see NotifyFrame); the caller ends it
        // with EndNotify, also when an exception leaves (in a handler). The notification is the pending
        // one (see _unposted). The one that was pending till now, which this one is nested in or
        // follows, is held if none of its listeners was told yet and nothing is held, and posted
        // otherwise. Returns the depth the notification has in _notify once it is posted.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int BeginNotify(int slot, int generation, int key, int kind) {
            int below = _unposted;
            if ((below & UnpostedPending) != 0) {
                below = HoldOrPostPending();
            }
            _pendingSlot = slot;
            _pendingGeneration = generation;
            _pendingKey = key;
            _pendingKind = kind;
            _pendingTold = -1;
            _unposted = below | UnpostedPending;
            // Above the frames of _notify and the held notification, if there is one.
            return _notifyDepth + (below >> 1);
        }

        // BeginNotify for a notification whose listeners are told only after other notifications ran
        // inside it (the creation of an entity: its components are added first): it starts as the
        // held one, so that those can be pending above it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int BeginHeld(int slot, int generation, int key, int kind) {
            if (_unposted != 0) {
                PostUnposted();
            }
            _heldSlot = slot;
            _heldGeneration = generation;
            _heldKey = key;
            _heldKind = kind;
            _unposted = UnpostedHeld;
            return _notifyDepth;
        }

        // Makes room for a new pending notification: the pending one is held when none of its
        // listeners was told and nothing is held (UnpostedHeld is returned), otherwise everything
        // unposted is posted (0).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int HoldOrPostPending() {
            if (_unposted != UnpostedPending || _pendingTold >= 0) {
                PostUnposted();
                return 0;
            }
            _heldSlot = _pendingSlot;
            _heldGeneration = _pendingGeneration;
            _heldKey = _pendingKey;
            _heldKind = _pendingKind;
            return UnpostedHeld;
        }

        // Writes the unposted notifications to _notify, as the frames they stand for (see _unposted):
        // the held one, then the pending one.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void PostUnposted() {
            int unposted = _unposted;
            if ((unposted & UnpostedHeld) != 0) {
                PostFrame(_heldSlot, _heldGeneration, _heldKey, _heldKind, -1);
            }
            if ((unposted & UnpostedPending) != 0) {
                PostFrame(_pendingSlot, _pendingGeneration, _pendingKey, _pendingKind, _pendingTold);
            }
            _unposted = 0;
        }

        private void PostFrame(int slot, int generation, int key, int kind, int told) {
            int depth = _notifyDepth;
            var frames = _notify;
            if (depth == frames.Length) {
                frames = GrowNotify();
            }
            ref var frame = ref frames[depth];
            frame.Slot = slot;
            frame.Generation = generation;
            frame.Key = key;
            frame.Kind = kind;
            frame.Told = told;
            // Once a listener was told, the listeners are every listener subscribed (they have not
            // changed since, or the notification would have been posted then).
            frame.Last = told >= 0 ? _eventListeners.Length - 1 : -2;
            _notifyDepth = depth + 1;
        }

        // The notification the caller began (BeginNotify or BeginHeld: slot, generation, key, kind) is
        // about to tell its listeners. True when it is still unposted and not nested in a notification
        // of the same slot and key: it is the pending one then (again, if it was held while others
        // ran inside it), and TellPending tells it. Otherwise it is in _notify when this returns.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TakePending(int slot, int generation, int key, int kind) {
            int unposted = _unposted;
            // The usual cases first: the pending one, with nothing held or above a held notification
            // of another key (a component of an entity being created), which it cannot be nested in.
            if (unposted != UnpostedPending
                && (unposted != (UnpostedPending | UnpostedHeld) || _heldKey == key)
                && !TakeUnposted(unposted, slot, generation, key, kind)) {
                return false;
            }
            if (NotifyOpenBelow(_notifyDepth, slot, key, generation)) {
                PostUnposted();
                return false;
            }
            return true;
        }

        // TakePending when the caller's notification is not simply the pending one: false when it is
        // posted (now, if it is nested in the held one), true when it is the pending one on return.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TakeUnposted(int unposted, int slot, int generation, int key, int kind) {
            if (unposted == 0) {
                return false;
            }
            if (unposted == UnpostedHeld) {
                // The held notification is the caller's: every one begun inside it has ended.
                _pendingSlot = slot;
                _pendingGeneration = generation;
                _pendingKey = key;
                _pendingKind = kind;
                _pendingTold = -1;
                _unposted = UnpostedPending;
                return true;
            }
            if (_heldSlot == slot && _heldKey == key && _heldGeneration == generation) {
                // Nested in the held one.
                PostUnposted();
                return false;
            }
            return true;
        }

        // The listeners a notification tells once the listeners changed since it began (or since the
        // one it is nested in began): of `heard` (positions up to `told`) the ones still subscribed,
        // in that order, then the ones of `mine` (the array when this change happened) that are not
        // in `before` (the array when the outer change happened) and are still subscribed: they
        // subscribed after the outer change, while the entity was as the outer change left it, so
        // this change is news to them, unless they heard of the outer one (an OnEntityCreated goes to
        // the listeners subscribed when it is sent). A listener subscribed after this change happened
        // hears it not.
        // Allocates; only after a listener subscribed or unsubscribed during a notification.
        // `listed`: the last position of `heard` whose listeners are not news to (normally `told`; for an
        // entity's lifecycle every listener the creation is sent to).
        private static IWorldEventListener[] Join(IWorldEventListener[] heard, int told, IWorldEventListener[] current,
            IWorldEventListener[] mine, IWorldEventListener[] before, int listed) {
            var joined = new IWorldEventListener[told + 1 + mine.Length];
            int count = 0;
            for (int i = 0; i <= told; i++) {
                if (Array.IndexOf(current, heard[i]) >= 0) {
                    joined[count++] = heard[i];
                }
            }
            if (before != null) {
                for (int i = 0; i < mine.Length; i++) {
                    if (Array.IndexOf(before, mine[i]) < 0 && Array.IndexOf(current, mine[i]) >= 0
                        && Array.IndexOf(heard, mine[i], 0, listed + 1) < 0) {
                        joined[count++] = mine[i];
                    }
                }
            }
            Array.Resize(ref joined, count);
            return joined;
        }

        // A notification that a component of the slot's entity was removed has listeners left to tell.
        // The slot is free here, so its generation is still the old entity's.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool RemovalOpen(int slot) {
            var frames = _notify;
            int generation = _generations[slot];
            for (int f = _notifyDepth - 1; f >= 0; f--) {
                ref var frame = ref frames[f];
                if (frame.Slot == slot && frame.Kind == NotifyRemoved && frame.Generation == generation
                    && (frame.Last == -2 || frame.Told < frame.Last)) {
                    return true;
                }
            }
            return false;
        }

        // Tells the listeners left of every open removal notification of the slot's old entity (see
        // CreateEntityNotified), innermost first, as each would have gone on. The notifications are
        // then over: once the slot holds the new entity, their own loops stop (ChangeHolds).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FinishRemovalsOfSlot(int slot) {
            int generation = _generations[slot];
            for (int f = _notifyDepth - 1; f >= 0; f--) {
                var frames = _notify;
                if (f >= _notifyDepth || frames[f].Slot != slot || frames[f].Kind != NotifyRemoved || frames[f].Generation != generation) {
                    continue;
                }
                int last = frames[f].Last == -2 ? ResolveNotify(f, NotifyRemoved) : frames[f].Last;
                var listeners = frames[f].Listeners ?? frames[f].Base ?? _eventListeners;
                int key = frames[f].Key;
                while (true) {
                    // Re-read after every callback: a nested notification may grow the array, a listener
                    // may create the entity that takes the slot (its CreateEntity finishes this first).
                    frames = _notify;
                    if (f >= _notifyDepth || frames[f].Generation != generation || _generations[slot] != generation) {
                        break;
                    }
                    int i = frames[f].Told + 1;
                    if (i > last) {
                        break;
                    }
                    frames[f].Told = i;
                    listeners[i].OnComponentRemoved(slot, key);
                }
            }
        }

        // A notification of the entity (slot and generation) and the key is in progress, the unposted
        // ones included. The callers that find one begin their own (BeginNotify), and that one finds
        // it again when it is told (TakePending), which posts.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool NotifyOpen(int slot, int key, int generation) {
            int unposted = _unposted;
            int posted = _notifyDepth;
            // Nothing in progress at all, the usual case, is one test.
            if ((posted | unposted) == 0) {
                return false;
            }
            // Nor is only a held notification of another key (the creation of an entity, asked for
            // one of its components) the one looked for.
            if (posted == 0 && unposted == UnpostedHeld && _heldKey != key) {
                return false;
            }
            return AnyNotifyOpen(slot, key, generation);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool AnyNotifyOpen(int slot, int key, int generation) {
            int unposted = _unposted;
            if ((unposted & UnpostedPending) != 0 && _pendingSlot == slot && _pendingKey == key && _pendingGeneration == generation) {
                return true;
            }
            if ((unposted & UnpostedHeld) != 0 && _heldSlot == slot && _heldKey == key && _heldGeneration == generation) {
                return true;
            }
            return NotifyOpenBelow(_notifyDepth, slot, key, generation);
        }

        // The same among the notifications below `depth`: the ones notification `depth` is nested in.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool NotifyOpenBelow(int depth, int slot, int key, int generation) {
            var frames = _notify;
            for (int f = depth - 1; f >= 0; f--) {
                if (frames[f].Slot == slot && frames[f].Key == key && frames[f].Generation == generation) {
                    return true;
                }
            }
            return false;
        }

        // Ends the notification BeginNotify or BeginHeld began at `depth`. While anything is unposted,
        // that notification is: the pending one, or the held one when nothing is pending (every
        // notification begun inside it has ended before this one does, also when an exception leaves:
        // the callers end theirs in a handler); a held one below the pending one is the notification
        // this one is nested in, and stays. The callers end the notification after the try and in
        // its catch, not in a finally: the JIT calls a finally of this size as a function on the way
        // out without an exception, which costs more than the notification itself.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EndNotify(int depth) {
            int unposted = _unposted;
            if ((unposted & UnpostedPending) != 0) {
                _unposted = unposted & UnpostedHeld;
            } else {
                EndHeldOrPosted(depth, unposted);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EndHeldOrPosted(int depth, int unposted) {
            if (unposted == 0) {
                EndPosted(depth);
            } else {
                // The held one, the caller's.
                _unposted = 0;
            }
        }

        // Also drops the notifications above it that an exception left open. The arrays are cleared
        // only when set (a listener subscribed or unsubscribed during the notification): on IL2CPP a
        // store into a reference field calls the GC write barrier, a store of null too.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EndPosted(int depth) {
            ref var frame = ref _notify[depth];
            if (frame.Base != null) {
                frame.Base = null;
            }
            if (frame.Listeners != null) {
                frame.Listeners = null;
            }
            _notifyDepth = depth;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private NotifyFrame[] GrowNotify() {
            Array.Resize(ref _notify, _notify == null ? 4 : _notify.Length * 2);
            return _notify;
        }

        // Tells the world listeners of notification `depth` (kind: NotifyAdded, NotifyRemoved,
        // NotifyCreated, NotifyDestroyed) about its change, stopping as soon as the change is undone.
        // `settled`: no user code ran since the change, so it holds for the first listener.
        //
        // A listener may undo the change it is told about: remove the component it is told was added,
        // add back the one it is told was removed, destroy the entity it is told was created. The
        // change that undoes it is nested in this notification, and so is a change of the same slot
        // and key made from any callback further in (a listener of another entity's change, a filter
        // listener). Every listener has to hear the changes of a slot and key alternately, and the
        // last one it hears has to match the world. So a nested notification goes only to the
        // listeners that have heard of the one it is nested in (positions 0 to its Told; none while
        // it updates the filters), in the same order, and the outer one goes on only while its
        // change holds: if the nested change undid it, the listeners after the current one have
        // heard of neither, which matches the world. A notification about another entity, or
        // another key, goes to every listener.
        // With one listener and no notification of the entity and key in progress, the callers keep no
        // notification: a nested one would be limited to that listener, which is every listener, and
        // the outer one has no listener after it to stop for. A listener subscribed in the meantime
        // hears the nested change, which happened after it subscribed, as below.
        // The entity is the slot and its generation. A listener that destroys the entity and creates
        // another in its slot does not cut the old entity's removal short: before the slot is handed
        // out, CreateEntityNotified (FinishRemovalsOfSlot) tells the listeners not told yet of that
        // removal, so every listener hears the old entity's change before the new entity's events.
        // A listener hears the changes that happen after it subscribed: a listener subscribed after a
        // change happened is not told of it, one subscribed after an outer change and before a
        // nested one is told of the nested one (Join); one that unsubscribed is told of nothing more.
        //
        // If a listener of a removal throws, the removal is finished before the exception goes on:
        // the entity that lost its last component is destroyed (SettleAfterListenerThrew).
        //
        // Two halves, both inlined into the notification they serve (OnComponentAddedNotifying,
        // OnComponentRemovedNotifying, NotifyLifecycle), where the kind and, for an entity's lifecycle,
        // the key are constants: NotifiedListeners chooses the listeners, TellWorld calls them. The
        // slot, generation and key are the ones the notification began with (BeginNotify).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private IWorldEventListener[] NotifiedListeners(int depth, int slot, int generation, int key, int kind,
            ref bool settled, out int first, out int last) {
            // No user code runs here, so the frame stays where it is.
            ref var frame = ref _notify[depth];
            first = 0;
            if (frame.Last == -2) {
                if (frame.Base == null && !NotifyOpenBelow(depth, slot, key, generation)) {
                    // The usual case, decided here without the call: no listener subscribed or
                    // unsubscribed since the change and it is not nested in a notification of the same
                    // entity and key, so every listener is told (what ResolveNotify would choose).
                    var current = _eventListeners;
                    last = current.Length - 1;
                    frame.Last = last;
                    return current;
                }
                last = ResolveNotify(depth, kind);
                return frame.Listeners ?? _eventListeners;
            }
            // A removal FinishRemovalsOfSlot has told (some of) the listeners of already, before the
            // filter update that runs before it here was over: go on after them.
            last = frame.Last;
            first = frame.Told + 1;
            settled = false;
            return frame.Listeners ?? frame.Base ?? _eventListeners;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TellWorld(IWorldEventListener[] listeners, int first, int last, int depth, int slot, int generation,
            int key, int kind, bool settled) {
            for (int i = first; i <= last; i++) {
                // FinishRemovalsOfSlot, run by a listener's CreateEntity, may have told the rest
                // (of a removal only: no one else moves the position of a notification).
                if (kind == NotifyRemoved && i <= _notify[depth].Told) {
                    continue;
                }
                // The generation of the frame: 0 once a Clear or a snapshot restore ended the
                // notification (AbandonWorkInProgress), when a restored entity may have the handle.
                if ((i != 0 || !settled) && !ChangeHolds(slot, _notify[depth].Generation, key, kind)) {
                    return;
                }
                var listener = listeners[i];
                _notify[depth].Told = i;
                switch (kind) {
                    case NotifyAdded:
                        listener.OnComponentAdded(slot, key);
                        break;
                    case NotifyRemoved:
                        listener.OnComponentRemoved(slot, key);
                        break;
                    case NotifyCreated:
                        listener.OnEntityCreated(slot);
                        break;
                    default:
                        listener.OnEntityDestroyed(slot);
                        break;
                }
            }
        }

        // TellWorld for the pending notification, not nested in one of the same entity and key
        // (TakePending): every listener is told, and while the notification stays unposted the change
        // is not checked before a listener and nothing is written to _notify (see _unposted). Once a
        // listener made it be posted, the rest goes through TellWorld, from the frame PostUnposted wrote.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TellPending(int depth, int slot, int generation, int key, int kind) {
            var listeners = _eventListeners;
            for (int i = 0; i < listeners.Length; i++) {
                if (_unposted == 0) {
                    TellWorld(listeners, i, listeners.Length - 1, depth, slot, generation, key, kind, false);
                    return;
                }
                var listener = listeners[i];
                _pendingTold = i;
                switch (kind) {
                    case NotifyAdded:
                        listener.OnComponentAdded(slot, key);
                        break;
                    case NotifyRemoved:
                        listener.OnComponentRemoved(slot, key);
                        break;
                    case NotifyCreated:
                        listener.OnEntityCreated(slot);
                        break;
                    default:
                        listener.OnEntityDestroyed(slot);
                        break;
                }
            }
        }

        // OnEntityCreated or OnEntityDestroyed (kind) of notification `depth`, about the slot's entity.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void NotifyLifecycle(int depth, int slot, int generation, int kind, bool settled) {
            if (TakePending(slot, generation, LifecycleKey, kind)) {
                TellPending(depth, slot, generation, LifecycleKey, kind);
                return;
            }
            var listeners = NotifiedListeners(depth, slot, generation, LifecycleKey, kind, ref settled, out int first, out int last);
            TellWorld(listeners, first, last, depth, slot, generation, LifecycleKey, kind, settled);
        }

        // Chooses the listeners notification `depth` tells (see NotifiedListeners) and returns the position of
        // the last one. Frame.Listeners is set when they are not the current array.
        private int ResolveNotify(int depth, int kind) {
            var frames = _notify;
            int slot = frames[depth].Slot;
            int generation = frames[depth].Generation;
            int key = frames[depth].Key;
            var current = _eventListeners;
            // The array when this change happened; null: the current one.
            var mine = frames[depth].Base;
            IWorldEventListener[] listeners = null;
            int last = -2;
            for (int f = depth - 1; f >= 0; f--) {
                ref var outer = ref frames[f];
                if (outer.Slot == slot && outer.Key == key && outer.Generation == generation) {
                    var outerBase = outer.Base;
                    var heard = outer.Listeners ?? outerBase;
                    if (heard == null && mine == null) {
                        // Nothing changed since the outer change: the prefix of the current array.
                        last = outer.Told;
                    } else {
                        // Of an entity's lifecycle the outer notification is its creation, and its
                        // OnEntityCreated goes to the listeners subscribed when it is sent. A listener that
                        // is to hear it but has not yet, or that subscribed before it was sent, is not told
                        // of the destroy that undoes it: it will never hear of the creation. One subscribed
                        // while it is sent is told, as of any destroy after it subscribed.
                        if (key == LifecycleKey) {
                            listeners = outer.Last == -2
                                ? Join(heard ?? current, outer.Told, current, mine ?? current, null, -1)
                                : Join(heard ?? current, outer.Told, current, mine ?? current, outerBase ?? current, outer.Last);
                        } else {
                            listeners = Join(heard ?? current, outer.Told, current, mine ?? current, outerBase ?? current, outer.Told);
                        }
                    }
                    break;
                }
            }
            if (last == -2 && listeners == null) {
                // OnEntityCreated goes to the listeners subscribed when it is sent, also to one that a
                // listener of the new entity's components subscribed while they were added: the entity
                // is news to it, as it is without a notification begun before (DispatchEntityCreated).
                if (mine == null) {
                    last = current.Length - 1;
                } else if (kind == NotifyCreated) {
                    listeners = current;
                } else {
                    // Some listeners changed since the change: the ones of then still subscribed.
                    listeners = Join(mine, mine.Length - 1, current, mine, null, -1);
                }
            }
            if (listeners != null) {
                frames[depth].Listeners = listeners;
                last = listeners.Length - 1;
            }
            frames[depth].Last = last;
            return last;
        }

        // The change of a notification still holds: the slot holds the same entity, and it has (or
        // lacks) the component, or is alive (or dead). False once the world was destroyed.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool ChangeHolds(int slot, int generation, int key, int kind) {
            var generations = _generations;
            if (generations == null || generations[slot] != generation) {
                return false;
            }
            if (key == LifecycleKey) {
                var alive = _alive;
                return alive != null && alive[slot] == (kind == NotifyCreated);
            }
            var masks = _componentMasks;
            return masks != null && ((masks[key >> 6][slot] & (1UL << (key & 63))) != 0) == (kind == NotifyAdded);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateFilterForEntity(Filter filter, int entityIndex) {
            if (EntityMatchesFilter(filter, entityIndex)) {
                filter.AddEntity(entityIndex);
            } else {
                filter.RemoveEntity(entityIndex);
            }
        }

        // No bounds check against _maskWordCount here: RegisterFilter
        // pre-allocates mask words for every word a registered filter
        // constrains, so _componentMasks[w] always exists.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool EntityMatchesFilter(Filter filter, int entityIndex) {
            return EntityMatchesFilter(_componentMasks, filter, entityIndex);
        }

        // The same test over mask arrays the caller read: for loops in which no user code runs, so the
        // arrays cannot be replaced between filters.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool EntityMatchesFilter(ulong[][] masks, Filter filter, int entityIndex) {
            int w = filter.SingleWord;
            if (w >= 0) {
                ulong entityWord = masks[w][entityIndex];
                ulong include = filter.SingleIncludeMask;
                return (entityWord & include) == include
                    && (entityWord & filter.SingleExcludeMask) == 0
                    && (entityWord & filter.SingleAnyMask) != 0;
            }

            return EntityMatchesFilterMultiWord(masks, filter, entityIndex);
        }

        private static bool EntityMatchesFilterMultiWord(ulong[][] masks, Filter filter, int entityIndex) {
            var includeMask = filter.IncludeMask;
            var excludeMask = filter.ExcludeMask;
            var anyMask = filter.AnyMask;
            var activeWords = filter.ActiveWords;
            bool anyHit = false;

            for (int i = 0; i < activeWords.Length; i++) {
                int w = activeWords[i];
                ulong entityWord = masks[w][entityIndex];
                if ((entityWord & includeMask[w]) != includeMask[w]) {
                    return false;
                }
                if ((entityWord & excludeMask[w]) != 0) {
                    return false;
                }
                anyHit |= (entityWord & anyMask[w]) != 0;
            }

            return anyHit || !filter.HasAny;
        }

        /// <summary>
        /// Fill a newly created filter with all currently matching entities.
        /// Iterates alive entities and checks full match.
        /// Runs once per filter creation, not per frame.
        /// </summary>
        private void PopulateFilter(Filter filter) {
            for (int i = 0; i < filter.IncludedTypeIndices.Length; i++) {
                int typeIdx = filter.IncludedTypeIndices[i];
                if (typeIdx >= _pools.Length || _pools[typeIdx] == null) {
                    return;
                }
            }

            for (int i = 0; i < _nextIndex; i++) {
                if (_alive[i] && EntityMatchesFilter(filter, i)) {
                    filter.AddEntity(i);
                }
            }
        }

        private static bool ArraysEqual(int[] a, int[] b) {
            if (a.Length != b.Length) {
                return false;
            }

            for (int i = 0; i < a.Length; i++) {
                if (a[i] != b[i]) {
                    return false;
                }
            }

            return true;
        }

        // Every slot array is allocated before any is replaced: running out of memory leaves all
        // of them at the old size instead of some grown and some not.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void GrowEntityCapacity(int index) {
            ResizeEntityStorage(Math.Max(_generations.Length * 2, index + 1));
        }

        private void ResizeEntityStorage(int newSize) {
            int oldSize = _generations.Length;
            var generations = new int[newSize];
            var alive = new bool[newSize];
            var counts = new int[newSize];
            var masks = new ulong[_maskWordCount][];
            for (int w = 0; w < masks.Length; w++) {
                masks[w] = new ulong[newSize];
            }
            var usedWords = _usedWords != null ? new ulong[newSize] : null;

            Array.Copy(_generations, generations, oldSize);
            Array.Fill(generations, 1, oldSize, newSize - oldSize);
            Array.Copy(_alive, alive, oldSize);
            Array.Copy(_componentCounts, counts, oldSize);
            for (int w = 0; w < masks.Length; w++) {
                Array.Copy(_componentMasks[w], masks[w], oldSize);
            }
            if (usedWords != null) {
                Array.Copy(_usedWords, usedWords, oldSize);
            }

            _generations = generations;
            _alive = alive;
            _componentCounts = counts;
            for (int w = 0; w < masks.Length; w++) {
                _componentMasks[w] = masks[w];
            }
            _usedWords = usedWords;
        }

        private void EnsurePoolCapacity(int typeIndex) {
            if (typeIndex < _pools.Length) {
                return;
            }

            int newSize = Math.Max(_pools.Length * 2, typeIndex + 1);
            Array.Resize(ref _pools, newSize);
        }

        private void EnsureMaskCapacity(int typeIndex) {
            EnsureMaskWords((typeIndex >> 6) + 1);
        }

        private void EnsureMaskWords(int needed) {
            if (needed <= _maskWordCount) {
                return;
            }

            int entityCapacity = _generations.Length;
            // The second word brings the summary of the words in use; every slot's words from 1 on are
            // new, and zero.
            if (_usedWords == null) {
                _usedWords = new ulong[entityCapacity];
            }
            Array.Resize(ref _componentMasks, needed);
            for (int w = _maskWordCount; w < needed; w++) {
                _componentMasks[w] = new ulong[entityCapacity];
            }
            _maskWordCount = needed;
        }

#if NET5_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int TrailingZeroCount(ulong value) {
            return System.Numerics.BitOperations.TrailingZeroCount(value);
        }
#else
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int TrailingZeroCount(ulong value) {
            return PortableTrailingZeroCount(value);
        }
#endif

        // Trailing zeros of a nonzero value without a lookup table (Unity has no BitOperations): a static
        // table would give World a static constructor, and IL2CPP then checks class initialization and loads
        // the static fields on every bit of DestroyEntity, CopyEntity and GetComponentTypes. ~value &
        // (value - 1) keeps exactly the zeros below the lowest set bit, and their population count is the
        // answer; clang folds this population count of that mask into a single count-trailing-zeros (rbit +
        // clz on ARM64). 64 for 0, as BitOperations.TrailingZeroCount.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int PortableTrailingZeroCount(ulong value) {
            ulong x = ~value & (value - 1);
            x -= (x >> 1) & 0x5555555555555555UL;
            x = (x & 0x3333333333333333UL) + ((x >> 2) & 0x3333333333333333UL);
            x = (x + (x >> 4)) & 0x0F0F0F0F0F0F0F0FUL;
            return (int)((x * 0x0101010101010101UL) >> 56);
        }
    }
}
