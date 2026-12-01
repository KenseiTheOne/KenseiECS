#if KENSEI_DEBUG
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // WorldRegistry is process-wide and other tests create worlds too: these tests look for
    // their own worlds and runners in the lists, never at the counts.
    [TestFixture]
    public class WorldRegistryTests {
        private static List<World> Worlds() {
            var result = new List<World>();
            WorldRegistry.GetWorlds(result);
            return result;
        }

        private static List<SystemsRunner> Runners() {
            var result = new List<SystemsRunner>();
            WorldRegistry.GetRunners(result);
            return result;
        }

        private static bool ListsWorldId(int id) {
            foreach (var world in Worlds()) {
                if (world.Id == id) {
                    return true;
                }
            }
            return false;
        }

        [Test]
        public void TwoWorldsCreatedInCode_AreBothListed_InCreationOrder() {
            var first = new World();
            var second = new World();
            try {
                var worlds = Worlds();
                int a = worlds.IndexOf(first);
                int b = worlds.IndexOf(second);
                Assert.That(a, Is.GreaterThanOrEqualTo(0), "the first world must be listed");
                Assert.That(b, Is.GreaterThanOrEqualTo(0), "the second world must be listed");
                Assert.That(a, Is.LessThan(b), "worlds must be listed in creation order");
            } finally {
                first.Destroy();
                second.Destroy();
            }
        }

        [Test]
        public void DestroyedWorld_IsDropped_OtherStaysListed() {
            var kept = new World();
            var destroyed = new World();
            destroyed.Destroy();
            try {
                var worlds = Worlds();
                Assert.That(worlds, Does.Not.Contain(destroyed), "a destroyed world must not be listed");
                Assert.That(worlds, Does.Contain(kept), "a live world must stay listed when another is destroyed");
            } finally {
                kept.Destroy();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference<World> CreateUnreferencedWorld(out int id) {
            var world = new World();
            world.CreateEntity(new Position());
            id = world.Id;
            Assert.That(ListsWorldId(id), Is.True, "a new world must be listed while it is referenced");
            return new WeakReference<World>(world);
        }

        // TryGetTarget in a separate frame: called in the test itself, the target it hands out can
        // stay in a hidden local of the test's frame and be kept alive by it through GC.Collect.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsAlive(WeakReference<World> weak) {
            return weak.TryGetTarget(out _);
        }

        [Test]
        public void WorldNobodyHolds_IsCollected_AndDropsOut() {
            var weak = CreateUnreferencedWorld(out int id);
            for (int i = 0; i < 3 && IsAlive(weak); i++) {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            Assert.That(IsAlive(weak), Is.False, "the registry must not keep an undestroyed world alive");
            Assert.That(ListsWorldId(id), Is.False, "a collected world must not be listed");
        }

        [Test]
        public void ManyUnreferencedWorlds_DoNotAccumulate() {
            for (int i = 0; i < 1000; i++) {
                CreateUnreferencedWorld(out _);
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var world = new World();
            try {
                Assert.That(Worlds(), Does.Contain(world), "a world created after a sweep must be listed");
                Assert.That(Worlds().Count, Is.LessThan(1000), "collected worlds must not stay listed");
            } finally {
                world.Destroy();
            }
        }

        [Test]
        public void RootRunner_IsListedAfterInit_NotBefore() {
            var world = new World();
            var runner = new SystemsRunner(world);
            try {
                Assert.That(Runners(), Does.Not.Contain(runner), "a runner must not be listed before Init");
                runner.Init();
                Assert.That(Runners(), Does.Contain(runner), "a root runner must be listed after Init");
                runner.Destroy();
                runner.Init();
                Assert.That(Runners().FindAll(r => r == runner).Count, Is.EqualTo(1), "a second Init must not list the runner twice");
            } finally {
                runner.Destroy();
                world.Destroy();
            }
        }

        [Test]
        public void NestedRunner_IsNotListed() {
            var world = new World();
            var root = new SystemsRunner(world);
            var phase = new SystemsRunner(world);
            root.AddPhase("fixed", phase);
            try {
                root.Init();
                var runners = Runners();
                Assert.That(runners, Does.Contain(root), "the root runner must be listed");
                Assert.That(runners, Does.Not.Contain(phase), "a nested runner must not be listed on its own");
            } finally {
                root.Destroy();
                world.Destroy();
            }
        }

        [Test]
        public void RunnerOfDestroyedWorld_IsDropped() {
            var world = new World();
            var runner = new SystemsRunner(world);
            runner.Init();
            runner.Destroy();
            world.Destroy();
            Assert.That(Runners(), Does.Not.Contain(runner), "the runner of a destroyed world must not be listed");
        }
    }
}
#endif
