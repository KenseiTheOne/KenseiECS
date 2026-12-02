using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // 2.5.1: the entities world listeners have not been told of (a creation in progress, a creation an
    // exception cut) and the operations a Clear or a snapshot restore ends. World listeners get
    // OnEntityDestroyed only for entities they were told OnEntityCreated of (or that existed when they
    // subscribed, or that a snapshot restored), and for every such entity that dies. A rollback (Clear,
    // then WorldSerializer.Load) brings back the same handles, so an operation still running when it
    // happens must not go on with what is now a restored entity.
    // Every test fails on 2.5.0 but CreationCutWithWorldListeners_DestroyAfterNextTick_IsTold and the
    // guards at the end, which state what the fix keeps.
    [TestFixture]
    public class V251UnannouncedFixTests {
        private struct UfA : IComponent { public int V; }
        private struct UfB : IComponent { public int V; }

        private struct UfD : IComponent, IAutoCopy<UfD> {
            public int V;
            public static Action OnCopy;

            public void AutoCopy(ref UfD component) {
                OnCopy?.Invoke();
            }
        }

        // UfA gets a lower type index than UfB and UfD: CopyEntity copies it first, DestroyEntity removes
        // it first.
        [OneTimeSetUp]
        public void RegisterTypes() {
            int a = ComponentType<UfA>.Index;
            int b = ComponentType<UfB>.Index;
            int d = ComponentType<UfD>.Index;
            Assert.That(a, Is.LessThan(b), "test setup: UfA is registered before UfB");
            Assert.That(a, Is.LessThan(d), "test setup: UfA is registered before UfD");
        }

        [TearDown]
        public void ResetAutoCopy() {
            UfD.OnCopy = null;
        }

        private sealed class WorldLog : IWorldEventListener {
            public readonly List<string> Log = new List<string>();
            public Action<int> Created;
            public Action<int, int> Added;
            public Action<int, int> Removed;

            public static string Name(int type) {
                return type == ComponentType<UfA>.Index ? "A" : type == ComponentType<UfB>.Index ? "B"
                    : type == ComponentType<UfD>.Index ? "D" : "?";
            }

            public void OnEntityCreated(int entityIndex) {
                Log.Add("created " + entityIndex);
                Created?.Invoke(entityIndex);
            }

            public void OnEntityDestroyed(int entityIndex) => Log.Add("destroyed " + entityIndex);

            public void OnComponentAdded(int entityIndex, int typeIndex) {
                Log.Add("added " + Name(typeIndex) + " " + entityIndex);
                Added?.Invoke(entityIndex, typeIndex);
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) {
                Log.Add("removed " + Name(typeIndex) + " " + entityIndex);
                Removed?.Invoke(entityIndex, typeIndex);
            }
        }

        private sealed class Typed<T> : IComponentListener<T> where T : struct, IComponent {
            public delegate void Callback(int entityIndex, ref T component);
            public Callback Added;

            public void OnAdded(int entityIndex, ref T component) => Added?.Invoke(entityIndex, ref component);

            public void OnRemoved(int entityIndex, ref T component) {
            }
        }

        private sealed class Idle : IRunSystem {
            public void Run(World world) {
            }
        }

        private static WorldSerializer Serializer() {
            var serializer = new WorldSerializer();
            serializer.Register<UfA>();
            serializer.Register<UfB>();
            serializer.Register<UfD>();
            return serializer;
        }

        private static byte[] Save(WorldSerializer serializer, World world) {
            var stream = new MemoryStream();
            serializer.Save(world, stream);
            return stream.ToArray();
        }

        private static void Rollback(World world, WorldSerializer serializer, byte[] snapshot) {
            world.Clear();
            serializer.Load(world, new MemoryStream(snapshot));
        }

        // --- NextTick and SystemsRunner.Run in the middle of creations ---

        // The 2.5.0 rollback test (DestroyEntity_AfterARollbackInsideTheCreationThatHadItsHandle_IsAnnounced)
        // with a NextTick before the rollback, called by a listener of the inner creation: it dropped the
        // records of both creations, the load could no longer empty the one the inner creation had saved
        // for the outer one, and the outer creation put it back when the inner one ended. The entity the
        // snapshot gave that handle was announced, and its destroy was told to no one.
        [Test]
        public void NextTickAndRollbackInsideNestedCreations_AnAnnouncedEntityWithTheHandleOfTheOuterOne_IsToldDestroyed() {
            var world = new World();
            var serializer = Serializer();
            var first = world.CreateEntity(new UfA { V = 1 });
            var snapshot = Save(serializer, world);
            world.DestroyEntity(first);
            var log = new WorldLog();
            Entity again = default;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (c.V == 2) {
                        world.CreateEntity(new UfA { V = 3 });
                        world.AddEventListener(log);
                        world.DestroyEntity(world.GetEntity(first.Index));
                        again = world.CreateEntity(new UfA { V = 4 });
                        world.DestroyEntity(again);
                    } else if (c.V == 3) {
                        world.NextTick();
                        Rollback(world, serializer, snapshot);
                    }
                }
            });

            var outer = world.CreateEntity(new UfA { V = 2 });

            Assert.That(again, Is.EqualTo(outer), "test setup: the same handle again");
            Assert.That(log.Log, Is.EqualTo(new[] {
                "destroyed " + first.Index, "removed A " + first.Index,
                "added A " + again.Index, "created " + again.Index, "destroyed " + again.Index, "removed A " + again.Index,
            }));
        }

        // A NextTick outside a runner, called by a listener of the component of an entity being created:
        // the creation is still in progress. A world listener subscribed after it, and the entity is
        // destroyed: the listener never heard of the entity, and must not hear of its destroy.
        [Test]
        public void NextTickInsideACreation_DestroyOfThatEntity_IsNotToldToAListenerSubscribedMeanwhile() {
            var world = new World();
            var log = new WorldLog();
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    world.NextTick();
                    world.AddEventListener(log);
                    world.DestroyEntity(world.GetEntity(e));
                }
            });

            var entity = world.CreateEntity(new UfA { V = 1 });

            Assert.That(world.IsAlive(entity), Is.False, "test setup: the listener destroyed it");
            Assert.That(log.Log, Has.No.Member("destroyed " + entity.Index));
            Assert.That(log.Log, Has.No.Member("created " + entity.Index));
        }

        // The same with the outer one of two nested creations: a listener of the inner one calls NextTick,
        // subscribes and destroys the outer entity.
        [Test]
        public void NextTickInsideANestedCreation_DestroyOfTheOuterEntity_IsNotToldToAListenerSubscribedMeanwhile() {
            var world = new World();
            var log = new WorldLog();
            int outerSlot = -1;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (c.V == 1) {
                        outerSlot = e;
                        world.CreateEntity(new UfA { V = 2 });
                    } else {
                        world.NextTick();
                        world.AddEventListener(log);
                        world.DestroyEntity(world.GetEntity(outerSlot));
                    }
                }
            });

            var outer = world.CreateEntity(new UfA { V = 1 });

            Assert.That(world.IsAlive(outer), Is.False, "test setup: the listener destroyed it");
            Assert.That(log.Log, Has.No.Member("destroyed " + outer.Index));
        }

        // SystemsRunner.Run (which calls NextTick, and ends a Run) called by a listener inside a creation:
        // the same.
        [Test]
        public void RunnerRunInsideACreation_DestroyOfThatEntity_IsNotToldToAListenerSubscribedMeanwhile() {
            var world = new World();
            var runner = new SystemsRunner(world).Add(new Idle());
            runner.Init();
            var log = new WorldLog();
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    runner.Run();
                    world.AddEventListener(log);
                    world.DestroyEntity(world.GetEntity(e));
                }
            });

            var entity = world.CreateEntity(new UfA { V = 1 });

            Assert.That(world.IsAlive(entity), Is.False, "test setup: the listener destroyed it");
            Assert.That(log.Log, Has.No.Member("destroyed " + entity.Index));
        }

        // CopyEntity: a listener of a copied component runs the runner (Run(world), without NextTick), then
        // subscribes and destroys the copy. The copy was never announced.
        [Test]
        public void RunnerRunInsideACopy_DestroyOfTheCopy_IsNotToldToAListenerSubscribedMeanwhile() {
            var world = new World();
            var runner = new SystemsRunner(world).Add(new Idle());
            runner.Init();
            var source = world.CreateEntity(new UfA { V = 1 });
            var log = new WorldLog();
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed) {
                        armed = false;
                        runner.Run(world);
                        world.AddEventListener(log);
                        world.DestroyEntity(world.GetEntity(e));
                    }
                }
            });

            var copy = world.CopyEntity(source);

            Assert.That(world.IsAlive(copy), Is.False, "test setup: the listener destroyed the copy");
            Assert.That(log.Log, Has.No.Member("destroyed " + copy.Index));
        }

        // --- A creation an exception cut while world listeners were subscribed ---

        // With a world listener subscribed, a typed listener of the component throws: the entity stays,
        // never announced. Its destroy is not announced either until the next NextTick (as without world
        // listeners, since 2.5.0); 2.5.0 told it.
        [Test]
        public void CreationCutWithWorldListeners_DestroyBeforeNextTick_IsNotTold() {
            var world = new World();
            var log = new WorldLog();
            world.AddEventListener(log);
            int slot = -1;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    slot = e;
                    throw new InvalidOperationException("thrown by OnAdded");
                }
            });

            Assert.That(() => world.CreateEntity(new UfA { V = 1 }), Throws.InvalidOperationException);
            var entity = world.GetEntity(slot);
            Assert.That(world.IsAlive(entity), Is.True, "test setup: the entity of the failed creation stays");
            world.DestroyEntity(entity);

            Assert.That(log.Log, Has.No.Member("created " + slot));
            Assert.That(log.Log, Has.No.Member("destroyed " + slot));
        }

        // After the NextTick the entity is like any other: its destroy is told.
        [Test]
        public void CreationCutWithWorldListeners_DestroyAfterNextTick_IsTold() {
            var world = new World();
            var log = new WorldLog();
            world.AddEventListener(log);
            int slot = -1;
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    slot = e;
                    if (armed) {
                        armed = false;
                        throw new InvalidOperationException("thrown by OnAdded");
                    }
                }
            });

            Assert.That(() => world.CreateEntity(new UfA { V = 1 }), Throws.InvalidOperationException);
            var entity = world.GetEntity(slot);
            world.NextTick();
            world.DestroyEntity(entity);

            Assert.That(log.Log, Has.Member("destroyed " + slot));
        }

        // --- A rollback in the middle of a creation, a copy, a notification or a destroy ---

        // Without world listeners when it began, a creation's listener saves the world (the entity being
        // created is in the snapshot), rolls back, and subscribes a world listener. The restored entity has
        // the handle of the one being created: the creation, when it ends, announces nothing (2.5.0 sent
        // OnEntityCreated for the restored entity), and the restored entity's destroy is told.
        [Test]
        public void RollbackInsideACreation_TheRestoredEntityWithItsHandle_IsNotAnnouncedAgainAndItsDestroyIsTold() {
            var world = new World();
            var serializer = Serializer();
            var log = new WorldLog();
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed) {
                        armed = false;
                        var snapshot = Save(serializer, world);
                        Rollback(world, serializer, snapshot);
                        world.AddEventListener(log);
                    }
                }
            });

            var entity = world.CreateEntity(new UfA { V = 1 });

            Assert.That(world.IsAlive(entity), Is.True, "test setup: the snapshot gave the handle to a restored entity");
            Assert.That(log.Log, Is.Empty, "the restored entity was not created after the rollback");
            world.DestroyEntity(entity);
            Assert.That(log.Log, Is.EqualTo(new[] { "destroyed " + entity.Index, "removed A " + entity.Index }));
        }

        // The same with a world listener subscribed from the start: the creation is a notification, which
        // the rollback ends. 2.5.0 told the restored entity's OnEntityCreated after the rollback.
        [Test]
        public void RollbackInsideACreationWithWorldListeners_TheRestoredEntity_IsNotAnnouncedAgain() {
            var world = new World();
            var serializer = Serializer();
            var log = new WorldLog();
            world.AddEventListener(log);
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed) {
                        armed = false;
                        var snapshot = Save(serializer, world);
                        Rollback(world, serializer, snapshot);
                    }
                }
            });

            var entity = world.CreateEntity(new UfA { V = 1 });

            Assert.That(world.IsAlive(entity), Is.True, "test setup: the snapshot gave the handle to a restored entity");
            Assert.That(log.Log, Has.No.Member("created " + entity.Index));
            world.DestroyEntity(entity);
            Assert.That(log.Log, Has.Member("destroyed " + entity.Index));
        }

        // The rollback made by the first of two world listeners told of the creation's component: the
        // second one is not told of the component, which the restored entity has without an event (2.5.0
        // told it, and then the entity's OnEntityCreated).
        [Test]
        public void RollbackByAWorldListener_TheListenersAfterIt_AreToldNothingMoreOfTheChange() {
            var world = new World();
            var serializer = Serializer();
            var first = new WorldLog();
            var second = new WorldLog();
            bool armed = true;
            first.Added = (e, t) => {
                if (armed) {
                    armed = false;
                    var snapshot = Save(serializer, world);
                    Rollback(world, serializer, snapshot);
                }
            };
            world.AddEventListener(first);
            world.AddEventListener(second);

            var entity = world.CreateEntity(new UfA { V = 1 });

            Assert.That(world.IsAlive(entity), Is.True, "test setup: the snapshot gave the handle to a restored entity");
            Assert.That(first.Log, Is.EqualTo(new[] { "added A " + entity.Index }));
            Assert.That(second.Log, Is.Empty);
        }

        // CopyEntity: a listener of the first copied component saves the world (the copy has that one
        // component) and rolls back. The snapshot restores the source and the copy with their handles: the
        // copy stops there, and the restored copy gets nothing more (2.5.0 copied the source's next
        // component into it).
        [Test]
        public void RollbackInsideACopy_TheRestoredCopy_GetsNoMoreComponents() {
            var world = new World();
            var serializer = Serializer();
            var source = world.CreateEntity(new UfA { V = 1 });
            world.Add(source, new UfB { V = 2 });
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed && e != source.Index) {
                        armed = false;
                        var snapshot = Save(serializer, world);
                        Rollback(world, serializer, snapshot);
                    }
                }
            });

            var copy = world.CopyEntity(source);

            Assert.That(world.IsAlive(copy), Is.True, "test setup: the snapshot gave the handle to the restored copy");
            Assert.That(world.Has<UfA>(copy), Is.True);
            Assert.That(world.Has<UfB>(copy), Is.False, "the copy stopped at the rollback");
            Assert.That(world.Has<UfB>(source), Is.True);
        }

        // The same without a further component: the copy, made without world listeners, announces nothing
        // to the world listener subscribed after the rollback (2.5.0 sent OnEntityCreated for the restored
        // copy).
        [Test]
        public void RollbackInsideACopy_TheRestoredCopy_IsNotAnnouncedAgain() {
            var world = new World();
            var serializer = Serializer();
            var source = world.CreateEntity(new UfA { V = 1 });
            var log = new WorldLog();
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed && e != source.Index) {
                        armed = false;
                        var snapshot = Save(serializer, world);
                        Rollback(world, serializer, snapshot);
                        world.AddEventListener(log);
                    }
                }
            });

            var copy = world.CopyEntity(source);

            Assert.That(world.IsAlive(copy), Is.True, "test setup: the snapshot gave the handle to the restored copy");
            Assert.That(log.Log, Is.Empty);
        }

        // A listener of a creation rolls back (the snapshot gives the entity's handle to a restored entity),
        // then a copy it makes fails. The creation, when it ends, still knows the rollback ended it, and
        // announces nothing.
        [Test]
        public void RollbackAndAFailedCopyInsideACreation_TheRestoredEntity_IsNotAnnouncedAgain() {
            var world = new World();
            var serializer = Serializer();
            var log = new WorldLog();
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed) {
                        armed = false;
                        var snapshot = Save(serializer, world);
                        Rollback(world, serializer, snapshot);
                        var source = world.CreateEntity(new UfD { V = 2 });
                        UfD.OnCopy = () => throw new InvalidOperationException("thrown by AutoCopy");
                        Assert.That(() => world.CopyEntity(source), Throws.InvalidOperationException);
                        UfD.OnCopy = null;
                        world.AddEventListener(log);
                    }
                }
            });

            var entity = world.CreateEntity(new UfA { V = 1 });

            Assert.That(world.IsAlive(entity), Is.True, "test setup: the snapshot gave the handle to a restored entity");
            Assert.That(log.Log, Has.No.Member("created " + entity.Index));
        }

        // CopyEntity: an AutoCopy saves the world, rolls back and throws. A copy that fails is destroyed,
        // but its handle now names the restored copy, which stays (2.5.0 destroyed it).
        [Test]
        public void RollbackInsideACopyThatThenFails_TheRestoredCopy_IsNotDestroyed() {
            var world = new World();
            var serializer = Serializer();
            var source = world.CreateEntity(new UfA { V = 1 });
            world.Add(source, new UfD { V = 2 });
            world.Pool<UfA>().AddListener(new Typed<UfA>());
            UfD.OnCopy = () => {
                UfD.OnCopy = null;
                var snapshot = Save(serializer, world);
                Rollback(world, serializer, snapshot);
                throw new InvalidOperationException("thrown by AutoCopy");
            };
            int copySlot = source.Index + 1;

            Assert.That(() => world.CopyEntity(source), Throws.InvalidOperationException);

            var restored = world.GetEntity(copySlot);
            Assert.That(world.IsAlive(restored), Is.True, "the restored copy stays");
            Assert.That(world.Has<UfA>(restored), Is.True);
            Assert.That(world.EntityCount, Is.EqualTo(2));
        }

        // AutoCopy is user code that runs in the middle of a component's copy, between reading the source's
        // value and storing it. One that rolls the world back and returns normally: the value goes nowhere,
        // the restored copy keeps what the snapshot gave it, and no world listener is told of the component
        // (2.5.0 stored it on the restored copy and told the listener, then sent a second OnEntityCreated).
        [Test]
        public void RollbackInsideAutoCopy_TheRestoredCopy_GetsNotTheComponent() {
            var world = new World();
            var serializer = Serializer();
            var source = world.CreateEntity(new UfA { V = 1 });
            world.Add(source, new UfD { V = 2 });
            var log = new WorldLog();
            world.AddEventListener(log);
            int copySlot = world.CopyEntity(source).Index;
            world.DestroyEntity(world.GetEntity(copySlot));
            log.Log.Clear();
            UfD.OnCopy = () => {
                UfD.OnCopy = null;
                var snapshot = Save(serializer, world);
                Rollback(world, serializer, snapshot);
                log.Log.Add("rollback");
            };

            var copy = world.CopyEntity(source);

            Assert.That(copy.Index, Is.EqualTo(copySlot), "test setup: the copy takes the freed slot");
            Assert.That(world.IsAlive(copy), Is.True, "test setup: the snapshot restored the copy with its handle");
            Assert.That(world.Has<UfA>(copy), Is.True);
            Assert.That(world.Has<UfD>(copy), Is.False, "the copy ended at the rollback");
            Assert.That(log.Log, Is.EqualTo(new[] { "added A " + copySlot, "rollback" }));
            WorldInvariants.AssertConsistent(world, "after the copy");
        }

        // An AutoCopy that clears the world: the value is not stored on the cleared slot, which the next
        // entity takes clean (2.5.0 stored it there: the next entity had the component without an Add, and an
        // Add of it threw "already has component"; KENSEI_DEBUG threw out of CopyEntity).
        [Test]
        public void ClearInsideAutoCopy_TheNextEntityInTheSlot_HasOnlyItsOwnComponents() {
            var world = new World();
            var source = world.CreateEntity(new UfD { V = 1 });
            world.Pool<UfA>().AddListener(new Typed<UfA>());
            UfD.OnCopy = () => {
                UfD.OnCopy = null;
                world.Clear();
            };

            world.CopyEntity(source);

            WorldInvariants.AssertConsistent(world, "after the copy");
            Assert.That(world.EntityCount, Is.Zero);
            var next = world.CreateEntity(new UfA { V = 2 });
            Assert.That(world.Has<UfD>(next), Is.False);
            Assert.That(world.GetComponentCount(next), Is.EqualTo(1));
        }

        // An AutoCopy that destroys the copy: the same (2.5.0 stored the component on the freed slot).
        [Test]
        public void AutoCopyDestroysTheCopy_TheComponentIsNotStoredOnTheFreedSlot() {
            var world = new World();
            var source = world.CreateEntity(new UfA { V = 1 });
            world.Add(source, new UfD { V = 2 });
            world.Pool<UfA>().AddListener(new Typed<UfA>());
            int copySlot = source.Index + 1;
            UfD.OnCopy = () => {
                UfD.OnCopy = null;
                world.DestroyEntity(world.GetEntity(copySlot));
            };

            var copy = world.CopyEntity(source);

            Assert.That(world.IsAlive(copy), Is.False, "test setup: AutoCopy destroyed the copy");
            WorldInvariants.AssertConsistent(world, "after the copy");
            var next = world.CreateEntity(new UfB { V = 3 });
            Assert.That(next.Index, Is.EqualTo(copySlot), "test setup: the next entity takes the slot");
            Assert.That(world.Has<UfD>(next), Is.False);
            Assert.That(() => world.Add(next, new UfD { V = 4 }), Throws.Nothing);
        }

        // The same with a Load alone: the listener destroys the copy and the source (the world is empty
        // then) and loads the snapshot, which restores both with their handles.
        [Test]
        public void LoadInsideACopyWhoseEntitiesWereDestroyed_TheRestoredCopy_GetsNoMoreComponents() {
            var world = new World();
            var serializer = Serializer();
            var source = world.CreateEntity(new UfA { V = 1 });
            world.Add(source, new UfB { V = 2 });
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed && e != source.Index) {
                        armed = false;
                        var snapshot = Save(serializer, world);
                        world.DestroyEntity(world.GetEntity(e));
                        world.DestroyEntity(source);
                        serializer.Load(world, new MemoryStream(snapshot));
                    }
                }
            });

            var copy = world.CopyEntity(source);

            Assert.That(world.IsAlive(copy) && world.IsAlive(source), Is.True, "test setup: the snapshot restored both");
            Assert.That(world.Has<UfA>(copy), Is.True);
            Assert.That(world.Has<UfB>(copy), Is.False, "the copy stopped at the load");
        }

        // FinishRemovalsOfSlot: a listener told of the removal of a component destroys the entity and
        // creates another, whose slot is the destroyed one: the listeners not told of the removal yet are
        // told first. One of them rolls back to a snapshot that restores the entity with the component:
        // the listeners after it are told nothing more of the removal (2.5.0 told them).
        [Test]
        public void RollbackWhileARemovalIsFinishedForANewEntity_TheListenersAfterIt_AreToldNothingMore() {
            var world = new World();
            var serializer = Serializer();
            var entity = world.CreateEntity(new UfA { V = 1 });
            world.Add(entity, new UfB { V = 2 });
            var snapshot = Save(serializer, world);
            var first = new WorldLog();
            var second = new WorldLog();
            var third = new WorldLog();
            bool armed = true;
            first.Removed = (e, t) => {
                if (armed) {
                    armed = false;
                    world.DestroyEntity(world.GetEntity(e));
                    world.CreateEntity(new UfA { V = 3 });
                }
            };
            bool rolled = false;
            second.Removed = (e, t) => {
                if (!rolled && t == ComponentType<UfB>.Index) {
                    rolled = true;
                    Rollback(world, serializer, snapshot);
                }
            };
            world.AddEventListener(first);
            world.AddEventListener(second);
            world.AddEventListener(third);

            world.Remove<UfB>(entity);

            Assert.That(rolled, Is.True, "test setup: the second listener rolled back");
            Assert.That(world.IsAlive(entity) && world.Has<UfB>(entity), Is.True, "test setup: restored with B");
            Assert.That(third.Log, Has.No.Member("removed B " + entity.Index));
        }

        // --- Guards of the fix (2.5.0 passes them too) ---

        // Without world listeners, a creation that a listener's exception cut: its entity is not announced
        // until the next NextTick, and is an entity like any other from then on.
        [Test]
        public void CreationCutWithoutWorldListeners_DestroyAfterNextTick_IsTold() {
            var world = new World();
            int slot = -1;
            bool armed = true;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    slot = e;
                    if (armed) {
                        armed = false;
                        throw new InvalidOperationException("thrown by OnAdded");
                    }
                }
            });

            Assert.That(() => world.CreateEntity(new UfA { V = 1 }), Throws.InvalidOperationException);
            world.NextTick();
            var log = new WorldLog();
            world.AddEventListener(log);
            world.DestroyEntity(world.GetEntity(slot));

            Assert.That(log.Log, Has.Member("destroyed " + slot));
        }

        // A world listener that throws in OnEntityCreated is told of an entity that is complete: the entity
        // is announced, not cut, and its destroy is told.
        [Test]
        public void WorldListenerThrowsInOnEntityCreated_TheEntityIsAnnounced_ItsDestroyIsTold() {
            var world = new World();
            var log = new WorldLog();
            bool armed = true;
            log.Created = e => {
                if (armed) {
                    armed = false;
                    throw new InvalidOperationException("thrown by OnEntityCreated");
                }
            };
            world.AddEventListener(log);
            world.Pool<UfA>().AddListener(new Typed<UfA>());

            Assert.That(() => world.CreateEntity(new UfA { V = 1 }), Throws.InvalidOperationException);
            var entity = world.GetEntity(0);
            Assert.That(world.IsAlive(entity), Is.True, "test setup: the entity stays");
            world.DestroyEntity(entity);

            Assert.That(log.Log, Is.EqualTo(new[] { "added A 0", "created 0", "destroyed 0", "removed A 0" }));
        }

        // A creation whose listener rolls back to a snapshot holding the entity being created, then throws:
        // the creation is not recorded as cut, since its handle names the restored entity, whose destroy
        // is told.
        [Test]
        public void RollbackInsideACreationThatThenThrows_TheRestoredEntityWithItsHandle_IsToldDestroyed() {
            var world = new World();
            var serializer = Serializer();
            var log = new WorldLog();
            bool armed = true;
            int slot = -1;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed) {
                        armed = false;
                        slot = e;
                        var snapshot = Save(serializer, world);
                        Rollback(world, serializer, snapshot);
                        throw new InvalidOperationException("thrown by OnAdded");
                    }
                }
            });

            Assert.That(() => world.CreateEntity(new UfA { V = 1 }), Throws.InvalidOperationException);
            world.AddEventListener(log);
            var restored = world.GetEntity(slot);
            Assert.That(world.IsAlive(restored), Is.True, "test setup: the snapshot restored the entity");
            world.DestroyEntity(restored);

            Assert.That(log.Log, Has.Member("destroyed " + slot));
        }

        // The same with world listeners subscribed from the start.
        [Test]
        public void RollbackInsideACreationWithWorldListenersThatThenThrows_TheRestoredEntity_IsToldDestroyed() {
            var world = new World();
            var serializer = Serializer();
            var log = new WorldLog();
            world.AddEventListener(log);
            bool armed = true;
            int slot = -1;
            world.Pool<UfA>().AddListener(new Typed<UfA> {
                Added = (int e, ref UfA c) => {
                    if (armed) {
                        armed = false;
                        slot = e;
                        var snapshot = Save(serializer, world);
                        Rollback(world, serializer, snapshot);
                        throw new InvalidOperationException("thrown by OnAdded");
                    }
                }
            });

            Assert.That(() => world.CreateEntity(new UfA { V = 1 }), Throws.InvalidOperationException);
            var restored = world.GetEntity(slot);
            Assert.That(world.IsAlive(restored), Is.True, "test setup: the snapshot restored the entity");
            world.DestroyEntity(restored);

            Assert.That(log.Log, Has.Member("destroyed " + slot));
        }
    }
}
