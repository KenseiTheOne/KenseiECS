using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace KenseiECS {
    /// <summary>
    /// Saves a world to a stream and restores it into an empty world.
    ///
    /// Entities keep their index and generation, so Entity values stored inside
    /// components stay valid after a round trip. The slots that hold no entity are
    /// saved too, with their generations and in the order the saved world would
    /// reuse them, so a handle that was dead when the world was saved stays dead,
    /// and the entities created after Load get the slots and handles they would
    /// have got in the saved world. Loaded into a world with a past of its own (a
    /// rollback: Clear, then Load), a free slot keeps the later of the two
    /// generations, so a handle of an entity that died after the snapshot was taken
    /// stays dead too. Component types are identified
    /// by assembly-qualified name, not by their runtime index, so the file does
    /// not depend on first-touch order.
    ///
    /// Unmanaged components are written bit-for-bit. Components with reference
    /// fields need a registered IComponentFormatter&lt;T&gt;. Register&lt;T&gt;() (with or
    /// without a formatter) also lets Load create the pool without reflection,
    /// which matters under IL2CPP when the type is not otherwise touched.
    ///
    /// Load fires no world events; filters and groups are populated normally.
    /// It refuses a world whose pools still hold components without an entity
    /// (left by a DestroyEntity that a listener or AutoReset interrupted): call
    /// world.Clear() first.
    /// Pool and filter listeners do run, as for any Add. If one destroys an entity
    /// that is being restored, the components of that entity not restored yet are
    /// skipped (they go neither to the freed slot nor to an entity the listener
    /// created in it). A component that a listener has already added to a restored
    /// entity when its stored value arrives is overwritten with that value, without
    /// a second OnAdded.
    ///
    /// Snapshots written by 2.4.0 and earlier (format version 1) still load; they
    /// hold no generations of free slots, so in a world restored from one a handle
    /// that was dead at Save can name the next entity created in its slot.
    ///
    /// Usage:
    /// <code>
    ///   var serializer = new WorldSerializer();
    ///   serializer.Register(new InventoryFormatter());
    ///   using (var file = File.Create(path)) { serializer.Save(world, file); }
    ///   world.Clear();
    ///   using (var file = File.OpenRead(path)) { serializer.Load(world, file); }
    /// </code>
    /// </summary>
    public sealed class WorldSerializer {
        private const uint Magic = 0x5343454B; // "KECS"
        // 2: the live entities are followed by the saved world's high-water mark, its free slots in
        // the order of its free-slot list (index and generation each), the slots it keeps off that list
        // until Clear, and the slots above the mark with a generation other than 1. 1 (up to 2.4.0) is
        // still read.
        private const int Version = 2;
        private const int VersionWithoutFreeSlots = 1;

        private interface IPoolAccessor {
            ComponentPoolBase GetPool(World world);
        }

        // Registered types reach the pool through a direct generic call; types
        // seen only in the stream fall back to reflection.
        private sealed class TypedAccessor<T> : IPoolAccessor where T : struct, IComponent {
            public ComponentPoolBase GetPool(World world) {
                return world.Pool<T>();
            }
        }

        private sealed class ReflectionAccessor : IPoolAccessor {
            private readonly MethodInfo _method;

            public ReflectionAccessor(Type type) {
                _method = PoolMethod.MakeGenericMethod(type);
            }

            public ComponentPoolBase GetPool(World world) {
                return (ComponentPoolBase)_method.Invoke(world, null);
            }
        }

        private readonly Dictionary<Type, object> _formatters = new();
        private readonly Dictionary<Type, IPoolAccessor> _poolAccessors = new();
        private readonly Dictionary<string, Type> _resolvedTypes = new();

        // Load: the generation of the entity restored into each slot, 0 for a slot without one. Kept
        // between calls so a repeated Load does not allocate it again.
        private int[] _restoredGenerations = Array.Empty<int>();

        // Load (version 2): the saved world's free-slot list, bottom to top, and the slots on it.
        private int[] _freeList = Array.Empty<int>();
        private bool[] _listedFree = Array.Empty<bool>();
        // Load (version 2): the slots the saved world kept off its free list (until Clear).
        private int[] _kept = Array.Empty<int>();

        private static readonly MethodInfo PoolMethod = typeof(World).GetMethod(nameof(World.Pool));

        /// <summary> Register a custom formatter for T. </summary>
        public void Register<T>(IComponentFormatter<T> formatter) where T : struct, IComponent {
            _formatters[typeof(T)] = formatter;
            _poolAccessors[typeof(T)] = new TypedAccessor<T>();
        }

        /// <summary> Register an unmanaged component type so Load creates its pool with a direct call instead of reflection. </summary>
        public void Register<T>() where T : struct, IComponent {
            _poolAccessors[typeof(T)] = new TypedAccessor<T>();
        }

        /// <summary>
        /// Write all alive entities and their components. The stream stays open. Called by a listener
        /// of a DestroyEntity, it saves the world without the entity being destroyed; components that
        /// an interrupted DestroyEntity left without an entity are not saved.
        /// </summary>
        public void Save(World world, Stream stream) {
            var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(world.Tick);

            // The saved entities: the live ones with components. Not EntityCount: an entity whose
            // DestroyEntity is running (Save called by one of its listeners) is still counted there, and an
            // entity inside the removal of its last component (Save called by a listener of that removal)
            // is alive without components until the auto-destroy that follows; neither is saved, and its
            // slot is free in the loaded world, on top, where its destroy puts it in the saved one.
            int slotCount = world._nextIndex;
            var alive = world._alive;
            var counts = world._componentCounts;
            var generations = world._generations;
            int aliveCount = 0;
            for (int i = 0; i < slotCount; i++) {
                if (alive[i] && counts[i] > 0) {
                    aliveCount++;
                }
            }
            writer.Write(aliveCount);
            for (int i = 0; i < slotCount; i++) {
                if (alive[i] && counts[i] > 0) {
                    writer.Write(i);
                    writer.Write(generations[i]);
                }
            }

            // The slots without an entity whose generation a new world would not have. Below the
            // high-water mark these are the free slots, in the order of the free-slot list (bottom to
            // top), so the world loaded from the snapshot creates its next entities in the same slots
            // and with the same handles; then the slots of the entities being destroyed (see above), on
            // top. Then the slots kept off the free list until Clear (an interrupted DestroyEntity left
            // orphans there): the loaded world keeps them off too. Above the mark, the slots that a Clear
            // left with a raised generation.
            int listedCount = world.FreeSlotCount;
            int keptCount = world.KeptSlotCount;
            var listed = new bool[slotCount];
            for (int i = 0; i < listedCount; i++) {
                listed[world.FreeSlotAt(i)] = true;
            }
            for (int i = 0; i < keptCount; i++) {
                listed[world.KeptSlotAt(i)] = true;
            }
            int dying = 0;
            int raised = 0;
            for (int i = 0; i < generations.Length; i++) {
                if (i < slotCount) {
                    if (!(alive[i] && counts[i] > 0) && !listed[i]) {
                        dying++;
                    }
                } else if (generations[i] != 1) {
                    raised++;
                }
            }

            writer.Write(slotCount);
            writer.Write(listedCount + dying);
            for (int i = 0; i < listedCount; i++) {
                int index = world.FreeSlotAt(i);
                writer.Write(index);
                writer.Write(generations[index]);
            }
            for (int i = 0; i < slotCount && dying > 0; i++) {
                if (!(alive[i] && counts[i] > 0) && !listed[i]) {
                    writer.Write(i);
                    writer.Write(generations[i]);
                }
            }
            writer.Write(keptCount);
            for (int i = 0; i < keptCount; i++) {
                int index = world.KeptSlotAt(i);
                writer.Write(index);
                writer.Write(generations[index]);
            }
            writer.Write(raised);
            for (int i = slotCount; i < generations.Length; i++) {
                if (generations[i] != 1) {
                    writer.Write(i);
                    writer.Write(generations[i]);
                }
            }

            // Only the components of the saved entities (SavedCount).
            int poolCount = 0;
            foreach (var pool in world.ActivePools) {
                if (pool.SavedCount() > 0) {
                    poolCount++;
                }
            }
            writer.Write(poolCount);

            foreach (var pool in world.ActivePools) {
                int saved = pool.SavedCount();
                if (saved == 0) {
                    continue;
                }
                writer.Write(pool.ComponentType.AssemblyQualifiedName);
                writer.Write(saved);
                _formatters.TryGetValue(pool.ComponentType, out var formatter);
                pool.WriteComponents(writer, formatter);
            }

            writer.Flush();
        }

        /// <summary> Restore a snapshot into an empty world. Throws if the world has entities or the stream is not a snapshot. </summary>
        public void Load(World world, Stream stream) {
            if (world.EntityCount != 0) {
                throw new InvalidOperationException(
                    $"WorldSerializer.Load requires an empty world, but it has {world.EntityCount} entities — call world.Clear() first");
            }
            // Without entities a component in a pool is an orphan of an interrupted DestroyEntity: its
            // slot is free, and the entity restored there would find the component in the pool but not
            // in its mask. The world refuses an Add on such a slot too.
            foreach (var pool in world.ActivePools) {
                if (pool.Count != 0) {
                    throw new InvalidOperationException(
                        $"WorldSerializer.Load requires an empty world, but Pool<{pool.ComponentType.Name}> still holds {pool.Count} components " +
                        "that a DestroyEntity interrupted by an exception left without an entity — call world.Clear() first");
                }
            }

            var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true);
            if (reader.ReadUInt32() != Magic) {
                throw new InvalidDataException("Stream is not a KenseiECS world snapshot");
            }
            int version = reader.ReadInt32();
            if (version != Version && version != VersionWithoutFreeSlots) {
                throw new InvalidDataException($"Unsupported snapshot version {version} (expected {Version} or {VersionWithoutFreeSlots})");
            }

            int tick = reader.ReadInt32();
            int aliveCount = reader.ReadInt32();

            // This world's own high-water mark: its slots below it are free (it has no entity), and
            // their generations are kept where they are later than the saved ones (RestoreFreeSlot).
            int ownSlots = world._nextIndex;

            world.SuppressEvents(true);
            try {
                Array.Clear(_restoredGenerations, 0, _restoredGenerations.Length);
                for (int i = 0; i < aliveCount; i++) {
                    int index = reader.ReadInt32();
                    int generation = reader.ReadInt32();
                    world.RestoreEntity(index, generation);
                    if (index >= _restoredGenerations.Length) {
                        Array.Resize(ref _restoredGenerations, Math.Max(_restoredGenerations.Length * 2, index + 1));
                    }
                    _restoredGenerations[index] = generation;
                }

                int slotCount = 0;
                int freeCount = 0;
                int keptCount = 0;
                Array.Clear(_listedFree, 0, _listedFree.Length);
                if (version != VersionWithoutFreeSlots) {
                    slotCount = reader.ReadInt32();
                    if (slotCount < 0) {
                        throw new InvalidDataException($"Snapshot has a negative slot count {slotCount}");
                    }
                    if (_listedFree.Length < slotCount) {
                        _listedFree = new bool[Math.Max(_listedFree.Length * 2, slotCount)];
                    }
                    freeCount = reader.ReadInt32();
                    if (freeCount < 0 || freeCount > slotCount) {
                        throw new InvalidDataException($"Snapshot lists {freeCount} free slots below its slot count {slotCount}");
                    }
                    if (_freeList.Length < freeCount) {
                        _freeList = new int[Math.Max(_freeList.Length * 2, freeCount)];
                    }
                    for (int i = 0; i < freeCount; i++) {
                        int index = reader.ReadInt32();
                        int generation = reader.ReadInt32();
                        if ((uint)index >= (uint)slotCount || _listedFree[index]) {
                            throw new InvalidDataException($"Snapshot lists free slot {index} twice or past its slot count {slotCount}");
                        }
                        world.RestoreFreeSlot(index, generation, true, slotCount, ownSlots);
                        _listedFree[index] = true;
                        _freeList[i] = index;
                    }
                    keptCount = reader.ReadInt32();
                    if (keptCount < 0 || keptCount > slotCount - freeCount) {
                        throw new InvalidDataException($"Snapshot keeps {keptCount} slots off the free list of {slotCount}");
                    }
                    if (_kept.Length < keptCount) {
                        _kept = new int[Math.Max(_kept.Length * 2, keptCount)];
                    }
                    for (int i = 0; i < keptCount; i++) {
                        int index = reader.ReadInt32();
                        int generation = reader.ReadInt32();
                        if ((uint)index >= (uint)slotCount || _listedFree[index]) {
                            throw new InvalidDataException($"Snapshot lists free slot {index} twice or past its slot count {slotCount}");
                        }
                        world.RestoreFreeSlot(index, generation, true, slotCount, ownSlots);
                        _listedFree[index] = true;
                        _kept[i] = index;
                    }
                    int raised = reader.ReadInt32();
                    for (int i = 0; i < raised; i++) {
                        int index = reader.ReadInt32();
                        int generation = reader.ReadInt32();
                        if (index < slotCount) {
                            throw new InvalidDataException($"Snapshot lists slot {index} above its slot count {slotCount}");
                        }
                        world.RestoreFreeSlot(index, generation, false, slotCount, ownSlots);
                    }
                }
                world.FinishRestore(tick, slotCount, _freeList, freeCount, _listedFree, _kept, keptCount);

                // A listener of a restored component may destroy the entity or add other components
                // to it; ReadComponent tells by the generation restored into the slot.
                var restored = _restoredGenerations;
                int poolCount = reader.ReadInt32();
                for (int p = 0; p < poolCount; p++) {
                    string typeName = reader.ReadString();
                    int count = reader.ReadInt32();
                    var pool = ResolvePool(world, typeName);
                    _formatters.TryGetValue(pool.ComponentType, out var formatter);
                    for (int i = 0; i < count; i++) {
                        int entityIndex = reader.ReadInt32();
                        int generation = (uint)entityIndex < (uint)restored.Length ? restored[entityIndex] : 0;
                        pool.ReadComponent(reader, entityIndex, formatter, generation);
                    }
                }
            } finally {
                world.SuppressEvents(false);
            }
        }

        private ComponentPoolBase ResolvePool(World world, string typeName) {
            if (!_resolvedTypes.TryGetValue(typeName, out var type)) {
                type = Type.GetType(typeName) ?? FindTypeByFullName(typeName);
                if (type == null) {
                    throw new InvalidDataException(
                        $"Snapshot contains component type '{typeName}' which is not loaded in this process");
                }
                _resolvedTypes[typeName] = type;
            }

            if (!_poolAccessors.TryGetValue(type, out var accessor)) {
                accessor = new ReflectionAccessor(type);
                _poolAccessors[type] = accessor;
            }
            return accessor.GetPool(world);
        }

        // Assembly-qualified names embed the assembly version; after a version
        // bump Type.GetType fails, so fall back to the namespace-qualified name.
        private static Type FindTypeByFullName(string assemblyQualifiedName) {
            int comma = assemblyQualifiedName.IndexOf(',');
            string fullName = comma >= 0 ? assemblyQualifiedName.Substring(0, comma) : assemblyQualifiedName;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) {
                var type = assembly.GetType(fullName);
                if (type != null) {
                    return type;
                }
            }
            return null;
        }
    }
}
