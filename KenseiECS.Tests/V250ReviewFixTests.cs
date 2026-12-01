using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // Findings of the second 2.4.0 review: a PendingEntity used after its buffer was played back,
    // SystemsRunner.Destroy with a throwing system, an iteration guard left held by an enumerator
    // that was never disposed, and the operations that stopped half-way when user code threw
    // (CopyEntity with AutoCopy, World.Clear with AutoReset, the OneFrame cleanup of one pool and
    // the cleanup of a disabled runner).
    [TestFixture]
    public class V250ReviewFixTests {
        private struct Plain : IComponent {
            public int V;
        }

        private struct Other : IComponent {
            public int V;
        }

        private struct Third : IComponent {
            public int V;
        }

        private struct ThrowingCopy : IComponent, IAutoCopy<ThrowingCopy> {
            public bool Throw;

            public void AutoCopy(ref ThrowingCopy c) {
                if (c.Throw) {
                    throw new InvalidOperationException("copy failed");
                }
            }
        }

        private sealed class TypedListener<T> : IComponentListener<T> where T : struct, IComponent {
            public Action<int> Removed;

            public void OnAdded(int entityIndex, ref T component) {
            }

            public void OnRemoved(int entityIndex, ref T component) {
                Removed?.Invoke(entityIndex);
            }
        }

        private sealed class WorldLog : IWorldEventListener {
            public readonly List<string> Log = new();

            public void OnEntityCreated(int entityIndex) => Log.Add("created " + entityIndex);
            public void OnEntityDestroyed(int entityIndex) => Log.Add("destroyed " + entityIndex);
            public void OnComponentAdded(int entityIndex, int typeIndex) => Log.Add("added " + entityIndex);
            public void OnComponentRemoved(int entityIndex, int typeIndex) => Log.Add("removed " + entityIndex);
        }

        // ------------------------------------------------------------------ the build this run tests

        // CI runs the tests also with -p:KenseiIl2Cpp=true (ENABLE_IL2CPP): this pins that the define
        // reached the package sources, so that run tests the IL2CPP code paths and not the .NET ones again.
        [Test]
        public void FilterEnumerator_IsTheOneOfThisBuild() {
            var field = typeof(Filter.Enumerator).GetField("_entities", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.That(field, Is.Not.Null);
#if ENABLE_IL2CPP
            Assert.That(field.FieldType, Is.EqualTo(typeof(int[])), "ENABLE_IL2CPP: the enumerator walks the raw array");
#else
            Assert.That(field.FieldType, Is.EqualTo(typeof(Span<int>)), "without ENABLE_IL2CPP: the enumerator walks a span");
#endif
        }

        // ------------------------------------------------------------------ PendingEntity of another Playback

#if KENSEI_DEBUG
        [Test]
        public void PendingEntity_FromBeforeTheLastPlayback_Throws() {
            var world = new World();
            var buffer = new CommandBuffer();
            var pending = buffer.CreateEntity(new Plain { V = 1 });
            buffer.Playback(world);

            Assert.That(() => buffer.Add(pending, new Other()),
                Throws.InvalidOperationException.With.Message.Contains("Playback"),
                "the id now names the first entity the next Playback creates, not the one it was handed out for");
        }

        [Test]
        public void PendingEntity_FromBeforeClear_Throws() {
            var buffer = new CommandBuffer();
            var pending = buffer.CreateEntity(new Plain());
            buffer.Clear();

            Assert.That(() => buffer.DestroyEntity(pending), Throws.InvalidOperationException.With.Message.Contains("Clear"));
        }

        [Test]
        public void PendingEntity_OfAnotherBuffer_Throws() {
            var first = new CommandBuffer();
            var second = new CommandBuffer();
            var pending = first.CreateEntity(new Plain());

            Assert.That(() => second.Set(pending, new Other()),
                Throws.InvalidOperationException.With.Message.Contains("another CommandBuffer"));
            Assert.That(() => second.Remove<Other>(pending), Throws.InvalidOperationException);
        }

        [Test]
        public void PendingEntity_Default_Throws() {
            var buffer = new CommandBuffer();
            buffer.CreateEntity(new Plain());

            Assert.That(() => buffer.Add(default(PendingEntity), new Other()),
                Throws.InvalidOperationException.With.Message.Contains("default"));
        }

        [Test]
        public void PendingEntity_RecordedByAListenerDuringPlayback_IsValidInThatPlayback() {
            var world = new World();
            var buffer = new CommandBuffer();
            world.Pool<Plain>().AddListener(new AddOnCreate(buffer));
            buffer.CreateEntity(new Plain { V = 1 });

            Assert.That(() => buffer.Playback(world), Throws.Nothing);
            Assert.That(world.Pool<Other>().Count, Is.EqualTo(1), "the command recorded on the pending entity ran");
        }

        private sealed class AddOnCreate : IComponentListener<Plain> {
            private readonly CommandBuffer _buffer;

            public AddOnCreate(CommandBuffer buffer) {
                _buffer = buffer;
            }

            public void OnAdded(int entityIndex, ref Plain component) {
                if (component.V == 1) {
                    var pending = _buffer.CreateEntity(new Plain { V = 2 });
                    _buffer.Add(pending, new Other());
                }
            }

            public void OnRemoved(int entityIndex, ref Plain component) {
            }
        }
#endif

        [Test]
        public void PendingEntity_OfTheCurrentRecording_StillWorks() {
            var world = new World();
            var buffer = new CommandBuffer();
            for (int round = 0; round < 3; round++) {
                var pending = buffer.CreateEntity(new Plain { V = round });
                buffer.Add(pending, new Other { V = round });
                buffer.Playback(world);
            }
            Assert.That(world.Pool<Other>().Count, Is.EqualTo(3));
        }

        // ------------------------------------------------------------------ SystemsRunner.Destroy with a throwing system

        private sealed class DestroyProbe : IInitSystem, IDestroySystem {
            private readonly string _name;
            private readonly List<string> _log;
            public bool Throw;

            public DestroyProbe(string name, List<string> log) {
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

        [Test]
        public void Destroy_OneSystemThrows_EverySystemIsDestroyed_AndItsExceptionIsRethrownAsIs() {
            var world = new World();
            var log = new List<string>();
            var group = new SystemsRunner(world).Add(new DestroyProbe("s2", log));
            var thrower = new DestroyProbe("s3", log) { Throw = true };
            var runner = new SystemsRunner(world)
                .Add(new DestroyProbe("s1", log))
                .Add(group)
                .Add(thrower)
                .Add(new DestroyProbe("s4", log));
            runner.Init();

            Assert.That(() => runner.Destroy(), Throws.InvalidOperationException.With.Message.EqualTo("s3 failed"));

            Assert.That(log, Is.EqualTo(new[] { "s4", "s3", "s2", "s1" }), "the systems before and after the throwing one are destroyed");
            Assert.That(runner.IsInitialized, Is.False);
            Assert.That(group.IsInitialized, Is.False, "the nested runner is destroyed too and can be initialized again");

            log.Clear();
            thrower.Throw = false;
            runner.Init();
            runner.Destroy();
            Assert.That(log, Is.EqualTo(new[] { "s4", "s3", "s2", "s1" }), "Init and Destroy work again after the failed Destroy");
        }

        [Test]
        public void Destroy_SeveralSystemsThrow_OneFlatAggregateException_InTheOrderThrown() {
            var world = new World();
            var log = new List<string>();
            var group = new SystemsRunner(world)
                .Add(new DestroyProbe("s2", log) { Throw = true })
                .Add(new DestroyProbe("s3", log) { Throw = true });
            var runner = new SystemsRunner(world)
                .Add(new DestroyProbe("s1", log) { Throw = true })
                .Add(group)
                .Add(new DestroyProbe("s4", log) { Throw = true });
            runner.Init();

            var thrown = Assert.Throws<AggregateException>(() => runner.Destroy());

            Assert.That(log, Is.EqualTo(new[] { "s4", "s3", "s2", "s1" }));
            var messages = new List<string>();
            foreach (var inner in thrown.InnerExceptions) {
                Assert.That(inner, Is.Not.InstanceOf<AggregateException>(), "the errors of a nested runner are not nested");
                messages.Add(inner.Message);
            }
            Assert.That(messages, Is.EqualTo(new[] { "s4 failed", "s3 failed", "s2 failed", "s1 failed" }),
                "the first error first, then the others in the order they were thrown");
            Assert.That(group.IsInitialized, Is.False);
        }

        [Test]
        public void Destroy_NestedRunnerDestroyedOnItsOwn_ThrowsLikeTheRoot() {
            var world = new World();
            var log = new List<string>();
            var group = new SystemsRunner(world)
                .Add(new DestroyProbe("s1", log) { Throw = true })
                .Add(new DestroyProbe("s2", log) { Throw = true });
            group.Init();

            var thrown = Assert.Throws<AggregateException>(() => group.Destroy(world));
            Assert.That(thrown.InnerExceptions.Count, Is.EqualTo(2));
            Assert.That(log, Is.EqualTo(new[] { "s2", "s1" }));
        }

        // ------------------------------------------------------------------ iteration guard of an enumerator never disposed

#if KENSEI_DEBUG
        private static void IterateByHandWithoutDispose(Filter filter) {
            var enumerator = filter.GetEnumerator();
            enumerator.MoveNext();
        }

        private sealed class HandIteratingSystem : IRunSystem {
            public Filter Filter;

            public void Run(World world) {
                IterateByHandWithoutDispose(Filter);
            }
        }

        [Test]
        public void IterationGuard_LeftHeldByAnEnumeratorNeverDisposed_IsReportedAtTheEndOfRun_AndReleased() {
            var world = new World();
            var filter = world.Filter().Inc<Plain>().End();
            var a = world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            var runner = new SystemsRunner(world).Add(new HandIteratingSystem { Filter = filter });
            runner.Init();

            Assert.That(() => runner.Run(),
                Throws.InvalidOperationException.With.Message.Contains(filter.ToString()).And.Message.Contains("Dispose"));

            Assert.That(() => world.DestroyEntity(a), Throws.Nothing,
                "the guard is released: a removal outside any loop is not taken for one during iteration");
            Assert.That(() => {
                foreach (int e in filter) {
                }
            }, Throws.Nothing, "the filter can be iterated again");
        }

        [Test]
        public void IterationGuard_LeftHeldOutsideARunner_IsReportedByNextTick() {
            var world = new World();
            var filter = world.Filter().Inc<Plain>().End();
            var a = world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            IterateByHandWithoutDispose(filter);

            Assert.That(() => world.NextTick(), Throws.InvalidOperationException.With.Message.Contains(filter.ToString()));
            Assert.That(() => world.DestroyEntity(a), Throws.Nothing);
            Assert.That(() => world.NextTick(), Throws.Nothing, "reported once");
        }

        [Test]
        public void IterationGuard_ReleasedEnumeratorDisposedLater_DoesNotUnbalanceTheGuard() {
            var world = new World();
            var filter = world.Filter().Inc<Plain>().End();
            var a = world.CreateEntity(new Plain());
            var b = world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            var leaked = filter.GetEnumerator();
            leaked.MoveNext();
            Assert.That(() => world.NextTick(), Throws.InvalidOperationException);

            leaked.MoveNext();
            leaked.Dispose();

            // A loop started now must still be guarded.
            Assert.That(() => {
                foreach (int e in filter) {
                    world.DestroyEntity(e == a.Index ? b : a);
                }
            }, Throws.InvalidOperationException.With.Message.Contains("visited twice"));
        }

        [Test]
        public void IterationGuard_LoopsThatEnd_AreNotReported() {
            var world = new World();
            var filter = world.Filter().Inc<Plain>().End();
            world.CreateEntity(new Plain());
            var runner = new SystemsRunner(world).Add(new LoopingSystem { Filter = filter });
            runner.Init();

            Assert.That(() => {
                runner.Run();
                runner.Run();
                world.NextTick();
            }, Throws.Nothing);
        }

        private sealed class LoopingSystem : IRunSystem {
            public Filter Filter;

            public void Run(World world) {
                foreach (int e in Filter) {
                    foreach (int inner in Filter) {
                    }
                }
                var enumerator = Filter.GetEnumerator();
                while (enumerator.MoveNext()) {
                }
                enumerator.Dispose();
            }
        }
#endif

        // ------------------------------------------------------------------ CopyEntity whose AutoCopy throws

        [Test]
        public void CopyEntity_AutoCopyThrowsOnTheFirstComponent_NoCopyIsLeft([Values] bool worldListener) {
            var world = new World();
            var log = new WorldLog();
            if (worldListener) {
                world.AddEventListener(log);
            }
            var source = world.CreateEntity(new ThrowingCopy { Throw = true });
            log.Log.Clear();

            Assert.That(() => world.CopyEntity(source), Throws.InvalidOperationException.With.Message.EqualTo("copy failed"));

            Assert.That(world.EntityCount, Is.EqualTo(1), "the half-made copy is destroyed");
            Assert.That(log.Log, Is.Empty, "world listeners never heard of the copy, so they hear nothing of its end either");
            WorldInvariants.AssertConsistent(world, "after a CopyEntity whose AutoCopy threw");
            var next = world.CreateEntity(new Plain());
            Assert.That(world.GetComponentCount(next), Is.EqualTo(1), "the freed slot is reused cleanly");
        }

        [Test]
        public void CopyEntity_AutoCopyThrowsAfterOtherComponents_TheCopyIsDestroyed([Values] bool worldListener) {
            var world = new World();
            var log = new WorldLog();
            if (worldListener) {
                world.AddEventListener(log);
            }
            // Plain first, so it is copied before ThrowingCopy.
            var source = world.CreateEntity(new Plain { V = 1 });
            world.Add(source, new ThrowingCopy { Throw = true });
            var filter = world.Filter().Inc<Plain>().End();
            log.Log.Clear();

            Assert.That(() => world.CopyEntity(source), Throws.InvalidOperationException);

            Assert.That(world.EntityCount, Is.EqualTo(1), "the caller never gets the handle: a partial copy would leak");
            Assert.That(filter.Count, Is.EqualTo(1));
            // Every Add a world listener heard is followed by its Remove; the copy was never announced,
            // so its end is not either.
            Assert.That(log.Log, Has.None.StartsWith("created").And.None.StartsWith("destroyed"));
            Assert.That(log.Log.FindAll(x => x.StartsWith("added")).Count, Is.EqualTo(log.Log.FindAll(x => x.StartsWith("removed")).Count));
            WorldInvariants.AssertConsistent(world, "after a CopyEntity whose AutoCopy threw on its second component");
        }

        // ------------------------------------------------------------------ World.Clear with a throwing AutoReset

        [Test]
        public void Clear_AutoResetThrows_TheWorldIsStillCleared_AndTheFirstExceptionIsRethrown() {
            var world = new World();
            var plainFilter = world.Filter().Inc<Plain>().End();
            var resetFilter = world.Filter().Inc<ThrowingReset>().End();
            var kept = new List<Entity>();
            for (int i = 0; i < 4; i++) {
                var e = world.CreateEntity(new Plain { V = i });
                world.Add(e, new ThrowingReset { Throw = i % 2 == 0 });
                world.Add(e, new Other());
                kept.Add(e);
            }

            Assert.That(() => world.Clear(), Throws.InvalidOperationException.With.Message.EqualTo("reset failed"));

            Assert.That(world.EntityCount, Is.EqualTo(0));
            Assert.That(world.Pool<Plain>().Count, Is.EqualTo(0));
            Assert.That(world.Pool<ThrowingReset>().Count, Is.EqualTo(0), "the pool whose AutoReset threw is emptied too");
            Assert.That(world.Pool<Other>().Count, Is.EqualTo(0), "the pools after it are cleared");
            Assert.That(plainFilter.Count, Is.EqualTo(0));
            Assert.That(resetFilter.Count, Is.EqualTo(0), "the filters are cleared");
            foreach (var e in kept) {
                Assert.That(world.IsAlive(e), Is.False);
            }
            WorldInvariants.AssertConsistent(world, "after a Clear whose AutoReset threw");
            var fresh = world.CreateEntity(new ThrowingReset());
            Assert.That(resetFilter.Count, Is.EqualTo(1));
            Assert.That(world.Has<Plain>(fresh), Is.False);
        }

        // ------------------------------------------------------------------ OneFrame cleanup of one pool

        [Test]
        public void OneFrameCleanup_OnRemovedThrowsForOneComponent_TheRestOfThePoolIsCleaned() {
            var world = new World();
            // The cleanup walks the pool from the last component down: the failing one is in the middle.
            world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            var failing = world.CreateEntity(new Plain { V = 1 });
            world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            var listener = new TypedListener<Plain> { Removed = e => { if (e == failing.Index) throw new InvalidOperationException("listener failed"); } };
            world.Pool<Plain>().AddListener(listener);
            var runner = new SystemsRunner(world).OneFrame<Plain>().OneFrame<Other>();
            runner.Init();
            world.CreateEntity(new Other());

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.EqualTo("listener failed"));

            Assert.That(world.Pool<Plain>().Count, Is.EqualTo(1), "only the component whose OnRemoved threw stays, as after any Remove");
            Assert.That(world.Has<Plain>(failing), Is.True);
            Assert.That(world.Pool<Other>().Count, Is.EqualTo(0), "the next OneFrame type is cleaned too");
            WorldInvariants.AssertConsistent(world, "after a cleanup whose listener threw");
        }

        [Test]
        public void OneFrameCleanup_AutoResetThrows_TheRestOfThePoolIsCleaned_AndTheFirstExceptionWins() {
            var world = new World();
            // The cleanup walks the pool from the last component down.
            world.CreateEntity(new ThrowingReset());
            world.CreateEntity(new ThrowingReset { Throw = true });
            world.CreateEntity(new ThrowingReset());
            world.CreateEntity(new ThrowingReset { Throw = true });
            world.CreateEntity(new ThrowingReset());
            var runner = new SystemsRunner(world).OneFrame<ThrowingReset>();
            runner.Init();

            var thrown = Assert.Throws<InvalidOperationException>(() => runner.Run());
            Assert.That(thrown.Message, Is.EqualTo("reset failed"));

            Assert.That(world.Pool<ThrowingReset>().Count, Is.EqualTo(2), "the two components whose AutoReset threw stay");
            Assert.That(world.EntityCount, Is.EqualTo(2));
            WorldInvariants.AssertConsistent(world, "after a cleanup whose AutoReset threw");
        }

        [Test]
        public void OneFrameCleanup_TwoListenersThrow_TheFirstExceptionIsReported() {
            var world = new World();
            world.CreateEntity(new Plain());
            var e1 = world.CreateEntity(new Plain());
            var e2 = world.CreateEntity(new Plain());
            world.CreateEntity(new Plain());
            var listener = new TypedListener<Plain> {
                Removed = e => {
                    if (e == e2.Index) throw new InvalidOperationException("first");
                    if (e == e1.Index) throw new InvalidOperationException("second");
                }
            };
            world.Pool<Plain>().AddListener(listener);
            var runner = new SystemsRunner(world).OneFrame<Plain>();
            runner.Init();

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.EqualTo("first"));
            Assert.That(world.Pool<Plain>().Count, Is.EqualTo(2));
        }

        // ------------------------------------------------------------------ cleanup of a disabled runner

        [Test]
        public void DisabledRunner_ACleanupThrows_TheOtherCleanWhenDisabledTypesAreStillCleaned() {
            var world = new World();
            var listener = new TypedListener<Plain> { Removed = e => throw new InvalidOperationException("cleanup failed") };
            world.Pool<Plain>().AddListener(listener);
            var group = new SystemsRunner(world).OneFrame<Third>(cleanWhenDisabled: true);
            var runner = new SystemsRunner(world)
                .OneFrame<Plain>(cleanWhenDisabled: true)
                .OneFrame<Other>(cleanWhenDisabled: true)
                .Add(group);
            runner.Init();
            runner.SetActive(false);
            world.CreateEntity(new Plain());
            world.CreateEntity(new Other());
            world.CreateEntity(new Third());

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.EqualTo("cleanup failed"));

            Assert.That(world.Pool<Other>().Count, Is.EqualTo(0), "the type after the failing one is cleaned");
            Assert.That(world.Pool<Third>().Count, Is.EqualTo(0), "and the types of the inline group skipped with the runner");
        }

        [Test]
        public void DisabledGroup_ACleanupThrows_TheOtherCleanWhenDisabledTypesAreStillCleaned() {
            var world = new World();
            var listener = new TypedListener<Plain> { Removed = e => throw new InvalidOperationException("cleanup failed") };
            world.Pool<Plain>().AddListener(listener);
            var group = new SystemsRunner(world)
                .OneFrame<Plain>(cleanWhenDisabled: true)
                .OneFrame<Other>(cleanWhenDisabled: true);
            var runner = new SystemsRunner(world).AddGroup("group", group);
            runner.Init();
            runner.SetActive("group", false);
            world.CreateEntity(new Plain());
            world.CreateEntity(new Other());

            Assert.That(() => runner.Run(), Throws.InvalidOperationException.With.Message.EqualTo("cleanup failed"));
            Assert.That(world.Pool<Other>().Count, Is.EqualTo(0));
        }
    }
}
