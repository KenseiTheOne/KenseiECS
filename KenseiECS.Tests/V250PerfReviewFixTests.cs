using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // Findings of the review of the 2.5.0 performance work (the notifications the world keeps out of its
    // bookkeeping, the buffer of WorldSerializer): a notification left unposted by an exception that a
    // listener caught, an entry of the entities being created that an exception left behind and a
    // rollback gave a second life, and one WorldSerializer used by two Saves or Loads at a time. The
    // first five state what 2.4.0 and the 2.5.0 work before the performance changes did.
    [TestFixture]
    public class V250PerfReviewFixTests {
        private struct PrX : IComponent { public int V; }
        private struct PrT : IComponent { public int V; }
        private struct PrA : IComponent { public int V; }
        private struct PrB : IComponent { public long L; }

        // PrX gets a lower type index than PrT: a DestroyEntity removes it first.
        [OneTimeSetUp]
        public void RegisterTypes() {
            int x = ComponentType<PrX>.Index;
            int t = ComponentType<PrT>.Index;
            Assert.That(x, Is.LessThan(t), "test setup: PrX is registered before PrT");
        }

        private sealed class WorldLog : IWorldEventListener {
            public readonly List<string> Log = new List<string>();
            public Action<int> Added;

            private static string Name(int type) {
                return type == ComponentType<PrX>.Index ? "X" : type == ComponentType<PrT>.Index ? "T"
                    : type == ComponentType<PrA>.Index ? "A" : "?";
            }

            public void OnEntityCreated(int entityIndex) => Log.Add("created " + entityIndex);
            public void OnEntityDestroyed(int entityIndex) => Log.Add("destroyed " + entityIndex);

            public void OnComponentAdded(int entityIndex, int typeIndex) {
                Log.Add("added " + Name(typeIndex) + " " + entityIndex);
                Added?.Invoke(entityIndex);
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) => Log.Add("removed " + Name(typeIndex) + " " + entityIndex);
        }

        private sealed class FilterActs : IFilterListener {
            public Action<int> Entered;
            public Action<int> Left;

            public void OnEntityAdded(Filter filter, int entityIndex) => Entered?.Invoke(entityIndex);
            public void OnEntityRemoved(Filter filter, int entityIndex) => Left?.Invoke(entityIndex);
        }

        private sealed class Typed<T> : IComponentListener<T> where T : struct, IComponent {
            public delegate void Callback(int entityIndex, ref T component);
            public Callback Added;

            public void OnAdded(int entityIndex, ref T component) => Added?.Invoke(entityIndex, ref component);

            public void OnRemoved(int entityIndex, ref T component) {
            }
        }

        // Add<T>: a filter listener of the Add destroys the entity inside try/catch; the removal of T
        // (the last component removed) is cut short by a filter listener that throws. No world listener
        // heard of the Add, and none may be told of it afterwards: the entity is dead and has no T.
        [Test]
        public void Add_UndoneByADestroyThatAListenerInterrupted_WorldListenersAreNotToldOfTheAdd() {
            var world = new World();
            var entity = world.CreateEntity(new PrX());
            Exception caught = null;
            world.Filter().Inc<PrT>().End().AddListener(new FilterActs {
                Entered = e => {
                    try {
                        world.DestroyEntity(world.GetEntity(e));
                    } catch (Exception ex) {
                        caught = ex;
                    }
                },
                Left = e => throw new InvalidOperationException("thrown by OnEntityRemoved"),
            });
            var log = new WorldLog();
            world.AddEventListener(log);

            world.Add(entity, new PrT());

            Assert.That(caught, Is.Not.Null, "test setup: the destroy was interrupted and the listener caught it");
            Assert.That(world.IsAlive(entity), Is.False);
            Assert.That(log.Log, Has.No.Member("added T " + entity.Index), "an Add that no longer holds is told to no world listener");
        }

        // Remove<T>: a filter listener of the removal adds T back inside try/catch; that Add is cut short
        // by a filter listener that throws. The entity has T: no world listener may be told it was removed.
        [Test]
        public void Remove_UndoneByAnAddThatAListenerInterrupted_WorldListenersAreNotToldOfTheRemove() {
            var world = new World();
            var entity = world.CreateEntity(new PrX());
            world.Add(entity, new PrT());
            bool armed = false;
            Exception caught = null;
            world.Filter().Inc<PrT>().End().AddListener(new FilterActs {
                Left = e => {
                    try {
                        world.Add(world.GetEntity(e), new PrT());
                    } catch (Exception ex) {
                        caught = ex;
                    }
                },
                Entered = e => {
                    if (armed) {
                        throw new InvalidOperationException("thrown by OnEntityAdded");
                    }
                },
            });
            var log = new WorldLog();
            world.AddEventListener(log);
            armed = true;

            world.Remove<PrT>(entity);

            Assert.That(caught, Is.Not.Null, "test setup: the Add was interrupted and the listener caught it");
            Assert.That(world.Has<PrT>(entity), Is.True, "test setup: the entity has the component again");
            Assert.That(log.Log, Has.No.Member("removed T " + entity.Index), "a removal that no longer holds is told to no world listener");
        }

        // The frame a rollback repeats: the entity of the snapshot dies, a CreateEntity reuses its slot and
        // a typed listener makes it throw (no world listener yet), which leaves that entity recorded as
        // not announced. Returns its handle; the world is then rolled back by the caller.
        private static Entity FailedCreation(World world, Entity first) {
            world.DestroyEntity(first);
            var thrower = new Typed<PrA> { Added = (int e, ref PrA c) => throw new InvalidOperationException("thrown by OnAdded") };
            world.Pool<PrA>().AddListener(thrower);
            Assert.That(() => world.CreateEntity(new PrA { V = 2 }), Throws.InvalidOperationException);
            world.Pool<PrA>().RemoveListener(thrower);
            return world.GetEntity(first.Index);
        }

        // After a rollback (Clear + Load) the next entity created in the slot of a failed creation gets
        // the same handle again. A world listener destroys it while it is created: no OnEntityCreated may
        // follow for it.
        [Test]
        public void CreateEntity_DestroyedWhileCreated_AfterARollbackThatBringsBackAnUnannouncedHandle_IsNotAnnounced() {
            var world = new World();
            var serializer = new WorldSerializer();
            serializer.Register<PrA>();
            var first = world.CreateEntity(new PrA { V = 1 });
            var snapshot = new MemoryStream();
            serializer.Save(world, snapshot);
            var failed = FailedCreation(world, first);

            world.Clear();
            serializer.Load(world, new MemoryStream(snapshot.ToArray()));
            world.DestroyEntity(world.GetEntity(first.Index));
            var listener = new WorldLog();
            listener.Added = e => world.DestroyEntity(world.GetEntity(e));
            world.AddEventListener(listener);

            var again = world.CreateEntity(new PrA { V = 3 });

            Assert.That(again, Is.EqualTo(failed), "test setup: the same handle again");
            Assert.That(world.IsAlive(again), Is.False, "test setup: the listener destroyed it");
            Assert.That(listener.Log, Has.No.Member("created " + again.Index));
        }

        // The record of a creation outlives a Clear when the creation still runs: here the rollback is made
        // by a listener inside a CreateEntity that is nested in another, and the outer one, when the inner
        // one returns, has its entity recorded again. The snapshot brings that handle back for an entity
        // created with a world listener, which destroys it while it is created: its destroy finds the
        // record and tells no one, and must not leave the creation to be announced afterwards.
        [Test]
        public void CreateEntity_DestroyedWhileCreated_AfterARollbackInsideTheCreationThatHadItsHandle_IsNotAnnounced() {
            var world = new World();
            var serializer = new WorldSerializer();
            serializer.Register<PrA>();
            var first = world.CreateEntity(new PrA { V = 1 });
            var snapshot = new MemoryStream();
            serializer.Save(world, snapshot);
            world.DestroyEntity(first);
            var log = new WorldLog();
            bool armed = false;
            log.Added = e => {
                if (armed) {
                    armed = false;
                    world.DestroyEntity(world.GetEntity(e));
                }
            };
            Entity again = default;
            world.Pool<PrA>().AddListener(new Typed<PrA> {
                Added = (int e, ref PrA c) => {
                    if (c.V == 2) {
                        // The entity being created has the handle the snapshot will give out again.
                        world.CreateEntity(new PrA { V = 3 });
                        world.AddEventListener(log);
                        world.DestroyEntity(world.GetEntity(first.Index));
                        armed = true;
                        again = world.CreateEntity(new PrA { V = 4 });
                    } else if (c.V == 3) {
                        world.Clear();
                        serializer.Load(world, new MemoryStream(snapshot.ToArray()));
                    }
                }
            });

            var outer = world.CreateEntity(new PrA { V = 2 });

            Assert.That(again, Is.EqualTo(outer), "test setup: the same handle again");
            Assert.That(world.IsAlive(again), Is.False, "test setup: the world listener destroyed it");
            Assert.That(log.Log, Is.EqualTo(new[] {
                "destroyed " + first.Index, "removed A " + first.Index, "added A " + again.Index, "removed A " + again.Index,
            }));
        }

        // As above, with a NextTick (outside a runner) before the rollback: it drops the entries of the
        // creations in progress, so the load cannot empty the one the inner creation pushed, and the outer
        // creation's entity is recorded again when the inner one returns. The destroy of the entity with
        // its handle finds that entry and tells no one; the creation still must not be announced.
        [Test]
        public void CreateEntity_DestroyedWhileCreated_AfterANextTickAndARollbackInsideTheCreationThatHadItsHandle_IsNotAnnounced() {
            var world = new World();
            var serializer = new WorldSerializer();
            serializer.Register<PrA>();
            var first = world.CreateEntity(new PrA { V = 1 });
            var snapshot = new MemoryStream();
            serializer.Save(world, snapshot);
            world.DestroyEntity(first);
            var log = new WorldLog();
            bool armed = false;
            log.Added = e => {
                if (armed) {
                    armed = false;
                    world.DestroyEntity(world.GetEntity(e));
                }
            };
            Entity again = default;
            world.Pool<PrA>().AddListener(new Typed<PrA> {
                Added = (int e, ref PrA c) => {
                    if (c.V == 2) {
                        world.CreateEntity(new PrA { V = 3 });
                        world.AddEventListener(log);
                        world.DestroyEntity(world.GetEntity(first.Index));
                        armed = true;
                        again = world.CreateEntity(new PrA { V = 4 });
                    } else if (c.V == 3) {
                        world.NextTick();
                        world.Clear();
                        serializer.Load(world, new MemoryStream(snapshot.ToArray()));
                    }
                }
            });

            var outer = world.CreateEntity(new PrA { V = 2 });

            Assert.That(again, Is.EqualTo(outer), "test setup: the same handle again");
            Assert.That(world.IsAlive(again), Is.False, "test setup: the world listener destroyed it");
            Assert.That(log.Log, Has.No.Member("created " + again.Index));
        }

        // The same rollback, and the entity lives: it was announced (OnEntityCreated), so its destroy is
        // announced too. Before the fix the entry of the failed creation outlived the rollback and the entity
        // with the same handle was taken for one that was never announced. (2.4.0 kept no such entry: it
        // announced every destroy.)
        [Test]
        public void DestroyEntity_AfterARollbackThatBringsBackAnUnannouncedHandle_IsAnnounced() {
            var world = new World();
            var serializer = new WorldSerializer();
            serializer.Register<PrA>();
            var first = world.CreateEntity(new PrA { V = 1 });
            var snapshot = new MemoryStream();
            serializer.Save(world, snapshot);
            var failed = FailedCreation(world, first);

            world.Clear();
            serializer.Load(world, new MemoryStream(snapshot.ToArray()));
            world.DestroyEntity(world.GetEntity(first.Index));
            var listener = new WorldLog();
            world.AddEventListener(listener);

            var again = world.CreateEntity(new PrA { V = 3 });
            world.DestroyEntity(again);

            Assert.That(again, Is.EqualTo(failed), "test setup: the same handle again");
            Assert.That(listener.Log, Is.EqualTo(new[] {
                "added A " + again.Index, "created " + again.Index, "destroyed " + again.Index, "removed A " + again.Index,
            }));
        }

        // The same without a Clear: the world is empty because the failed entity was destroyed, and Load
        // alone brings the generation of the slot back.
        [Test]
        public void DestroyEntity_AfterALoadIntoTheEmptiedWorldThatBringsBackAnUnannouncedHandle_IsAnnounced() {
            var world = new World();
            var serializer = new WorldSerializer();
            serializer.Register<PrA>();
            var first = world.CreateEntity(new PrA { V = 1 });
            var snapshot = new MemoryStream();
            serializer.Save(world, snapshot);
            var failed = FailedCreation(world, first);
            Assert.That(world.IsAlive(failed), Is.True, "test setup: the entity of the failed creation stays");

            world.DestroyEntity(failed);
            serializer.Load(world, new MemoryStream(snapshot.ToArray()));
            world.DestroyEntity(world.GetEntity(first.Index));
            var listener = new WorldLog();
            world.AddEventListener(listener);

            var again = world.CreateEntity(new PrA { V = 3 });
            world.DestroyEntity(again);

            Assert.That(again, Is.EqualTo(failed), "test setup: the same handle again");
            Assert.That(listener.Log, Has.Member("destroyed " + again.Index));
        }

        // A rollback may be made by a listener in the middle of a CreateEntity that is nested in others.
        // The entities those were making are gone, but the creations still run: what the world keeps of
        // them must not be given to the creations that follow the rollback. Here an entity created (and
        // finished) after it is destroyed once a world listener is subscribed: the listener is told.
        [Test]
        public void Rollback_InsideNestedCreations_AnEntityCreatedAfterItIsNotTakenForOneStillBeingCreated() {
            var world = new World();
            var serializer = new WorldSerializer();
            serializer.Register<PrA>();
            var empty = new MemoryStream();
            serializer.Save(world, empty);
            var log = new WorldLog();
            Entity afterRollback = default;
            world.Pool<PrA>().AddListener(new Typed<PrA> {
                Added = (int e, ref PrA c) => {
                    switch (c.V) {
                        case 1:
                            world.CreateEntity(new PrA { V = 2 });
                            break;
                        case 2:
                            world.CreateEntity(new PrA { V = 3 });
                            // The creation of the entity with V = 3 has ended; the one of V = 2 goes on.
                            world.DestroyEntity(afterRollback);
                            break;
                        case 3:
                            world.Clear();
                            serializer.Load(world, new MemoryStream(empty.ToArray()));
                            afterRollback = world.CreateEntity(new PrA { V = 4 });
                            world.AddEventListener(log);
                            break;
                        case 4:
                            world.CreateEntity(new PrA { V = 5 });
                            break;
                    }
                }
            });

            world.CreateEntity(new PrA { V = 1 });

            Assert.That(world.IsAlive(afterRollback), Is.False, "test setup: the entity created after the rollback was destroyed");
            Assert.That(log.Log, Is.EqualTo(new[] { "destroyed " + afterRollback.Index, "removed A " + afterRollback.Index }));
        }

        // The rollback made inside a creation nested in another, and the snapshot gives the handle of the
        // outer creation's entity to an entity created with a world listener, which lives: it was announced,
        // so its destroy (still inside the outer creation) is announced too. Before the fix the outer
        // creation put its entry back when the inner one ended, and the destroy was taken for the one of
        // the entity it was making.
        [Test]
        public void DestroyEntity_AfterARollbackInsideTheCreationThatHadItsHandle_IsAnnounced() {
            var world = new World();
            var serializer = new WorldSerializer();
            serializer.Register<PrA>();
            var first = world.CreateEntity(new PrA { V = 1 });
            var snapshot = new MemoryStream();
            serializer.Save(world, snapshot);
            world.DestroyEntity(first);
            var log = new WorldLog();
            Entity again = default;
            world.Pool<PrA>().AddListener(new Typed<PrA> {
                Added = (int e, ref PrA c) => {
                    if (c.V == 2) {
                        world.CreateEntity(new PrA { V = 3 });
                        world.AddEventListener(log);
                        world.DestroyEntity(world.GetEntity(first.Index));
                        again = world.CreateEntity(new PrA { V = 4 });
                        world.DestroyEntity(again);
                    } else if (c.V == 3) {
                        world.Clear();
                        serializer.Load(world, new MemoryStream(snapshot.ToArray()));
                    }
                }
            });

            var outer = world.CreateEntity(new PrA { V = 2 });

            Assert.That(again, Is.EqualTo(outer), "test setup: the same handle again");
            Assert.That(log.Log, Is.EqualTo(new[] {
                "destroyed " + first.Index, "removed A " + first.Index,
                "added A " + again.Index, "created " + again.Index, "destroyed " + again.Index, "removed A " + again.Index,
            }));
        }

        private sealed class CheckpointOnAdded : IComponentListener<PrB> {
            public Action Checkpoint;
            private bool _done;

            public void OnAdded(int entityIndex, ref PrB component) {
                if (!_done) {
                    _done = true;
                    Checkpoint();
                }
            }

            public void OnRemoved(int entityIndex, ref PrB component) {
            }
        }

        private static WorldSerializer SerializerAB() {
            var serializer = new WorldSerializer();
            serializer.Register<PrA>();
            serializer.Register<PrB>();
            return serializer;
        }

        private static World BuildAB(int count) {
            var world = new World();
            for (int i = 0; i < count; i++) {
                var e = world.CreateEntity(new PrA { V = i });
                if (i % 2 == 0) {
                    world.Add(e, new PrB { L = i * 1000L });
                }
            }
            return world;
        }

        private static string Describe(World world) {
            var sb = new System.Text.StringBuilder();
            foreach (var e in world.AliveEntities) {
                sb.Append(e.Index).Append('g').Append(e.Generation);
                if (world.Has<PrA>(e)) sb.Append(" A").Append(world.Get<PrA>(e).V);
                if (world.Has<PrB>(e)) sb.Append(" B").Append(world.Get<PrB>(e).L);
                sb.Append('\n');
            }
            return sb.ToString();
        }

        // Pool listeners run during Load (documented). One of them saves the world with the serializer
        // that is loading it (a checkpoint on some event): the Load goes on with what it read.
        [Test]
        public void Load_AListenerSavesWithTheSameSerializer_TheLoadedWorldIsTheSavedOne() {
            var source = BuildAB(200);
            var serializer = SerializerAB();
            var bytes = new MemoryStream();
            serializer.Save(source, bytes);

            var world = new World();
            var checkpoint = new MemoryStream();
            world.Pool<PrB>().AddListener(new CheckpointOnAdded { Checkpoint = () => serializer.Save(world, checkpoint) });
            serializer.Load(world, new MemoryStream(bytes.ToArray()));

            Assert.That(checkpoint.Length, Is.GreaterThan(0), "test setup: the listener saved");
            Assert.That(Describe(world), Is.EqualTo(Describe(source)));
        }

        // The same with a Load: a listener of the world being loaded loads another world with the same
        // serializer. Both worlds are the saved ones.
        [Test]
        public void Load_AListenerLoadsAnotherWorldWithTheSameSerializer_BothWorldsAreTheSavedOnes() {
            var source = BuildAB(200);
            var otherSource = BuildAB(61);
            var serializer = SerializerAB();
            var bytes = new MemoryStream();
            serializer.Save(source, bytes);
            var otherBytes = new MemoryStream();
            serializer.Save(otherSource, otherBytes);

            var world = new World();
            var other = new World();
            world.Pool<PrB>().AddListener(new CheckpointOnAdded {
                Checkpoint = () => serializer.Load(other, new MemoryStream(otherBytes.ToArray()))
            });
            serializer.Load(world, new MemoryStream(bytes.ToArray()));

            Assert.That(Describe(other), Is.EqualTo(Describe(otherSource)));
            Assert.That(Describe(world), Is.EqualTo(Describe(source)));
        }

        // The same, where the slots of the other world hold other generations and the listener also
        // destroys an entity of the world being loaded: the components read after that are checked
        // against the generations this Load restored (a destroyed entity's are dropped), not against the
        // ones of the nested Load. Before the fix both used one array of the serializer, and every
        // component restored after the nested Load was dropped.
        [Test]
        public void Load_AListenerLoadsAnotherWorldAndDestroysAnEntity_TheOtherEntitiesKeepTheirComponents() {
            var source = BuildAB(200);
            var otherSource = new World();
            var made = new List<Entity>();
            for (int i = 0; i < 200; i++) {
                made.Add(otherSource.CreateEntity(new PrA { V = -i }));
            }
            foreach (var e in made) {
                otherSource.DestroyEntity(e);
            }
            for (int i = 0; i < 200; i++) {
                otherSource.CreateEntity(new PrA { V = 1000 + i });
            }
            var serializer = SerializerAB();
            var bytes = new MemoryStream();
            serializer.Save(source, bytes);
            var otherBytes = new MemoryStream();
            serializer.Save(otherSource, otherBytes);

            var world = new World();
            var other = new World();
            bool done = false;
            world.Pool<PrA>().AddListener(new Typed<PrA> {
                Added = (int e, ref PrA c) => {
                    if (!done) {
                        done = true;
                        serializer.Load(other, new MemoryStream(otherBytes.ToArray()));
                        world.DestroyEntity(world.GetEntity(199));
                    }
                }
            });
            serializer.Load(world, new MemoryStream(bytes.ToArray()));
            source.DestroyEntity(source.GetEntity(199));

            Assert.That(other.GetEntity(0).Generation, Is.Not.EqualTo(world.GetEntity(0).Generation), "test setup: other generations");
            Assert.That(Describe(other), Is.EqualTo(Describe(otherSource)));
            Assert.That(Describe(world), Is.EqualTo(Describe(source)));
        }

        // One serializer (formatters registered once), two worlds saved from two threads.
        [Test]
        public void Save_OfTwoWorldsFromTwoThreadsWithOneSerializer_WritesBothSnapshots() {
            var serializer = SerializerAB();
            var first = BuildAB(3000);
            var second = BuildAB(2999);
            byte[] Save(World w) {
                var s = new MemoryStream();
                serializer.Save(w, s);
                return s.ToArray();
            }
            byte[] expectedFirst = Save(first), expectedSecond = Save(second);
            int corrupted = 0;
            void Work(World w, byte[] expected) {
                for (int i = 0; i < 300; i++) {
                    if (!Save(w).AsSpan().SequenceEqual(expected)) {
                        Interlocked.Increment(ref corrupted);
                    }
                }
            }
            var t1 = new Thread(() => Work(first, expectedFirst));
            var t2 = new Thread(() => Work(second, expectedSecond));
            t1.Start();
            t2.Start();
            t1.Join();
            t2.Join();

            Assert.That(corrupted, Is.EqualTo(0));
        }

        // Takes what is written and keeps nothing, so the stream allocates nothing itself.
        private sealed class CountingStream : Stream {
            public long Written;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => Written;
            public override long Position { get => Written; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => Written += count;
            public override void Write(ReadOnlySpan<byte> buffer) => Written += buffer.Length;
            public override void WriteByte(byte value) => Written++;
        }

        // The buffer is taken out of the serializer while a Save or Load uses it and put back afterwards:
        // one call after another keeps using the same one. (A call allocates its reader or writer and
        // the names of the types; the buffer is 16 KB.)
        [Test]
        public void SaveAndLoad_OneAfterAnother_DoNotAllocateTheBufferAgain() {
            var serializer = SerializerAB();
            var world = BuildAB(500);
            var bytes = new MemoryStream();
            serializer.Save(world, bytes);
            byte[] snapshot = bytes.ToArray();
            var sink = new CountingStream();
            var target = new World();
            for (int i = 0; i < 3; i++) {
                serializer.Save(world, sink);
                target.Clear();
                serializer.Load(target, new MemoryStream(snapshot));
            }

            const int Calls = 20;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Calls; i++) {
                serializer.Save(world, sink);
            }
            long perSave = (GC.GetAllocatedBytesForCurrentThread() - before) / Calls;

            var streams = new MemoryStream[Calls];
            for (int i = 0; i < Calls; i++) {
                streams[i] = new MemoryStream(snapshot);
            }
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Calls; i++) {
                target.Clear();
                serializer.Load(target, streams[i]);
            }
            long perLoad = (GC.GetAllocatedBytesForCurrentThread() - before) / Calls;

            Assert.That(perSave, Is.LessThan(4096), "bytes allocated per Save");
            Assert.That(perLoad, Is.LessThan(4096), "bytes allocated per Load");
        }

        private sealed class FailingStream : Stream {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new IOException("the disk is full");
        }

        // A Save that the stream makes throw puts the buffer back as well: the Saves after it (an autosave
        // tried again every frame) do not allocate one each.
        [Test]
        public void Save_ThatThrows_PutsTheBufferBack() {
            var serializer = SerializerAB();
            var world = BuildAB(500);
            var sink = new CountingStream();
            serializer.Save(world, sink);
            Assert.That(() => serializer.Save(world, new FailingStream()), Throws.InstanceOf<IOException>());
            // The first Save after the failure would allocate the buffer if the failed one kept it.
            long before = GC.GetAllocatedBytesForCurrentThread();
            serializer.Save(world, sink);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(allocated, Is.LessThan(4096), "bytes allocated by the Save after the one that threw");
        }
    }
}
