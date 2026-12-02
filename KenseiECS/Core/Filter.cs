using System;
using System.Runtime.CompilerServices;
#if ENABLE_IL2CPP
using Unity.IL2CPP.CompilerServices;
#endif

namespace KenseiECS {
    /// <summary>
    /// Cached query result — holds a dense list of entity indices
    /// that match the Include/Exclude/Any component constraints.
    ///
    /// Updated reactively by World when components are added/removed.
    /// Iteration is zero-allocation via struct enumerator.
    ///
    /// Internally a sparse set (dense + sparse) without data — only entity indices.
    /// </summary>
#if ENABLE_IL2CPP
    [Il2CppSetOption(Option.NullChecks, false)]
    [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
#endif
    public class Filter {
        // Freed dense slots hold this sentinel so an enumerator detects structural
        // changes from the element value it loads anyway — a per-step version or
        // count check would cost an extra heap load in the hottest loop.
        private const int FreeSlot = -1;

        // Owning world, set by World.RegisterFilter: it counts, per component type, the filters
        // that have listeners, and under KENSEI_DEBUG it gets the growth-after-Reserve signal.
        internal World _world;

#if KENSEI_DEBUG
        // ToString() builds a new string per call; growth reports name the filter with this copy.
        private string _debugName;
        private string DebugName => _debugName ??= ToString();
#endif

        // Constraints
        internal int[] IncludedTypeIndices;
        internal int[] ExcludedTypeIndices;
        internal int[] AnyTypeIndices;

        // Precomputed multi-word bitmasks for O(1) filter matching
        internal ulong[] IncludeMask;
        internal ulong[] ExcludeMask;
        internal ulong[] AnyMask;
        internal bool HasAny;

        // Word indices where any mask has bits — matching
        // skips the all-zero words a sparse filter never constrains.
        internal int[] ActiveWords;

        // Most filters constrain a single mask word — matching then reads
        // scalar fields instead of walking ActiveWords and the mask arrays.
        // SingleWord is -1 when the filter spans multiple words.
        // SingleAnyMask is all-ones when the filter has no Any constraint:
        // Inc is then non-empty, so a matching word is never zero and the
        // Any test passes without a branch.
        internal int SingleWord;
        internal ulong SingleIncludeMask;
        internal ulong SingleExcludeMask;
        internal ulong SingleAnyMask;

        // Sparse set of matching entity indices.
        // Dense slot 0 is a permanent FreeSlot terminator and entities occupy
        // slots 1.._count, so the reverse enumerator stops on the same sentinel
        // probe it already does — no separate end-of-range check per step.
        //
        // The sparse side is paged: iteration never reads it, so the extra
        // indirection costs nothing on the hot path, and a filter over a few
        // entities in a world of thousands of types and slots only pays for the
        // pages it touches instead of an int per entity slot.
        private const int PageShift = 10;
        private const int PageSize = 1 << PageShift;
        private const int PageMask = PageSize - 1;

        private int[][] _sparsePages;  // [entityIndex >> PageShift][entityIndex & PageMask] → dense slot (1-based), -1 = not in filter
        private int[] _denseEntities;  // dense[slot] → entityIndex; free slots hold FreeSlot
        private int _count;

        // Copy-on-write, null when nobody listens.
        private IFilterListener[] _listeners;

        // Notifications in progress, innermost last (Notify). Allocated with the first listener; indexed
        // again after every callback, since a nested notification may grow it.
        private struct NotifyFrame {
            public int Entity;
            // Position in the listeners being told of the one being told.
            public int Told;
            // The listener array when the entity entered or left (the notification began), once a
            // listener subscribed or unsubscribed since (AddListener and RemoveListener set it); null
            // while _listeners is still that array.
            public IFilterListener[] Base;
            // The listeners being told when they are not simply Base (a notification nested in one
            // whose listeners changed); null while they are.
            public IFilterListener[] Listeners;
        }

        private NotifyFrame[] _notify;
        private int _notifyDepth;

        // A notification that is not nested in another is not written to _notify at once: while nothing
        // looks for it, it is kept in these fields (pending). It stands for the frame _notify[0] would
        // hold: its entity and the position of the listener being told, no Base and no Listeners;
        // PostPending writes exactly that frame.
        // The rule that keeps this unobservable: whatever reads the notifications in progress, begins
        // another one, changes the listeners, or takes the pending notification's entity out of the
        // filter or puts it back without a notification, posts it first. So while a notification is
        // still pending, the entity is where the notification says and its listeners are the ones
        // subscribed when it began: they are told without a look at the filter between them.
        // The places that post: Notify (every notification begun while one is in progress),
        // KeepNotifiedArray (listeners), SetMemberQuietly and Clear (membership without a notification).
        private bool _pending;
        private int _pendingEntity;
        private int _pendingTold;

        // The highest count passed to Reserve, and the reserve taken from the reserves of the filter's
        // component types (World.DerivedFilterReserve). The filter is reserved for the larger one. Read
        // when the filter or one of its types is reserved and when the world reserves entity slots,
        // never when an entity enters or leaves.
        private int _explicitReserve;
        private int _derivedReserve;

#if KENSEI_DEBUG
        // Structural-change guard. Each live enumerator records the slot it is
        // on (innermost last). Reverse iteration has visited every slot above
        // the cursor, so a swap-remove that moves an entity from slot >= cursor
        // into a slot < cursor makes that enumerator visit it twice.
        private int[] _debugCursors = new int[4];
        private int _debugIterators;
        // Raised when the world releases the guard of enumerators that were never disposed
        // (ReleaseIterationGuard): an enumerator of an earlier epoch no longer owns a cursor.
        private int _debugGuardEpoch;

        // At a point where no loop over the filter can be running (World.NextTick and the end of the
        // outermost SystemsRunner.Run): an iteration still registered belongs to an enumerator that
        // was driven by hand and never disposed. Its guard is dropped, so later removals are not
        // checked against a cursor nobody moves. Returns how many were dropped.
        internal int ReleaseIterationGuard() {
            int held = _debugIterators;
            if (held != 0) {
                _debugIterators = 0;
                _debugGuardEpoch++;
            }
            return held;
        }
#endif

        /// <summary> Number of entities currently matching. </summary>
        public int Count => _count;

        /// <summary> True when no entity matches. </summary>
        public bool IsEmpty => _count == 0;

        /// <summary>
        /// Matching entity indices as a span; order is unspecified. Valid until the next structural
        /// change that adds an entity to the filter or removes one from it, and until a reserve that
        /// grows the filter (<see cref="Reserve"/>, <see cref="ComponentPoolBase.Reserve"/> of one of its
        /// types, a <see cref="World.ReserveEntities"/> that raises the reserve it takes from its types, the
        /// obsolete <see cref="World.Reserve(int, int)"/>): growth moves the entities to a new
        /// array and fills the old one with -1, so a span taken before it reads -1 from then on. Take a
        /// new span afterwards.
        /// </summary>
        public ReadOnlySpan<int> Entities => new(_denseEntities, 1, _count);

        /// <summary> Type indices required by this filter. </summary>
        public ReadOnlySpan<int> IncludedTypes => IncludedTypeIndices;

        /// <summary> Type indices excluded by this filter. </summary>
        public ReadOnlySpan<int> ExcludedTypes => ExcludedTypeIndices;

        /// <summary> Type indices of which at least one is required. </summary>
        public ReadOnlySpan<int> AnyTypes => AnyTypeIndices;

        /// <summary> Capacity of the dense entity array. </summary>
        public int DenseCapacity => _denseEntities.Length - 1;

        /// <summary>
        /// Entities this filter is reserved for, 0 while it is not reserved: the larger of the highest
        /// count passed to <see cref="Reserve"/> and the reserve it takes from its component types. A filter
        /// whose Inc types are all reserved (<see cref="ComponentPoolBase.Reserve"/>) takes the smallest of
        /// their reserves, since a matching entity has every one of them; when its Any types are all reserved
        /// too, at most the sum of theirs. A filter without Inc types takes the sum of its Any types' reserves
        /// when they are all reserved. Once the world reserved entity slots, the reserve taken from the types
        /// is at most <see cref="World.ReservedEntities"/>: no filter holds more entities than are alive.
        /// This holds for a filter created after its types were reserved as well. The reserve taken from
        /// the types follows their reserves as they are now, whatever the order of the calls, so a later
        /// <see cref="World.ReserveEntities"/> can also bring it down; the arrays keep the larger size. A
        /// reserved filter has room for that many entities and covers <see cref="World.ReservedEntities"/>
        /// with its sparse pages, extended by a later <see cref="World.ReserveEntities"/>.
        /// </summary>
        public int ReservedCount => _explicitReserve > _derivedReserve ? _explicitReserve : _derivedReserve;

        // The reserve taken from the component types, for World.
        internal int DerivedReserve => _derivedReserve;

        /// <summary> Bytes held by the sparse and dense arrays. </summary>
        public long AllocatedBytes {
            get {
                long bytes = (long)_denseEntities.Length * sizeof(int) + (long)_sparsePages.Length * IntPtr.Size;
                for (int i = 0; i < _sparsePages.Length; i++) {
                    if (_sparsePages[i] != null) {
                        bytes += PageSize * sizeof(int);
                    }
                }
                return bytes;
            }
        }

        internal Filter(int[] included, int[] excluded, int[] any, int denseCapacity) {
            IncludedTypeIndices = included;
            ExcludedTypeIndices = excluded;
            AnyTypeIndices = any;
            HasAny = any.Length > 0;

            int maxIdx = 0;
            foreach (int idx in included) {
                if (idx > maxIdx) maxIdx = idx;
            }
            foreach (int idx in excluded) {
                if (idx > maxIdx) maxIdx = idx;
            }
            foreach (int idx in any) {
                if (idx > maxIdx) maxIdx = idx;
            }

            int wordCount = (maxIdx >> 6) + 1;
            IncludeMask = new ulong[wordCount];
            ExcludeMask = new ulong[wordCount];
            AnyMask = new ulong[wordCount];

            foreach (int idx in included) {
                IncludeMask[idx >> 6] |= 1UL << (idx & 63);
            }
            foreach (int idx in excluded) {
                ExcludeMask[idx >> 6] |= 1UL << (idx & 63);
            }
            foreach (int idx in any) {
                AnyMask[idx >> 6] |= 1UL << (idx & 63);
            }

            int activeCount = 0;
            for (int w = 0; w < wordCount; w++) {
                if ((IncludeMask[w] | ExcludeMask[w] | AnyMask[w]) != 0) {
                    activeCount++;
                }
            }
            ActiveWords = new int[activeCount];
            int active = 0;
            for (int w = 0; w < wordCount; w++) {
                if ((IncludeMask[w] | ExcludeMask[w] | AnyMask[w]) != 0) {
                    ActiveWords[active++] = w;
                }
            }

            if (ActiveWords.Length == 1) {
                int word = ActiveWords[0];
                SingleWord = word;
                SingleIncludeMask = IncludeMask[word];
                SingleExcludeMask = ExcludeMask[word];
                SingleAnyMask = HasAny ? AnyMask[word] : ulong.MaxValue;
            } else {
                SingleWord = -1;
            }

            _sparsePages = new int[4][];

            _denseEntities = new int[denseCapacity + 1];
            Array.Fill(_denseEntities, FreeSlot);
            _count = 0;
        }

        /// <summary> Check if entity is currently in this filter. O(1). </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(int entityIndex) {
            int pageIdx = entityIndex >> PageShift;
            var pages = _sparsePages;
            if ((uint)pageIdx >= (uint)pages.Length) {
                return false;
            }
            var page = pages[pageIdx];
            return page != null && page[entityIndex & PageMask] != -1;
        }

        /// <summary> Describes the filter constraints by component name, e.g. <c>Filter Inc&lt;A, B&gt;</c>. </summary>
        public override string ToString() {
            var sb = new System.Text.StringBuilder("Filter");
            AppendTypes(sb, " Inc<", IncludedTypeIndices);
            AppendTypes(sb, " Exc<", ExcludedTypeIndices);
            AppendTypes(sb, " Any<", AnyTypeIndices);
            return sb.ToString();
        }

        private static void AppendTypes(System.Text.StringBuilder sb, string prefix, int[] types) {
            if (types.Length == 0) {
                return;
            }
            sb.Append(prefix);
            for (int i = 0; i < types.Length; i++) {
                if (i > 0) {
                    sb.Append(", ");
                }
                sb.Append(ComponentType.NameOf(types[i]));
            }
            sb.Append('>');
        }

        /// <summary> Index of some matching entity. Throws when the filter is empty. </summary>
        public int First() {
            if (_count == 0) {
                ThrowEmpty();
            }
            return _denseEntities[1];
        }

        /// <summary> Index of some matching entity, or false when the filter is empty. </summary>
        public bool TryGetFirst(out int entityIndex) {
            if (_count == 0) {
                entityIndex = -1;
                return false;
            }
            entityIndex = _denseEntities[1];
            return true;
        }

        /// <summary> Index of the only matching entity. Throws unless exactly one entity matches. </summary>
        public int Single() {
            if (_count != 1) {
                ThrowNotSingle();
            }
            return _denseEntities[1];
        }

        /// <summary> Register a listener notified when entities enter or leave this filter. </summary>
        public void AddListener(IFilterListener listener) {
            if (_notify == null) {
                GrowNotify();
            }
            if (_listeners == null && _world != null) {
                _world.OnFilterListening(this, 1);
            }
            var old = _listeners ?? Array.Empty<IFilterListener>();
            var grown = new IFilterListener[old.Length + 1];
            Array.Copy(old, grown, old.Length);
            grown[old.Length] = listener;
            KeepNotifiedArray(old);
            _listeners = grown;
        }

        /// <summary> Unregister a filter listener. </summary>
        public void RemoveListener(IFilterListener listener) {
            var old = _listeners;
            if (old == null) {
                return;
            }
            int idx = Array.IndexOf(old, listener);
            if (idx < 0) {
                return;
            }
            KeepNotifiedArray(old);
            if (old.Length == 1) {
                _listeners = null;
                if (_world != null) {
                    _world.OnFilterListening(this, -1);
                }
                return;
            }

            var shrunk = new IFilterListener[old.Length - 1];
            Array.Copy(old, 0, shrunk, 0, idx);
            Array.Copy(old, idx + 1, shrunk, idx, old.Length - idx - 1);
            _listeners = shrunk;
        }

        // The listener array is about to be replaced: the notifications in progress that tell the
        // current one keep it.
        private void KeepNotifiedArray(IFilterListener[] current) {
            if (_pending) {
                PostPending();
            }
            for (int f = 0; f < _notifyDepth; f++) {
                if (_notify[f].Base == null) {
                    _notify[f].Base = current;
                }
            }
        }

        /// <summary>
        /// Add entity to filter. Called by World when entity matches. O(1).
        /// Returns true when the entity entered and listeners were notified (user code ran).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool AddEntity(int entityIndex) {
            var page = GetOrCreatePage(entityIndex);
            ref int slotRef = ref page[entityIndex & PageMask];
            if (slotRef != -1) {
                return false;
            }

            // Count and dense array read once (again only after a growth).
            int slot = _count + 1;
            var dense = _denseEntities;
            if (slot + 1 > dense.Length) {
#if KENSEI_DEBUG
                ReportGrowth("filter dense", WatchedDense(), dense.Length - 1,
                    Math.Max(dense.Length * 2, slot + 1) - 1);
#endif
                GrowDense(slot + 1);
                dense = _denseEntities;
            }

            slotRef = slot;
            dense[slot] = entityIndex;
            _count = slot;

            var listeners = _listeners;
            if (listeners != null) {
                NotifyEntered(listeners, entityIndex);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Remove entity from filter via swap-remove. O(1).
        /// Returns true when the entity left and listeners were notified (user code ran).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool RemoveEntity(int entityIndex) {
            int pageIdx = entityIndex >> PageShift;
            var pages = _sparsePages;
            if ((uint)pageIdx >= (uint)pages.Length) {
                return false;
            }
            var page = pages[pageIdx];
            if (page == null) {
                return false;
            }

            ref int slotRef = ref page[entityIndex & PageMask];
            int denseIdx = slotRef;
            if (denseIdx == -1) {
                return false;
            }
            int lastIdx = _count;

#if KENSEI_DEBUG
            // Checked against the running loops before the swap-remove, reported after it: see
            // ReportRemovalDuringIteration.
            bool visitsTwice = _debugIterators > 0 && RemovalVisitsTwice(denseIdx, lastIdx);
            int movedEntity = visitsTwice ? _denseEntities[lastIdx] : -1;
#endif

            var dense = _denseEntities;
            if (denseIdx != lastIdx) {
                int lastEntity = dense[lastIdx];
                dense[denseIdx] = lastEntity;
                pages[lastEntity >> PageShift][lastEntity & PageMask] = denseIdx;
            }

            dense[lastIdx] = FreeSlot;
            slotRef = -1;
            _count = lastIdx - 1;

#if KENSEI_DEBUG
            if (visitsTwice) {
                ReportRemovalDuringIteration(entityIndex, movedEntity);
            }
#endif

            var listeners = _listeners;
            if (listeners != null) {
                NotifyLeft(listeners, entityIndex);
                return true;
            }
            return false;
        }

        // AddEntity or RemoveEntity without the listeners. Only for World.SettleAfterListenerThrew, to
        // finish a structural change after a listener of it threw: the filters the update had not
        // reached must agree with the entity before the exception leaves, and that exception ends the
        // notifications of the change. No user code runs while the listeners are set aside.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void SetMemberQuietly(int entityIndex, bool member) {
            // The entity enters or leaves without a notification.
            if (_pending) {
                PostPending();
            }
            var listeners = _listeners;
            _listeners = null;
#if KENSEI_DEBUG
            // Nor does the removal-during-iteration check: an exception is already on its way out,
            // and a second one thrown from here would leave the settling half done.
            int iterators = _debugIterators;
            _debugIterators = 0;
#endif
            try {
                if (member) {
                    AddEntity(entityIndex);
                } else {
                    RemoveEntity(entityIndex);
                }
            } finally {
                _listeners = listeners;
#if KENSEI_DEBUG
                _debugIterators = iterators;
#endif
            }
        }

        /// <summary> Remove all entities from filter. Used by World.Clear(). Fires no listener events. </summary>
        internal void Clear() {
            // Every entity leaves without a notification.
            if (_pending) {
                PostPending();
            }
            var entities = _denseEntities;
            var pages = _sparsePages;
            for (int i = 1; i <= _count; i++) {
                int entity = entities[i];
                pages[entity >> PageShift][entity & PageMask] = -1;
            }
            Array.Fill(_denseEntities, FreeSlot, 1, _count);
            _count = 0;
        }

        // =================================================================
        // Zero-allocation reverse iteration via struct enumerator.
        // Iterating from end to start is safe for structural changes:
        // swap-remove replaces removed element with the last one,
        // which was already processed (we started from the end).
        // =================================================================

        /// <summary> Get enumerator for foreach. No heap allocation. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Enumerator GetEnumerator() {
            return new Enumerator(this);
        }

        // Il2CppSetOption does not propagate to nested types, so the hottest
        // loop needs its own attributes.
        /// <summary>
        /// Allocation-free enumerator over the matching entity indices, walking the
        /// dense array from the end. Removing the current entity during iteration is safe.
        /// </summary>
#if ENABLE_IL2CPP
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
#endif
        public ref struct Enumerator {
            private readonly Filter _filter;
#if ENABLE_IL2CPP
            // The raw array under IL2CPP: the attributes above drop its bounds check, while a Span
            // indexer checks bounds in every build (an IL2CPP intrinsic the attributes do not reach) and
            // adds a metadata initialization check to every inlined MoveNext. The cursor never leaves
            // the cached array: it starts at the filter's count, below the array's length, only goes
            // down, and is clamped to the count of the array it switches to. A default(Enumerator),
            // with no array, is caught by the sign of its cursor (MoveNext).
            private int[] _entities;
#else
            // Span instead of the raw array: its length lives in the promoted
            // struct (a register), so re-caching after a resize does not turn
            // the per-step bounds check into a heap load of array.Length.
            private Span<int> _entities;
#endif
            private int _index;
            private int _current;
#if KENSEI_DEBUG
            private readonly int _debugDepth;
            private readonly int _debugEpoch;
            // Dispose has ended this enumerator's part of the removal-during-iteration checks.
            private bool _debugDisposed;
#endif

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal Enumerator(Filter filter) {
                _filter = filter;
                _entities = filter._denseEntities;
                _index = filter._count + 1;  // start past the last 1-based slot
                _current = 0;
#if KENSEI_DEBUG
                _debugDisposed = false;
                _debugEpoch = filter._debugGuardEpoch;
                _debugDepth = filter._debugIterators++;
                if (_debugDepth == filter._debugCursors.Length) {
                    Array.Resize(ref filter._debugCursors, _debugDepth * 2);
                }
                filter._debugCursors[_debugDepth] = _index;
#endif
            }

            /// <summary> Entity index at the current position. </summary>
            public int Current {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _current;
            }

            // Hot path has no method calls on `this` (address exposure kills
            // struct promotion) and no heap loads beyond the element itself.
            // Hitting FreeSlot means the terminator at slot 0 (normal end),
            // the live range shrank below the cursor (several removals per
            // loop step), or the cached span was replaced by growth (the old
            // array is poisoned with FreeSlot on resize).
            /// <summary> Advances to the previous dense slot. </summary>
            /// <returns> False when all entities have been visited. </returns>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool MoveNext() {
                int i = _index - 1;
#if ENABLE_IL2CPP
                if (i < 0) {
                    // Only default(Enumerator) gets here (a real one keeps its cursor at 1 or above).
                    // The Span read it replaces threw IndexOutOfRangeException; without the bounds
                    // and null checks the array read would crash the process instead.
                    ThrowNotStarted();
                }
#endif
                int entity = _entities[i];
                if (entity == FreeSlot) {
                    Filter filter = _filter;
                    _entities = filter._denseEntities;
                    int count = filter._count;
                    if (i > count) {
                        i = count;
                    }
                    if (i == 0) {
                        // Stay at slot 1 so extra MoveNext calls keep probing
                        // the terminator instead of reading out of range.
                        _index = 1;
                        return false;
                    }
                    entity = _entities[i];
                }

                _index = i;
                _current = entity;
#if KENSEI_DEBUG
                if (_debugEpoch == _filter._debugGuardEpoch) {
                    _filter._debugCursors[_debugDepth] = i;
                }
#endif
                return true;
            }

#if ENABLE_IL2CPP
            [MethodImpl(MethodImplOptions.NoInlining)]
            private static void ThrowNotStarted() {
                throw new IndexOutOfRangeException("Filter.Enumerator.MoveNext on a default enumerator: get one from Filter.GetEnumerator (foreach)");
            }
#endif

#if KENSEI_DEBUG
            /// <summary> Ends the iteration for the removal-during-iteration checks. Called by <c>foreach</c>. </summary>
            public void Dispose() {
                // A second Dispose of the same enumerator ends nothing more: it would take the guard
                // of another loop over the filter, or leave the count of running loops below zero
                // (the next GetEnumerator would then fail, and World.NextTick report "-1 enumerators").
                if (_debugDisposed) {
                    return;
                }
                _debugDisposed = true;
                // An enumerator whose guard the world released (never disposed in time) owns no cursor.
                // The count is not taken below zero either way: a copy of a disposed enumerator
                // (a struct) does not know it was disposed.
                if (_debugEpoch == _filter._debugGuardEpoch && _filter._debugIterators > 0) {
                    _filter._debugIterators--;
                }
            }
#endif
        }

        // =================================================================
        // Private
        // =================================================================

        // Tells the listeners that the entity entered (OnEntityAdded) or left (OnEntityRemoved).
        // A listener may undo the change it is told about: OnEntityAdded removes a component (or
        // destroys the entity), OnEntityRemoved adds one back. That change, and every change of the
        // entity's membership made from a callback further in, is nested in this notification. Every
        // listener has to hear an entity enter and leave alternately, and the last thing it hears has
        // to match the filter. So a nested notification of the same entity goes only to the listeners
        // that have heard of the one it is nested in (the positions up to its Told), in the same
        // order, and the outer one goes on only while the entity is still where it said: if the
        // nested change undid it, the listeners after the current one have heard of neither, which
        // matches the filter. A notification of another entity goes to every listener.
        // Entities are told by slot, as the listeners get them and as the filter holds them: a new
        // entity that a listener creates in the slot of the one it destroyed is the same one here.
        // A listener hears the changes that happen after it subscribed: one subscribed after an outer
        // change is told of a nested one (Join), one that unsubscribed is told of nothing more.
        // A listener may also throw. The structural change that caused the call is then finished from
        // the state of the entity before the exception goes on (World.SettleAfterListenerThrew): the
        // handler is here, in the one place that calls the listeners, and not in the world's Add and
        // Remove paths.
        //
        // NotifyEntered and NotifyLeft are what AddEntity and RemoveEntity call. While no notification of
        // this filter is in progress (the usual case) they do the same as Notify, written out for it:
        // nothing to look for among the notifications in progress, every listener is told, and the
        // notification is the first one. It is kept pending (see _pending) and posted to _notify[0]
        // only when a listener makes something look for it. A notification nested in another goes to Notify.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void NotifyEntered(IFilterListener[] listeners, int entityIndex) {
            if (_notifyDepth != 0 || _pending) {
                Notify(listeners, entityIndex, true);
                return;
            }
            if (listeners.Length == 1) {
                // One listener: no notification is kept (see Notify).
                try {
                    listeners[0].OnEntityAdded(this, entityIndex);
                } catch {
                    _world.SettleAfterListenerThrew(entityIndex);
                    throw;
                }
                return;
            }

            _pendingEntity = entityIndex;
            _pending = true;
            try {
                for (int i = 0; i < listeners.Length; i++) {
                    if (!_pending) {
                        // A listener made the notification be posted: the rest as Notify tells it.
                        TellPosted(listeners, i, entityIndex, true);
                        break;
                    }
                    var listener = listeners[i];
                    _pendingTold = i;
                    listener.OnEntityAdded(this, entityIndex);
                }
            } catch {
                EndOutermost();
                _world.SettleAfterListenerThrew(entityIndex);
                throw;
            }
            EndOutermost();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void NotifyLeft(IFilterListener[] listeners, int entityIndex) {
            if (_notifyDepth != 0 || _pending) {
                Notify(listeners, entityIndex, false);
                return;
            }
            if (listeners.Length == 1) {
                try {
                    listeners[0].OnEntityRemoved(this, entityIndex);
                } catch {
                    _world.SettleAfterListenerThrew(entityIndex);
                    throw;
                }
                return;
            }

            _pendingEntity = entityIndex;
            _pending = true;
            try {
                for (int i = 0; i < listeners.Length; i++) {
                    if (!_pending) {
                        TellPosted(listeners, i, entityIndex, false);
                        break;
                    }
                    var listener = listeners[i];
                    _pendingTold = i;
                    listener.OnEntityRemoved(this, entityIndex);
                }
            } catch {
                EndOutermost();
                _world.SettleAfterListenerThrew(entityIndex);
                throw;
            }
            EndOutermost();
        }

        // Writes the pending notification to _notify, as the frame it stands for (see _pending). A
        // pending notification is the outermost one, and a listener is being told.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void PostPending() {
            ref var frame = ref _notify[0];
            frame.Entity = _pendingEntity;
            frame.Told = _pendingTold;
            _notifyDepth = 1;
            _pending = false;
        }

        // The listeners from `first` on of the outermost notification, after it was posted: the loop
        // of Notify for a notification that is nested in none.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TellPosted(IFilterListener[] listeners, int first, int entityIndex, bool entered) {
            var page = _sparsePages[entityIndex >> PageShift];
            int pageSlot = entityIndex & PageMask;
            for (int i = first; i < listeners.Length; i++) {
                if ((page[pageSlot] != -1) != entered) {
                    break;
                }
                var listener = listeners[i];
                _notify[0].Told = i;
                if (entered) {
                    listener.OnEntityAdded(this, entityIndex);
                } else {
                    listener.OnEntityRemoved(this, entityIndex);
                }
            }
        }

        // Ends the outermost notification, pending or posted.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EndOutermost() {
            if (_pending) {
                _pending = false;
            } else {
                EndNotify(0);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Notify(IFilterListener[] listeners, int entityIndex, bool entered) {
            if (_pending) {
                PostPending();
            }
            int depth = _notifyDepth;
            if (listeners.Length == 1 && !NotifyOpen(entityIndex)) {
                // One listener and no notification of the entity in progress: a nested notification
                // would be limited to that listener, which is every listener, and there is no listener
                // after it to stop for, so none is kept. A listener subscribed in the meantime hears a
                // nested change like any listener that subscribes after an entity entered: from then on.
                try {
                    if (entered) {
                        listeners[0].OnEntityAdded(this, entityIndex);
                    } else {
                        listeners[0].OnEntityRemoved(this, entityIndex);
                    }
                } catch {
                    _world.SettleAfterListenerThrew(entityIndex);
                    throw;
                }
                return;
            }
            var frames = _notify;
            int last = listeners.Length - 1;
            IFilterListener[] told = null;
            for (int f = depth - 1; f >= 0; f--) {
                ref var outer = ref frames[f];
                if (outer.Entity == entityIndex) {
                    var heard = outer.Listeners ?? outer.Base;
                    if (heard == null) {
                        // Nothing changed since the outer change: the prefix of the current array.
                        last = outer.Told;
                    } else {
                        listeners = told = Join(heard, outer.Told, listeners, outer.Base ?? listeners);
                        last = told.Length - 1;
                    }
                    break;
                }
            }
            if (depth == frames.Length) {
                frames = GrowNotify();
            }
            ref var frame = ref frames[depth];
            frame.Entity = entityIndex;
            // Written only when set: the slots from _notifyDepth up hold no arrays (EndNotify), and a
            // store into a reference field costs a GC write barrier, on IL2CPP a store of null too.
            if (told != null) {
                frame.Listeners = told;
            }
            _notifyDepth = depth + 1;

            // The entity's sparse page, read once: it exists (the entity has just entered or left) and
            // a page is never replaced, so the membership test before each listener is one element read.
            var page = _sparsePages[entityIndex >> PageShift];
            int pageSlot = entityIndex & PageMask;

            try {
                for (int i = 0; i <= last; i++) {
                    // No user code ran between the change and the first listener.
                    if (i != 0 && (page[pageSlot] != -1) != entered) {
                        break;
                    }
                    var listener = listeners[i];
                    _notify[depth].Told = i;
                    if (entered) {
                        listener.OnEntityAdded(this, entityIndex);
                    } else {
                        listener.OnEntityRemoved(this, entityIndex);
                    }
                }
            } catch {
                EndNotify(depth);
                _world.SettleAfterListenerThrew(entityIndex);
                throw;
            }
            EndNotify(depth);
        }

        // The listeners of a notification nested in one whose listeners changed since it began: of
        // `heard` (positions up to `told`) the ones still subscribed, in that order, then the current
        // ones that are not in `before` (the array when the outer change happened): they subscribed
        // after the outer change, while the entity was as it left it, so this change is news to them.
        // A listener subscribed after this change is not told of it (it subscribes only after this
        // call). Allocates; only after a listener subscribed or unsubscribed during a notification.
        private static IFilterListener[] Join(IFilterListener[] heard, int told, IFilterListener[] current, IFilterListener[] before) {
            var joined = new IFilterListener[told + 1 + current.Length];
            int count = 0;
            for (int i = 0; i <= told; i++) {
                if (Array.IndexOf(current, heard[i]) >= 0) {
                    joined[count++] = heard[i];
                }
            }
            for (int i = 0; i < current.Length; i++) {
                if (Array.IndexOf(before, current[i]) < 0 && Array.IndexOf(heard, current[i], 0, told + 1) < 0) {
                    joined[count++] = current[i];
                }
            }
            Array.Resize(ref joined, count);
            return joined;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool NotifyOpen(int entityIndex) {
            var frames = _notify;
            for (int f = _notifyDepth - 1; f >= 0; f--) {
                if (frames[f].Entity == entityIndex) {
                    return true;
                }
            }
            return false;
        }

        // Also drops the notifications above it that an exception left open. The arrays are cleared
        // only when set (see Notify).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EndNotify(int depth) {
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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowEmpty() {
            throw new InvalidOperationException("Filter.First() on an empty filter");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowNotSingle() {
            throw new InvalidOperationException($"Filter.Single() requires exactly one matching entity, found {_count}");
        }

#if KENSEI_DEBUG
        // The swap-remove of dense slot denseIdx moves an entity a running loop has visited (a slot
        // at or above its cursor) into a slot the loop has not reached.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool RemovalVisitsTwice(int denseIdx, int lastIdx) {
            for (int d = 0; d < _debugIterators; d++) {
                int cursor = _debugCursors[d];
                if (denseIdx < cursor && lastIdx >= cursor) {
                    return true;
                }
            }
            return false;
        }

        // The report of a removal that breaks a running loop. It is thrown after the entity left
        // this filter, as it does in release, and after the structural change the removal is part of
        // was finished the way it is when a listener throws in the middle of it
        // (World.SettleAfterListenerThrew: the other filters of the entity, the auto-destroy of an
        // entity left without components), so the exception leaves a world whose filters agree with
        // its pools. Thrown before the removal, as up to 2.4.0, it left the entity in this filter
        // without the component, and the filters after this one not updated. The listeners of this
        // filter are not told of the removal: the exception ends the notifications of the change.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReportRemovalDuringIteration(int entityIndex, int movedEntity) {
            _world.SettleAfterListenerThrew(entityIndex);
            throw new InvalidOperationException(
                $"Entity {entityIndex} left a filter that is being iterated before the loop reached it, " +
                $"and the swap-remove moved an already visited entity ({movedEntity}) into its place — " +
                "that entity would be visited twice if the loop went on. Destroy or modify only the current entity inside foreach; " +
                "defer other structural changes with a CommandBuffer");
        }
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int[] GetOrCreatePage(int entityIndex) {
            int pageIdx = entityIndex >> PageShift;
            var pages = _sparsePages;
            if ((uint)pageIdx < (uint)pages.Length) {
                var page = pages[pageIdx];
                if (page != null) {
                    return page;
                }
            }
#if KENSEI_DEBUG
            ReportGrowth("filter sparse page", WatchedSparse(), pageIdx * PageSize, (pageIdx + 1) * PageSize);
#endif
            return CreatePage(pageIdx);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int[] CreatePage(int pageIdx) {
            if (pageIdx >= _sparsePages.Length) {
                Array.Resize(ref _sparsePages, Math.Max(_sparsePages.Length * 2, pageIdx + 1));
            }
            var page = new int[PageSize];
            Array.Fill(page, -1);
            _sparsePages[pageIdx] = page;
            return page;
        }

        /// <summary>
        /// Reserve this filter for <paramref name="count"/> matching entities: its dense entity array gets
        /// room for exactly <paramref name="count"/> (it does not round up), and its sparse pages cover
        /// <see cref="World.ReservedEntities"/> (or the indices below <paramref name="count"/>, when that is
        /// larger), also after a later <see cref="World.ReserveEntities"/>. Raises
        /// <see cref="ReservedCount"/>; never shrinks. Allocates; call at load time.
        /// </summary>
        /// <remarks>
        /// A filter whose Inc types are all reserved is reserved by them already (see
        /// <see cref="ReservedCount"/>): call this for a filter that needs more room than that, or one over a
        /// type that is not reserved. Safe during iteration: a running enumerator switches to the new array
        /// as after any other growth. A span from <see cref="Entities"/> taken before a Reserve that grows
        /// the array is invalid afterwards (it reads -1), as after any growth.
        /// </remarks>
        /// <param name="count"> Number of matching entities to have room for. 0 does nothing. </param>
        /// <exception cref="ArgumentOutOfRangeException"> When <paramref name="count"/> is negative. </exception>
        /// <exception cref="ObjectDisposedException"> When the filter's world was destroyed. </exception>
        /// <exception cref="OutOfMemoryException">
        /// When an array cannot be allocated, which includes <c>int.MaxValue</c> (the dense array needs one
        /// slot more than <paramref name="count"/>). The filter keeps its old arrays and its reserve.
        /// </exception>
        public void Reserve(int count) {
            if (count < 0) {
                throw new ArgumentOutOfRangeException(nameof(count), count, "Must not be negative");
            }
            if (_world.IsDestroyed) {
                throw new ObjectDisposedException(nameof(World), "Filter.Reserve after World.Destroy: a destroyed world has no storage to grow");
            }
            if (count == 0) {
                return;
            }
            ReserveDense(count);
            int entities = _world.ReservedEntities;
            ReserveSparse(count > entities ? count : entities);
            if (count > _explicitReserve) {
                _explicitReserve = count;
            }
        }

        // The filter's types bound it to count entities now (World.DerivedFilterReserve, 0: no bound):
        // room for them, and sparse pages for the reserved entity slots while the filter is reserved at
        // all. Set, not raised: the bound follows the current reserves whatever order they came in, so it
        // can go down (a later ReserveEntities caps it); arrays never shrink. Recorded only once
        // everything is allocated.
        internal void SetDerivedReserve(int count, int entities) {
            ReserveDense(count);
            int reserved = count > _explicitReserve ? count : _explicitReserve;
            if (reserved != 0) {
                ReserveSparse(reserved > entities ? reserved : entities);
            }
            _derivedReserve = count;
        }

#if KENSEI_DEBUG
        // The size a reserve stated for the dense array (entities), 0 when none did.
        private int WatchedDense() {
            int watched = _world.EveryPoolComponents;
            int reserved = ReservedCount;
            return reserved > watched ? reserved : watched;
        }

        // The size a reserve stated for the sparse pages (entity slots), 0 when none did: the reserved
        // entity slots for a reserved filter, the obsolete World.Reserve's entities for any.
        private int WatchedSparse() {
            int watched = _world.EveryPoolEntities;
            int reserved = ReservedCount;
            if (reserved != 0) {
                int entities = _world.ReservedEntities;
                if (entities != 0) {
                    int covered = entities > reserved ? entities : reserved;
                    if (covered > watched) {
                        watched = covered;
                    }
                }
            }
            return watched;
        }

        // A growth past what a reserve stated is counted; one that nothing reserved is only logged while
        // the profiler records. Both name the filter, so the name is built only then.
        private void ReportGrowth(string array, int watched, int oldSize, int newSize) {
            if (watched != 0) {
                _world.OnStorageGrown(DebugName, array, oldSize, newSize, watched);
            } else if (_world.LogsUnreservedGrowth) {
                _world.OnUnreservedGrowth(DebugName, array, oldSize, newSize);
            }
        }
#endif

        // Dense room for count matching entities. Used by Reserve, SetDerivedReserve and the obsolete World.Reserve.
        internal void ReserveDense(int count) {
            // Slot 0 is the terminator, entities occupy 1..count. Exact size: Reserve
            // states the need, doubling would overshoot it.
            if (count >= _denseEntities.Length) {
                if (count == int.MaxValue) {
                    // count + 1 would overflow into a negative size (OverflowException from the
                    // allocation); no array holds that many slots anyway.
                    ThrowDenseTooLarge(count);
                }
                ResizeDense(count + 1);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowDenseTooLarge(int count) {
            throw new OutOfMemoryException(
                $"A filter cannot hold {count} entities: its dense array needs {count} + 1 slots, more than an array can have");
        }

        // Allocate the sparse pages covering entity indices below entities, so adding any of them
        // never allocates a page. Used by Reserve, SetDerivedReserve, World.ReserveEntities and the
        // obsolete World.Reserve.
        internal void ReserveSparse(int entities) {
            if (entities <= 0) {
                return;
            }
            int lastPage = (entities - 1) >> PageShift;
            for (int p = 0; p <= lastPage; p++) {
                if (p >= _sparsePages.Length || _sparsePages[p] == null) {
                    CreatePage(p);
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void GrowDense(int needed) {
            ResizeDense(Math.Max(_denseEntities.Length * 2, needed));
        }

        private void ResizeDense(int newSize) {
            int[] old = _denseEntities;
            int[] grown = new int[newSize];
            Array.Copy(old, grown, old.Length);
            Array.Fill(grown, FreeSlot, old.Length, newSize - old.Length);
            _denseEntities = grown;

            // Poison the retired array so an enumerator still holding it lands
            // on the FreeSlot path and re-caches the current one.
            Array.Fill(old, FreeSlot, 0, old.Length);
        }
    }
}
