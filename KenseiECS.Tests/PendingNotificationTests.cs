using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // The cases where a notification the world or a filter keeps out of its bookkeeping (World._unposted,
    // Filter._pending) has to be written down because something changed behind it without a notification
    // of its own, and what Add returns after such a notification. ReentrantListenerMatrixTests covers a
    // single listener that re-enters the world; these need two listeners, or look at something no
    // listener hears.
    [TestFixture]
    public class PendingNotificationTests {
        private struct PnFirst : IComponent { public int V; }
        private struct PnSecond : IComponent { public int V; }
        private struct PnThird : IComponent { public int V; }

        // PnFirst gets a lower type index than PnSecond: a DestroyEntity removes it first.
        [OneTimeSetUp]
        public void RegisterTypes() {
            int first = ComponentType<PnFirst>.Index;
            int second = ComponentType<PnSecond>.Index;
            Assert.That(first, Is.LessThan(second), "test setup: PnFirst is registered before PnSecond");
        }

        private sealed class WorldLog : IWorldEventListener {
            private readonly List<string> _log;
            private readonly string _name;
            public Action<int, int> Added;

            public WorldLog(string name, List<string> log) {
                _name = name;
                _log = log;
            }

            private static string Type(int type) {
                return type == ComponentType<PnFirst>.Index ? "First" : type == ComponentType<PnSecond>.Index ? "Second"
                    : type == ComponentType<PnThird>.Index ? "Third" : "?";
            }

            public void OnEntityCreated(int entityIndex) => _log.Add(_name + " created " + entityIndex);
            public void OnEntityDestroyed(int entityIndex) => _log.Add(_name + " destroyed " + entityIndex);

            public void OnComponentAdded(int entityIndex, int typeIndex) {
                _log.Add(_name + " added " + Type(typeIndex) + " " + entityIndex);
                Added?.Invoke(entityIndex, typeIndex);
            }

            public void OnComponentRemoved(int entityIndex, int typeIndex) => _log.Add(_name + " removed " + Type(typeIndex) + " " + entityIndex);
        }

        private sealed class Typed<T> : IComponentListener<T> where T : struct, IComponent {
            public Action<int> Added;
            public Action<int> Removed;

            public void OnAdded(int entityIndex, ref T component) => Added?.Invoke(entityIndex);
            public void OnRemoved(int entityIndex, ref T component) => Removed?.Invoke(entityIndex);
        }

        private sealed class FilterLog : IFilterListener {
            private readonly List<string> _log;
            private readonly string _name;
            public Action<int> Entered;
            public Action<int> Left;

            public FilterLog(string name, List<string> log) {
                _name = name;
                _log = log;
            }

            public void OnEntityAdded(Filter filter, int entityIndex) {
                _log?.Add(_name + " entered " + entityIndex);
                Entered?.Invoke(entityIndex);
            }

            public void OnEntityRemoved(Filter filter, int entityIndex) {
                _log?.Add(_name + " left " + entityIndex);
                Left?.Invoke(entityIndex);
            }
        }

        // The first world listener runs Warmup, which tells no world listener of what happens during it;
        // a typed listener answers the temporary entity of the Warmup by removing the component the
        // world listeners are being told about. The second world listener must not be told of an Add
        // that no longer holds.
        [Test]
        public void WorldListeners_ComponentRemovedWhileEventsAreSuppressed_TheNextListenerIsNotToldOfTheAdd() {
            var world = new World();
            var log = new List<string>();
            var target = world.CreateEntity(new PnSecond());
            world.Pool<PnFirst>().AddListener(new Typed<PnFirst> {
                Added = e => {
                    // Only for the temporary entity of the Warmup.
                    if (e != target.Index) {
                        world.Remove<PnFirst>(target);
                    }
                }
            });
            bool warmed = false;
            world.AddEventListener(new WorldLog("w0", log) {
                Added = (e, type) => {
                    if (!warmed && type == ComponentType<PnFirst>.Index) {
                        warmed = true;
                        world.Warmup();
                    }
                }
            });
            world.AddEventListener(new WorldLog("w1", log));

            world.Add(target, new PnFirst());

            Assert.That(world.Has<PnFirst>(target), Is.False, "test setup: the component was removed during the Warmup");
            Assert.That(log, Is.EqualTo(new[] { "w0 added First " + target.Index }));
        }

        // An entity is destroyed while it is still being created without world listeners (so its destroy
        // is told to no one), and the destroy is interrupted: a listener of its first component throws,
        // the slot is released and the components left are dropped from the entity without a
        // notification. The world listener after the one that destroyed it must not be told of the
        // component whose Add they were being told about.
        [Test]
        public void WorldListeners_ComponentDroppedByAnInterruptedDestroy_TheNextListenerIsNotToldOfTheAdd() {
            var world = new World();
            var log = new List<string>();
            var w0 = new WorldLog("w0", log);
            var w1 = new WorldLog("w1", log);
            bool subscribed = false;
            world.Pool<PnFirst>().AddListener(new Typed<PnFirst> {
                Added = e => {
                    if (!subscribed) {
                        subscribed = true;
                        world.AddEventListener(w0);
                        world.AddEventListener(w1);
                        world.Add(world.GetEntity(e), new PnSecond());
                    }
                },
                Removed = e => throw new InvalidOperationException("thrown by the listener of the first component")
            });
            bool destroyed = false;
            w0.Added = (e, type) => {
                if (!destroyed && type == ComponentType<PnSecond>.Index) {
                    destroyed = true;
                    Assert.That(() => world.DestroyEntity(world.GetEntity(e)), Throws.InvalidOperationException);
                }
            };

            var entity = world.CreateEntity(new PnFirst());

            Assert.That(world.IsAlive(entity), Is.False, "test setup: the entity was destroyed while it was created");
            Assert.That(log, Is.EqualTo(new[] { "w0 added Second " + entity.Index }),
                "w1 is told of nothing: the component is no longer the entity's, and the entity was never announced");
        }

        // The only listener of the filter of the added component unsubscribes in OnEntityAdded and removes
        // the component again. With that listener gone and one world listener, the removal looks like
        // one that no user code runs before and that nothing has to be kept for, but the Add it undoes
        // is still in progress, with its listeners not told yet: the world listener, which has not
        // heard of the Add, hears of neither.
        [Test]
        public void WorldListener_OnlyFilterListenerLeavesAndUndoesTheAdd_IsToldOfNeither() {
            var world = new World();
            var log = new List<string>();
            var entity = world.CreateEntity(new PnSecond());
            var filter = world.Filter().Inc<PnFirst>().End();
            FilterLog leaving = null;
            leaving = new FilterLog("f0", log) {
                Entered = e => {
                    filter.RemoveListener(leaving);
                    world.Remove<PnFirst>(world.GetEntity(e));
                }
            };
            filter.AddListener(leaving);
            world.AddEventListener(new WorldLog("w0", log));

            world.Add(entity, new PnFirst());

            Assert.That(world.Has<PnFirst>(entity), Is.False, "test setup: the component was removed again");
            Assert.That(log, Is.EqualTo(new[] { "f0 entered " + entity.Index }));
        }

        // The same for a removal: the only filter listener leaves in OnEntityRemoved and adds the
        // component back.
        [Test]
        public void WorldListener_OnlyFilterListenerLeavesAndUndoesTheRemove_IsToldOfNeither() {
            var world = new World();
            var log = new List<string>();
            var entity = world.CreateEntity(new PnSecond());
            world.Add(entity, new PnFirst());
            var filter = world.Filter().Inc<PnFirst>().End();
            FilterLog leaving = null;
            leaving = new FilterLog("f0", log) {
                Left = e => {
                    filter.RemoveListener(leaving);
                    world.Add(world.GetEntity(e), new PnFirst());
                }
            };
            filter.AddListener(leaving);
            world.AddEventListener(new WorldLog("w0", log));

            world.Remove<PnFirst>(entity);

            Assert.That(world.Has<PnFirst>(entity), Is.True, "test setup: the component was added back");
            Assert.That(log, Is.EqualTo(new[] { "f0 left " + entity.Index }));
        }

        // The ref Add returns after world listeners ran: when one of them destroyed the entity and a new
        // entity with the same component took the slot, the ref is the scratch value, not the new
        // entity's component.
        [Test]
        public void Add_WorldListenerReplacesTheEntityInTheSlot_TheReturnedRefIsNotTheNewEntitysComponent() {
            var world = new World();
            var log = new List<string>();
            var entity = world.CreateEntity(new PnSecond());
            Entity replacement = default;
            bool replaced = false;
            world.AddEventListener(new WorldLog("w0", log) {
                Added = (e, type) => {
                    if (!replaced && type == ComponentType<PnFirst>.Index) {
                        replaced = true;
                        world.DestroyEntity(world.GetEntity(e));
                        replacement = world.CreateEntity(new PnFirst { V = 7 });
                    }
                }
            });
            world.AddEventListener(new WorldLog("w1", log));

            ref var added = ref world.Add(entity, new PnFirst { V = 1 });
            added.V = 99;

            Assert.That(replacement.Index, Is.EqualTo(entity.Index), "test setup: the new entity took the slot");
            Assert.That(world.Get<PnFirst>(replacement).V, Is.EqualTo(7), "the write through the ref of the destroyed entity's Add went nowhere");
        }

        // A listener of a filter takes the entity out of the filter again, but the removal is interrupted
        // by a listener of another filter that throws: the entity leaves this filter without a
        // notification (the world settles the filters before the exception goes on). The listener after
        // the one that removed it must not be told that the entity entered.
        [Test]
        public void FilterListeners_EntityLeftWithoutANotification_TheNextListenerIsNotToldItEntered() {
            var world = new World();
            var log = new List<string>();
            var entity = world.CreateEntity(new PnSecond());
            // Registered first, so it is updated first when PnFirst is added or removed.
            var both = world.Filter().Inc<PnFirst>().Inc<PnSecond>().End();
            var first = world.Filter().Inc<PnFirst>().End();
            both.AddListener(new FilterLog(null, null) {
                Left = e => throw new InvalidOperationException("thrown by the listener of the other filter")
            });
            bool removed = false;
            first.AddListener(new FilterLog("f0", log) {
                Entered = e => {
                    if (!removed) {
                        removed = true;
                        Assert.That(() => world.Remove<PnFirst>(entity), Throws.InvalidOperationException);
                    }
                }
            });
            first.AddListener(new FilterLog("f1", log));

            world.Add(entity, new PnFirst());

            Assert.That(world.Has<PnFirst>(entity), Is.False, "test setup: the component is gone");
            Assert.That(first.Contains(entity.Index), Is.False, "test setup: the world took the entity out of the filter");
            Assert.That(log, Is.EqualTo(new[] { "f0 entered " + entity.Index }));
        }
    }
}
