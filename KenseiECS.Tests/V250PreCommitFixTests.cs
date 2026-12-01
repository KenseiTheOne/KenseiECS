using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // Findings of the checks before the 2.5.0 commit: PendingEntity as an unmanaged struct and the
    // message of a stale one, the OneFrame cleanup and the world after the removal-during-iteration
    // report, a nested runner whose class implements IDestroySystem.Destroy again, World.Destroy when
    // Clear rethrows, the first exception of a listener that throws twice, and a typed listener
    // subscribed while its component is being added.
    [TestFixture]
    public class V250PreCommitFixTests {
        private struct Plain : IComponent {
            public int V;
        }

        private struct Other : IComponent {
            public int V;
        }

        private struct Tag : IComponent {
        }

        private struct Resetting : IComponent, IAutoReset<Resetting> {
            public int V;
            public static int ThrowFor;
            public static int Calls;

            public void AutoReset(ref Resetting c) {
                Calls++;
                if (c.V == ThrowFor) {
                    throw new InvalidOperationException("reset failed for " + c.V);
                }
                c.V = 0;
            }
        }

        [SetUp]
        public void ResetStatics() {
            Resetting.ThrowFor = -1;
            Resetting.Calls = 0;
        }

        // ------------------------------------------------------------------ PendingEntity is unmanaged

        private static int SizeOfUnmanaged<T>() where T : unmanaged => Unsafe.SizeOf<T>();

        // Compile-time: `stackalloc PendingEntity[n]` and `where T : unmanaged` do not compile for a
        // struct that holds a reference, which PendingEntity did under KENSEI_DEBUG (its buffer).
        [Test]
        public void PendingEntity_IsUnmanaged_InEveryBuild() {
            var world = new World();
            var buffer = new CommandBuffer();
            Span<PendingEntity> pending = stackalloc PendingEntity[4];
            for (int i = 0; i < pending.Length; i++) {
                pending[i] = buffer.CreateEntity(new Plain { V = i });
            }
            for (int i = 0; i < pending.Length; i++) {
                buffer.Add(pending[i], new Other { V = i });
            }
            buffer.Playback(world);

            Assert.That(world.Pool<Other>().Count, Is.EqualTo(4));
            Assert.That(RuntimeHelpers.IsReferenceOrContainsReferences<PendingEntity>(), Is.False);
#if KENSEI_DEBUG
            Assert.That(SizeOfUnmanaged<PendingEntity>(), Is.EqualTo(12), "id, buffer number, recording");
#else
            Assert.That(SizeOfUnmanaged<PendingEntity>(), Is.EqualTo(4), "the id alone");
#endif
        }

#if KENSEI_DEBUG
        [Test]
        public void PendingEntity_OfABufferCreatedLater_IsStillAnotherBuffers() {
            // Buffers are told apart by a number, not by reference: each gets its own.
            var buffers = new CommandBuffer[5];
            var handles = new PendingEntity[5];
            for (int i = 0; i < buffers.Length; i++) {
                buffers[i] = new CommandBuffer();
                handles[i] = buffers[i].CreateEntity(new Plain());
            }
            for (int i = 0; i < buffers.Length; i++) {
                for (int j = 0; j < buffers.Length; j++) {
                    if (i == j) {
                        Assert.That(() => buffers[i].Add(handles[j], new Other()), Throws.Nothing);
                    } else {
                        Assert.That(() => buffers[i].Add(handles[j], new Other()),
                            Throws.InvalidOperationException.With.Message.Contains("another CommandBuffer"));
                    }
                }
            }
        }

        // ------------------------------------------------------------------ what a stale PendingEntity stands for

        // Up to 2.4.0 this reached the entity the Playback had created, by accident: the id was still in
        // the table of resolved entities. It throws now, and the message must not claim that the id
        // names another entity when nothing was recorded since.
        [Test]
        public void StalePending_NothingRecordedSince_ThrowsWithoutClaimingAnotherEntity() {
            var world = new World();
            var buffer = new CommandBuffer();
            var pending = buffer.CreateEntity(new Plain { V = 1 });
            buffer.Playback(world);

            var thrown = Assert.Throws<InvalidOperationException>(() => buffer.Add(pending, new Other()));

            Assert.That(thrown.Message, Does.Contain("Playback or Clear"));
            Assert.That(thrown.Message, Does.Contain("no entity recorded since has its id"));
            Assert.That(thrown.Message, Does.Not.Contain("now names another entity"));
            Assert.That(buffer.Count, Is.EqualTo(0), "the command is not recorded");
        }

        [Test]
        public void StalePending_AnEntityRecordedSinceHasItsId_SaysSo() {
            var world = new World();
            var buffer = new CommandBuffer();
            var pending = buffer.CreateEntity(new Plain { V = 1 });
            buffer.Playback(world);
            buffer.CreateEntity(new Plain { V = 2 });

            var thrown = Assert.Throws<InvalidOperationException>(() => buffer.Add(pending, new Other()));

            Assert.That(thrown.Message, Does.Contain("now names another entity"));
            Assert.That(thrown.Message, Does.Not.Contain("no entity recorded since"));
        }

        [Test]
        public void StalePending_SecondOfTwo_OnlyTheFirstIdWasRecordedSince() {
            var world = new World();
            var buffer = new CommandBuffer();
            buffer.CreateEntity(new Plain { V = 1 });
            var second = buffer.CreateEntity(new Plain { V = 2 });
            buffer.Clear();
            buffer.CreateEntity(new Plain { V = 3 });

            var thrown = Assert.Throws<InvalidOperationException>(() => buffer.DestroyEntity(second));

            Assert.That(thrown.Message, Does.Contain("no entity recorded since has its id"));
            Assert.That(buffer.Count, Is.EqualTo(1));
        }
#else
        // Release does not check: the documented accident of 2.4.0 stays what it was.
        [Test]
        public void StalePending_NothingRecordedSince_Release_ReachesTheEntityOfTheEarlierPlayback() {
            var world = new World();
            var buffer = new CommandBuffer();
            var pending = buffer.CreateEntity(new Plain { V = 1 });
            buffer.Playback(world);
            buffer.Add(pending, new Other { V = 7 });
            buffer.Playback(world);

            var filter = world.Filter().Inc<Plain>().End();
            Assert.That(world.Get<Other>(world.GetEntity(filter.First())).V, Is.EqualTo(7));
        }
#endif

        // ------------------------------------------------------------------ OneFrame cleanup when a removal throws

        private sealed class Body : IRunSystem {
            public Action<World> Action;

            public void Run(World world) => Action?.Invoke(world);
        }

        // AutoReset throws for one component in the middle: that one stays (nothing of its removal
        // was done), every other one is removed, and no AutoReset runs twice.
        [Test]
        public void OneFrameCleanup_AutoResetThrowsInTheMiddle_OnlyThatComponentStays() {
            var world = new World();
            var entities = new List<Entity>();
            for (int i = 0; i < 6; i++) {
                var e = world.CreateEntity(new Plain());
                world.Add(e, new Resetting { V = i + 1 });
                entities.Add(e);
            }
            var runner = new SystemsRunner(world).OneFrame<Resetting>();
            runner.Init();
            Resetting.ThrowFor = 3;

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.EqualTo("reset failed for 3"));

            var pool = world.Pool<Resetting>();
            for (int i = 0; i < 6; i++) {
                Assert.That(pool.Has(entities[i].Index), Is.EqualTo(i == 2), "entity " + i);
            }
            // 6 resets by the first pass over the pool; the plain Remove loop that takes over below
            // the failed one does not reset any component a second time.
            Assert.That(Resetting.Calls, Is.EqualTo(6));
            WorldInvariants.AssertConsistent(world, "after the cleanup that threw");
        }

#if KENSEI_DEBUG
        // The removal-during-iteration report comes from the world's side of a removal, after the
        // component left the pool. The cleanup took it for an AutoReset that threw before anything
        // was removed and skipped the component below; and the report itself left its entity in the
        // iterated filter without the component.
        [TestCase(true)]
        [TestCase(false)]
        public void OneFrameCleanup_IterationGuardReports_EveryComponentIsRemoved_AndFiltersAgree(bool autoReset) {
            var world = new World();
            var filter = autoReset
                ? world.Filter().Inc<Resetting>().Inc<Tag>().End()
                : world.Filter().Inc<Plain>().Inc<Tag>().End();
            var entities = new List<Entity>();
            for (int i = 0; i < 4; i++) {
                var e = world.CreateEntity(new Other());
                if (autoReset) {
                    world.Add(e, new Resetting { V = i + 1 });
                } else {
                    world.Add(e, new Plain { V = i + 1 });
                }
                entities.Add(e);
            }
            // The filter's order is the reverse of the pool's, so the cleanup removes entities the
            // enumerator below has not reached.
            for (int i = 3; i >= 0; i--) {
                world.Add(entities[i], new Tag());
            }
            var runner = new SystemsRunner(world)
                .Add(new Body { Action = _ => { var leaked = filter.GetEnumerator(); leaked.MoveNext(); } });
            if (autoReset) {
                runner.OneFrame<Resetting>();
            } else {
                runner.OneFrame<Plain>();
            }
            runner.Init();

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.Contains("visited twice"));

            Assert.That(autoReset ? world.Pool<Resetting>().Count : world.Pool<Plain>().Count, Is.EqualTo(0),
                "no component is skipped");
            Assert.That(filter.Count, Is.EqualTo(0), "no entity stays in the filter without the component");
            Assert.That(world.EntityCount, Is.EqualTo(4));
            WorldInvariants.AssertConsistent(world, "after the cleanup the iteration guard reported");
        }

        // The report used to be thrown before the entity left the filter: the component was gone from
        // the pool and the mask, the entity still in the filter, the filters after it not updated.
        [Test]
        public void IterationGuardReport_OfARemove_LeavesFiltersThatAgreeWithThePools() {
            var world = new World();
            var iterated = world.Filter().Inc<Plain>().End();
            var after = world.Filter().Inc<Plain>().Inc<Other>().End();
            var without = world.Filter().Inc<Other>().Exc<Plain>().End();
            var entities = new List<Entity>();
            for (int i = 0; i < 4; i++) {
                var e = world.CreateEntity(new Plain { V = i });
                world.Add(e, new Other());
                entities.Add(e);
            }

            Assert.That(() => {
                foreach (int e in iterated) {
                    world.Remove<Plain>(entities[0]);
                }
            }, Throws.InvalidOperationException.With.Message.Contains("visited twice"));

            Assert.That(world.Has<Plain>(entities[0]), Is.False);
            Assert.That(iterated.Contains(entities[0].Index), Is.False, "the entity left the iterated filter");
            Assert.That(after.Contains(entities[0].Index), Is.False, "and the filters after it");
            Assert.That(without.Contains(entities[0].Index), Is.True, "and entered the Exc filter");
            WorldInvariants.AssertConsistent(world, "after the report");
            Assert.That(() => {
                foreach (int e in iterated) {
                }
                world.NextTick();
            }, Throws.Nothing, "the guard is not left held");
        }

        [Test]
        public void IterationGuardReport_OfTheLastComponent_DestroysTheEntity() {
            var world = new World();
            var filter = world.Filter().Inc<Plain>().End();
            var entities = new List<Entity>();
            for (int i = 0; i < 3; i++) {
                entities.Add(world.CreateEntity(new Plain { V = i }));
            }

            Assert.That(() => {
                foreach (int e in filter) {
                    world.Remove<Plain>(entities[0]);
                }
            }, Throws.InvalidOperationException);

            Assert.That(world.IsAlive(entities[0]), Is.False, "an entity without components does not stay alive");
            Assert.That(world.EntityCount, Is.EqualTo(2));
            WorldInvariants.AssertConsistent(world, "after the report");
        }

        // DestroyEntity of an entity with several components: the report interrupts the destroy, whose
        // cleanup then takes the slot out of every filter. That second removal from the iterated
        // filter must not report again from inside the cleanup (the entity count stayed too high).
        [Test]
        public void IterationGuardReport_InsideDestroyEntity_ReleasesTheSlotOnce() {
            var world = new World();
            var filter = world.Filter().Inc<Plain>().End();
            var second = world.Filter().Inc<Other>().End();
            var entities = new List<Entity>();
            for (int i = 0; i < 3; i++) {
                var e = world.CreateEntity(new Plain { V = i });
                world.Add(e, new Other());
                entities.Add(e);
            }

            Assert.That(() => {
                foreach (int e in filter) {
                    world.DestroyEntity(entities[0]);
                }
            }, Throws.InvalidOperationException.With.Message.Contains("visited twice"));

            Assert.That(world.IsAlive(entities[0]), Is.False);
            Assert.That(world.EntityCount, Is.EqualTo(2));
            Assert.That(filter.Contains(entities[0].Index), Is.False);
            Assert.That(second.Contains(entities[0].Index), Is.False);
            Assert.That(filter.Count, Is.EqualTo(2));
            Assert.That(second.Count, Is.EqualTo(2));
            world.Clear();
            WorldInvariants.AssertConsistent(world, "after Clear");
        }
#endif

        // ------------------------------------------------------------------ a nested runner class with its own Destroy

        private sealed class Probe : IInitSystem, IDestroySystem {
            private readonly string _name;
            private readonly List<string> _log;
            public bool Throw;

            public Probe(string name, List<string> log) {
                _name = name;
                _log = log;
            }

            public void Init(World world, SharedData shared) {
            }

            public void Destroy(World world) {
                _log.Add(_name);
                if (Throw) {
                    throw new InvalidOperationException(_name + " failed");
                }
            }
        }

        private sealed class OwnDestroyRunner : SystemsRunner, IDestroySystem {
            private readonly List<string> _log;
            public int Calls;
            public bool CallBase = true;
            public bool ThrowBeforeBase;
            public bool ThrowAfterBase;

            public OwnDestroyRunner(World world, List<string> log) : base(world) {
                _log = log;
            }

            void IDestroySystem.Destroy(World world) {
                Calls++;
                _log.Add("own:before");
                if (ThrowBeforeBase) {
                    throw new InvalidOperationException("own failed before");
                }
                if (CallBase) {
                    base.Destroy(world);
                }
                _log.Add("own:after");
                if (ThrowAfterBase) {
                    throw new InvalidOperationException("own failed after");
                }
            }
        }

        // 2.4.0 called the nested runner's Destroy through IDestroySystem, so a derived class that
        // implements it again had its method run. The walk that destroys every system went past it.
        [Test]
        public void Destroy_NestedRunnerClassWithItsOwnDestroy_IsCalledOnce() {
            var world = new World();
            var log = new List<string>();
            var nested = new OwnDestroyRunner(world, log);
            nested.Add(new Probe("n1", log)).Add(new Probe("n2", log));
            var root = new SystemsRunner(world).Add(new Probe("r1", log)).Add(nested).Add(new Probe("r2", log));
            root.Init();

            root.Destroy();

            Assert.That(nested.Calls, Is.EqualTo(1));
            Assert.That(log, Is.EqualTo(new[] { "r2", "own:before", "n2", "n1", "own:after", "r1" }));
            Assert.That(nested.IsInitialized, Is.False);

            root.Destroy();
            Assert.That(nested.Calls, Is.EqualTo(1), "a second Destroy of the root is a no-op");
        }

        [Test]
        public void Destroy_NestedRunnerClassWithItsOwnDestroy_ErrorsStayFlatAndInOrder() {
            var world = new World();
            var log = new List<string>();
            var nested = new OwnDestroyRunner(world, log) { ThrowAfterBase = true };
            nested.Add(new Probe("n1", log) { Throw = true }).Add(new Probe("n2", log) { Throw = true });
            var root = new SystemsRunner(world).Add(new Probe("r1", log) { Throw = true }).Add(nested).Add(new Probe("r2", log));
            root.Init();

            var thrown = Assert.Throws<AggregateException>(() => root.Destroy());

            // base.Destroy threw the nested runner's two errors as one AggregateException, which ended
            // the derived method before its own throw.
            var messages = new List<string>();
            foreach (var inner in thrown.InnerExceptions) {
                Assert.That(inner, Is.Not.InstanceOf<AggregateException>());
                messages.Add(inner.Message);
            }
            Assert.That(messages, Is.EqualTo(new[] { "n2 failed", "n1 failed", "r1 failed" }));
            Assert.That(log, Is.EqualTo(new[] { "r2", "own:before", "n2", "n1", "r1" }));
            Assert.That(nested.Calls, Is.EqualTo(1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Destroy_NestedRunnerClassThatDoesNotReachTheBaseDestroy_ItsSystemsAreStillDestroyed(bool throws) {
            var world = new World();
            var log = new List<string>();
            var nested = new OwnDestroyRunner(world, log) { ThrowBeforeBase = throws, CallBase = false };
            nested.Add(new Probe("n1", log));
            var root = new SystemsRunner(world).Add(new Probe("r1", log)).Add(nested);
            root.Init();

            if (throws) {
                Assert.That(() => root.Destroy(), Throws.InvalidOperationException.With.Message.EqualTo("own failed before"));
                Assert.That(log, Is.EqualTo(new[] { "own:before", "n1", "r1" }));
            } else {
                root.Destroy();
                Assert.That(log, Is.EqualTo(new[] { "own:before", "own:after", "n1", "r1" }));
            }
            Assert.That(nested.Calls, Is.EqualTo(1));
            Assert.That(nested.IsInitialized, Is.False);
        }

        // ------------------------------------------------------------------ World.Destroy when Clear rethrows

        [Test]
        public void WorldDestroy_AutoResetThrows_TheWorldIsDestroyed_ThenTheExceptionLeaves() {
            var world = new World();
            world.CreateEntity(new Resetting { V = 5 });
            world.CreateEntity(new Plain());
            Resetting.ThrowFor = 5;

            Assert.That(() => world.Destroy(), Throws.InvalidOperationException.With.Message.EqualTo("reset failed for 5"));

            Assert.That(world.IsDestroyed, Is.True);
#if KENSEI_DEBUG
            var listed = new List<World>();
            WorldRegistry.GetWorlds(listed);
            Assert.That(listed, Has.No.Member(world), "a destroyed world is not left in the registry");
#endif
            Assert.That(() => world.Destroy(), Throws.Nothing, "a second Destroy is a no-op");
            Assert.That(() => world.Clear(), Throws.InstanceOf<ObjectDisposedException>());
        }

        // ------------------------------------------------------------------ the first exception of a listener that throws twice

        private sealed class ThrowsTwice : IWorldEventListener {
            public readonly List<string> Log = new();

            public void OnEntityCreated(int entityIndex) {
            }

            public void OnEntityDestroyed(int entityIndex) {
                Log.Add("destroyed " + entityIndex);
                throw new InvalidOperationException("second: OnEntityDestroyed");
            }

            public void OnComponentAdded(int entityIndex, int typeIndex) {
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) {
                Log.Add("removed " + entityIndex);
                throw new InvalidOperationException("first: OnComponentRemoved");
            }
        }

        private sealed class Quiet : IWorldEventListener {
            public void OnEntityCreated(int entityIndex) {
            }

            public void OnEntityDestroyed(int entityIndex) {
            }

            public void OnComponentAdded(int entityIndex, int typeIndex) {
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) {
            }
        }

        // The listener throws in OnComponentRemoved of an entity's last component; the entity is then
        // destroyed before the exception leaves, and the listener throws again in OnEntityDestroyed.
        // The exception reported is the first one. With one world listener and with two (the two
        // dispatch paths).
        [TestCase(1)]
        [TestCase(2)]
        public void Remove_ListenerThrowsAgainInTheAutoDestroy_TheFirstExceptionIsReported(int listeners) {
            var world = new World();
            var thrower = new ThrowsTwice();
            world.AddEventListener(thrower);
            if (listeners == 2) {
                world.AddEventListener(new Quiet());
            }
            var entity = world.CreateEntity(new Plain());

            Assert.That(() => world.Remove<Plain>(entity),
                Throws.InvalidOperationException.With.Message.EqualTo("first: OnComponentRemoved"));

            Assert.That(thrower.Log, Is.EqualTo(new[] { "removed 0", "destroyed 0" }));
            Assert.That(world.IsAlive(entity), Is.False, "the entity is destroyed all the same");
            Assert.That(world.EntityCount, Is.EqualTo(0));
            WorldInvariants.AssertConsistent(world, "after both throws");
        }

        [Test]
        public void OneFrameCleanup_ListenerThrowsAgainInTheAutoDestroy_TheFirstExceptionIsReported() {
            var world = new World();
            world.AddEventListener(new ThrowsTwice());
            world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            var runner = new SystemsRunner(world).OneFrame<Plain>();
            runner.Init();

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.EqualTo("first: OnComponentRemoved"));

            Assert.That(world.Pool<Plain>().Count, Is.EqualTo(0));
            Assert.That(world.EntityCount, Is.EqualTo(0));
        }

        private sealed class ThrowingFilterListener : IFilterListener {
            public void OnEntityAdded(Filter filter, int entityIndex) {
            }

            public void OnEntityRemoved(Filter filter, int entityIndex) {
                throw new InvalidOperationException("first: OnEntityRemoved");
            }
        }

        private sealed class ThrowOnDestroyed : IWorldEventListener {
            public void OnEntityCreated(int entityIndex) {
            }

            public void OnEntityDestroyed(int entityIndex) {
                throw new InvalidOperationException("second: OnEntityDestroyed");
            }

            public void OnComponentAdded(int entityIndex, int typeIndex) {
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) {
            }
        }

        [Test]
        public void Remove_FilterListenerThrows_ThenAWorldListenerInTheAutoDestroy_TheFirstExceptionIsReported() {
            var world = new World();
            world.Filter().Inc<Plain>().End().AddListener(new ThrowingFilterListener());
            world.AddEventListener(new ThrowOnDestroyed());
            var entity = world.CreateEntity(new Plain());

            Assert.That(() => world.Remove<Plain>(entity),
                Throws.InvalidOperationException.With.Message.EqualTo("first: OnEntityRemoved"));
            Assert.That(world.IsAlive(entity), Is.False);
            WorldInvariants.AssertConsistent(world, "after both throws");
        }

        // ------------------------------------------------------------------ a typed listener subscribed during an Add

        private sealed class Typed : IComponentListener<Plain> {
            public readonly List<string> Log;
            private readonly string _name;
            public Action<int> Added;

            public Typed(string name, List<string> log) {
                _name = name;
                Log = log;
            }

            public void OnAdded(int entityIndex, ref Plain component) {
                Log.Add(_name + " added " + entityIndex);
                Added?.Invoke(entityIndex);
            }

            public void OnRemoved(int entityIndex, ref Plain component) {
                Log.Add(_name + " removed " + entityIndex);
            }
        }

        private sealed class OnEnter : IFilterListener {
            public Action<int> Entered;

            public void OnEntityAdded(Filter filter, int entityIndex) => Entered?.Invoke(entityIndex);

            public void OnEntityRemoved(Filter filter, int entityIndex) {
            }
        }

        private sealed class OnWorldAdded : IWorldEventListener {
            public Action<int> Added;

            public void OnEntityCreated(int entityIndex) {
            }

            public void OnEntityDestroyed(int entityIndex) {
            }

            public void OnComponentAdded(int entityIndex, int typeIndex) {
                if (typeIndex == ComponentType<Plain>.Index) {
                    Added?.Invoke(entityIndex);
                }
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) {
            }
        }

        public enum PoolSetup {
            Bare,
            WithTypedListener,
            Tracked,
            InOwningGroup
        }

        // A listener hears the changes that happen after it subscribed. A typed listener that a filter
        // listener (or a world listener) subscribes while a component is being added subscribed after
        // the component was stored: no OnAdded for it, whatever the pool looks like. Up to 2.4.0 it
        // got the OnAdded when the pool already had a typed listener, and not otherwise.
        [Test]
        public void TypedListener_SubscribedDuringAnAdd_IsNotToldOfThatAdd(
            [Values] PoolSetup setup, [Values] bool byWorldListener) {
            var world = new World();
            var log = new List<string>();
            var pool = world.Pool<Plain>();
            var first = new Typed("first", log);
            var late = new Typed("late", log);
            switch (setup) {
                case PoolSetup.WithTypedListener:
                    pool.AddListener(first);
                    break;
                case PoolSetup.Tracked:
                    pool.TrackChanges();
                    break;
                case PoolSetup.InOwningGroup:
                    world.Group<Plain, Other>();
                    break;
            }
            bool subscribed = false;
            Action<int> subscribe = _ => {
                if (!subscribed) {
                    subscribed = true;
                    pool.AddListener(late);
                }
            };
            if (byWorldListener) {
                world.AddEventListener(new OnWorldAdded { Added = subscribe });
            } else {
                world.Filter().Inc<Plain>().End().AddListener(new OnEnter { Entered = subscribe });
            }

            var a = world.CreateEntity(new Other());
            world.Add(a, new Plain { V = 1 });

            var expected = new List<string>();
            if (setup == PoolSetup.WithTypedListener) {
                expected.Add("first added " + a.Index);
            }
            Assert.That(log, Is.EqualTo(expected), "the Add during which `late` subscribed");

            log.Clear();
            var b = world.CreateEntity(new Other());
            world.Add(b, new Plain { V = 2 });
            if (setup == PoolSetup.WithTypedListener) {
                Assert.That(log, Is.EqualTo(new[] { "first added " + b.Index, "late added " + b.Index }));
            } else {
                Assert.That(log, Is.EqualTo(new[] { "late added " + b.Index }), "it hears the next Add");
            }
        }

        [Test]
        public void TypedListener_UnsubscribedDuringAnAdd_IsNotTold_AndTheOthersAreInOrder() {
            var world = new World();
            var log = new List<string>();
            var pool = world.Pool<Plain>();
            var one = new Typed("one", log);
            var two = new Typed("two", log);
            var three = new Typed("three", log);
            var late = new Typed("late", log);
            pool.AddListener(one);
            pool.AddListener(two);
            pool.AddListener(three);
            bool done = false;
            world.Filter().Inc<Plain>().End().AddListener(new OnEnter {
                Entered = _ => {
                    if (!done) {
                        done = true;
                        pool.RemoveListener(two);
                        pool.AddListener(late);
                    }
                }
            });

            var a = world.CreateEntity(new Plain());

            Assert.That(log, Is.EqualTo(new[] { "one added " + a.Index, "three added " + a.Index }));
        }

        // The dispatch that has started goes over the listeners it started with, as before.
        [Test]
        public void TypedListener_SubscribedOrUnsubscribedByATypedListener_DispatchKeepsItsListeners() {
            var world = new World();
            var log = new List<string>();
            var pool = world.Pool<Plain>();
            var one = new Typed("one", log);
            var two = new Typed("two", log);
            var late = new Typed("late", log);
            bool done = false;
            one.Added = _ => {
                if (!done) {
                    done = true;
                    pool.RemoveListener(two);
                    pool.AddListener(late);
                }
            };
            pool.AddListener(one);
            pool.AddListener(two);

            var a = world.CreateEntity(new Plain());

            Assert.That(log, Is.EqualTo(new[] { "one added " + a.Index, "two added " + a.Index }));
        }

        [Test]
        public void TypedListener_SubscribedTwice_OneRemovedDuringAnAdd_IsToldOnce() {
            var world = new World();
            var log = new List<string>();
            var pool = world.Pool<Plain>();
            var twice = new Typed("twice", log);
            pool.AddListener(twice);
            pool.AddListener(twice);
            bool done = false;
            world.Filter().Inc<Plain>().End().AddListener(new OnEnter {
                Entered = _ => {
                    if (!done) {
                        done = true;
                        pool.RemoveListener(twice);
                    }
                }
            });

            var a = world.CreateEntity(new Plain());

            Assert.That(log, Is.EqualTo(new[] { "twice added " + a.Index }));
        }
    }
}
