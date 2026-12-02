using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
#if ENABLE_IL2CPP
using Unity.IL2CPP.CompilerServices;
#endif

namespace KenseiECS {
    /// <summary>
    /// Sparse Set — storage for components of a single type.
    ///
    /// Layout:
    ///   sparse[entityIndex] → denseIndex       (O(1) lookup by entity)
    ///   dense[denseIndex]   → entityIndex       (reverse mapping)
    ///   data[denseIndex]    → T                 (component data)
    ///
    /// Dense array has no gaps — ideal for linear iteration.
    /// Removal via swap-remove: last element takes the place of the removed one.
    /// Notifies World on Add/Remove so filters stay up to date.
    /// </summary>
#if ENABLE_IL2CPP
    [Il2CppSetOption(Option.NullChecks, false)]
    [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
#endif
    // Sealed so the Pool<T>() fast-path type check compiles to a single
    // method-table comparison instead of a cast helper call.
    public sealed class ComponentPool<T> : ComponentPoolBase where T : struct, IComponent {
        private T[] _denseData;

        // AutoReset / AutoCopy: one boxed default(T) seen through the interface, made at construction,
        // null if T does not implement it. The hooks are called through the interface on that box
        // (the component is passed by ref, so a call boxes nothing). A plain interface call, so
        // trimming (.NET trimming, NativeAOT, Unity managed stripping) keeps every implementation
        // of a type it keeps, and nothing is looked up by reflection.
        // Hot paths test this instance field rather than a static readonly flag:
        // IL2CPP does not fold static readonly into a constant and would pay a
        // class-init check plus an RGCTX load on every Remove.
        private readonly IAutoReset<T> _autoReset;
        private readonly IAutoCopy<T> _autoCopy;

        // Ownership of a pooled list (EventBuffer<T>), null for every other type. Every store of a
        // value goes through it, so a copy that outlived its component cannot put a list that went
        // back to the pool, or that another entity holds, on this entity.
        private readonly PooledListOwner<T> _listOwner;

        // Copy-on-write, null when nobody listens.
        private IComponentListener<T>[] _listeners;

        // Change version per dense slot, null unless TrackChanges() was called.
        private int[] _changedVersions;

        // The world's change counter has passed int.MaxValue and started again (World.ChangeVersionWrapped,
        // copied here when it happens and when tracking starts): ChangedSince compares by age from then
        // on, and reads this flag instead of the world's on every call.
        private bool _changeCounterWrapped;

        // Add/Remove take the hooked path: listeners, owning group or change tracking present, plus a
        // list owner (Add only: Return releases the list on Remove) or a running frame (Remove only:
        // the frames must see every removal). One flag per direction keeps the common Add/Remove
        // path at a single extra branch.
        private bool _addHooks;
        private bool _removeHooks;

        // An Add or Remove of this pool whose typed listeners are running. Calls nested in those
        // listeners look here: a Remove of a component whose removal is in progress continues that
        // notification instead of starting a second one, and the removal of a component marks every
        // frame of its entity Done. A call whose frame is Done stops, so a component added to the slot
        // again (by the same entity or by a new entity in the reused slot) is never taken for its own.
        private struct HookFrame {
            public int Entity;
            public bool Removing;
            public bool Done;
            // Removing: the next listener to notify, and the listener array as the removal started
            // when it has been replaced since (null while _listeners is still that array), so a
            // listener that unsubscribes during the removal does not shift the others.
            public int Next;
            public IComponentListener<T>[] Listeners;
        }

        // The innermost running frame lives in these fields, so a call that does not nest touches no
        // array; a nested call moves it to _frames and back. _frames holds the frames below it,
        // outermost first, and is allocated with the first listener. While any frame runs
        // _removeHooks stays set, so every nested Remove of this pool takes the hooked path and keeps
        // the frames exact.
        private int _topEntity;
        private int _topNext;
        private bool _topRemoving;
        private bool _topDone;
        private IComponentListener<T>[] _topListeners;
        private HookFrame[] _frames;
        private int _frameCount;

        // Target of the ref returned by Add when a listener removed the component
        // again before Add returned: writes through it land nowhere.
        private static T _orphan;

#if KENSEI_DEBUG
        // typeof(T).Name allocates a new string per call on Mono — cache it for the profiler.
        private string _typeName;
        private string TypeName => _typeName ??= typeof(T).Name;
#endif

        private static readonly int Size = MeasureSize();

        /// <summary> Whether this pool records a change version per component. </summary>
        public bool TracksChanges => _changedVersions != null;

        /// <summary>
        /// Start recording change versions. Existing components count as changed now.
        /// Costs one int per component and one store per Add, Remove and Modify.
        /// </summary>
        public void TrackChanges() {
            if (_changedVersions != null) {
                return;
            }
            _changedVersions = new int[_denseData.Length];
            _changeCounterWrapped = _world.ChangeVersionWrapped;
            int version = _world.NextChangeVersion();
            for (int i = 0; i < _count; i++) {
                _changedVersions[i] = version;
            }
            _addHooks = true;
            _removeHooks = true;
        }

        internal override void SetOwnerGroup(Group group) {
            _ownerGroup = group;
            RefreshHooks();
        }

        private void RefreshHooks() {
            bool hooks = _listeners != null || _ownerGroup != null || _changedVersions != null;
            _addHooks = hooks || _listOwner != null;
            _removeHooks = hooks || _frameCount > 0;
        }

        /// <summary>
        /// Get component by ref and mark it changed. Use instead of Get when writing
        /// to a tracked component. The ref has the same validity as Get.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref T Modify(int entityIndex) {
#if KENSEI_DEBUG
            if (!Has(entityIndex)) {
                ThrowMissing(entityIndex);
            }
#endif
            int denseIdx = _sparse[entityIndex];
            var versions = _changedVersions;
            if (versions != null) {
                versions[denseIdx] = _world.NextChangeVersion();
            }
            return ref _denseData[denseIdx];
        }

        /// <summary> Mark the component changed without reading it. </summary>
        public void MarkChanged(int entityIndex) {
#if KENSEI_DEBUG
            if (!Has(entityIndex)) {
                ThrowMissing(entityIndex);
            }
#endif
            var versions = _changedVersions;
            if (versions != null) {
                versions[_sparse[entityIndex]] = _world.NextChangeVersion();
            }
        }

        /// <summary>
        /// Change version recorded for the component (from Add, Modify or MarkChanged). Requires TrackChanges.
        /// Compare it with <see cref="ChangedSince"/>, not with <c>&gt;</c>: the world's counter starts again
        /// at 1 after <c>int.MaxValue</c>, and from then on the version of a component that was not written
        /// for more than 2^30 counted writes is moved up to stay that old (see <see cref="World.ChangeVersion"/>).
        /// </summary>
        public int ChangedVersion(int entityIndex) {
            if (_changedVersions == null) {
                ThrowNotTracking();
            }
#if KENSEI_DEBUG
            if (!Has(entityIndex)) {
                ThrowMissing(entityIndex);
            }
#endif
            return _changedVersions[_sparse[entityIndex]];
        }

        /// <summary>
        /// True when the component was added or modified after the given world.ChangeVersion, also when
        /// the world's counter has passed <c>int.MaxValue</c> and started again in between (see
        /// <see cref="World.ChangeVersion"/> for how long a bookmark stays exact then).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ChangedSince(int entityIndex, int version) {
            int changed = ChangedVersion(entityIndex);
            // Until the counter starts again versions are ordered as plain ints.
            return _changeCounterWrapped ? _world.ChangedAfterWrap(changed, version) : changed > version;
        }

        // World.AgeChangeVersions, called when the counter wraps and at every aging point after that: a
        // version older than World.ChangeVersionAgeLimit counted writes gets exactly that age, so it
        // never comes within a turn of the counter and looks new again.
        // The write that reaches the point may be a Modify or MarkChanged in a ParallelRunner job, with
        // other workers writing versions of this pool meanwhile (no structural change runs then, so the
        // arrays stay), and with `current` behind what they handed out. An old version is replaced only
        // if it is still the one read, and a version ahead of `current` counts as the newest
        // (World.StoredChangeVersionAge): a version a worker has written is never overwritten with an
        // old one. Several workers may age at once; each only moves old versions. The point is reached
        // once in 2^29 writes, so the compare-exchange costs nothing that matters.
        // wrap: the pass at the wrap of the counter, where a version stored before it may be of any age
        // (nothing was aged yet), and none can be ahead of int.MaxValue.
        internal override void AgeChangeVersions(int current, bool wrap) {
            _changeCounterWrapped = true;
            var versions = _changedVersions;
            if (versions == null) {
                return;
            }
            int oldest = current - World.ChangeVersionAgeLimit;
            if (oldest <= 0) {
                oldest += int.MaxValue;
            }
            for (int i = 0; i < _count; i++) {
                int version = versions[i];
                int age = wrap ? World.ChangeVersionAge(current, version) : World.StoredChangeVersionAge(current, version);
                if (age > World.ChangeVersionAgeLimit) {
                    System.Threading.Interlocked.CompareExchange(ref versions[i], oldest, version);
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNotTracking() {
            throw new InvalidOperationException(
                $"Pool<{typeof(T).Name}> does not track changes — call TrackChanges() once (e.g. in Init) before using ChangedSince");
        }

        /// <summary> Dense data array — for linear iteration in systems. Valid range is 0..Count. </summary>
        public T[] RawData => _denseData;

        /// <inheritdoc/>
        public override int ComponentSize => Size;

        private static int MeasureSize() {
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) {
                return 0;
            }
            try {
                return System.Runtime.InteropServices.Marshal.SizeOf<T>();
            } catch (ArgumentException) {
                return 0;
            }
        }

        /// <summary>
        /// Register a typed listener notified on Add (after filters update) and Remove (before AutoReset).
        /// It hears the changes that happen after it subscribed: registered by a filter or world listener
        /// while an Add of this pool is running, it gets no OnAdded for that Add.
        /// </summary>
        public void AddListener(IComponentListener<T> listener) {
            var old = _listeners ?? Array.Empty<IComponentListener<T>>();
            var grown = new IComponentListener<T>[old.Length + 1];
            Array.Copy(old, grown, old.Length);
            grown[old.Length] = listener;
            KeepListenersOfRunningRemovals();
            if (_listeners == null) {
                _world.OnPoolListening(1);
            }
            _listeners = grown;
            _frames ??= new HookFrame[4];
            _addHooks = true;
            _removeHooks = true;
        }

        /// <summary> Unregister a typed listener. </summary>
        public void RemoveListener(IComponentListener<T> listener) {
            var old = _listeners;
            if (old == null) {
                return;
            }
            int idx = Array.IndexOf(old, listener);
            if (idx < 0) {
                return;
            }
            KeepListenersOfRunningRemovals();
            if (old.Length == 1) {
                _listeners = null;
                _world.OnPoolListening(-1);
                RefreshHooks();
                return;
            }

            var shrunk = new IComponentListener<T>[old.Length - 1];
            Array.Copy(old, 0, shrunk, 0, idx);
            Array.Copy(old, idx + 1, shrunk, idx, old.Length - idx - 1);
            _listeners = shrunk;
        }

        // _listeners is about to be replaced: a removal in progress keeps notifying the array it started with.
        private void KeepListenersOfRunningRemovals() {
            if (_frameCount == 0) {
                return;
            }
            if (_topRemoving && _topListeners == null) {
                _topListeners = _listeners;
            }
            for (int i = 0; i < _frameCount - 1; i++) {
                if (_frames[i].Removing && _frames[i].Listeners == null) {
                    _frames[i].Listeners = _listeners;
                }
            }
        }

        internal ComponentPool(World world, int sparseCapacity, int denseCapacity)
            : base(world, ComponentType<T>.Index, typeof(T), sparseCapacity, denseCapacity) {
            _denseData = new T[denseCapacity];

            // No MakeGenericType and no reflection: runtime generic instantiation of a value-type
            // bridge is not AOT-safe (ExecutionEngineException on IL2CPP), and a method found
            // through the interface map is invisible to trimming. One boxing allocation per hook.
            _autoReset = (object)default(T) as IAutoReset<T>;
            _autoCopy = (object)default(T) as IAutoCopy<T>;
            if (_autoCopy != null) {
                world.OnAutoCopyPool();
            }

            // The component names its owner class (a closed generic, so AOT compiles it with the type).
            if (typeof(IPooledListComponent<T>).IsAssignableFrom(typeof(T))) {
                _listOwner = ((IPooledListComponent<T>)(object)default(T)).CreateListOwner();
                _addHooks = true;
            }
        }

        /// <summary>
        /// Get component by ref. O(1).
        /// ref return is critical for struct components — avoids copying.
        /// The ref is valid until the next Add or Remove of this component type on any entity:
        /// Add may grow the dense array, Remove swaps the last component into the freed slot.
        /// If this pool belongs to an owning group, an Add or Remove of any of the group's
        /// types also invalidates it — the group reorders the dense arrays of all its pools.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref T Get(int entityIndex) {
#if KENSEI_DEBUG
            if (!Has(entityIndex)) {
                ThrowMissing(entityIndex);
            }
#endif
            int denseIdx = _sparse[entityIndex];
            return ref _denseData[denseIdx];
        }

        /// <summary>
        /// Add component. O(1). Returns ref to the added component. Throws if the entity already has it.
        /// The ref has the same validity as Get. If a listener removes the component again or destroys
        /// the entity before Add returns, the ref points at a scratch value and writes through it are
        /// discarded, even when a new entity has taken the slot; if a listener removed the component
        /// and added it to the same entity again, the ref points at that new component.
        /// </summary>
        public ref T Add(int entityIndex, T value) {
#if KENSEI_DEBUG
            if (!_world.IsSlotAcceptingComponents(entityIndex)) {
                ThrowDeadSlot(entityIndex);
            }
#endif
            // Has and the growth check share one length test: an index inside the sparse array is
            // checked for the component, one past it grows the array (and cannot have it).
            var sparse = _sparse;
            if (entityIndex < sparse.Length) {
                if (sparse[entityIndex] != -1) {
                    ThrowAlreadyHas(entityIndex);
                }
            } else {
#if KENSEI_DEBUG
                // ReportGrowth builds the type name only for a growth it reports: built before the
                // check, every pool would pay for its name on its first growth.
                ReportGrowth("pool sparse", WatchedSparse(), sparse.Length, Math.Max(sparse.Length * 2, entityIndex + 1));
#endif
                GrowSparse(entityIndex);
                sparse = _sparse;
            }

            int denseIdx = _count;
            var data = _denseData;
            if (denseIdx == data.Length) {
#if KENSEI_DEBUG
                ReportGrowth("pool dense", WatchedDense(), data.Length, Math.Max(data.Length * 2, denseIdx + 1));
#endif
                GrowDense(denseIdx + 1);
                data = _denseData;
            }

            sparse[entityIndex] = denseIdx;
            _denseEntities[denseIdx] = entityIndex;
            ref T slot = ref data[denseIdx];
            slot = value;
            _count = denseIdx + 1;

            if (_addHooks) {
                return ref AddHooked(entityIndex, denseIdx);
            }

            // Filter and world listeners run inside OnComponentAdded. When one ran, the component
            // may have moved or been removed, or the entity destroyed and its slot taken by another.
            int added = _world.OnComponentAdded(entityIndex, _typeIndex);
#if KENSEI_DEBUG
            if (EcsProfiler.IsEnabled) {
                EcsProfiler.OnComponentAdded(_world, _world.Tick, entityIndex, TypeName);
            }
#endif
            if (added == World.AddedQuietly) {
                // No callback ran: the component is in the slot it was written to, in the same array.
                return ref slot;
            }
            return ref RefAfterWorldListeners(entityIndex, added);
        }

        // The entity's component after filter or world listeners ran, or the scratch value when
        // they removed it or destroyed the entity.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private ref T RefAfterWorldListeners(int entityIndex, int added) {
            int denseIdx = _sparse[entityIndex];
            if (added == World.AddedLost || denseIdx < 0) {
                _orphan = default;
                return ref _orphan;
            }
            return ref _denseData[denseIdx];
        }

        // The entity's component once callbacks ran, or the scratch value when the component is gone
        // or the slot holds another entity now (generation read when Add stored the component).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref T RefAfterListeners(int entityIndex, int generation) {
            int denseIdx = _sparse[entityIndex];
            if (denseIdx < 0 || _world._generations[entityIndex] != generation) {
                _orphan = default;
                return ref _orphan;
            }
            return ref _denseData[denseIdx];
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ref T AddHooked(int entityIndex, int denseIdx) {
            var listOwner = _listOwner;
            if (listOwner != null) {
                listOwner.Adopt(ref _denseData[denseIdx], PoolId, entityIndex);
            }

            var versions = _changedVersions;
            if (versions != null) {
                versions[denseIdx] = _world.NextChangeVersion();
            }

            var group = _ownerGroup;
            if (group != null) {
                group.OnAdded(entityIndex);
            }

            // The typed listeners subscribed when the Add starts are the ones it notifies: a listener
            // hears the changes that happen after it subscribed, and one that a filter or world
            // listener of this Add subscribes comes after the component was stored. Without typed
            // listeners at the start no frame runs and none is notified.
            var listeners = _listeners;
            if (listeners == null) {
                int added = _world.OnComponentAdded(entityIndex, _typeIndex);
#if KENSEI_DEBUG
                if (EcsProfiler.IsEnabled) {
                    EcsProfiler.OnComponentAdded(_world, _world.Tick, entityIndex, TypeName);
                }
#endif
                if (added == World.AddedQuietly) {
                    // The group swap may have moved it before.
                    return ref _denseData[_sparse[entityIndex]];
                }
                return ref RefAfterWorldListeners(entityIndex, added);
            }

            // Typed listeners run after the world update; telling a component re-added to this
            // entity from one of a new entity in the slot takes the generation from before them.
            int generation = _world._generations[entityIndex];

            // Every callback may move the component or remove it again (then the remaining listeners
            // get no OnAdded): the dense index is re-read before each typed listener. A component added
            // to the slot again is a new one, whose own Add notifies every listener, so the frame stops
            // the loop as soon as this one is removed. Nested calls run their own frames and leave this
            // one on top again before they return.
            int depth = PushFrame(entityIndex, false);
            try {
                _world.OnComponentAdded(entityIndex, _typeIndex);
#if KENSEI_DEBUG
                if (EcsProfiler.IsEnabled) {
                    EcsProfiler.OnComponentAdded(_world, _world.Tick, entityIndex, TypeName);
                }
#endif
                // The OnAdded dispatch starts here, after the filter and world listeners: one of them
                // may have unsubscribed typed listeners, the last one included, and those are told of
                // nothing more; the ones it subscribed are not told of this Add (see above). From
                // here on the dispatch goes over the listeners it starts with.
                var current = _listeners;
                if (!ReferenceEquals(current, listeners)) {
                    listeners = current == null ? null : StillSubscribed(listeners, current);
                }
                if (listeners != null) {
                    for (int i = 0; i < listeners.Length; i++) {
                        denseIdx = _sparse[entityIndex];
                        if (denseIdx < 0 || _topDone) {
                            break;
                        }
                        listeners[i].OnAdded(entityIndex, ref _denseData[denseIdx]);
                    }
                }
            } finally {
                PopFrame(depth);
            }
            return ref RefAfterListeners(entityIndex, generation);
        }

        // The listeners of `before` that are still subscribed (`current`), in their order: the ones an
        // Add tells when filter or world listeners changed the pool's listeners during it. A listener
        // subscribed twice counts twice, and loses one place per RemoveListener. Allocates; only
        // after a listener subscribed or unsubscribed a typed listener during the Add.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IComponentListener<T>[] StillSubscribed(IComponentListener<T>[] before, IComponentListener<T>[] current) {
            var kept = new IComponentListener<T>[Math.Min(before.Length, current.Length)];
            var taken = new bool[current.Length];
            int count = 0;
            for (int i = 0; i < before.Length && count < kept.Length; i++) {
                for (int j = 0; j < current.Length; j++) {
                    if (!taken[j] && ReferenceEquals(current[j], before[i])) {
                        taken[j] = true;
                        kept[count++] = before[i];
                        break;
                    }
                }
            }
            if (count != kept.Length) {
                Array.Resize(ref kept, count);
            }
            return kept;
        }

        // Remove on a pool with hooks. Without typed listeners (or running frames) the only user code
        // before the swap-remove is AutoReset, which runs first: the group swap and the version move
        // come after it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RemoveHooked(int entityIndex) {
            if (_listeners != null || _frameCount != 0) {
                RemoveNotified(entityIndex);
                return;
            }

            TakeOut(entityIndex);
            _world.OnComponentRemoved(entityIndex, _typeIndex);
#if KENSEI_DEBUG
            if (EcsProfiler.IsEnabled) {
                EcsProfiler.OnComponentRemoved(_world, _world.Tick, entityIndex, TypeName);
            }
#endif
        }

        // AutoReset, group swap, version move and swap-remove of a Remove on a hooked pool.
        // AutoReset is the one user code here and runs first, as in the plain path of Remove: if it
        // throws, nothing has been changed for the removal yet. The component stays, its entity is
        // still a member of the owning group (it has every owned component) and the component keeps
        // its own change version. An AutoReset only resets the value, so it cannot tell that the
        // group swap and the version move come after it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TakeOut(int entityIndex) {
            var autoReset = _autoReset;
            if (autoReset != null) {
                autoReset.AutoReset(ref _denseData[_sparse[entityIndex]]);
            }

            var group = _ownerGroup;
            if (group != null) {
                group.OnRemoving(entityIndex);
            }

            var versions = _changedVersions;
            if (versions != null) {
                versions[_sparse[entityIndex]] = versions[_count - 1];
            }

            RemoveFromDense(entityIndex);
        }

        // Listeners run before any index is read: they may remove other components of this type and
        // shift the dense layout. AutoReset, the group swap and the version move follow, right before
        // the swap-remove itself (FinishRemove).
        // A listener may remove this very component again, directly or by destroying the entity, also
        // while another component of this type is being removed (two linked entities removing each
        // other): the nested Remove finds the removal in progress (JoinRemoval), continues its
        // notification from the next listener and removes the component, and the outer Remove sees
        // its frame Done and stops. Every listener gets one OnRemoved per component, and a cycle of
        // removals ends.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RemoveNotified(int entityIndex) {
            if (_frameCount != 0 && JoinRemoval(entityIndex)) {
                return;
            }

            var listeners = _listeners;
            if (listeners == null) {
                // The last listener unsubscribed while frames run: no one to notify, but the
                // frames of this entity must still see the removal.
                FinishRemove(entityIndex);
                return;
            }

            int depth = PushFrame(entityIndex, true);
            try {
                for (int i = 0; i < listeners.Length; i++) {
                    // Nested calls leave this frame on top again before they return. One that joins
                    // the removal continues from Next and finishes it, so while the frame is not Done
                    // this loop's i is the frame's position.
                    _topNext = i + 1;
                    listeners[i].OnRemoved(entityIndex, ref _denseData[_sparse[entityIndex]]);
                    // Has is a guard only: while the frame is not Done the component is still here.
                    if (_topDone || !Has(entityIndex)) {
                        return;
                    }
                }
                FinishRemove(entityIndex);
            } finally {
                PopFrame(depth);
            }
        }

        // A Remove nested in a removal of the same component: continue that notification from its
        // next listener, with the listener array it started with, then remove the component. False
        // when no removal of entityIndex's component is in progress.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool JoinRemoval(int entityIndex) {
            if (_topRemoving && !_topDone && _topEntity == entityIndex) {
                // The innermost frame: it is on top again after every nested call returns.
                var listeners = _topListeners ?? _listeners;
                while (true) {
                    int i = _topNext;
                    if (i >= listeners.Length) {
                        break;
                    }
                    _topNext = i + 1;
                    listeners[i].OnRemoved(entityIndex, ref _denseData[_sparse[entityIndex]]);
                    if (_topDone || !Has(entityIndex)) {
                        return true;
                    }
                }
                FinishRemove(entityIndex);
                return true;
            }

            int frame = _frameCount - 2;
            while (frame >= 0 && (_frames[frame].Entity != entityIndex || !_frames[frame].Removing || _frames[frame].Done)) {
                frame--;
            }
            if (frame < 0) {
                return false;
            }

            // A frame below the top stays at its index in _frames; the array is re-read after every
            // callback, a nested call may have grown it.
            var frameListeners = _frames[frame].Listeners ?? _listeners;
            while (true) {
                int i = _frames[frame].Next;
                if (i >= frameListeners.Length) {
                    break;
                }
                _frames[frame].Next = i + 1;
                frameListeners[i].OnRemoved(entityIndex, ref _denseData[_sparse[entityIndex]]);
                if (_frames[frame].Done || !Has(entityIndex)) {
                    return true;
                }
            }
            FinishRemove(entityIndex);
            return true;
        }

        // AutoReset, group swap, version move, swap-remove and world update of a Remove on a hooked pool.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FinishRemove(int entityIndex) {
            TakeOut(entityIndex);
            if (_frameCount != 0) {
                MarkRemoved(entityIndex);
            }

            _world.OnComponentRemoved(entityIndex, _typeIndex);
#if KENSEI_DEBUG
            if (EcsProfiler.IsEnabled) {
                EcsProfiler.OnComponentRemoved(_world, _world.Tick, entityIndex, TypeName);
            }
#endif
        }

        // The entity's component left the pool: every Add or Remove running for it is over.
        // Called only while frames run.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkRemoved(int entityIndex) {
            if (_topEntity == entityIndex) {
                _topDone = true;
            }
            for (int i = _frameCount - 2; i >= 0; i--) {
                if (_frames[i].Entity == entityIndex) {
                    _frames[i].Done = true;
                }
            }
        }

        // Make a new innermost frame; the current one, if any, moves to _frames. Returns the new
        // frame's depth, which PopFrame takes back.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int PushFrame(int entityIndex, bool removing) {
            int depth = _frameCount;
            if (depth != 0) {
                SpillTop(depth - 1);
            }
            _topEntity = entityIndex;
            _topRemoving = removing;
            _topDone = false;
            _topNext = 0;
            _frameCount = depth + 1;
            return depth;
        }

        // The listener arrays of the frames are written only when set: on IL2CPP every store into a
        // reference field calls the GC write barrier, a store of null too, and these run on every hooked
        // Add and Remove. _topListeners and the Listeners of the slots in _frames above the running
        // frames are null unless the listener array was replaced while a removal ran.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PopFrame(int depth) {
            _frameCount = depth;
            if (depth != 0) {
                RestoreTop(depth - 1);
                return;
            }
            if (_topListeners != null) {
                _topListeners = null;
            }
            // A listener may have removed the last listener: _removeHooks stayed set while the frames ran.
            if (_listeners == null) {
                RefreshHooks();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void SpillTop(int index) {
            if (_frames == null) {
                _frames = new HookFrame[4];
            } else if (index == _frames.Length) {
                Array.Resize(ref _frames, _frames.Length * 2);
            }
            ref var frame = ref _frames[index];
            frame.Entity = _topEntity;
            frame.Removing = _topRemoving;
            frame.Done = _topDone;
            frame.Next = _topNext;
            // The slot's Listeners is null (RestoreTop clears it).
            var listeners = _topListeners;
            if (listeners != null) {
                frame.Listeners = listeners;
                _topListeners = null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RestoreTop(int index) {
            ref var frame = ref _frames[index];
            _topEntity = frame.Entity;
            _topRemoving = frame.Removing;
            _topDone = frame.Done;
            _topNext = frame.Next;
            var listeners = frame.Listeners;
            if (listeners != null) {
                frame.Listeners = null;
            }
            if (!ReferenceEquals(_topListeners, listeners)) {
                _topListeners = listeners;
            }
        }

        internal override void AddDefault(int entityIndex) {
            Add(entityIndex, default);
        }

        /// <summary>
        /// Remove component. O(1) via swap-remove. No-op if the entity does not have it.
        /// Last dense element moves to the removed slot, keeping the array dense.
        /// A typed listener may remove the same component again from OnRemoved (for example
        /// by destroying its entity), also while removing another component of this type
        /// (linked entities that remove each other): the component is removed once and every
        /// listener still gets exactly one OnRemoved for it. A component added to the entity
        /// again from OnRemoved, or to a new entity that took the slot, is a new component:
        /// this Remove does not touch it.
        /// </summary>
        public override void Remove(int entityIndex) {
            // Has, with the dense index it reads kept for the swap-remove.
            var sparse = _sparse;
            if (entityIndex >= sparse.Length) {
                return;
            }
            int denseIdx = sparse[entityIndex];
            if (denseIdx == -1) {
                return;
            }

            // Without hooks no frames run (they keep _removeHooks set), so no nested call can be
            // waiting for this component and the plain swap-remove needs no bookkeeping.
            if (_removeHooks) {
                RemoveHooked(entityIndex);
                return;
            }

            // The same AutoReset and swap-remove as RemoveFromDense, written out: the JIT may not
            // inline a helper here once Remove itself is inlined into a caller. The arrays are read
            // once into locals (after AutoReset, the only call before the swap-remove).
            int lastDenseIdx = _count - 1;

            var autoReset = _autoReset;
            if (autoReset != null) {
                autoReset.AutoReset(ref _denseData[denseIdx]);
                sparse = _sparse;
            }

            var data = _denseData;
            if (denseIdx != lastDenseIdx) {
                var entities = _denseEntities;
                int lastEntity = entities[lastDenseIdx];

                entities[denseIdx] = lastEntity;
                data[denseIdx] = data[lastDenseIdx];
                sparse[lastEntity] = denseIdx;
            }

            // See RemoveFromDense: the freed tail slot gets plain default, not AutoReset.
            data[lastDenseIdx] = default;
            sparse[entityIndex] = -1;
            _count = lastDenseIdx;

            _world.OnComponentRemoved(entityIndex, _typeIndex);
#if KENSEI_DEBUG
            if (EcsProfiler.IsEnabled) {
                EcsProfiler.OnComponentRemoved(_world, _world.Tick, entityIndex, TypeName);
            }
#endif
        }

        // OneFrame cleanup (OneFrameCleanup<T>, DelHere): Remove of every component, from the last dense
        // slot down to the first, over the entity array and the count taken at the start.
        // When no callback can run during the removals (no hooks on this pool, no world listener, no
        // filter of this type with listeners), nothing else changes the pool, so each component to
        // remove is the last one: it is removed in place, without the lookup, the hook check and the
        // swap of Remove. Otherwise each component goes through Remove, which skips one a callback
        // has removed already.
        // AutoReset is the one user code the in-place path runs. It runs as in Remove: the indices are
        // read before it (the component's dense slot is the last one, as Remove would find), the
        // arrays after it. A reset that changes the world (an AutoReset should only reset the value)
        // is caught after its removal: when the pool's count or entity array moved, or a listener
        // was subscribed, the rest goes through Remove as the plain loop would.
        // A removal that throws does not stop the cleanup, on either path: the components below it
        // are still removed (through Remove), then the first exception leaves. What threw decides
        // what is left of that one removal, as for a Remove: an AutoReset throws before anything was
        // changed, so its component stays; an exception from the world's side of the removal (under
        // KENSEI_DEBUG the report of a removal that breaks a running loop over a filter) comes after
        // the component left the pool.
        internal void RemoveAll() {
            int count = _count;
            if (count == 0) {
                return;
            }
            var entities = _denseEntities;
            if (_removeHooks || !_world.RemovesQuietly(_typeIndex)) {
                RemoveEach(entities, count - 1);
                return;
            }

            var autoReset = _autoReset;
            if (autoReset == null) {
#if KENSEI_DEBUG
                try {
                    RemoveAllInPlace(entities, count);
                } catch {
                    // Only the world's side of a removal can throw here, after the count moved: the
                    // component of slot _count is out of the pool, the ones below it are still there.
                    RemoveEachAfterFailure(entities, _count - 1);
                    throw;
                }
#else
                // No user code runs in this loop, so it has no handler.
                RemoveAllInPlace(entities, count);
#endif
                return;
            }

            // The dense slot whose removal is running: the handler cannot tell it from the pool's
            // count, which an AutoReset that throws has not moved and the world's side has.
            int slot = count;
            int rest;
            try {
                rest = RemoveAllResetting(entities, count, autoReset, ref slot);
            } catch {
                RemoveEachAfterFailure(entities, slot - 1);
                throw;
            }
            if (rest >= 0) {
                RemoveEach(entities, rest);
            }
        }

        // The in-place loop of RemoveAll (see above) for a type without AutoReset.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemoveAllInPlace(int[] entities, int count) {
            var world = _world;
            int typeIndex = _typeIndex;
            var sparse = _sparse;
            var data = _denseData;
            for (int i = count - 1; i >= 0; i--) {
                int entityIndex = entities[i];
                data[i] = default;
                sparse[entityIndex] = -1;
                _count = i;
                world.OnComponentRemoved(entityIndex, typeIndex);
#if KENSEI_DEBUG
                if (EcsProfiler.IsEnabled) {
                    EcsProfiler.OnComponentRemoved(world, world.Tick, entityIndex, TypeName);
                }
#endif
            }
        }

        // The in-place loop of RemoveAll for a type with AutoReset. Returns the dense slot from which the
        // rest has to go through Remove (an AutoReset changed the world), or -1. `slot` is the dense slot
        // whose removal is running, for the caller's handler; the handler is there and not here so that
        // nothing else of the loop is kept for it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int RemoveAllResetting(int[] entities, int count, IAutoReset<T> autoReset, ref int slot) {
            var world = _world;
            int typeIndex = _typeIndex;
            var sparse = _sparse;
            var data = _denseData;
            for (int i = count - 1; i >= 0; i--) {
                int entityIndex = entities[i];
                slot = i;
                autoReset.AutoReset(ref data[i]);
                sparse = _sparse;
                data = _denseData;
                data[i] = default;
                sparse[entityIndex] = -1;
                _count = i;
                world.OnComponentRemoved(entityIndex, typeIndex);
#if KENSEI_DEBUG
                if (EcsProfiler.IsEnabled) {
                    EcsProfiler.OnComponentRemoved(world, world.Tick, entityIndex, TypeName);
                }
#endif
                if (_count != i || _denseEntities != entities || _removeHooks || !world.RemovesQuietly(typeIndex)) {
                    return i - 1;
                }
            }
            return -1;
        }

        // The plain loop of RemoveAll from dense slot `from` down, over the entity array it started with.
        // A Remove that throws (a listener, AutoReset) leaves its component, as any Remove does, and
        // does not stop the loop: the components below it are still removed, then the first exception
        // leaves, as in the OneFrame cleanup of a SystemsRunner.Run.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RemoveEach(int[] entities, int from) {
            for (int i = from; i >= 0; i--) {
                try {
                    Remove(entities[i]);
                } catch {
                    RemoveEachAfterFailure(entities, i - 1);
                    throw;
                }
            }
        }

        // The rest of a RemoveAll after a Remove threw: the exception on its way out is the one
        // reported, so the ones thrown here are dropped.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RemoveEachAfterFailure(int[] entities, int from) {
            for (int i = from; i >= 0; i--) {
                try {
                    Remove(entities[i]);
                } catch {
                    // The first exception is the one RemoveAll reports.
                }
            }
        }

        // Swap-remove of the hooked paths, after AutoReset (TakeOut): the last component moves into the
        // freed dense slot. Remove has its own copy for the plain path.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemoveFromDense(int entityIndex) {
            int denseIdx = _sparse[entityIndex];
            int lastDenseIdx = _count - 1;

            if (denseIdx != lastDenseIdx) {
                int lastEntity = _denseEntities[lastDenseIdx];

                _denseEntities[denseIdx] = lastEntity;
                _denseData[denseIdx] = _denseData[lastDenseIdx];
                _sparse[lastEntity] = denseIdx;
            }

            // The freed tail slot is a bitwise duplicate of the moved live component
            // (or the already-reset removed one) — AutoReset here would corrupt
            // reference fields shared with the live copy, so plain default is used.
            _denseData[lastDenseIdx] = default;

            _sparse[entityIndex] = -1;
            _count = lastDenseIdx;
        }

        // Replace an existing component; the write is marked changed. The old value is
        // not reset: CommandBuffer.Set often stores a modified copy of it that still
        // shares its references (an EventBuffer list), and a reset would clear them.
        // A pooled list is the exception (_listOwner): a copy holding the entity's own list
        // keeps it, a value with a new list of its own returns the old one to the pool, and a
        // stale copy (its list back in the pool or on another entity) leaves the component as it is.
        internal void Overwrite(int entityIndex, T value) {
            ref T slot = ref Modify(entityIndex);
            var listOwner = _listOwner;
            if (listOwner != null) {
                listOwner.Replace(ref slot, ref value, PoolId, entityIndex);
            }
            slot = value;
        }

        // CopyEntity (World.CopyEachComponent), which has checked that the copy (dstEntityIndex) is alive.
        internal override void CopyTo(int srcEntityIndex, int dstEntityIndex) {
            if (!Has(srcEntityIndex)) {
                return;
            }

            var value = Get(srcEntityIndex);
            if (_autoCopy != null && !AutoCopyKeepsCopy(ref value, dstEntityIndex)) {
                return;
            }

            if (Has(dstEntityIndex)) {
                // AutoCopy gave value its own references, so the old ones can be
                // returned; without it the old value may share them with the source.
                ref T slot = ref Modify(dstEntityIndex);
                if (_autoCopy != null && _autoReset != null) {
                    _autoReset.AutoReset(ref slot);
                }
                slot = value;
                var listOwner = _listOwner;
                if (listOwner != null) {
                    listOwner.Adopt(ref slot, PoolId, dstEntityIndex);
                }
            } else {
                Add(dstEntityIndex, value);
            }
        }

        // AutoCopy is user code: if it destroyed the copy, cleared the world or restored a snapshot (which
        // may give the copy's handle to a restored entity), the value goes nowhere: not to a freed slot,
        // nor to an entity that now has the handle. False then. (If it destroyed the source, the value read
        // before is stored, and the copy stops after it, as after a listener: World.CopyEachComponent.)
        private bool AutoCopyKeepsCopy(ref T value, int dstEntityIndex) {
            var world = _world;
            int releases = world.Releases;
            int clears = world.Clears;
            var copy = world.GetEntity(dstEntityIndex);
            _autoCopy.AutoCopy(ref value);
            return world.Releases == releases || world.CopyTargetHolds(copy, clears);
        }

        // Unmanaged components are written as raw bytes; anything else needs a
        // registered IComponentFormatter<T>.
        private static readonly bool IsBlittable = !RuntimeHelpers.IsReferenceOrContainsReferences<T>();

        internal override int SavedCount() {
            int saved = 0;
            var entities = _denseEntities;
            for (int i = 0; i < _count; i++) {
                if (_world.HoldsComponent(entities[i], _typeIndex)) {
                    saved++;
                }
            }
            return saved;
        }

        internal override void WriteComponents(System.IO.BinaryWriter writer, object formatter, bool all, byte[] block) {
            var typed = formatter as IComponentFormatter<T>;
            if (typed == null && !IsBlittable) {
                ThrowNoFormatter();
            }

            var entities = _denseEntities;
            var data = _denseData;
            int record = sizeof(int) + ByteSize;
            if (typed != null || record > block.Length) {
                for (int i = 0; i < _count; i++) {
                    if (!all && !_world.HoldsComponent(entities[i], _typeIndex)) {
                        continue;
                    }
                    writer.Write(entities[i]);
                    if (typed != null) {
                        typed.Write(writer, ref data[i]);
                    } else {
                        writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                            System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref data[i], 1)));
                    }
                }
                return;
            }

            // Raw bytes: the same stream (entity index, little-endian as BinaryWriter writes it, then
            // the component), collected in the block and written when it is full.
            int used = 0;
            for (int i = 0; i < _count; i++) {
                if (!all && !_world.HoldsComponent(entities[i], _typeIndex)) {
                    continue;
                }
                if (used + record > block.Length) {
                    writer.Write(block, 0, used);
                    used = 0;
                }
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(block, used, sizeof(int)), entities[i]);
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                    System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref data[i], 1))
                    .CopyTo(new Span<byte>(block, used + sizeof(int), ByteSize));
                used += record;
            }
            if (used != 0) {
                writer.Write(block, 0, used);
            }
        }

        // Size of T as raw bytes (what MemoryMarshal.AsBytes gives), 0 when it holds references.
        private static readonly int ByteSize = MeasureByteSize();

        private static int MeasureByteSize() {
            if (!IsBlittable) {
                return 0;
            }
            T probe = default;
            return System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref probe, 1)).Length;
        }

        internal override void ReadComponents(System.IO.BinaryReader reader, int count, object formatter, int[] restored,
            int releases, byte[] block) {
            var typed = formatter as IComponentFormatter<T>;
            if (typed == null && !IsBlittable) {
                ThrowNoFormatter();
            }

            int size = ByteSize;
            int record = sizeof(int) + size;
            if (typed != null || record > block.Length) {
                for (int i = 0; i < count; i++) {
                    int entityIndex = reader.ReadInt32();
                    T value;
                    if (typed != null) {
                        typed.Read(reader, out value);
                    } else {
                        value = default;
                        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                            System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref value, 1));
                        int read = 0;
                        while (read < bytes.Length) {
                            int n = reader.Read(bytes.Slice(read));
                            if (n <= 0) {
                                ThrowEndedInside();
                            }
                            read += n;
                        }
                    }
                    Restore(entityIndex, value, restored, releases);
                }
                return;
            }

            // Raw bytes: as many whole components as the block takes are read at once and then
            // restored one by one, as they are when read one by one.
            int perBlock = block.Length / record;
            int remaining = count;
            while (remaining > 0) {
                int batch = remaining < perBlock ? remaining : perBlock;
                int want = batch * record;
                int got = 0;
                while (got < want) {
                    int n = reader.Read(block, got, want - got);
                    if (n <= 0) {
                        break;
                    }
                    got += n;
                }
                int whole = got / record;
                for (int r = 0; r < whole; r++) {
                    int at = r * record;
                    int entityIndex = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
                        new ReadOnlySpan<byte>(block, at, sizeof(int)));
                    T value = System.Runtime.InteropServices.MemoryMarshal.Read<T>(
                        new ReadOnlySpan<byte>(block, at + sizeof(int), size));
                    Restore(entityIndex, value, restored, releases);
                }
                if (got < want) {
                    // The stream ended in this block. The components before the end were restored;
                    // the end is reported as it is when the next one is read alone: inside its entity
                    // index by the reader (it has nothing left to read), inside its value here.
                    if (got - whole * record < sizeof(int)) {
                        reader.ReadInt32();
                    }
                    ThrowEndedInside();
                }
                remaining -= batch;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowEndedInside() {
            throw new System.IO.EndOfStreamException($"Snapshot ended inside a {typeof(T).Name} component");
        }

        // One component of a snapshot: generation is the generation of the entity the snapshot
        // restored into the slot, 0 when it restored none there (a malformed stream; the component is
        // added as before).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Restore(int entityIndex, T value, int[] restored, int releases) {
            int generation = (uint)entityIndex < (uint)restored.Length ? restored[entityIndex] : 0;
            if (generation != 0) {
                // Pool and filter listeners run during Load. One of a component restored before may
                // have destroyed the entity, and put an entity of its own into the slot: the rest of
                // the restored entity's components are dropped then, as CreateEntity and CopyEntity
                // drop them, instead of landing on the freed slot or on that other entity. No entity
                // was destroyed while the world has released no slot since the entities were restored
                // (World.Releases), so the entity is looked at only after it did.
                if (_world.Releases != releases && !_world.IsAlive(new Entity(entityIndex, generation))) {
                    return;
                }
                // Or it has added this component already (a listener that derives one component from
                // another, in a world wired like the saved one): the stored value is the one to restore.
                // The entity's mask tells, not the pool: a component an interrupted DestroyEntity left
                // in the pool belongs to no entity (Load refuses such a world, and Add throws for it).
                // The pool is asked first all the same: a component that is not in it is not in the
                // mask either, and Add reads the same sparse entry next.
                if (Has(entityIndex) && _world.HasComponentBit(entityIndex, _typeIndex)) {
                    RestoreOver(entityIndex, value);
                    return;
                }
            }
            Add(entityIndex, value);
        }

        // Replace a component a listener added during Load with the value from the snapshot, which
        // shares nothing with it: the old value is reset as a Remove would reset it (a pooled list
        // goes back through its owner). The write is marked changed; no listener is told.
        private void RestoreOver(int entityIndex, T value) {
            ref T slot = ref Modify(entityIndex);
            var listOwner = _listOwner;
            if (listOwner != null) {
                listOwner.Replace(ref slot, ref value, PoolId, entityIndex);
            } else if (_autoReset != null) {
                _autoReset.AutoReset(ref slot);
            }
            slot = value;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNoFormatter() {
            throw new InvalidOperationException(
                $"{typeof(T).Name} contains references and cannot be serialized bit-for-bit — register an IComponentFormatter<{typeof(T).Name}> on the WorldSerializer");
        }

        // Does not notify World — only World.Clear calls this, and it resets
        // masks, counts and filters itself.
        // An AutoReset that throws does not stop the clear: every component is reset and dropped, then
        // the first exception leaves (World.Clear finishes the other pools before it rethrows).
        internal override void Clear() {
            var entities = _denseEntities;
            for (int i = 0; i < _count; i++) {
                _sparse[entities[i]] = -1;
            }
            Exception failed = null;
            if (_autoReset != null) {
                failed = ResetEach();
            }
            Array.Clear(_denseData, 0, _count);
            _count = 0;
            // World.Clear from a listener: the Add or Remove that called it must not go on.
            if (_frameCount != 0) {
                _topDone = true;
                for (int i = 0; i < _frameCount - 1; i++) {
                    _frames[i].Done = true;
                }
            }
            if (failed != null) {
                ExceptionDispatchInfo.Capture(failed).Throw();
            }
        }

        // AutoReset of every component, for Clear: the first exception, or null.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private Exception ResetEach() {
            Exception first = null;
            for (int i = 0; i < _count; i++) {
                try {
                    _autoReset.AutoReset(ref _denseData[i]);
                } catch (Exception e) {
                    first ??= e;
                }
            }
            return first;
        }

#if KENSEI_DEBUG
        /// <inheritdoc/>
        public override object GetRaw(int entityIndex) {
            return Get(entityIndex);
        }

        /// <inheritdoc/>
        public override void SetRaw(int entityIndex, object value) {
            int denseIdx = _sparse[entityIndex];
            var typed = (T)value;
            var listOwner = _listOwner;
            if (listOwner != null) {
                listOwner.Replace(ref _denseData[denseIdx], ref typed, PoolId, entityIndex);
            }
            _denseData[denseIdx] = typed;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowMissing(int entityIndex) {
            throw new InvalidOperationException(
                $"Get<{typeof(T).Name}> on entity {entityIndex} without this component");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowDeadSlot(int entityIndex) {
            throw new InvalidOperationException(
                $"Add<{typeof(T).Name}> on entity slot {entityIndex} that is not alive — an int index from a filter is only valid until the end of the current iteration; store Entity handles instead");
        }
#endif

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowAlreadyHas(int entityIndex) {
            throw new InvalidOperationException(
                $"Entity {entityIndex} already has component {typeof(T).Name}");
        }

        internal override void SwapDense(int denseA, int denseB) {
            if (denseA == denseB) {
                return;
            }

            int entityA = _denseEntities[denseA];
            int entityB = _denseEntities[denseB];
            _denseEntities[denseA] = entityB;
            _denseEntities[denseB] = entityA;

            var data = _denseData;
            var tmp = data[denseA];
            data[denseA] = data[denseB];
            data[denseB] = tmp;

            var versions = _changedVersions;
            if (versions != null) {
                int v = versions[denseA];
                versions[denseA] = versions[denseB];
                versions[denseB] = v;
            }

            _sparse[entityA] = denseB;
            _sparse[entityB] = denseA;
        }

#if KENSEI_DEBUG
        // A growth past what a reserve stated is counted; one that nothing reserved is only logged while
        // the profiler records. Both build the type name, so it is built only then.
        private void ReportGrowth(string array, int watched, int oldSize, int newSize) {
            if (watched != 0) {
                _world.OnStorageGrown(TypeName, array, oldSize, newSize, watched);
            } else if (_world.LogsUnreservedGrowth) {
                _world.OnUnreservedGrowth(TypeName, array, oldSize, newSize);
            }
        }
#endif

        internal override void ReserveDense(int count) {
            if (count > _denseData.Length) {
                // Exact size: Reserve states the need, doubling would overshoot it.
                ResizeDense(count);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void GrowDense(int needed) {
            ResizeDense(Math.Max(_denseData.Length * 2, needed));
        }

        // Every array is allocated before any is replaced: running out of memory leaves the
        // parallel dense arrays at their old, equal sizes instead of some grown and some not.
        private void ResizeDense(int newSize) {
            var entities = new int[newSize];
            var data = new T[newSize];
            var versions = _changedVersions != null ? new int[newSize] : null;
            Array.Copy(_denseEntities, entities, _denseEntities.Length);
            Array.Copy(_denseData, data, _denseData.Length);
            if (versions != null) {
                Array.Copy(_changedVersions, versions, _changedVersions.Length);
                _changedVersions = versions;
            }
            _denseEntities = entities;
            _denseData = data;
        }
    }
}
