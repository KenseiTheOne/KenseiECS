using System;
using System.Runtime.CompilerServices;

namespace KenseiECS {
    /// <summary>
    /// Handle to an entity that a CommandBuffer will create on Playback.
    /// Usable as a target for further commands in the same buffer.
    /// </summary>
    /// <remarks>
    /// Valid only in the buffer that returned it, until that buffer is played back or cleared: after
    /// Playback the same id names the first entity the next recording creates. Under KENSEI_DEBUG a
    /// PendingEntity of another buffer, of an earlier recording or a default one throws when it is
    /// recorded: that command is not recorded, and the commands recorded before it stay in the buffer.
    /// In release it is not checked.
    /// An unmanaged struct in every build (it holds no reference), so it can be kept in a
    /// <c>stackalloc</c> span or a native container; its size differs between the builds.
    /// </remarks>
    public readonly struct PendingEntity {
        internal readonly int Id;
#if KENSEI_DEBUG
        // The buffer (CommandBuffer._debugId, 0 for a default PendingEntity) and the recording
        // (CommandBuffer._recording) that handed the id out. Numbers, not a reference to the buffer:
        // the struct has to stay unmanaged, as it is in release.
        internal readonly int Buffer;
        internal readonly int Recording;

        internal PendingEntity(int id, int buffer, int recording) {
            Id = id;
            Buffer = buffer;
            Recording = recording;
        }
#else
        internal PendingEntity(int id) {
            Id = id;
        }
#endif
    }

    /// <summary>
    /// Records structural changes and applies them later with Playback(world), in order.
    /// Use it to defer changes from inside a filter iteration or a nested loop,
    /// where destroying or modifying a not-yet-visited entity is unsafe.
    ///
    /// Commands targeting an Entity that is dead at Playback time are skipped.
    /// Payloads are stored per component type without boxing; after the first
    /// frame the buffer allocates nothing.
    ///
    /// Usage:
    /// <code>
    ///   foreach (int e in filter) {
    ///       if (hp.Get(e).Value &lt;= 0) {
    ///           buffer.DestroyEntity(world.GetEntity(e));
    ///       }
    ///   }
    ///   buffer.Playback(world);
    /// </code>
    /// </summary>
    public sealed class CommandBuffer {
        private enum Op : byte {
            Create,
            Add,
            Set,
            Remove,
            Destroy
        }

        private struct Command {
            public Op Op;
            public int PendingId;     // -1 when Entity is the target
            public Entity Entity;
            public int TypeIndex;
            public int PayloadIndex;
        }

        private Command[] _commands = new Command[64];
        private int _count;
        private PayloadStore[] _stores = new PayloadStore[64];
        // The stores created so far, in creation order: Clear walks these instead of every slot of
        // _stores, which is indexed by type index and mostly empty.
        private PayloadStore[] _storeList = new PayloadStore[8];
        private int _storeCount;
        private int _pendingCount;
        private Entity[] _resolved = new Entity[16];
#if KENSEI_DEBUG
        // Raised by every Clear (Playback ends with one): the ids of a PendingEntity start over.
        private int _recording;
        // Names this buffer in the PendingEntity handles it returns; never 0 (a default handle's).
        private readonly int _debugId = NextDebugId();
        private static int _lastDebugId;

        private static int NextDebugId() {
            int id;
            do {
                id = System.Threading.Interlocked.Increment(ref _lastDebugId);
            } while (id == 0);
            return id;
        }
#endif

        /// <summary> Number of recorded commands. </summary>
        public int Count => _count;

        /// <summary> Record CreateEntity with one initial component. Returns a handle for further commands. </summary>
        public PendingEntity CreateEntity<T>(T component) where T : struct, IComponent {
            int id = _pendingCount++;
            Push(Op.Create, id, default, ComponentType<T>.Index, Store<T>().Push(component));
#if KENSEI_DEBUG
            return new PendingEntity(id, _debugId, _recording);
#else
            return new PendingEntity(id);
#endif
        }

        /// <summary> Record Add. At Playback throws if the entity already has the component, like World.Add. </summary>
        public void Add<T>(Entity entity, T component) where T : struct, IComponent {
            Push(Op.Add, -1, entity, ComponentType<T>.Index, Store<T>().Push(component));
        }

        /// <summary> Record Add on an entity created earlier in this buffer. At Playback throws if it already has the component. </summary>
        /// <exception cref="InvalidOperationException">Under KENSEI_DEBUG, when <paramref name="entity"/> was returned by another buffer, is from before this buffer's last Playback or Clear, or is a default PendingEntity.</exception>
        public void Add<T>(PendingEntity entity, T component) where T : struct, IComponent {
            CheckPending(entity);
            Push(Op.Add, entity.Id, default, ComponentType<T>.Index, Store<T>().Push(component));
        }

        /// <summary>
        /// Record Add-or-overwrite. An overwrite is a plain write that change tracking sees
        /// as a modification; AutoReset is not run on the old value, so a modified copy of
        /// the component that shares its references (a list) can be written back.
        /// Typed listeners see an Add only when the component was missing.
        /// </summary>
        /// <remarks>
        /// Do not use it to add events to an <see cref="EventBuffer{T}"/>: a copy taken with <c>Get</c>
        /// shares the entity's list, so <c>Add</c> on it changes the buffer at once, and if the buffer is
        /// removed before Playback (OneFrame cleanup, possibly of a nested runner, DelHere, Remove,
        /// DestroyEntity) the copy is stale and its events are gone. Set then stores an empty buffer, or
        /// keeps the entity's current one, instead of a list that went back to the pool. Call
        /// <c>world.AddEvent</c> directly, or record the event values and add them after Playback.
        /// </remarks>
        public void Set<T>(Entity entity, T component) where T : struct, IComponent {
            Push(Op.Set, -1, entity, ComponentType<T>.Index, Store<T>().Push(component));
        }

        /// <summary> Record Add-or-overwrite on an entity created earlier in this buffer. Overwrites behave as in <see cref="Set{T}(Entity, T)"/>. </summary>
        /// <exception cref="InvalidOperationException">Under KENSEI_DEBUG, when <paramref name="entity"/> was returned by another buffer, is from before this buffer's last Playback or Clear, or is a default PendingEntity.</exception>
        public void Set<T>(PendingEntity entity, T component) where T : struct, IComponent {
            CheckPending(entity);
            Push(Op.Set, entity.Id, default, ComponentType<T>.Index, Store<T>().Push(component));
        }

        /// <summary> Record Remove. No-op at Playback if the component is absent. </summary>
        public void Remove<T>(Entity entity) where T : struct, IComponent {
            Push(Op.Remove, -1, entity, ComponentType<T>.Index, -1);
        }

        /// <summary> Record Remove on an entity created earlier in this buffer. No-op at Playback if the component is absent. </summary>
        /// <exception cref="InvalidOperationException">Under KENSEI_DEBUG, when <paramref name="entity"/> was returned by another buffer, is from before this buffer's last Playback or Clear, or is a default PendingEntity.</exception>
        public void Remove<T>(PendingEntity entity) where T : struct, IComponent {
            CheckPending(entity);
            Push(Op.Remove, entity.Id, default, ComponentType<T>.Index, -1);
        }

        /// <summary> Record DestroyEntity. No-op at Playback if the entity is already dead. </summary>
        public void DestroyEntity(Entity entity) {
            Push(Op.Destroy, -1, entity, -1, -1);
        }

        /// <summary> Record DestroyEntity on an entity created earlier in this buffer. No-op at Playback if it is already dead. </summary>
        /// <exception cref="InvalidOperationException">Under KENSEI_DEBUG, when <paramref name="entity"/> was returned by another buffer, is from before this buffer's last Playback or Clear, or is a default PendingEntity.</exception>
        public void DestroyEntity(PendingEntity entity) {
            CheckPending(entity);
            Push(Op.Destroy, entity.Id, default, -1, -1);
        }

        /// <summary>
        /// Apply all recorded commands to the world in order, then clear the buffer.
        /// If a command throws, the remaining commands are discarded.
        /// Commands that a listener records into this buffer while it is played back are applied by
        /// the same Playback, after the ones recorded before.
        /// </summary>
        public void Playback(World world) {
            if (_resolved.Length < _pendingCount) {
                _resolved = new Entity[Math.Max(_pendingCount, _resolved.Length * 2)];
            }

            try {
                for (int i = 0; i < _count; i++) {
                    ref var cmd = ref _commands[i];

                    Entity target;
                    if (cmd.Op == Op.Create) {
                        // Read before the command runs: a listener of the new component may record
                        // commands, and a growing _commands leaves cmd in the old array.
                        int pendingId = cmd.PendingId;
                        target = _stores[cmd.TypeIndex].Create(world, cmd.PayloadIndex);
                        // _resolved was sized for the entities recorded before Playback; a listener
                        // may have recorded more since.
                        if (pendingId >= _resolved.Length) {
                            GrowResolved(pendingId + 1);
                        }
                        _resolved[pendingId] = target;
                        continue;
                    }

                    target = cmd.PendingId >= 0 ? _resolved[cmd.PendingId] : cmd.Entity;
                    if (!world.IsAlive(target)) {
                        continue;
                    }

                    switch (cmd.Op) {
                        case Op.Add:
                            _stores[cmd.TypeIndex].Apply(world, target, cmd.PayloadIndex, false);
                            break;
                        case Op.Set:
                            _stores[cmd.TypeIndex].Apply(world, target, cmd.PayloadIndex, true);
                            break;
                        case Op.Remove:
                            world.GetPool(cmd.TypeIndex)?.Remove(target.Index);
                            break;
                        case Op.Destroy:
                            world.DestroyEntity(target);
                            break;
                    }
                }
            } finally {
                Clear();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void GrowResolved(int needed) {
            Array.Resize(ref _resolved, Math.Max(needed, _resolved.Length * 2));
        }

        /// <summary> Discard all recorded commands. The PendingEntity handles returned so far are no longer valid. </summary>
        public void Clear() {
            _count = 0;
            _pendingCount = 0;
#if KENSEI_DEBUG
            _recording++;
#endif
            var stores = _storeList;
            for (int i = 0; i < _storeCount; i++) {
                stores[i].Clear();
            }
        }

        // A PendingEntity names an entity of this buffer's current recording by its position: one of
        // another buffer or of an earlier recording would silently name a different entity.
        [System.Diagnostics.Conditional("KENSEI_DEBUG")]
        private void CheckPending(PendingEntity entity) {
#if KENSEI_DEBUG
            if (entity.Buffer == _debugId && entity.Recording == _recording) {
                return;
            }
            ThrowBadPending(entity);
#endif
        }

#if KENSEI_DEBUG
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowBadPending(PendingEntity entity) {
            if (entity.Buffer == 0) {
                throw new InvalidOperationException(
                    "CommandBuffer: a default PendingEntity names no entity; use the one CreateEntity returned");
            }
            if (entity.Buffer != _debugId) {
                throw new InvalidOperationException(
                    $"CommandBuffer: PendingEntity {entity.Id} was returned by another CommandBuffer; a PendingEntity is valid only in the buffer that created it");
            }
            // An earlier recording of this buffer. What the id stands for now depends on what was
            // recorded since, and the message says which: nothing here claims more than is true.
            string now = entity.Id < _pendingCount
                ? "its id now names another entity, one recorded since"
                : "no entity recorded since has its id, and a release build, which does not check, would apply the command to " +
                  "the entity an earlier Playback last created under that id, if any";
            throw new InvalidOperationException(
                $"CommandBuffer: PendingEntity {entity.Id} is from before the buffer's last Playback or Clear, and a PendingEntity is valid only until then: {now}. " +
                "Record the commands of a pending entity before the Playback that creates it; afterwards use the Entity it created");
        }
#endif

        private void Push(Op op, int pendingId, Entity entity, int typeIndex, int payloadIndex) {
            if (_count == _commands.Length) {
                Array.Resize(ref _commands, _commands.Length * 2);
            }
            ref var cmd = ref _commands[_count++];
            cmd.Op = op;
            cmd.PendingId = pendingId;
            cmd.Entity = entity;
            cmd.TypeIndex = typeIndex;
            cmd.PayloadIndex = payloadIndex;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PayloadStore<T> Store<T>() where T : struct, IComponent {
            int typeIdx = ComponentType<T>.Index;
            var stores = _stores;
            if ((uint)typeIdx < (uint)stores.Length && stores[typeIdx] is PayloadStore<T> store) {
                return store;
            }
            return CreateStore<T>(typeIdx);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private PayloadStore<T> CreateStore<T>(int typeIdx) where T : struct, IComponent {
            if (typeIdx >= _stores.Length) {
                Array.Resize(ref _stores, Math.Max(_stores.Length * 2, typeIdx + 1));
            }
            if (_storeCount == _storeList.Length) {
                Array.Resize(ref _storeList, _storeList.Length * 2);
            }
            var store = new PayloadStore<T>();
            _storeList[_storeCount] = store;
            _storeCount++;
            _stores[typeIdx] = store;
            return store;
        }

        private abstract class PayloadStore {
            public abstract Entity Create(World world, int payloadIndex);
            public abstract void Apply(World world, Entity entity, int payloadIndex, bool overwrite);
            public abstract void Clear();
        }

        private sealed class PayloadStore<T> : PayloadStore where T : struct, IComponent {
            private T[] _items = new T[16];
            private int _count;

            public int Push(T value) {
                if (_count == _items.Length) {
                    Array.Resize(ref _items, _items.Length * 2);
                }
                _items[_count] = value;
                return _count++;
            }

            public override Entity Create(World world, int payloadIndex) {
                return world.CreateEntity(_items[payloadIndex]);
            }

            public override void Apply(World world, Entity entity, int payloadIndex, bool overwrite) {
                var pool = world.Pool<T>();
                int idx = entity.Index;
                if (overwrite && pool.Has(idx)) {
                    pool.Overwrite(idx, _items[payloadIndex]);
                } else {
                    pool.Add(idx, _items[payloadIndex]);
                }
            }

            public override void Clear() {
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) {
                    Array.Clear(_items, 0, _count);
                }
                _count = 0;
            }
        }
    }
}
