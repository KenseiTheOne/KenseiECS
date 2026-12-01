using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // Findings of the 2.4.0 review of the core: snapshots and the generations of free slots, Load
    // with listeners that react to the restored components, structural changes interrupted by a
    // throwing listener or AutoReset, a listener that undoes the change the others are still being
    // told about, the change counter past int.MaxValue, a CommandBuffer written during its Playback.
    [TestFixture]
    public class V240ReviewFixTests {
        private struct Link : IComponent {
            public Entity Other;
        }

        // Types of this fixture only, so their type indices (and with them the order of the pools in
        // a snapshot) are set here: First, Second, Third.
        private struct First : IComponent {
            public int V;
        }

        private struct Second : IComponent {
            public int V;
        }

        private struct Third : IComponent {
            public int V;
        }

        private static void TouchTypesInOrder() {
            _ = ComponentType<First>.Index;
            _ = ComponentType<Second>.Index;
            _ = ComponentType<Third>.Index;
        }

        private sealed class TypedListener<T> : IComponentListener<T> where T : struct, IComponent {
            public readonly List<string> Log = new();
            public Action<int> Added;
            public Action<int> Removed;

            public void OnAdded(int entityIndex, ref T component) {
                Log.Add("added");
                Added?.Invoke(entityIndex);
            }

            public void OnRemoved(int entityIndex, ref T component) {
                Log.Add("removed");
                Removed?.Invoke(entityIndex);
            }
        }

        private sealed class FilterLog : IFilterListener {
            public readonly List<string> Log = new();
            public Action<int> Added;
            public Action<int> Removed;

            public void OnEntityAdded(Filter filter, int entityIndex) {
                Log.Add("added");
                Added?.Invoke(entityIndex);
            }

            public void OnEntityRemoved(Filter filter, int entityIndex) {
                Log.Add("removed");
                Removed?.Invoke(entityIndex);
            }
        }

        private sealed class WorldLog : IWorldEventListener {
            public readonly List<string> Log = new();
            public Action<int> Created;
            public Action<int, int> Added;
            public Action<int, int> Removed;

            public void OnEntityCreated(int entityIndex) {
                Log.Add("created");
                Created?.Invoke(entityIndex);
            }

            public void OnEntityDestroyed(int entityIndex) {
                Log.Add("destroyed");
            }

            public void OnComponentAdded(int entityIndex, int typeIndex) {
                Log.Add("added");
                Added?.Invoke(entityIndex, typeIndex);
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) {
                Log.Add("removed");
                Removed?.Invoke(entityIndex, typeIndex);
            }
        }

        private static MemoryStream Save(World world, WorldSerializer serializer) {
            var stream = new MemoryStream();
            serializer.Save(world, stream);
            stream.Position = 0;
            return stream;
        }

        // ------------------------------------------------------------------ snapshots: free slots

        [Test]
        public void Snapshot_HandleOfEntityDestroyedBeforeSave_StaysDeadAfterLoad() {
            var world = new World();
            var keeper = world.CreateEntity(new Frozen());
            var target = world.CreateEntity(new Frozen());
            world.Add(keeper, new Link { Other = target });
            world.DestroyEntity(target);
            var serializer = new WorldSerializer();
            var stream = Save(world, serializer);
            var nextInOriginal = world.CreateEntity(new Frozen());

            var loaded = new World();
            serializer.Load(loaded, stream);
            var stale = loaded.Get<Link>(keeper).Other;
            Assert.That(loaded.IsAlive(stale), Is.False, "the handle was dead when the world was saved");

            var next = loaded.CreateEntity(new Frozen());
            Assert.That(next, Is.EqualTo(nextInOriginal), "the next entity gets the handle it got in the saved world");
            Assert.That(loaded.IsAlive(stale), Is.False,
                "a handle that was dead when the world was saved must not name the entity that takes its slot after Load");
        }

        [Test]
        public void Snapshot_FreeSlotBelowLiveOnes_KeepsItsGeneration() {
            var world = new World();
            var keeper = world.CreateEntity(new Frozen());
            var first = world.CreateEntity(new Frozen());
            world.CreateEntity(new Frozen());
            world.DestroyEntity(first);
            var second = world.CreateEntity(new Frozen());
            Assert.That(second.Index, Is.EqualTo(first.Index), "the test needs the slot to be reused");
            world.Add(keeper, new Link { Other = second });
            world.DestroyEntity(second);
            var serializer = new WorldSerializer();
            var stream = Save(world, serializer);

            var loaded = new World();
            serializer.Load(loaded, stream);
            var next = loaded.CreateEntity(new Frozen());

            Assert.That(next.Index, Is.EqualTo(second.Index), "the free slot is reused first");
            Assert.That(next.Generation, Is.EqualTo(second.Generation + 1), "the slot goes on from the generation it had when saved");
            Assert.That(loaded.IsAlive(loaded.Get<Link>(keeper).Other), Is.False, "the stored handle of the destroyed entity stays dead");
            Assert.That(loaded.IsAlive(first), Is.False, "an older handle of the slot stays dead too");
        }

        [Test]
        public void Snapshot_ClearThenLoadIntoTheSameWorld_KeepsDeadHandlesDead() {
            var world = new World();
            var keeper = world.CreateEntity(new Frozen());
            var target = world.CreateEntity(new Frozen());
            world.Add(keeper, new Link { Other = target });
            world.DestroyEntity(target);
            var serializer = new WorldSerializer();
            var stream = Save(world, serializer);

            world.Clear();
            serializer.Load(world, stream);
            var next = world.CreateEntity(new Frozen());

            Assert.That(next.Index, Is.EqualTo(target.Index), "the free slot is reused");
            Assert.That(world.IsAlive(target), Is.False, "the handle that was dead at Save stays dead after Clear and Load");
            Assert.That(world.IsAlive(keeper), Is.True, "the saved entity is back under its handle");
        }

        [Test]
        public void Snapshot_GenerationsAboveTheHighestUsedSlot_AreKept() {
            var world = new World();
            for (int i = 0; i < 4; i++) {
                world.CreateEntity(new Frozen());
            }
            var beforeClear = world.GetEntity(3);
            world.Clear();
            world.CreateEntity(new Frozen());
            var serializer = new WorldSerializer();
            var stream = Save(world, serializer);
            Entity lastInOriginal = default;
            for (int i = 0; i < 3; i++) {
                lastInOriginal = world.CreateEntity(new Frozen());
            }

            var loaded = new World();
            serializer.Load(loaded, stream);
            Entity last = default;
            for (int i = 0; i < 3; i++) {
                last = loaded.CreateEntity(new Frozen());
            }

            Assert.That(last, Is.EqualTo(lastInOriginal), "slots the saved world had used before its Clear keep their generation");
            Assert.That(loaded.IsAlive(beforeClear), Is.False, "a handle from before the Clear stays dead after the round trip");
        }

        // Reported: a rollback (Clear, then Load into the same world) lowered the generation of a free
        // slot back to the saved one, and the next entity there took the handle of an entity that had
        // lived and died in the slot after the snapshot was taken. Also without Clear, when the world
        // loaded into has no entities left but its own past in the slot.
        [Test]
        public void Snapshot_RollbackIntoTheSameWorld_HandleOfAnEntityThatDiedAfterTheSave_StaysDead([Values] bool clear) {
            var world = new World();
            var keeper = world.CreateEntity(new Frozen());
            var gone = world.CreateEntity(new Frozen());
            world.DestroyEntity(gone);
            var serializer = new WorldSerializer();
            var stream = Save(world, serializer);

            // The game goes on: an entity lives in the free slot and dies, and a view keeps its handle.
            var later = world.CreateEntity(new Frozen());
            Assert.That(later.Index, Is.EqualTo(gone.Index), "test setup: the later entity takes the free slot");
            world.DestroyEntity(later);
            if (clear) {
                world.Clear();
            } else {
                world.DestroyEntity(keeper);
            }

            serializer.Load(world, stream);
            var next = world.CreateEntity(new Frozen());

            Assert.That(next.Index, Is.EqualTo(gone.Index), "the free slot is reused first");
            Assert.That(world.IsAlive(later), Is.False, "a handle that died after the snapshot must not name the entity created after the rollback");
            Assert.That(world.IsAlive(gone), Is.False, "nor one that was dead when the world was saved");
            Assert.That(world.IsAlive(keeper), Is.True, "the saved entity is back under its handle");
            WorldInvariants.AssertConsistent(world, "after the rollback");
        }

        // A slot that a Clear left with a raised generation above the high-water mark, in the world
        // loaded into: its own past counts there too.
        [Test]
        public void Snapshot_LoadAfterClear_SlotAboveTheSavedMark_KeepsItsRaisedGeneration() {
            var source = new World();
            source.CreateEntity(new Frozen());
            var serializer = new WorldSerializer();
            var stream = Save(source, serializer);

            var world = new World();
            Entity third = default;
            for (int i = 0; i < 3; i++) {
                third = world.CreateEntity(new Frozen());
            }
            world.Clear();
            serializer.Load(world, stream);
            Entity created = default;
            for (int i = 0; i < 2; i++) {
                created = world.CreateEntity(new Frozen());
            }

            Assert.That(created.Index, Is.EqualTo(third.Index), "test setup: the slot is taken again");
            Assert.That(world.IsAlive(third), Is.False, "a handle from before the Clear stays dead after the Load");
        }

        // The free slots are saved in the order of the free-slot list: the entities created after Load
        // take the same slots, with the same handles, as the ones created in the saved world.
        [Test]
        public void Snapshot_FreeSlotOrder_EntitiesCreatedAfterLoadMatchTheSavedWorld() {
            var world = new World();
            var entities = new List<Entity>();
            for (int i = 0; i < 8; i++) {
                entities.Add(world.CreateEntity(new Frozen()));
            }
            foreach (int i in new[] { 5, 1, 6, 3 }) {
                world.DestroyEntity(entities[i]);
            }
            var reused = world.CreateEntity(new Frozen());
            world.DestroyEntity(reused);
            var serializer = new WorldSerializer();
            var stream = Save(world, serializer);

            var loaded = new World();
            serializer.Load(loaded, stream);

            for (int i = 0; i < 7; i++) {
                var inSaved = world.CreateEntity(new Frozen());
                var inLoaded = loaded.CreateEntity(new Frozen());
                Assert.That(inLoaded, Is.EqualTo(inSaved), $"entity {i} created after the snapshot");
            }
            WorldInvariants.AssertConsistent(loaded, "after creating past the saved free slots");
        }

        // A world with free slots of its own above the saved high-water mark takes them after the
        // saved free slots, lowest first, as the saved world would take new slots.
        [Test]
        public void Snapshot_LoadedWorldsOwnFreeSlots_AreTakenAfterTheSavedOnes_LowestFirst() {
            var source = new World();
            var a = source.CreateEntity(new Frozen());
            source.CreateEntity(new Frozen());
            source.DestroyEntity(a);
            var serializer = new WorldSerializer();
            var stream = Save(source, serializer);

            var world = new World();
            var own = new List<Entity>();
            for (int i = 0; i < 5; i++) {
                own.Add(world.CreateEntity(new Frozen()));
            }
            foreach (var e in own) {
                world.DestroyEntity(e);
            }
            serializer.Load(world, stream);

            var indices = new List<int>();
            for (int i = 0; i < 4; i++) {
                indices.Add(world.CreateEntity(new Frozen()).Index);
            }
            Assert.That(indices, Is.EqualTo(new[] { 0, 2, 3, 4 }), "the saved free slot, then this world's own free slots in ascending order");
            foreach (var e in own) {
                if (e.Index == 1) {
                    // The snapshot restores an entity with this very handle there.
                    continue;
                }
                Assert.That(world.IsAlive(e), Is.False, $"a handle of this world's own past in slot {e.Index} stays dead");
            }
            WorldInvariants.AssertConsistent(world, "after creating past the free slots");
        }

        [Test]
        public void Snapshot_Version1_StillLoads() {
            // A snapshot as 2.4.0 and earlier wrote it: no free slots, only the live entities.
            var stream = new MemoryStream();
            var writer = new BinaryWriter(stream);
            writer.Write(0x5343454Bu);
            writer.Write(1);
            writer.Write(7);
            writer.Write(2);
            writer.Write(0);
            writer.Write(1);
            writer.Write(2);
            writer.Write(3);
            writer.Write(1);
            writer.Write(typeof(Health).AssemblyQualifiedName);
            writer.Write(2);
            writer.Write(0);
            writer.Write(10f);
            writer.Write(2);
            writer.Write(30f);
            writer.Flush();
            stream.Position = 0;

            var world = new World();
            new WorldSerializer().Load(world, stream);

            Assert.That(world.Tick, Is.EqualTo(7), "the tick of a version 1 snapshot is restored");
            Assert.That(world.EntityCount, Is.EqualTo(2), "both entities of a version 1 snapshot are restored");
            Assert.That(world.Get<Health>(world.GetEntity(0)).Value, Is.EqualTo(10f), "component of slot 0");
            var third = world.GetEntity(2);
            Assert.That(third.Generation, Is.EqualTo(3), "the generation of a live entity is restored");
            Assert.That(world.Get<Health>(third).Value, Is.EqualTo(30f), "component of slot 2");
            Assert.That(world.CreateEntity(new Health()).Index, Is.EqualTo(1), "the gap below the live slots is reused first");
            WorldInvariants.AssertConsistent(world, "after loading a version 1 snapshot");
        }

        [Test]
        public void Snapshot_UnknownVersion_Throws() {
            var stream = new MemoryStream();
            var writer = new BinaryWriter(stream);
            writer.Write(0x5343454Bu);
            writer.Write(99);
            writer.Flush();
            stream.Position = 0;

            Assert.That(() => new WorldSerializer().Load(new World(), stream), Throws.InstanceOf<InvalidDataException>(),
                "a snapshot of a version this build does not know is rejected");
        }

        // ------------------------------------------------------------------ Load and listeners

        [Test]
        public void Load_ListenerDestroysTheRestoredEntity_ItsOtherComponentsAreNotRestored() {
            TouchTypesInOrder();
            var source = new World();
            var doomed = source.CreateEntity(new First { V = 0 });
            source.Add(doomed, new Third { V = 7 });
            var other = source.CreateEntity(new Third { V = 1 });
            var serializer = new WorldSerializer();
            var stream = Save(source, serializer);

            var world = new World();
            // A rule that destroys entities whose First is 0 ("no health left").
            var rule = new TypedListener<First>();
            rule.Added = e => {
                if (world.Pool<First>().Get(e).V == 0) {
                    world.DestroyEntity(world.GetEntity(e));
                }
            };
            world.Pool<First>().AddListener(rule);
            var thirds = world.Filter().Inc<Third>().End();

            Assert.That(() => serializer.Load(world, stream), Throws.Nothing,
                "a listener that destroys an entity being restored must not fail the Load");

            Assert.That(world.IsAlive(doomed), Is.False, "the listener destroyed the entity");
            Assert.That(world.EntityCount, Is.EqualTo(1), "only the other entity is left");
            Assert.That(world.Pool<Third>().Count, Is.EqualTo(1), "the destroyed entity's Third must not be put on the freed slot");
            Assert.That(thirds.Count, Is.EqualTo(1), "nor the freed slot into the filter");
            Assert.That(world.Get<Third>(other).V, Is.EqualTo(1), "the other entity is restored");
            WorldInvariants.AssertConsistent(world, "after a Load whose listener destroyed a restored entity");

            var next = world.CreateEntity(new Second());
            Assert.That(world.GetComponentCount(next), Is.EqualTo(1), "the next entity in the slot inherits nothing");
        }

        [Test]
        public void Load_ListenerPutsANewEntityIntoTheSlot_ItDoesNotGetTheRestoredComponents() {
            TouchTypesInOrder();
            var source = new World();
            var doomed = source.CreateEntity(new First { V = 0 });
            source.Add(doomed, new Third { V = 7 });
            var serializer = new WorldSerializer();
            var stream = Save(source, serializer);

            var world = new World();
            Entity replacement = default;
            var rule = new TypedListener<First>();
            rule.Added = e => {
                world.DestroyEntity(world.GetEntity(e));
                replacement = world.CreateEntity(new Second { V = 5 });
            };
            world.Pool<First>().AddListener(rule);

            serializer.Load(world, stream);

            Assert.That(replacement.Index, Is.EqualTo(doomed.Index), "the test needs the listener's entity in the freed slot");
            Assert.That(world.IsAlive(replacement), Is.True, "the listener's entity lives");
            Assert.That(world.Has<Third>(replacement), Is.False, "it must not get a component of the entity that was restored there");
            Assert.That(world.GetComponentCount(replacement), Is.EqualTo(1), "it has only what the listener gave it");
            WorldInvariants.AssertConsistent(world, "after a Load whose listener reused a restored slot");
        }

        [Test]
        public void Load_ListenerAddsAComponentTheSnapshotAlsoHolds_TheStoredValueIsRestored() {
            TouchTypesInOrder();
            // The same wiring in the saved world and in the one it is loaded into: a First brings a Second.
            static TypedListener<Second> Wire(World w) {
                var derive = new TypedListener<First>();
                derive.Added = e => w.Pool<Second>().Add(e, new Second { V = 1 });
                w.Pool<First>().AddListener(derive);
                var seconds = new TypedListener<Second>();
                w.Pool<Second>().AddListener(seconds);
                return seconds;
            }

            var source = new World();
            Wire(source);
            var entity = source.CreateEntity(new First { V = 5 });
            source.Get<Second>(entity).V = 42;
            var serializer = new WorldSerializer();
            var stream = Save(source, serializer);

            var world = new World();
            var secondListener = Wire(world);
            Assert.That(() => serializer.Load(world, stream), Throws.Nothing,
                "a component a listener derived before the snapshot's own value arrived must not fail the Load");

            Assert.That(world.EntityCount, Is.EqualTo(1), "the entity is restored");
            Assert.That(world.Get<First>(entity).V, Is.EqualTo(5), "its First is restored");
            Assert.That(world.Get<Second>(entity).V, Is.EqualTo(42), "the stored Second replaces the one the listener derived");
            Assert.That(secondListener.Log, Is.EqualTo(new[] { "added" }), "the component was added once, by the listener");
            WorldInvariants.AssertConsistent(world, "after a Load whose listener derived a stored component");
        }

        // Reported: Load took a component an interrupted DestroyEntity had left in its pool (its slot
        // free, no bit in the mask) for one a listener had added, and overwrote it: the restored entity
        // was alive with a component count of 0 and no bit. The world refuses an Add on such a slot,
        // and Load now refuses the world before it restores anything.
        [Test]
        public void Load_IntoAWorldWithComponentsLeftByAnInterruptedDestroy_IsRefused() {
            var source = new World();
            source.CreateEntity(new ThrowingReset());
            var serializer = new WorldSerializer();
            var stream = Save(source, serializer);

            var world = new World();
            var filter = world.Filter().Inc<ThrowingReset>().End();
            var entity = world.CreateEntity(new ThrowingReset { Throw = true });
            Assert.That(() => world.DestroyEntity(entity), Throws.InvalidOperationException, "test setup: AutoReset interrupts the destroy");
            Assert.That(world.EntityCount, Is.EqualTo(0));
            Assert.That(world.Pool<ThrowingReset>().Has(entity.Index), Is.True, "test setup: the component stays orphaned in its pool");

            Assert.That(() => serializer.Load(world, stream), Throws.InvalidOperationException.With.Message.Contains("Clear"),
                "Load refuses a world whose pools still hold orphaned components");
            Assert.That(world.EntityCount, Is.EqualTo(0), "nothing was restored");
            Assert.That(filter.Count, Is.EqualTo(0));

            world.Pool<ThrowingReset>().Get(entity.Index).Throw = false;
            world.Clear();
            stream.Position = 0;
            serializer.Load(world, stream);
            Assert.That(world.EntityCount, Is.EqualTo(1), "after Clear the snapshot loads");
            Assert.That(filter.Count, Is.EqualTo(1));
            WorldInvariants.AssertConsistent(world, "after Clear and Load");
        }

        // ------------------------------------------------------------------ a listener throws mid-change

        [Test]
        public void Remove_WorldListenerThrowsOnTheLastComponent_TheEntityIsStillDestroyed() {
            var world = new World();
            var entity = world.CreateEntity(new Position());
            var listener = new WorldLog();
            listener.Removed = (e, t) => throw new InvalidOperationException("listener failed");
            world.AddEventListener(listener);

            Assert.That(() => world.Remove<Position>(entity), Throws.InvalidOperationException.With.Message.EqualTo("listener failed"),
                "the listener's exception reaches the caller");
            world.RemoveEventListener(listener);

            Assert.That(world.IsAlive(entity), Is.False, "an entity that lost its last component is destroyed, also when a listener threw");
            Assert.That(world.EntityCount, Is.EqualTo(0), "no live entity without components is left");
            WorldInvariants.AssertConsistent(world, "after a world listener threw in OnComponentRemoved");
        }

        [Test]
        public void Remove_FilterListenerThrows_TheFiltersAfterItStillLoseTheEntity() {
            var world = new World();
            var first = world.Filter().Inc<Position>().End();
            var second = world.Filter().Inc<Position>().Exc<Frozen>().End();
            var withoutPosition = world.Filter().Inc<Health>().Exc<Position>().End();
            var entity = world.CreateEntity(new Position());
            world.Add(entity, new Health());
            var listener = new FilterLog();
            listener.Removed = e => throw new InvalidOperationException("listener failed");
            first.AddListener(listener);

            Assert.That(() => world.Remove<Position>(entity), Throws.InvalidOperationException.With.Message.EqualTo("listener failed"),
                "the listener's exception reaches the caller");

            Assert.That(world.Has<Position>(entity), Is.False, "the component is removed");
            Assert.That(first.Contains(entity.Index), Is.False, "the filter whose listener threw lost the entity");
            Assert.That(second.Contains(entity.Index), Is.False, "a filter after it must not keep an entity without the component");
            Assert.That(withoutPosition.Contains(entity.Index), Is.True, "and the entity enters the filter that excludes the component");
            WorldInvariants.AssertConsistent(world, "after a filter listener threw in OnEntityRemoved");
        }

        [Test]
        public void Remove_FilterListenerThrowsOnTheLastComponent_TheEntityIsStillDestroyed() {
            var world = new World();
            var first = world.Filter().Inc<Position>().End();
            var second = world.Filter().Inc<Position>().Exc<Frozen>().End();
            var entity = world.CreateEntity(new Position());
            var listener = new FilterLog();
            listener.Removed = e => throw new InvalidOperationException("listener failed");
            first.AddListener(listener);

            Assert.That(() => world.Remove<Position>(entity), Throws.InvalidOperationException, "the listener's exception reaches the caller");

            Assert.That(second.Count, Is.EqualTo(0), "no filter keeps the entity");
            Assert.That(world.IsAlive(entity), Is.False, "an entity that lost its last component is destroyed");
            WorldInvariants.AssertConsistent(world, "after a filter listener threw in the removal of the last component");
        }

        [Test]
        public void Add_FilterListenerThrows_TheFiltersAfterItAreStillUpdated() {
            var world = new World();
            var withPosition = world.Filter().Inc<Position>().End();
            var both = world.Filter().Inc<Position>().Inc<Health>().End();
            var withoutPosition = world.Filter().Inc<Health>().Exc<Position>().End();
            var entity = world.CreateEntity(new Health());
            var listener = new FilterLog();
            listener.Added = e => throw new InvalidOperationException("listener failed");
            withPosition.AddListener(listener);

            Assert.That(() => world.Add(entity, new Position()), Throws.InvalidOperationException.With.Message.EqualTo("listener failed"),
                "the listener's exception reaches the caller");

            Assert.That(world.Has<Position>(entity), Is.True, "the component is added");
            Assert.That(withPosition.Contains(entity.Index), Is.True, "the filter whose listener threw has the entity");
            Assert.That(both.Contains(entity.Index), Is.True, "a filter after it gets the entity too");
            Assert.That(withoutPosition.Contains(entity.Index), Is.False, "a filter that excludes the component must not keep the entity");
            WorldInvariants.AssertConsistent(world, "after a filter listener threw in OnEntityAdded");
        }

        [Test]
        public void DestroyEntity_FilterListenerThrows_TheOtherFiltersOfTheTypeLoseTheSlot() {
            var world = new World();
            var first = world.Filter().Inc<Position>().End();
            var second = world.Filter().Inc<Position>().Exc<Frozen>().End();
            var entity = world.CreateEntity(new Position());
            var listener = new FilterLog();
            listener.Removed = e => throw new InvalidOperationException("listener failed");
            first.AddListener(listener);

            Assert.That(() => world.DestroyEntity(entity), Throws.InvalidOperationException, "the listener's exception reaches the caller");

            Assert.That(world.IsAlive(entity), Is.False, "the entity is destroyed");
            Assert.That(second.Count, Is.EqualTo(0), "the component was removed, so no filter of its type keeps the freed slot");
            WorldInvariants.AssertConsistent(world, "after a filter listener threw while the entity was destroyed");
        }

        [Test]
        public void Remove_AutoResetThrowsOnAGroupOwnedPool_TheEntityStaysInTheGroup() {
            var world = new World();
            var group = world.Group<ThrowingReset, Health>();
            var other = world.CreateEntity(new ThrowingReset());
            world.Add(other, new Health());
            var entity = world.CreateEntity(new ThrowingReset { Throw = true });
            world.Add(entity, new Health());
            var third = world.CreateEntity(new ThrowingReset());
            world.Add(third, new Health());
            Assert.That(group.Count, Is.EqualTo(3), "all three are members");

            Assert.That(() => world.Remove<ThrowingReset>(entity), Throws.InvalidOperationException.With.Message.EqualTo("reset failed"),
                "the exception of AutoReset reaches the caller");

            Assert.That(world.Has<ThrowingReset>(entity), Is.True, "the component stays: its removal did not happen");
            Assert.That(group.Count, Is.EqualTo(3), "an entity with every owned component is still a member of the group");
            WorldInvariants.AssertConsistent(world, "after AutoReset threw on a group-owned pool");

            world.Get<ThrowingReset>(entity).Throw = false;
            world.Remove<ThrowingReset>(entity);
            Assert.That(group.Count, Is.EqualTo(2), "a later removal works");
            WorldInvariants.AssertConsistent(world, "after the retried removal");
        }

        // Owned by a group together with ThrowingReset; first touched after it, so a DestroyEntity
        // removes ThrowingReset (lower type index) first.
        private struct GroupMate : IComponent {
            public int V;
        }

        // Reported: AutoReset runs before the group swap, so when it throws in a DestroyEntity the
        // released slot stayed a member of the owning group, which then counted a dead entity.
        [Test]
        public void DestroyEntity_AutoResetThrowsOnAGroupOwnedPool_TheSlotLeavesTheGroupAndTheFilters() {
            _ = ComponentType<ThrowingReset>.Index;
            _ = ComponentType<GroupMate>.Index;
            var world = new World();
            var group = world.Group<ThrowingReset, GroupMate>();
            var filter = world.Filter().Inc<ThrowingReset>().End();
            var both = world.Filter().Inc<ThrowingReset>().Inc<GroupMate>().End();
            var other = world.CreateEntity(new ThrowingReset());
            world.Add(other, new GroupMate());
            var entity = world.CreateEntity(new ThrowingReset { Throw = true });
            world.Add(entity, new GroupMate());

            Assert.That(() => world.DestroyEntity(entity), Throws.InvalidOperationException.With.Message.EqualTo("reset failed"),
                "the exception of AutoReset reaches the caller");

            Assert.That(world.IsAlive(entity), Is.False, "the slot is released");
            Assert.That(group.Count, Is.EqualTo(1), "the group counts only the live entity");
            Assert.That(group.Entities[0], Is.EqualTo(other.Index));
            Assert.That(filter.Contains(entity.Index) || both.Contains(entity.Index), Is.False, "no filter keeps the released slot");
            Assert.That(filter.Count, Is.EqualTo(1));

            var next = world.CreateEntity(new GroupMate());
            Assert.That(next.Index, Is.Not.EqualTo(entity.Index), "the slot with orphans is not handed out until Clear");
            Assert.That(group.Count, Is.EqualTo(1), "an entity with one of the owned components is not a member");
            Assert.That(world.Has<ThrowingReset>(next), Is.False);

            world.Pool<ThrowingReset>().Get(entity.Index).Throw = false;
            world.Clear();
            Assert.That(group.Count, Is.EqualTo(0));
            WorldInvariants.AssertConsistent(world, "after Clear");
        }

        [Test]
        public void Remove_AutoResetThrowsOnATrackedPool_TheComponentKeepsItsChangeVersion() {
            var world = new World();
            var pool = world.Pool<ThrowingReset>();
            pool.TrackChanges();
            var entity = world.CreateEntity(new ThrowingReset { Throw = true });
            int bookmark = world.ChangeVersion;
            var last = world.CreateEntity(new ThrowingReset());
            int version = pool.ChangedVersion(entity.Index);

            Assert.That(() => world.Remove<ThrowingReset>(entity), Throws.InvalidOperationException, "the exception of AutoReset reaches the caller");

            Assert.That(pool.ChangedVersion(entity.Index), Is.EqualTo(version), "the component that stayed keeps its own version");
            Assert.That(pool.ChangedSince(entity.Index, bookmark), Is.False, "it must not look changed by the version of the last component");
            Assert.That(pool.ChangedSince(last.Index, bookmark), Is.True, "the last component is untouched");
        }

        // ------------------------------------------------------------------ a listener undoes the change

        // Every listener hears an entity enter and leave (a component come and go) alternately, in the
        // order of the changes, and the last thing it hears matches the world. A listener that undoes
        // the change it is told about tells the listeners before it (they heard of the change), and
        // the listeners after it hear of neither change.

        // Counts enter/leave (added/removed) and fails on two in a row.
        private sealed class Pairing {
            public int Count;
            public readonly List<string> Errors = new();

            public void Added(string what) {
                if (++Count > 1) {
                    Errors.Add("added twice: " + what);
                }
            }

            public void Removed(string what) {
                if (--Count < 0) {
                    Errors.Add("removed without added: " + what);
                }
            }
        }

        private sealed class PairedFilterLog : IFilterListener {
            public readonly List<string> Log = new();
            public readonly Dictionary<int, Pairing> PerEntity = new();
            public Action<int> Added;
            public Action<int> Removed;

            public void OnEntityAdded(Filter filter, int entityIndex) {
                Log.Add("added " + entityIndex);
                Get(entityIndex).Added("entity " + entityIndex);
                Added?.Invoke(entityIndex);
            }

            public void OnEntityRemoved(Filter filter, int entityIndex) {
                Log.Add("removed " + entityIndex);
                Get(entityIndex).Removed("entity " + entityIndex);
                Removed?.Invoke(entityIndex);
            }

            private Pairing Get(int entityIndex) {
                if (!PerEntity.TryGetValue(entityIndex, out var pairing)) {
                    PerEntity[entityIndex] = pairing = new Pairing();
                }
                return pairing;
            }

            // What the listener believes, entity by entity, against the filter.
            public void AssertMatches(Filter filter, string name) {
                foreach (var pair in PerEntity) {
                    Assert.That(pair.Value.Errors, Is.Empty, $"{name}: events of entity {pair.Key}");
                    Assert.That(pair.Value.Count == 1, Is.EqualTo(filter.Contains(pair.Key)),
                        $"{name}: what it heard last of entity {pair.Key} against the filter (log: {string.Join(", ", Log)})");
                }
            }
        }

        [Test]
        public void FilterListeners_FirstRemovesTheComponentOnEnter_TheSecondHearsOfNeither() {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var first = new PairedFilterLog();
            var second = new PairedFilterLog();
            first.Added = e => world.Pool<Position>().Remove(e);
            filter.AddListener(first);
            filter.AddListener(second);
            var entity = world.CreateEntity(new Health());

            world.Add(entity, new Position());

            Assert.That(filter.Contains(entity.Index), Is.False, "the entity is not in the filter");
            Assert.That(first.Log, Is.EqualTo(new[] { "added " + entity.Index, "removed " + entity.Index }),
                "the first listener hears of the entry and of the removal it made");
            Assert.That(second.Log, Is.Empty,
                "the second hears of neither: an OnEntityRemoved alone would not pair, an OnEntityAdded after it would contradict the filter");
            first.AssertMatches(filter, "first");
        }

        [Test]
        public void FilterListeners_FirstAddsTheComponentBackOnLeave_TheSecondHearsOfNeither() {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            world.Add(entity, new Position());
            var first = new PairedFilterLog();
            var second = new PairedFilterLog();
            // Both heard the entity enter before the test.
            first.PerEntity[entity.Index] = new Pairing { Count = 1 };
            second.PerEntity[entity.Index] = new Pairing { Count = 1 };
            first.Removed = e => world.Pool<Position>().Add(e, new Position());
            filter.AddListener(first);
            filter.AddListener(second);

            world.Remove<Position>(entity);

            Assert.That(filter.Contains(entity.Index), Is.True, "the entity is in the filter again");
            Assert.That(second.Log, Is.Empty, "the second hears of neither the removal nor the entity coming back");
            first.AssertMatches(filter, "first");
            second.AssertMatches(filter, "second");
        }

        // Reported: the counting second listener drifted from filter.Count (DeterministicProbes).
        [Test]
        public void FilterListeners_ListenerUndoesTheChange_EveryListenerCountsAsTheFilter([Values] bool onEnter) {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            if (!onEnter) {
                world.Add(entity, new Position());
            }
            var listeners = new[] { new PairedFilterLog(), new PairedFilterLog(), new PairedFilterLog() };
            foreach (var listener in listeners) {
                if (!onEnter) {
                    listener.PerEntity[entity.Index] = new Pairing { Count = 1 };
                }
            }
            // The middle one undoes the change.
            if (onEnter) {
                listeners[1].Added = e => world.Pool<Position>().Remove(e);
            } else {
                listeners[1].Removed = e => world.Pool<Position>().Add(e, new Position());
            }
            foreach (var listener in listeners) {
                filter.AddListener(listener);
            }

            if (onEnter) {
                world.Add(entity, new Position());
            } else {
                world.Remove<Position>(entity);
            }

            for (int i = 0; i < listeners.Length; i++) {
                listeners[i].AssertMatches(filter, "listener " + i);
            }
            Assert.That(listeners[2].Log, Is.Empty, "the listener after the one that undid the change hears of neither");
        }

        // A chain: the first listener removes the component on enter, and adds it back when it hears
        // of that removal. Every listener ends up believing the entity is in.
        [Test]
        public void FilterListeners_ChainOfUndos_EveryListenerEndsWhereTheFilterIs() {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            var first = new PairedFilterLog();
            var second = new PairedFilterLog();
            bool removed = false;
            bool readded = false;
            first.Added = e => {
                if (!removed) {
                    removed = true;
                    world.Pool<Position>().Remove(e);
                }
            };
            first.Removed = e => {
                if (!readded) {
                    readded = true;
                    world.Pool<Position>().Add(e, new Position());
                }
            };
            filter.AddListener(first);
            filter.AddListener(second);

            world.Add(entity, new Position());

            Assert.That(filter.Contains(entity.Index), Is.True, "the entity is back in the filter");
            string e0 = entity.Index.ToString();
            Assert.That(first.Log, Is.EqualTo(new[] { "added " + e0, "removed " + e0, "added " + e0 }));
            Assert.That(second.Log, Is.EqualTo(new[] { "added " + e0 }), "the second hears only of the entity being in");
            first.AssertMatches(filter, "first");
            second.AssertMatches(filter, "second");
        }

        // The undo comes from the notification of another entity: the first listener adds Position
        // to a second entity, and the second listener, hearing of that entity, removes Position from
        // the first one. The second listener never heard of the first entity entering, so it must not
        // hear of it leaving; the other entity's events reach every listener.
        [Test]
        public void FilterListeners_UndoFromTheNotificationOfAnotherEntity_IsToldOnlyToThoseWhoHeardTheChange() {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            var other = world.CreateEntity(new Health());
            var first = new PairedFilterLog();
            var second = new PairedFilterLog();
            first.Added = e => {
                if (e == entity.Index) {
                    world.Add(other, new Position());
                }
            };
            second.Added = e => {
                if (e == other.Index) {
                    world.Remove<Position>(entity);
                }
            };
            filter.AddListener(first);
            filter.AddListener(second);

            world.Add(entity, new Position());

            Assert.That(filter.Contains(entity.Index), Is.False);
            Assert.That(filter.Contains(other.Index), Is.True);
            Assert.That(second.Log, Is.EqualTo(new[] { "added " + other.Index }), "the second listener hears only of the other entity");
            Assert.That(first.Log, Is.EqualTo(new[] { "added " + entity.Index, "added " + other.Index, "removed " + entity.Index }));
            first.AssertMatches(filter, "first");
            second.AssertMatches(filter, "second");
        }

        // The listener destroys the entity on enter and creates another that takes the slot and enters
        // the filter: the new entity is news to every listener, the old one to none after the first.
        [Test]
        public void FilterListeners_ListenerReplacesTheEntityInTheSlot_EveryListenerHearsOfTheNewOne() {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            var first = new PairedFilterLog();
            var second = new PairedFilterLog();
            Entity replacement = default;
            bool done = false;
            first.Added = e => {
                if (!done) {
                    done = true;
                    world.DestroyEntity(world.GetEntity(e));
                    replacement = world.CreateEntity(new Position());
                }
            };
            filter.AddListener(first);
            filter.AddListener(second);

            world.Add(entity, new Position());

            Assert.That(replacement.Index, Is.EqualTo(entity.Index), "test setup: the new entity takes the slot");
            Assert.That(filter.Contains(entity.Index), Is.True);
            Assert.That(second.Log, Is.EqualTo(new[] { "added " + entity.Index }), "the second hears once that the slot's entity is in");
            first.AssertMatches(filter, "first");
            second.AssertMatches(filter, "second");
        }

        // The first listener subscribes a third one and unsubscribes the second on enter, then removes the
        // component: the removal goes to the first (it heard of the entry) and to the new one, which
        // hears the entity's changes from then on, as any listener subscribed while the entity is in.
        // The second, gone, hears nothing more.
        [Test]
        public void FilterListeners_ListenersChangeDuringTheNotification_TheNestedChangeGoesToTheSubscribedOnes() {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            var first = new PairedFilterLog();
            var second = new PairedFilterLog();
            var third = new PairedFilterLog();
            first.Added = e => {
                filter.AddListener(third);
                filter.RemoveListener(second);
                world.Pool<Position>().Remove(e);
            };
            filter.AddListener(first);
            filter.AddListener(second);

            world.Add(entity, new Position());

            string e0 = entity.Index.ToString();
            Assert.That(first.Log, Is.EqualTo(new[] { "added " + e0, "removed " + e0 }));
            Assert.That(second.Log, Is.Empty, "unsubscribed before it was told");
            Assert.That(third.Log, Is.EqualTo(new[] { "removed " + e0 }), "subscribed while the entity was in: it hears it leave");
        }

        private sealed class PairedWorldLog : IWorldEventListener {
            public readonly List<string> Log = new();
            public readonly Pairing Lifecycle = new();
            public readonly Dictionary<(int, int), Pairing> Components = new();
            public Action<int> Created;
            public Action<int, int> Added;
            public Action<int, int> Removed;

            public void OnEntityCreated(int entityIndex) {
                Log.Add("created");
                Lifecycle.Added("entity " + entityIndex);
                Created?.Invoke(entityIndex);
            }

            public void OnEntityDestroyed(int entityIndex) {
                Log.Add("destroyed");
                Lifecycle.Removed("entity " + entityIndex);
            }

            public void OnComponentAdded(int entityIndex, int typeIndex) {
                Log.Add("added");
                Get(entityIndex, typeIndex).Added($"{ComponentType.NameOf(typeIndex)} of {entityIndex}");
                Added?.Invoke(entityIndex, typeIndex);
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) {
                Log.Add("removed");
                Get(entityIndex, typeIndex).Removed($"{ComponentType.NameOf(typeIndex)} of {entityIndex}");
                Removed?.Invoke(entityIndex, typeIndex);
            }

            private Pairing Get(int entityIndex, int typeIndex) {
                if (!Components.TryGetValue((entityIndex, typeIndex), out var pairing)) {
                    Components[(entityIndex, typeIndex)] = pairing = new Pairing();
                }
                return pairing;
            }

            public void AssertMatches(World world, string name) {
                Assert.That(Lifecycle.Errors, Is.Empty, $"{name}: created/destroyed");
                foreach (var pair in Components) {
                    Assert.That(pair.Value.Errors, Is.Empty, $"{name}: added/removed");
                    var (entityIndex, typeIndex) = pair.Key;
                    bool has = world._alive[entityIndex] && world.HasComponentBit(entityIndex, typeIndex);
                    Assert.That(pair.Value.Count == 1, Is.EqualTo(has),
                        $"{name}: what it heard last of {ComponentType.NameOf(typeIndex)} of {entityIndex} (log: {string.Join(", ", Log)})");
                }
            }
        }

        [Test]
        public void WorldListeners_FirstRemovesTheComponentOnAdded_TheSecondHearsOfNeither() {
            var world = new World();
            var entity = world.CreateEntity(new Health());
            int position = ComponentType<Position>.Index;
            var first = new PairedWorldLog();
            var second = new PairedWorldLog();
            first.Added = (e, t) => {
                if (t == position) {
                    world.Pool<Position>().Remove(e);
                }
            };
            world.AddEventListener(first);
            world.AddEventListener(second);

            world.Add(entity, new Position());

            Assert.That(world.Has<Position>(entity), Is.False, "the entity does not have the component");
            Assert.That(first.Log, Is.EqualTo(new[] { "added", "removed" }));
            Assert.That(second.Log, Is.Empty, "the second listener hears of neither the Add nor the removal");
            first.AssertMatches(world, "first");
        }

        [Test]
        public void WorldListeners_FirstAddsTheComponentBackOnRemoved_TheSecondHearsOfNeither() {
            var world = new World();
            var entity = world.CreateEntity(new Health());
            world.Add(entity, new Position());
            int position = ComponentType<Position>.Index;
            var first = new PairedWorldLog();
            var second = new PairedWorldLog();
            bool armed = true;
            first.Removed = (e, t) => {
                if (t == position && armed) {
                    armed = false;
                    world.Pool<Position>().Add(e, new Position());
                }
            };
            world.AddEventListener(first);
            world.AddEventListener(second);

            world.Remove<Position>(entity);

            Assert.That(world.Has<Position>(entity), Is.True, "the entity has the component again");
            Assert.That(first.Log, Is.EqualTo(new[] { "removed", "added" }));
            Assert.That(second.Log, Is.Empty, "the second listener hears of neither the removal nor the new component");
        }

        // Reported: the counting second world listener drifted from the pool's count (DeterministicProbes).
        [Test]
        public void WorldListeners_ListenerRemovesTheComponentOnAdded_EveryListenerCountsAsThePool() {
            var world = new World();
            var entity = world.CreateEntity(new Health());
            int position = ComponentType<Position>.Index;
            var listeners = new[] { new PairedWorldLog(), new PairedWorldLog(), new PairedWorldLog() };
            listeners[1].Added = (e, t) => {
                if (t == position) {
                    world.Pool<Position>().Remove(e);
                }
            };
            foreach (var listener in listeners) {
                world.AddEventListener(listener);
            }

            world.Add(entity, new Position());

            for (int i = 0; i < listeners.Length; i++) {
                listeners[i].AssertMatches(world, "listener " + i);
            }
            Assert.That(listeners[0].Log, Is.EqualTo(new[] { "added", "removed" }), "the first heard of both, in order");
            Assert.That(listeners[2].Log, Is.Empty, "the last heard of neither");
        }

        // A filter listener removes the component while it is being added, before any world listener
        // heard of the Add: the world listeners hear of neither.
        [Test]
        public void WorldListeners_FilterListenerUndoesTheAdd_WorldListenersHearOfNeither() {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var undo = new FilterLog();
            undo.Added = e => world.Pool<Position>().Remove(e);
            filter.AddListener(undo);
            var entity = world.CreateEntity(new Health());
            var log = new PairedWorldLog();
            world.AddEventListener(log);

            world.Add(entity, new Position());

            Assert.That(world.Has<Position>(entity), Is.False);
            Assert.That(log.Log, Is.Empty, "no OnComponentRemoved for a component the world listeners never heard of");
            log.AssertMatches(world, "world listener");
        }

        // A filter listener of the new entity's component destroys it while CreateEntity (or CopyEntity)
        // adds it: no world listener heard of the entity, and none hears of it going.
        [Test]
        public void WorldListeners_EntityDestroyedWhileItIsCreated_HearNothingOfIt([Values] bool copy) {
            var world = new World();
            var source = copy ? world.CreateEntity(new Health()) : default;
            var filter = world.Filter().Inc<Health>().Exc<Frozen>().End();
            bool armed = true;
            var destroyer = new FilterLog();
            destroyer.Added = e => {
                if (armed) {
                    armed = false;
                    world.DestroyEntity(world.GetEntity(e));
                }
            };
            filter.AddListener(destroyer);
            var log = new PairedWorldLog();
            world.AddEventListener(log);

            var entity = copy ? world.CopyEntity(source) : world.CreateEntity(new Health());

            Assert.That(world.IsAlive(entity), Is.False, "test setup: the filter listener destroyed the new entity");
            Assert.That(log.Log, Is.Empty, "no event of an entity the world listeners never heard of");
            log.AssertMatches(world, "world listener");
        }

        [Test]
        public void WorldListeners_FirstDestroysTheEntityOnCreated_TheSecondGetsNoCreatedAfterTheDestroyed() {
            var world = new World();
            var first = new PairedWorldLog();
            var second = new PairedWorldLog();
            first.Created = e => world.DestroyEntity(world.GetEntity(e));
            world.AddEventListener(first);
            world.AddEventListener(second);

            var entity = world.CreateEntity(new Position());

            Assert.That(world.IsAlive(entity), Is.False, "the first listener destroyed the entity");
            Assert.That(first.Log, Is.EqualTo(new[] { "added", "created", "destroyed", "removed" }));
            Assert.That(second.Log, Is.EqualTo(new[] { "added", "removed" }),
                "the second hears of the component coming and going, and of neither the creation nor the destroy");
            first.AssertMatches(world, "first");
            second.AssertMatches(world, "second");
        }

        // ------------------------------------------------------------------ second review: listeners that change

        // A listener hears the changes that happen after it subscribed, alternately. Reported: when the
        // listeners changed during a notification and a nested change was nested in it twice (an undo
        // that is undone), the inner one took the listeners that had not been told yet for listeners
        // subscribed since, and the second listener heard OnComponentAdded twice.
        [Test]
        public void WorldListeners_ListenersChangeAndTheUndoIsUndone_NoListenerHearsTheSameChangeTwice([Values] bool subscribe) {
            var world = new World();
            var entity = world.CreateEntity(new Health());
            int position = ComponentType<Position>.Index;
            var first = new PairedWorldLog();
            var second = new PairedWorldLog();
            var other = new PairedWorldLog();
            var late = new PairedWorldLog();
            int step = 0;
            first.Added = (e, t) => {
                if (t == position && step == 0) {
                    step = 1;
                    if (subscribe) {
                        world.AddEventListener(late);
                    } else {
                        world.RemoveEventListener(other);
                    }
                    world.Pool<Position>().Remove(e);
                }
            };
            first.Removed = (e, t) => {
                if (t == position && step == 1) {
                    step = 2;
                    world.Pool<Position>().Add(e, new Position());
                }
            };
            world.AddEventListener(first);
            world.AddEventListener(second);
            world.AddEventListener(other);

            world.Add(entity, new Position());

            Assert.That(world.Has<Position>(entity), Is.True);
            first.AssertMatches(world, "first");
            second.AssertMatches(world, "second");
            Assert.That(second.Log, Is.EqualTo(new[] { "added" }), "the second hears once that the entity has the component");
            // The late listener subscribed while the entity had the component; the removal and the Add that
            // undid it both came before its turn: it hears of neither, and still believes what is true.
            Assert.That(late.Log, Is.Empty, "a listener subscribed after the Add hears nothing of the undo that was undone");
        }

        [Test]
        public void FilterListeners_ListenersChangeAndTheUndoIsUndone_NoListenerHearsTheSameChangeTwice([Values] bool subscribe) {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            var first = new PairedFilterLog();
            var second = new PairedFilterLog();
            var other = new PairedFilterLog();
            var late = new PairedFilterLog();
            int step = 0;
            first.Added = e => {
                if (step == 0) {
                    step = 1;
                    if (subscribe) {
                        filter.AddListener(late);
                    } else {
                        filter.RemoveListener(other);
                    }
                    world.Pool<Position>().Remove(e);
                }
            };
            first.Removed = e => {
                if (step == 1) {
                    step = 2;
                    world.Pool<Position>().Add(e, new Position());
                }
            };
            filter.AddListener(first);
            filter.AddListener(second);
            filter.AddListener(other);

            world.Add(entity, new Position());

            string e0 = entity.Index.ToString();
            first.AssertMatches(filter, "first");
            second.AssertMatches(filter, "second");
            Assert.That(second.Log, Is.EqualTo(new[] { "added " + e0 }));
            Assert.That(late.Log, Is.Empty, "a listener subscribed after the entry hears nothing of the undo that was undone");
        }

        // Reported (R1s): a one-shot consumer unsubscribes itself and removes the component it is told
        // was added; a keeper adds it back. The listeners after them hear the Add once.
        [Test]
        public void WorldListeners_OneShotConsumerAndKeeper_TheOthersHearTheAddOnce() {
            var world = new World();
            var entity = world.CreateEntity(new Health());
            int position = ComponentType<Position>.Index;
            var keeper = new PairedWorldLog();
            var consumer = new PairedWorldLog();
            var third = new PairedWorldLog();
            var fourth = new PairedWorldLog();
            bool kept = false;
            keeper.Removed = (e, t) => {
                if (t == position && !kept) {
                    kept = true;
                    world.Pool<Position>().Add(e, new Position());
                }
            };
            consumer.Added = (e, t) => {
                if (t == position) {
                    world.RemoveEventListener(consumer);
                    world.Pool<Position>().Remove(e);
                }
            };
            world.AddEventListener(keeper);
            world.AddEventListener(consumer);
            world.AddEventListener(third);
            world.AddEventListener(fourth);

            world.Add(entity, new Position());

            Assert.That(world.Has<Position>(entity), Is.True);
            keeper.AssertMatches(world, "keeper");
            third.AssertMatches(world, "third");
            fourth.AssertMatches(world, "fourth");
            Assert.That(third.Log, Is.EqualTo(new[] { "added" }));
        }

        // Reported (R3, R3b, R6): a world listener that a filter listener subscribes while the filters
        // are updated is not told of the change in progress (it happened before it subscribed), only of
        // the changes after it; it used to hear the same change twice when the filter listener also
        // undid and redid it. Also with no world listener before (no notification was begun then).
        [Test]
        public void WorldListeners_SubscribedDuringTheFilterUpdate_HearOnlyTheChangesAfterIt([Values] bool listenerBefore, [Values] bool remove) {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            if (remove) {
                world.Add(entity, new Position());
            }
            if (listenerBefore) {
                world.AddEventListener(new PairedWorldLog());
            }
            var late = new PairedWorldLog();
            var redo = new FilterLog();
            bool done = false;
            void Redo(int e) {
                if (done) {
                    return;
                }
                done = true;
                world.AddEventListener(late);
                if (remove) {
                    world.Pool<Position>().Add(e, new Position());
                    world.Pool<Position>().Remove(e);
                } else {
                    world.Pool<Position>().Remove(e);
                    world.Pool<Position>().Add(e, new Position());
                }
            }
            if (remove) {
                redo.Removed = Redo;
            } else {
                redo.Added = Redo;
            }
            filter.AddListener(redo);

            if (remove) {
                world.Remove<Position>(entity);
            } else {
                world.Add(entity, new Position());
            }

            Assert.That(late.Log, Is.EqualTo(remove ? new[] { "added", "removed" } : new[] { "removed", "added" }),
                "the undo and the redo, and not the change in progress a second time");
        }

        // Reported (R5a, R5b): a listener destroys the entity whose component's removal it is told about
        // and creates a replacement with that component, which takes the slot. That ended the removal's
        // notification: the listeners after it never heard the old component go and then heard the new
        // one come. They are now told of the removal when the slot is handed out, before the new
        // entity's events; the slot is the one the replacement gets without listeners too.
        [Test]
        public void WorldListeners_ListenerReplacesTheEntityDuringARemoval_EveryListenerHearsTheRemoval([Values] bool fromFilterListener) {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entity = world.CreateEntity(new Health());
            world.Add(entity, new Position());
            int position = ComponentType<Position>.Index;
            var first = new PairedWorldLog();
            var second = new PairedWorldLog();
            first.Components[(entity.Index, position)] = new Pairing { Count = 1 };
            second.Components[(entity.Index, position)] = new Pairing { Count = 1 };
            first.Components[(entity.Index, ComponentType<Health>.Index)] = new Pairing { Count = 1 };
            second.Components[(entity.Index, ComponentType<Health>.Index)] = new Pairing { Count = 1 };
            first.Lifecycle.Count = 1;
            second.Lifecycle.Count = 1;
            Entity replacement = default;
            bool done = false;
            void Replace(int e) {
                if (done) {
                    return;
                }
                done = true;
                world.DestroyEntity(world.GetEntity(e));
                replacement = world.CreateEntity(new Position());
            }
            if (fromFilterListener) {
                filter.AddListener(new FilterLog { Removed = Replace });
            } else {
                first.Removed = (e, t) => {
                    if (t == position) {
                        Replace(e);
                    }
                };
            }
            world.AddEventListener(first);
            world.AddEventListener(second);

            world.Remove<Position>(entity);

            Assert.That(replacement.Index, Is.EqualTo(entity.Index), "the replacement takes the slot, as without listeners");
            Assert.That(world.IsAlive(replacement), Is.True);
            first.AssertMatches(world, "first");
            second.AssertMatches(world, "second");
            int removed = second.Log.IndexOf("removed");
            Assert.That(removed, Is.GreaterThanOrEqualTo(0), "the second hears the old entity's component go");
            Assert.That(second.Log.LastIndexOf("added"), Is.GreaterThan(second.Log.LastIndexOf("removed")),
                "before the replacement's component comes (log: " + string.Join(", ", second.Log) + ")");
        }

        // OnEntityCreated goes to the listeners subscribed when it is sent, also to one that a listener
        // of the new entity's component subscribed while the component was added (as without a world
        // listener before), and the late listener's events stay paired when the entity is then destroyed.
        [Test]
        public void WorldListeners_SubscribedWhileTheEntityIsCreated_HearItsCreation() {
            var world = new World();
            world.AddEventListener(new PairedWorldLog());
            var late = new PairedWorldLog();
            var subscriber = new TypedListener<Position>();
            subscriber.Added = e => {
                if (late.Log.Count == 0) {
                    world.AddEventListener(late);
                }
            };
            world.Pool<Position>().AddListener(subscriber);

            var entity = world.CreateEntity(new Position());
            world.DestroyEntity(entity);

            Assert.That(late.Log, Is.EqualTo(new[] { "created", "destroyed", "removed" }));
            Assert.That(late.Lifecycle.Errors, Is.Empty);
        }

        // Reported (D1): which slot and handle an entity gets must not depend on listeners. A passive
        // world listener used to change the slot of a replacement created by a filter listener during a
        // removal (the slot was held back while world listeners were told).
        [Test]
        public void CreateEntity_DuringANotification_GetsTheSameHandleWithAndWithoutWorldListeners([Values] bool fromWorldListener) {
            Entity Run(bool passive) {
                var world = new World();
                var filter = world.Filter().Inc<Position>().End();
                world.CreateEntity(new Health());
                var entity = world.CreateEntity(new Health());
                world.Add(entity, new Position());
                world.CreateEntity(new Health());
                Entity replacement = default;
                bool done = false;
                void Replace(int e) {
                    if (!done) {
                        done = true;
                        world.DestroyEntity(world.GetEntity(e));
                        replacement = world.CreateEntity(new Position());
                    }
                }
                if (fromWorldListener) {
                    world.AddEventListener(new PairedWorldLog { Removed = (e, t) => Replace(e) });
                } else {
                    filter.AddListener(new FilterLog { Removed = Replace });
                }
                if (passive) {
                    world.AddEventListener(new PairedWorldLog());
                    world.AddEventListener(new PairedWorldLog());
                }
                world.Remove<Position>(entity);
                return replacement;
            }

            Assert.That(Run(true), Is.EqualTo(Run(false)), "the replacement's handle with passive world listeners and without");
        }

        // Reported (R7): a world listener subscribed while an entity is made (by a listener of its
        // component) that then destroys it heard OnEntityDestroyed without OnEntityCreated. Also when no
        // world listener was there before.
        [Test]
        public void WorldListeners_SubscribedWhileTheEntityIsCreatedAndItIsDestroyed_HearNeitherCreatedNorDestroyed([Values] bool listenerBefore) {
            var world = new World();
            if (listenerBefore) {
                world.AddEventListener(new PairedWorldLog());
            }
            var late = new PairedWorldLog();
            var subscriber = new TypedListener<Position>();
            subscriber.Added = e => {
                world.AddEventListener(late);
                world.DestroyEntity(world.GetEntity(e));
            };
            world.Pool<Position>().AddListener(subscriber);

            var entity = world.CreateEntity(new Position());

            Assert.That(world.IsAlive(entity), Is.False);
            Assert.That(late.Log, Has.None.EqualTo("destroyed").And.None.EqualTo("created"), "log: " + string.Join(", ", late.Log));
            world.RemoveEventListener(late);
            var next = world.CreateEntity(new Health());
            world.DestroyEntity(next);
            Assert.That(late.Log, Has.None.EqualTo("destroyed"), "it hears nothing once unsubscribed");
        }

        // Reported (R7b): CreateEntity of e0 with no world listener; a filter listener of it creates e1,
        // whose filter listener subscribes a world listener and destroys e0, still not announced. The
        // world listener heard OnEntityDestroyed of e0, whose OnEntityCreated never comes.
        [Test]
        public void WorldListeners_OuterUnannouncedEntityDestroyedDuringAnInnerCreation_NoDestroyed() {
            TouchTypesInOrder();
            var world = new World();
            var outerFilter = world.Filter().Inc<First>().End();
            var innerFilter = world.Filter().Inc<Second>().End();
            var late = new PairedWorldLog();
            int outer = -1;
            bool createdInner = false;
            bool destroyedOuter = false;
            outerFilter.AddListener(new FilterLog {
                Added = e => {
                    if (!createdInner) {
                        createdInner = true;
                        outer = e;
                        world.CreateEntity(new Second());
                    }
                }
            });
            innerFilter.AddListener(new FilterLog {
                Added = e => {
                    if (!destroyedOuter) {
                        destroyedOuter = true;
                        world.AddEventListener(late);
                        world.DestroyEntity(world.GetEntity(outer));
                    }
                }
            });

            var entity = world.CreateEntity(new First());

            Assert.That(world.IsAlive(entity), Is.False, "test setup: the outer entity was destroyed while it was made");
            // It hears the inner entity's creation (it subscribed before that OnEntityCreated was sent).
            Assert.That(late.Log, Has.None.EqualTo("destroyed"), "log: " + string.Join(", ", late.Log));
        }

        // Reported (C1): CopyEntity checked its source before the world listeners still to be told of a
        // removal in the slot it hands out were told; one of them destroyed the source, and the copy was
        // left alive without components. The source is checked after them: CopyEntity of a source
        // destroyed that way is CopyEntity of a dead source.
        [Test]
        public void CopyEntity_SourceDestroyedByAListenerToldBeforeTheCopyTakesItsSlot_IsACopyOfADeadSource() {
            TouchTypesInOrder();
            var world = new World();
            var entity = world.CreateEntity(new First());
            world.Add(entity, new Third());
            var source = world.CreateEntity(new Second { V = 5 });
            int first = ComponentType<First>.Index;
            Entity copy = default;
            Exception thrown = null;
            bool copied = false;
            bool destroyedSource = false;
            world.AddEventListener(new PairedWorldLog {
                Removed = (e, t) => {
                    if (t == first && !copied) {
                        copied = true;
                        world.DestroyEntity(entity);
                        try {
                            copy = world.CopyEntity(source);
                        } catch (InvalidOperationException e2) {
                            thrown = e2;
                        }
                    }
                }
            });
            world.AddEventListener(new PairedWorldLog {
                Removed = (e, t) => {
                    if (t == first && e == entity.Index && !destroyedSource) {
                        destroyedSource = true;
                        world.DestroyEntity(source);
                    }
                }
            });

            world.Remove<First>(entity);

            Assert.That(destroyedSource, Is.True, "test setup: the second listener destroyed the source");
#if KENSEI_DEBUG
            Assert.That(thrown, Is.Not.Null, "KENSEI_DEBUG: CopyEntity of a dead source throws");
#else
            Assert.That(thrown, Is.Null);
            Assert.That(copy, Is.EqualTo(Entity.Null), "CopyEntity of a dead source returns Entity.Null");
#endif
            Assert.That(world.EntityCount, Is.EqualTo(0), "no entity without components is left");
            WorldInvariants.AssertConsistent(world, "after the copy of a source destroyed meanwhile");
        }

        // ------------------------------------------------------------------ second review: orphans and snapshots

        private sealed class ThrowOnRemoved<T> : IComponentListener<T> where T : struct, IComponent {
            public bool Armed = true;

            public void OnAdded(int entityIndex, ref T component) {
            }

            public void OnRemoved(int entityIndex, ref T component) {
                if (Armed) {
                    Armed = false;
                    throw new InvalidOperationException("listener failed");
                }
            }
        }

        // Reported (O1, O2): after an interrupted destroy left Second orphaned, a new entity in that
        // slot joined an owning group through the orphan (a pool's Has answered for it), and a
        // CreateEntity with Second threw "already has" after it had made the slot alive. The slot is no
        // longer handed out until Clear.
        [Test]
        public void CreateEntity_AfterAnInterruptedDestroy_TheOrphanSlotIsNotReused() {
            TouchTypesInOrder();
            var world = new World();
            var group = world.Group<Second, Third>();
            world.Pool<Second>().AddListener(new ThrowOnRemoved<Second>());
            var entity = world.CreateEntity(new Second());
            Assert.That(() => world.DestroyEntity(entity), Throws.InvalidOperationException, "test setup: the destroy is interrupted");
            Assert.That(world.Pool<Second>().Has(entity.Index), Is.True, "test setup: Second is orphaned");

            var withThird = world.CreateEntity(new First());
            world.Add(withThird, new Third());
            Assert.That(withThird.Index, Is.Not.EqualTo(entity.Index));
            Assert.That(group.Count, Is.EqualTo(0), "no entity has both owned components");

            int count = world.EntityCount;
            var withSecond = world.CreateEntity(new Second());
            Assert.That(world.EntityCount, Is.EqualTo(count + 1));
            Assert.That(world.Has<Second>(withSecond), Is.True);
            Assert.That(world.GetComponentCount(withSecond), Is.EqualTo(1));
        }

        // Reported (S2): Save of a world with orphans wrote them, and Load put them on a free slot,
        // where the next entity inherited them. Save writes the components of live entities only.
        [Test]
        public void Save_OfAWorldWithOrphans_LeavesThemOut() {
            TouchTypesInOrder();
            var world = new World();
            world.Pool<Second>().AddListener(new ThrowOnRemoved<Second>());
            var keeper = world.CreateEntity(new First { V = 1 });
            var entity = world.CreateEntity(new Second { V = 2 });
            world.Add(entity, new Third { V = 3 });
            Assert.That(() => world.DestroyEntity(entity), Throws.InvalidOperationException, "test setup: the destroy is interrupted");
            var serializer = new WorldSerializer();
            var stream = Save(world, serializer);

            var loaded = new World();
            serializer.Load(loaded, stream);

            Assert.That(loaded.EntityCount, Is.EqualTo(1));
            Assert.That(loaded.Pool<Second>().Count, Is.EqualTo(0), "the orphan is not restored");
            Assert.That(loaded.Get<First>(keeper).V, Is.EqualTo(1));
            WorldInvariants.AssertConsistent(loaded, "after loading a world saved with orphans");
            var next = loaded.CreateEntity(new First());
            Assert.That(loaded.GetComponentCount(next), Is.EqualTo(1), "the next entity inherits nothing");
        }

        // Reported (S3): Save called by a listener of a DestroyEntity counted the dying entity
        // (EntityCount) but did not list it, and wrote its components: Load threw. The world is saved
        // without the entity being destroyed, and its slot is free in the loaded world, on top, where
        // the destroy puts it in the saved one.
        [Test]
        public void Save_FromAListenerOfDestroyEntity_SavesTheWorldWithoutThatEntity() {
            TouchTypesInOrder();
            var world = new World();
            var keeper = world.CreateEntity(new First { V = 1 });
            var dying = world.CreateEntity(new Second { V = 2 });
            world.Add(dying, new Third { V = 3 });
            var serializer = new WorldSerializer();
            MemoryStream stream = null;
            world.AddEventListener(new DestroyedSaver { Save = () => stream = Save(world, serializer) });

            world.DestroyEntity(dying);

            var loaded = new World();
            Assert.That(() => serializer.Load(loaded, stream), Throws.Nothing);
            Assert.That(loaded.EntityCount, Is.EqualTo(1));
            Assert.That(loaded.IsAlive(dying), Is.False);
            Assert.That(loaded.Pool<Second>().Count + loaded.Pool<Third>().Count, Is.EqualTo(0), "none of its components");
            Assert.That(loaded.Get<First>(keeper).V, Is.EqualTo(1));
            WorldInvariants.AssertConsistent(loaded, "after loading a world saved during a destroy");
            Assert.That(loaded.CreateEntity(new First()), Is.EqualTo(world.CreateEntity(new First())),
                "the next entity takes the same slot, with the same handle, in both worlds");
        }

        // Reported (S6): Save called by a listener of the removal of an entity's last component saved the
        // entity, alive and without components until the auto-destroy that follows; after Load it stayed
        // alive with none. It is not saved, and its slot is free in the loaded world as in the saved one.
        [Test]
        public void Save_DuringTheRemovalOfTheLastComponent_DoesNotSaveTheEntity() {
            TouchTypesInOrder();
            var world = new World();
            var keeper = world.CreateEntity(new First { V = 1 });
            var last = world.CreateEntity(new Second { V = 2 });
            var serializer = new WorldSerializer();
            MemoryStream stream = null;
            // A world listener: OnComponentRemoved comes after the removal, before the auto-destroy.
            world.AddEventListener(new WorldLog { Removed = (e, t) => stream ??= Save(world, serializer) });

            world.Remove<Second>(last);

            var loaded = new World();
            serializer.Load(loaded, stream);
            Assert.That(loaded.EntityCount, Is.EqualTo(1));
            Assert.That(loaded.IsAlive(last), Is.False);
            WorldInvariants.AssertConsistent(loaded, "after loading a world saved inside the removal of a last component");
            Assert.That(loaded.CreateEntity(new First()), Is.EqualTo(world.CreateEntity(new First())));
            Assert.That(loaded.Get<First>(keeper).V, Is.EqualTo(1));
        }

        // Reported (Q1): a slot kept off the free list (orphans of an interrupted destroy) was saved as
        // free, and the loaded world reused it at once while the saved world would not before Clear.
        [Test]
        public void Save_OfAWorldWithAKeptSlot_TheLoadedWorldKeepsItOffTheFreeListToo() {
            TouchTypesInOrder();
            var world = new World();
            world.Pool<Second>().AddListener(new ThrowOnRemoved<Second>());
            world.CreateEntity(new First());
            var broken = world.CreateEntity(new Second());
            var other = world.CreateEntity(new First());
            world.DestroyEntity(other);
            Assert.That(() => world.DestroyEntity(broken), Throws.InvalidOperationException, "test setup: the destroy is interrupted");
            var serializer = new WorldSerializer();
            var stream = Save(world, serializer);

            var loaded = new World();
            serializer.Load(loaded, stream);
            // And once more from the loaded world: the slot stays kept.
            var again = new World();
            serializer.Load(again, Save(loaded, serializer));

            for (int i = 0; i < 3; i++) {
                var inSaved = world.CreateEntity(new First());
                Assert.That(loaded.CreateEntity(new First()), Is.EqualTo(inSaved), "entity " + i);
                Assert.That(again.CreateEntity(new First()), Is.EqualTo(inSaved), "entity " + i + " after a second round trip");
            }
            loaded.Clear();
            Assert.That(loaded.CreateEntity(new First()).Index, Is.EqualTo(0), "Clear frees the kept slot");
        }

        private sealed class DestroyedSaver : IWorldEventListener {
            public Action Save;

            public void OnEntityCreated(int entityIndex) {
            }

            public void OnEntityDestroyed(int entityIndex) {
                Save?.Invoke();
                Save = null;
            }

            public void OnComponentAdded(int entityIndex, int typeIndex) {
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) {
            }
        }

        // ------------------------------------------------------------------ change counter

        private static void SetChangeVersion(World world, int value) {
            typeof(World).GetField("_changeVersion", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(world, value);
        }

        // Moves the counter forward to `value` as writes would, without making two billion of them: it
        // jumps from one point where the world ages the stored versions to the next and lets one write
        // (MarkChanged of `scratch`) cross each, so no stored version is ever older than a run allows.
        private static void AdvanceChangeVersion(World world, ComponentPool<Health> pool, Entity scratch, int value) {
            int period = World.ChangeVersionAgingPeriod;
            for (long point = ((long)world.ChangeVersion / period + 1) * period; point <= value; point += period) {
                SetChangeVersion(world, (int)point - 1);
                pool.MarkChanged(scratch.Index);
            }
            if (world.ChangeVersion < value) {
                SetChangeVersion(world, value);
            }
        }

        [Test]
        public void ChangedSince_WhenTheCounterPassesIntMaxValue_StillSeesTheChange() {
            var world = new World();
            var pool = world.Pool<Health>();
            pool.TrackChanges();
            var old = world.CreateEntity(new Health());
            var hot = world.CreateEntity(new Health());
            var scratch = world.CreateEntity(new Health());
            AdvanceChangeVersion(world, pool, scratch, int.MaxValue - 1);

            int bookmark = world.ChangeVersion;
            pool.Modify(hot.Index).Value = 2;
            pool.Modify(hot.Index).Value = 3;
            Assert.That(pool.ChangedSince(hot.Index, bookmark), Is.True, "a component written after the bookmark is changed, across the wrap of the counter");
            Assert.That(pool.ChangedSince(old.Index, bookmark), Is.False, "a component written long before the bookmark is not");

            bookmark = world.ChangeVersion;
            Assert.That(pool.ChangedSince(hot.Index, bookmark), Is.False, "nothing was written after the new bookmark");
            Assert.That(pool.ChangedSince(old.Index, bookmark), Is.False,
                "a component written before the wrap must not look changed against a bookmark taken after it");

            pool.MarkChanged(old.Index);
            Assert.That(pool.ChangedSince(old.Index, bookmark), Is.True, "tracking goes on after the wrap");
            Assert.That(pool.ChangedSince(hot.Index, bookmark), Is.False, "and only for what was written");
        }

        [Test]
        public void ChangedSince_ComponentUntouchedForBillionsOfWrites_NeverLooksChanged() {
            var world = new World();
            var pool = world.Pool<Health>();
            pool.TrackChanges();
            var old = world.CreateEntity(new Health());
            var hot = world.CreateEntity(new Health());
            var scratch = world.CreateEntity(new Health());

            // Three turns of the counter. Around every point where the stored versions are aged, and
            // around the wrap, a bookmark is taken and one component is written.
            int period = World.ChangeVersionAgingPeriod;
            for (int turn = 0; turn < 3; turn++) {
                for (long point = period; point <= int.MaxValue + 1L; point += period) {
                    int before = (int)Math.Min(point, int.MaxValue) - 2;
                    if (world.ChangeVersion < before) {
                        AdvanceChangeVersion(world, pool, scratch, before);
                    }
                    for (int i = 0; i < 5; i++) {
                        int bookmark = world.ChangeVersion;
                        Assert.That(pool.ChangedSince(old.Index, bookmark), Is.False,
                            $"turn {turn}, counter {bookmark}: a component nobody wrote must not look changed");
                        pool.MarkChanged(hot.Index);
                        Assert.That(pool.ChangedSince(hot.Index, bookmark), Is.True,
                            $"turn {turn}, counter {bookmark}: the written component is changed");
                        Assert.That(pool.ChangedSince(old.Index, bookmark), Is.False,
                            $"turn {turn}, counter {bookmark}: the other one is not");
                    }
                }
            }
        }

        [Test]
        public void ChangedSince_BookmarkOfAFreshWorld_MeansEverything_AlsoAfterTheWrap() {
            var world = new World();
            var pool = world.Pool<Health>();
            pool.TrackChanges();
            var entity = world.CreateEntity(new Health());
            var scratch = world.CreateEntity(new Health());
            Assert.That(pool.ChangedSince(entity.Index, 0), Is.True, "against the bookmark of a fresh world everything is changed");

            AdvanceChangeVersion(world, pool, scratch, int.MaxValue - 1);
            pool.MarkChanged(scratch.Index);
            pool.MarkChanged(scratch.Index);
            pool.MarkChanged(scratch.Index);

            Assert.That(world.ChangeVersion, Is.GreaterThan(0), "the counter stays positive: 0 never names a write");
            Assert.That(pool.ChangedSince(entity.Index, 0), Is.True, "a system that starts with bookmark 0 still sees every component after the wrap");
            Assert.That(pool.ChangedSince(scratch.Index, 0), Is.True, "and the ones written after it");
        }

        private struct ModifyJob : IRangeJob {
            public ComponentPool<Health> Pool;
            public int[] Entities;

            public void Execute(int start, int end) {
                for (int i = start; i < end; i++) {
                    Pool.Modify(Entities[i]).Value++;
                }
            }
        }

        // Reported: Modify in ParallelRunner jobs past the first wrap lost changes. The counter is not
        // incremented atomically, so a worker can leave it below versions others handed out; those
        // looked a whole turn old, to ChangedSince and to the aging, which several workers could run at
        // once. Also across the first wrap itself, where the versions of the new turn must not meet the
        // aging of the old one. Every component a job modified is changed since a bookmark taken before.
        [Test]
        public void ChangedSince_ModifyInParallelJobs_AcrossTheWrapAndAgingPoints_LosesNoChange([Values(0, 1, 2)] int mode) {
            const int count = 60_000;
            using var runner = new ParallelRunner(Math.Max(2, Environment.ProcessorCount - 1));
            for (int round = 0; round < 4; round++) {
                var world = new World();
                var pool = world.Pool<Health>();
                pool.TrackChanges();
                var entities = new int[count];
                for (int i = 0; i < count; i++) {
                    entities[i] = world.CreateEntity(new Health()).Index;
                }
                var scratch = world.CreateEntity(new Health());
                // 0: the job crosses the first wrap; 1: after it, no aging point; 2: it crosses an aging point.
                if (mode == 0) {
                    SetChangeVersion(world, int.MaxValue - count / 3);
                } else {
                    AdvanceChangeVersion(world, pool, scratch, int.MaxValue - 10);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    pool.MarkChanged(scratch.Index);
                    AdvanceChangeVersion(world, pool, scratch, mode == 1 ? (3 << 29) - (1 << 28) : (3 << 29) - count / 3);
                }
                int bookmark = world.ChangeVersion;
                runner.Run(new ModifyJob { Pool = pool, Entities = entities }, count, 256);

                int lost = 0;
                for (int i = 0; i < count; i++) {
                    if (!pool.ChangedSince(entities[i], bookmark)) {
                        lost++;
                    }
                }
                Assert.That(lost, Is.EqualTo(0), $"round {round}: components modified by the job but not changed since the bookmark");
            }
        }

        [Test]
        public void ChangedSince_BeforeTheFirstWrap_ComparesAsBefore() {
            var world = new World();
            var pool = world.Pool<Health>();
            pool.TrackChanges();
            var entity = world.CreateEntity(new Health());

            Assert.That(pool.ChangedSince(entity.Index, -1), Is.True, "a negative bookmark is below every version");
            Assert.That(pool.ChangedSince(entity.Index, int.MinValue), Is.True, "so is int.MinValue");
            Assert.That(pool.ChangedSince(entity.Index, int.MaxValue), Is.False, "a bookmark above the counter is above every version");
        }

        // ------------------------------------------------------------------ CommandBuffer

        [Test]
        public void Playback_CommandsRecordedByAListenerDuringPlayback_AreApplied_PastSixteenNewEntities() {
            var world = new World();
            var buffer = new CommandBuffer();
            var spawner = new TypedListener<First>();
            spawner.Added = e => {
                for (int i = 0; i < 40; i++) {
                    var pending = buffer.CreateEntity(new Second { V = i });
                    buffer.Add(pending, new Third { V = i });
                }
            };
            world.Pool<First>().AddListener(spawner);
            var target = world.CreateEntity(new Health());
            buffer.CreateEntity(new First());
            buffer.Add(target, new Position { X = 7 });

            Assert.That(() => buffer.Playback(world), Throws.Nothing,
                "entities created by commands that a listener records during Playback must not overflow the buffer");

            Assert.That(world.Pool<Second>().Count, Is.EqualTo(40), "every recorded CreateEntity ran");
            Assert.That(world.Pool<Third>().Count, Is.EqualTo(40), "and every command on those pending entities");
            foreach (int e in world.Filter().Inc<Second>().Inc<Third>().End()) {
                Assert.That(world.Pool<Third>().Get(e).V, Is.EqualTo(world.Pool<Second>().Get(e).V), "each pending entity got its own command");
            }
            Assert.That(world.Get<Position>(target).X, Is.EqualTo(7f), "the commands recorded before Playback ran too");
            Assert.That(buffer.Count, Is.EqualTo(0), "Playback cleared the buffer");
        }

        // ------------------------------------------------------------------ OneFrame cleanup of a failing Run

        private sealed class ThrowingSystem : IRunSystem {
            public void Run(World world) {
                throw new InvalidOperationException("system failed");
            }
        }

        [Test]
        public void Run_SystemThrowsAndACleanupThrowsToo_TheSystemsExceptionIsReported_AndTheOtherTypesAreCleaned() {
            TouchTypesInOrder();
            var world = new World();
            var failing = new TypedListener<First>();
            failing.Removed = e => throw new InvalidOperationException("cleanup listener failed");
            world.Pool<First>().AddListener(failing);
            var runner = new SystemsRunner(world)
                .Add(new ThrowingSystem())
                .OneFrame<First>()
                .OneFrame<Second>()
                .OneFrame<Third>();
            runner.Init();
            world.CreateEntity(new First());
            world.CreateEntity(new Second());
            world.CreateEntity(new Third());

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.EqualTo("system failed"),
                "the exception of the system must not be replaced by the one of a cleanup listener");

            Assert.That(world.Pool<Second>().Count, Is.EqualTo(0), "a OneFrame type after the failing cleanup is still cleaned");
            Assert.That(world.Pool<Third>().Count, Is.EqualTo(0), "and the one after it");
            Assert.That(world.Pool<First>().Count, Is.EqualTo(1), "the component whose OnRemoved threw stays, as after any Remove");
            WorldInvariants.AssertConsistent(world, "after a Run whose system and cleanup threw");
        }

        [Test]
        public void Run_ACleanupThrows_TheOtherTypesAreStillCleaned_AndItsExceptionIsReported() {
            TouchTypesInOrder();
            var world = new World();
            var failing = new TypedListener<First>();
            failing.Removed = e => throw new InvalidOperationException("cleanup listener failed");
            world.Pool<First>().AddListener(failing);
            var runner = new SystemsRunner(world)
                .OneFrame<First>()
                .OneFrame<Second>();
            runner.Init();
            world.CreateEntity(new First());
            world.CreateEntity(new Second());

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.EqualTo("cleanup listener failed"),
                "without a failing system the exception of the cleanup is the one Run reports");

            Assert.That(world.Pool<Second>().Count, Is.EqualTo(0), "the OneFrame type after the failing cleanup is still cleaned");
        }

        // ------------------------------------------------------------------ documented behaviour the review asked about

#if KENSEI_DEBUG
        // docs/architecture.md, "Debug validation": foreach releases the iteration guard "on normal exit, break and exceptions".
        [Test]
        public void IterationGuard_IsReleased_WhenTheLoopBodyThrows() {
            var world = new World();
            var filter = world.Filter().Inc<Position>().End();
            var entities = new List<Entity>();
            for (int i = 0; i < 5; i++) {
                entities.Add(world.CreateEntity(new Position()));
            }

            try {
                foreach (int e in filter) {
                    throw new InvalidOperationException("system failed");
                }
            } catch (InvalidOperationException) {
            }

            Assert.That(() => world.DestroyEntity(entities[1]), Throws.Nothing, "no loop runs any more: the removal is legal");
        }
#endif

        private struct CountingJob : IRangeJob {
            public int[] Calls;
            public int Local;

            public void Execute(int start, int end) {
                System.Threading.Interlocked.Increment(ref Calls[0]);
                Local++;
            }
        }

        // IRangeJob: the runner executes one copy of the job; the caller's struct is never written back.
        [Test]
        public void ParallelRunner_CallersJobStruct_IsNotWrittenBack() {
            using var runner = new ParallelRunner(2);
            var job = new CountingJob { Calls = new int[1] };

            runner.Run(job, 10_000, 100);

            Assert.That(job.Calls[0], Is.EqualTo(100), "every chunk ran");
            Assert.That(job.Local, Is.EqualTo(0), "a field the job writes stays in the runner's copy");
        }
    }
}
