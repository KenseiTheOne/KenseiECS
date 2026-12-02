using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // What every listener hears when one of them changes the world from inside its callback, pinned for
    // every combination of: 0 to 3 world listeners, 0 to 3 listeners of a filter, 0 to 2 typed listeners
    // (and, for fewer of those, 1 or 2 listeners of a second filter); the listener that acts (kind and
    // position), the callback it acts in, what it does (remove or add the component, destroy or create
    // or copy an entity, reuse the slot, subscribe or unsubscribe a listener, Clear, Warmup, throw, do
    // one of those in a try block while another listener throws inside it, ...), once or three times;
    // and the operation that starts it all.
    //
    // The world and the filters tell their listeners from notifications they keep out of their
    // bookkeeping until a listener makes something look for them (World._unposted, Filter._pending): a
    // listener that re-enters the world is exactly where that could go wrong. The expected values below
    // are digests of the full event logs, taken from the implementation that wrote every notification
    // down at once (2.5.0 before the unposted notifications, commit 2a21fa8). A digest that differs
    // means some listener heard something else, in another order, or the world ended in another state.
    //
    // A failure names the scenarios it can be: next to the digest of a configuration the table keeps a
    // short digest per acting listener, per action, per repeat count and per operation, and the message
    // lists the ones that differ and prints the log this build writes for the first scenario made of
    // them. With one changed scenario that is the scenario; with several, PrintScenarioLogs (Explicit)
    // writes the logs of a configuration (RL_SCENARIO: only the scenarios whose name contains the text).
    // After an intended change of what listeners hear, run PrintDigests (Explicit) and replace the tables.
    [TestFixture]
    public class ReentrantListenerMatrixTests {
        private struct RlA : IComponent { public int V; }
        private struct RlB : IComponent { public int V; }
        private struct RlC : IComponent { public int V; }

        private const int Actions = 62;
        private const int Ops = 8;
        private static readonly string[] OpNames = {
            "create A", "add A", "remove A of AB", "remove A of A", "destroy AB", "copy AB", "add B to A", "destroy A",
        };
        private static readonly string[] WorldTriggers = { "created", "destroyed", "addedA", "removedA", "addedB" };
        private static readonly string[] FilterTriggers = { "entered", "left" };
        private static readonly string[] TypedTriggers = { "onAdded", "onRemoved" };

        private sealed class Scenario {
            public World W;
            public readonly StringBuilder Log = new StringBuilder();
            public Filter FA, FAB, FnB;
            public readonly List<WorldLog> Ws = new List<WorldLog>();
            public readonly List<FilterLog> Fs = new List<FilterLog>();
            // Listeners of the second filter, FnB (kind 'G').
            public readonly List<FilterLog> Gs = new List<FilterLog>();
            public readonly List<TypedLog> Ts = new List<TypedLog>();
            public char ActorKind;
            public int ActorPos;
            public string Trigger;
            public int Action;
            public int Repeat;
            public int Fired;
            public Entity Other, Other2;
            public int NextId = 100;
            // The kind of listener whose next callback throws ('\0': none): set by an acting listener
            // around a call it makes in a try block.
            public char Thrower;

            public string State(int e) {
                if (W.IsDestroyed) {
                    return "X";
                }
                if (!W.TryGetEntity(e, out var entity)) {
                    return "dead";
                }
                return "alive" + (W.Has<RlA>(entity) ? "A" : "") + (W.Has<RlB>(entity) ? "B" : "") + (W.Has<RlC>(entity) ? "C" : "");
            }

            public void Event(char kind, int id, int pos, string name, int e) {
                Log.Append(kind).Append(id).Append('.').Append(name).Append(" e").Append(e).Append(' ').Append(State(e)).Append('\n');
                if (kind == Thrower) {
                    Thrower = '\0';
                    Log.Append(kind).Append(id).Append(" throws\n");
                    throw new InvalidOperationException("thrown inside the call of the acting listener");
                }
                if (kind == ActorKind && pos == ActorPos && name == Trigger && Fired < Repeat) {
                    Fired++;
                    Act(e, kind, id);
                }
            }

            private void Act(int e, char kind, int id) {
                var w = W;
                bool alive = w.TryGetEntity(e, out var entity);
                switch (Action) {
                    case 1: if (alive) w.Remove<RlA>(entity); break;
                    case 2: if (alive && !w.Has<RlA>(entity)) w.Add(entity, new RlA()); break;
                    case 3: if (alive && !w.Has<RlB>(entity)) w.Add(entity, new RlB()); break;
                    case 4: if (alive) w.Remove<RlB>(entity); break;
                    case 5: if (alive) w.DestroyEntity(entity); break;
                    case 6: w.CreateEntity(new RlA { V = 1 }); break;
                    case 7: if (alive) w.DestroyEntity(entity); w.CreateEntity(new RlA { V = 2 }); break;
                    case 8: if (alive) w.CopyEntity(entity); break;
                    case 9: { var l = new WorldLog(this, NextId++); Ws.Add(l); w.AddEventListener(l); break; }
                    case 10:
                        if (kind == 'W') w.RemoveEventListener(Ws.Find(x => x.Id == id));
                        else Leave(kind, id);
                        break;
                    case 11: {
                        // The world listener after this one (the first one for a listener of another kind).
                        int next = kind == 'W' ? Ws.FindIndex(x => x.Id == id) + 1 : 0;
                        if (next < Ws.Count) w.RemoveEventListener(Ws[next]);
                        break;
                    }
                    case 12: if (Ws.Count > 0) w.RemoveEventListener(Ws[0]); break;
                    case 13: { var l = new FilterLog(this, NextId++); Fs.Add(l); FA.AddListener(l); break; }
                    case 14: {
                        int next = kind == 'F' ? Fs.FindIndex(x => x.Id == id) + 1 : 0;
                        if (next < Fs.Count) FA.RemoveListener(Fs[next]);
                        break;
                    }
                    case 15: w.Clear(); break;
                    case 16: if (w.IsAlive(Other) && !w.Has<RlA>(Other)) w.Add(Other, new RlA()); break;
                    case 17: if (w.IsAlive(Other2)) w.Remove<RlA>(Other2); break;
                    case 18: if (w.IsAlive(Other2)) w.DestroyEntity(Other2); break;
                    case 19: throw new InvalidOperationException("thrown by the listener");
                    case 20: if (alive) { w.Remove<RlA>(entity); if (w.IsAlive(entity)) w.Add(entity, new RlA { V = 9 }); } break;
                    case 21: if (alive && !w.Has<RlA>(entity)) { w.Add(entity, new RlA()); w.Remove<RlA>(entity); } break;
                    case 22: { var l = new TypedLog(this, NextId++); Ts.Add(l); w.Pool<RlA>().AddListener(l); break; }
                    case 23: if (alive && !w.Has<RlC>(entity)) w.Add(entity, new RlC()); break;
                    case 24: if (alive) { w.DestroyEntity(entity); var n = w.CreateEntity(new RlB { V = 3 }); w.Add(n, new RlA()); } break;
                    case 25: w.Warmup(); break;
                    case 38:
                    case 39:
                    case 40:
                    case 41:
                        // A listener of a filter or of the type leaves (for a world listener: the first
                        // listener of the filter does), then the entity changes as in 26 to 37.
                        Leave(kind, id);
                        if (alive) {
                            Change(entity, Action - 38);
                        }
                        break;
                    case int nested when nested >= 42: {
                        // 42 to 61: one call in a try block, while the next callback of a listener of one
                        // kind (filter, world, typed, second filter) throws: the acting listener catches
                        // what its own nested call throws and returns normally. (Run once per scenario,
                        // see Scenarios.)
                        Thrower = "FWTG"[(Action - 42) / 5];
                        try {
                            switch ((Action - 42) % 5) {
                                case 0: if (alive) w.Remove<RlA>(entity); break;
                                case 1: if (alive && !w.Has<RlA>(entity)) w.Add(entity, new RlA()); break;
                                case 2: if (alive) w.DestroyEntity(entity); break;
                                case 3: w.CreateEntity(new RlA { V = 5 }); break;
                                default: if (alive) w.CopyEntity(entity); break;
                            }
                        } catch (Exception caught) {
                            Log.Append(kind).Append(id).Append(" caught ").Append(caught.GetType().Name).Append('\n');
                        }
                        Thrower = '\0';
                        break;
                    }
                    default: {
                        // 26 to 37: the listeners change (a new world listener, the next one gone, this
                        // one gone), then the entity does (component removed, added back, entity
                        // destroyed, destroyed and its slot reused).
                        int change = (Action - 26) / 4;
                        int then = (Action - 26) % 4;
                        if (change == 0) {
                            var l = new WorldLog(this, NextId++);
                            Ws.Add(l);
                            w.AddEventListener(l);
                        } else if (change == 1) {
                            int next = kind == 'W' ? Ws.FindIndex(x => x.Id == id) + 1 : 0;
                            if (next < Ws.Count) w.RemoveEventListener(Ws[next]);
                        } else if (kind == 'W') {
                            w.RemoveEventListener(Ws.Find(x => x.Id == id));
                        } else if (Ws.Count > 0) {
                            w.RemoveEventListener(Ws[Ws.Count - 1]);
                        }
                        if (!alive) {
                            break;
                        }
                        Change(entity, then);
                        break;
                    }
                }
            }

            // The component removed, added back, the entity destroyed, destroyed and its slot reused.
            private void Change(Entity entity, int then) {
                var w = W;
                if (then == 0) {
                    w.Remove<RlA>(entity);
                } else if (then == 1) {
                    if (!w.Has<RlA>(entity)) w.Add(entity, new RlA());
                } else {
                    w.DestroyEntity(entity);
                    if (then == 3) w.CreateEntity(new RlA { V = 4 });
                }
            }

            // The listener (not a world listener) unsubscribes; for a world listener the first listener
            // of the filter does.
            private void Leave(char kind, int id) {
                if (kind == 'F') FA.RemoveListener(Fs.Find(x => x.Id == id));
                else if (kind == 'G') FnB.RemoveListener(Gs.Find(x => x.Id == id));
                else if (kind == 'T') W.Pool<RlA>().RemoveListener(Ts.Find(x => x.Id == id));
                else if (Fs.Count > 0) FA.RemoveListener(Fs[0]);
            }
        }

        private sealed class WorldLog : IWorldEventListener {
            private readonly Scenario _s;
            public readonly int Id;

            public WorldLog(Scenario s, int id) {
                _s = s;
                Id = id;
            }

            private static string Name(int type) {
                return type == ComponentType<RlA>.Index ? "A" : type == ComponentType<RlB>.Index ? "B" : type == ComponentType<RlC>.Index ? "C" : "?";
            }

            public void OnEntityCreated(int e) => _s.Event('W', Id, _s.Ws.IndexOf(this), "created", e);
            public void OnEntityDestroyed(int e) => _s.Event('W', Id, _s.Ws.IndexOf(this), "destroyed", e);
            public void OnComponentAdded(int e, int type) => _s.Event('W', Id, _s.Ws.IndexOf(this), "added" + Name(type), e);
            public void OnComponentRemoved(int e, int type) => _s.Event('W', Id, _s.Ws.IndexOf(this), "removed" + Name(type), e);
        }

        private sealed class FilterLog : IFilterListener {
            private readonly Scenario _s;
            private readonly char _kind;
            public readonly int Id;

            public FilterLog(Scenario s, int id, char kind = 'F') {
                _s = s;
                Id = id;
                _kind = kind;
            }

            private int Position => (_kind == 'F' ? _s.Fs : _s.Gs).IndexOf(this);

            public void OnEntityAdded(Filter filter, int e) => _s.Event(_kind, Id, Position, "entered", e);
            public void OnEntityRemoved(Filter filter, int e) => _s.Event(_kind, Id, Position, "left", e);
        }

        private sealed class TypedLog : IComponentListener<RlA> {
            private readonly Scenario _s;
            public readonly int Id;

            public TypedLog(Scenario s, int id) {
                _s = s;
                Id = id;
            }

            public void OnAdded(int e, ref RlA component) => _s.Event('T', Id, _s.Ts.IndexOf(this), "onAdded", e);
            public void OnRemoved(int e, ref RlA component) => _s.Event('T', Id, _s.Ts.IndexOf(this), "onRemoved", e);
        }

        private static void Step(Scenario s, string name, Action action) {
            s.Log.Append("> ").Append(name).Append('\n');
            try {
                action();
            } catch (Exception e) {
                s.Log.Append("! ").Append(e.GetType().Name).Append('\n');
            }
        }

        private static void Run(Scenario s, int op, int worldListeners, int filterListeners, int typedListeners, int secondFilterListeners) {
            var w = s.W = new World();
            s.FA = w.Filter().Inc<RlA>().End();
            s.FAB = w.Filter().Inc<RlA>().Inc<RlB>().End();
            s.FnB = w.Filter().Inc<RlA>().Exc<RlB>().End();
            // Entities made before anyone listens, and a free slot for the creations to reuse.
            var ab = w.CreateEntity(new RlA { V = 10 });
            w.Add(ab, new RlB { V = 11 });
            var onlyA = w.CreateEntity(new RlA { V = 20 });
            var onlyB = w.CreateEntity(new RlB { V = 30 });
            s.Other = w.CreateEntity(new RlB { V = 40 });
            s.Other2 = w.CreateEntity(new RlA { V = 50 });
            w.DestroyEntity(w.CreateEntity(new RlC()));
            for (int i = 0; i < worldListeners; i++) { var l = new WorldLog(s, i); s.Ws.Add(l); w.AddEventListener(l); }
            for (int i = 0; i < filterListeners; i++) { var l = new FilterLog(s, i); s.Fs.Add(l); s.FA.AddListener(l); }
            for (int i = 0; i < typedListeners; i++) { var l = new TypedLog(s, i); s.Ts.Add(l); w.Pool<RlA>().AddListener(l); }
            for (int i = 0; i < secondFilterListeners; i++) { var l = new FilterLog(s, i, 'G'); s.Gs.Add(l); s.FnB.AddListener(l); }

            switch (op) {
                case 0: Step(s, OpNames[0], () => w.CreateEntity(new RlA { V = 1 })); break;
                case 1: Step(s, OpNames[1], () => w.Add(onlyB, new RlA { V = 2 })); break;
                case 2: Step(s, OpNames[2], () => w.Remove<RlA>(ab)); break;
                case 3: Step(s, OpNames[3], () => w.Remove<RlA>(onlyA)); break;
                case 4: Step(s, OpNames[4], () => w.DestroyEntity(ab)); break;
                case 5: Step(s, OpNames[5], () => w.CopyEntity(ab)); break;
                case 6: Step(s, OpNames[6], () => w.Add(onlyA, new RlB { V = 3 })); break;
                case 7: Step(s, OpNames[7], () => w.DestroyEntity(onlyA)); break;
            }

            // Afterwards: what the listeners still hear, and where the world is.
            if (w.IsDestroyed) {
                return;
            }
            Step(s, "after: create", () => {
                var e = w.CreateEntity(new RlA { V = 7 });
                w.Add(e, new RlB());
                w.Remove<RlA>(e);
                w.DestroyEntity(e);
            });
            Step(s, "after: copy", () => {
                if (w.IsAlive(s.Other)) {
                    w.DestroyEntity(w.CopyEntity(s.Other));
                }
            });
            s.Log.Append("= count ").Append(w.EntityCount).Append(" FA ").Append(s.FA.Count).Append(" FAB ").Append(s.FAB.Count)
                .Append(" FnB ").Append(s.FnB.Count).Append('\n');
            foreach (var e in w.AliveEntities) {
                s.Log.Append("= e").Append(e.Index).Append('g').Append(e.Generation).Append(' ').Append(s.State(e.Index))
                    .Append(s.FA.Contains(e.Index) ? " inFA" : "").Append(s.FAB.Contains(e.Index) ? " inFAB" : "")
                    .Append(s.FnB.Contains(e.Index) ? " inFnB" : "").Append('\n');
            }
#if KENSEI_DEBUG
            Step(s, "after: tick", () => w.NextTick());
#endif
        }

        private readonly struct Config {
            public readonly int World, Filter, Typed, Second;

            public Config(int world, int filter, int typed, int second) {
                World = world;
                Filter = filter;
                Typed = typed;
                Second = second;
            }

            public string Key => "W" + World + "F" + Filter + "T" + Typed + (Second > 0 ? "G" + Second : "");

            public bool Has(char kind) {
                return (kind == 'W' ? World : kind == 'F' ? Filter : kind == 'T' ? Typed : Second) > 0;
            }

            public static Config Parse(string key) {
                return new Config(key[1] - '0', key[3] - '0', key[5] - '0', key.Length > 6 ? key[7] - '0' : 0);
            }

            // The listeners that can act, with the callback each acts in; first the scenarios without one.
            public List<(char kind, int pos, string trigger)> Actors() {
                var actors = new List<(char kind, int pos, string trigger)> { ('-', 0, "") };
                for (int p = 0; p < World; p++) foreach (string t in WorldTriggers) actors.Add(('W', p, t));
                for (int p = 0; p < Filter; p++) foreach (string t in FilterTriggers) actors.Add(('F', p, t));
                for (int p = 0; p < Typed; p++) foreach (string t in TypedTriggers) actors.Add(('T', p, t));
                for (int p = 0; p < Second; p++) foreach (string t in FilterTriggers) actors.Add(('G', p, t));
                return actors;
            }
        }

        private readonly struct ScenarioLog {
            public readonly int Actor, Action, Repeat, Op;
            public readonly string Name, Log;

            public ScenarioLog(int actor, int action, int repeat, int op, string name, string log) {
                Actor = actor;
                Action = action;
                Repeat = repeat;
                Op = op;
                Name = name;
                Log = log;
            }
        }

        private static string ActorName((char kind, int pos, string trigger) actor) {
            return actor.kind == '-' ? "no acting listener" : actor.kind + actor.pos.ToString() + "." + actor.trigger;
        }

        // Every scenario of one listener configuration.
        private static IEnumerable<ScenarioLog> Scenarios(Config config) {
            var actors = config.Actors();
            for (int a = 0; a < actors.Count; a++) {
                var (kind, pos, trigger) = actors[a];
                for (int action = kind == '-' ? 0 : 1; action < (kind == '-' ? 1 : Actions); action++) {
                    // A call in a try block (42 and up): once, and only where a listener of the kind
                    // that throws exists (without one it is the call alone, which other actions make).
                    bool tries = action >= 42;
                    if (tries && !config.Has("FWTG"[(action - 42) / 5])) {
                        continue;
                    }
                    for (int repeat = 1; repeat <= (kind == '-' || tries ? 1 : 3); repeat += 2) {
                        for (int op = 0; op < Ops; op++) {
                            var s = new Scenario { ActorKind = kind, ActorPos = pos, Trigger = trigger, Action = action, Repeat = repeat };
                            try {
                                Run(s, op, config.World, config.Filter, config.Typed, config.Second);
                            } catch (Exception e) {
                                s.Log.Append("!! ").Append(e.GetType().Name).Append('\n');
                            }
                            yield return new ScenarioLog(a, action, repeat, op, $"{kind}{pos}.{trigger} action {action} x{repeat} op {op}", s.Log.ToString());
                        }
                    }
                }
            }
        }

        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        private static ulong Fnv(ulong hash, string text) {
            for (int i = 0; i < text.Length; i++) {
                hash = (hash ^ text[i]) * FnvPrime;
            }
            return hash;
        }

        // The digests of one configuration: of every log, then (four hex digits per value) of the logs
        // of each acting listener, each action, each repeat count and each operation.
        private sealed class Digests {
            public ulong All = FnvOffset;
            public readonly ulong[] Actors, ByAction = new ulong[Actions], Repeats = new ulong[2], ByOp = new ulong[Ops];

            public Digests(int actors) {
                Actors = new ulong[actors];
            }

            public void Add(ScenarioLog s) {
                All = Fnv(Fnv(All, s.Name), s.Log);
                ulong one = Fnv(Fnv(FnvOffset, s.Name), s.Log);
                Actors[s.Actor] = Actors[s.Actor] * FnvPrime + one;
                ByAction[s.Action] = ByAction[s.Action] * FnvPrime + one;
                Repeats[s.Repeat / 2] = Repeats[s.Repeat / 2] * FnvPrime + one;
                ByOp[s.Op] = ByOp[s.Op] * FnvPrime + one;
            }

            private static string Short(ulong[] values) {
                var sb = new StringBuilder();
                foreach (ulong v in values) {
                    sb.Append(((v ^ (v >> 16) ^ (v >> 32) ^ (v >> 48)) & 0xFFFF).ToString("x4"));
                }
                return sb.ToString();
            }

            public override string ToString() {
                return All.ToString("x16") + "/" + Short(Actors) + "/" + Short(ByAction) + "/" + Short(Repeats) + "/" + Short(ByOp);
            }
        }

        private static string Digest(Config config) {
            var digests = new Digests(config.Actors().Count);
            foreach (var s in Scenarios(config)) {
                digests.Add(s);
            }
            return digests.ToString();
        }

        // The positions (of four hex digits each) where two digest strings of one axis differ.
        private static List<int> Differing(string expected, string actual) {
            var differing = new List<int>();
            for (int i = 0; i * 4 < Math.Max(expected.Length, actual.Length); i++) {
                if (i * 4 + 4 > expected.Length || i * 4 + 4 > actual.Length || string.CompareOrdinal(expected, i * 4, actual, i * 4, 4) != 0) {
                    differing.Add(i);
                }
            }
            return differing;
        }

        // What a digest mismatch can be narrowed down to without the build the table was taken from.
        private static string Explain(Config config, string expected, string actual) {
            string[] e = expected.Split('/'), a = actual.Split('/');
            var sb = new StringBuilder();
            sb.Append(config.Key).Append(": some listener heard something else than before.\n");
            if (e.Length != 5 || a.Length != 5) {
                return sb.Append("The expected value is not of the form the test writes: run PrintDigests and replace the tables.").ToString();
            }
            var actorNames = config.Actors();
            var actors = Differing(e[1], a[1]);
            var actions = Differing(e[2], a[2]);
            var repeats = Differing(e[3], a[3]);
            var ops = Differing(e[4], a[4]);
            if (actors.Count == 0 || actions.Count == 0 || repeats.Count == 0 || ops.Count == 0) {
                return sb.Append("The digests per acting listener, action, repeat count and operation do not tell where: "
                    + "write the logs with PrintScenarioLogs and compare them with the ones of the build the table was taken from.").ToString();
            }
            sb.Append("The scenarios whose logs changed are among:\n  acting listener: ");
            for (int i = 0; i < actors.Count; i++) {
                sb.Append(i == 0 ? "" : ", ").Append(actors[i] < actorNames.Count ? ActorName(actorNames[actors[i]]) : "#" + actors[i]);
            }
            sb.Append("\n  action: ").Append(string.Join(", ", actions));
            sb.Append("\n  repeated: ");
            for (int i = 0; i < repeats.Count; i++) {
                sb.Append(i == 0 ? "" : ", ").Append('x').Append(repeats[i] * 2 + 1);
            }
            sb.Append("\n  operation: ");
            for (int i = 0; i < ops.Count; i++) {
                sb.Append(i == 0 ? "" : ", ").Append(ops[i]).Append(" (").Append(ops[i] < Ops ? OpNames[ops[i]] : "?").Append(')');
            }
            long candidates = (long)actors.Count * actions.Count * repeats.Count * ops.Count;
            foreach (var s in Scenarios(config)) {
                if (actors.Contains(s.Actor) && actions.Contains(s.Action) && repeats.Contains(s.Repeat / 2) && ops.Contains(s.Op)) {
                    sb.Append(candidates == 1 ? "\nThat is one scenario, \"" : "\nThe first of them (which need not be one that changed) is \"")
                        .Append(s.Name).Append("\". Its log in this build:\n").Append(s.Log);
                    break;
                }
            }
            sb.Append("PrintScenarioLogs (Explicit, RL_CONFIG=").Append(config.Key)
                .Append(", RL_SCENARIO to choose) writes the logs; PrintDigests the table after an intended change.");
            return sb.ToString();
        }

        private static IEnumerable<Config> AllConfigurations() {
            for (int w = 0; w <= 3; w++) {
                for (int f = 0; f <= 3; f++) {
                    for (int t = 0; t <= 2; t++) {
                        yield return new Config(w, f, t, 0);
                    }
                }
            }
            // With listeners of the second filter: fewer of the others.
            for (int w = 0; w <= 3; w++) {
                for (int f = 0; f <= 2; f++) {
                    for (int t = 0; t <= 1; t++) {
                        yield return new Config(w, f, t, 1);
                    }
                }
                for (int f = 0; f <= 1; f++) {
                    yield return new Config(w, f, 0, 2);
                }
            }
        }

        private static IEnumerable<TestCaseData> Configurations() {
            foreach (var config in AllConfigurations()) {
                yield return new TestCaseData(config.Key).SetName("{m}(" + config.Key + ")");
            }
        }

        [TestCaseSource(nameof(Configurations))]
        public void EveryListenerHearsWhatItHeardBeforeTheUnpostedNotifications(string key) {
            var config = Config.Parse(key);
            string expected = Expected[key];
            string actual = Digest(config);
            if (actual != expected) {
                Assert.Fail(Explain(config, expected, actual));
            }
        }

        // The message of a failure, on a table entry made wrong on purpose: one digest of one acting
        // listener, action, repeat count and operation each, as one changed scenario leaves them.
        [Test]
        public void AMismatch_NamesTheScenarioAndPrintsItsLog() {
            var config = new Config(2, 1, 0, 0);
            string actual = Digest(config);
            string[] parts = actual.Split('/');
            // The acting listener at position 11 (after none and the five callbacks of two world
            // listeners: the filter listener in "entered"), action 5, x3, operation 6.
            string Changed(string digests, int position) {
                char[] chars = digests.ToCharArray();
                chars[position * 4] = chars[position * 4] == '0' ? '1' : '0';
                return new string(chars);
            }
            string expected = "0000000000000000/" + Changed(parts[1], 11) + "/" + Changed(parts[2], 5) + "/" + Changed(parts[3], 1) + "/" + Changed(parts[4], 6);

            string message = Explain(config, expected, actual);

            string name = ActorName(config.Actors()[11]) + " action 5 x3 op 6";
            Assert.That(message, Does.Contain("That is one scenario, \"" + name + "\""));
            foreach (var s in Scenarios(config)) {
                if (s.Name == name) {
                    Assert.That(message, Does.Contain(s.Log));
                    return;
                }
            }
            Assert.Fail("test setup: no scenario " + name);
        }

        [Test, Explicit("Prints the table of expected digests for the build it runs in (and writes it to the file named by RL_OUT)")]
        public void PrintDigests() {
            var sb = new StringBuilder();
            foreach (var config in AllConfigurations()) {
                sb.Append("            [\"").Append(config.Key).Append("\"] = \"").Append(Digest(config)).Append("\",\n");
            }
            TestContext.Out.WriteLine(sb.ToString());
            string path = Environment.GetEnvironmentVariable("RL_OUT");
            if (path != null) {
                System.IO.File.WriteAllText(path, sb.ToString());
            }
        }

        [Test, Explicit("Writes the full logs of one configuration to the file named by RL_OUT (RL_CONFIG: W2F1T0 or W2F1T0G1; RL_SCENARIO: only the scenarios whose name contains it)")]
        public void PrintScenarioLogs() {
            string key = Environment.GetEnvironmentVariable("RL_CONFIG") ?? "W2F0T0";
            string only = Environment.GetEnvironmentVariable("RL_SCENARIO");
            string path = Environment.GetEnvironmentVariable("RL_OUT") ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "reentrant-" + key + ".txt");
            var sb = new StringBuilder();
            foreach (var s in Scenarios(Config.Parse(key))) {
                if (only == null || s.Name.Contains(only)) {
                    sb.Append("## ").Append(s.Name).Append('\n').Append(s.Log);
                }
            }
            System.IO.File.WriteAllText(path, sb.ToString());
            TestContext.Out.WriteLine("written " + path);
        }

        private static readonly Dictionary<string, string> Expected = new Dictionary<string, string> {
#if KENSEI_DEBUG
            ["W0F0T0"] = "173b48df4ccbaeca/716f/716f0000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000/716f0000/902da08a7d152d231bda69843bec01fb",
            ["W0F0T1"] = "46d72e6d417de0e7/394787bb862f/394798abac28b8fd9d46f4cb2517921357956265d6b46ebc9ae5516b9053ecb9c50ef649276fe6ad2f099e1aa9a1be078df8807af1b5b274c192ef6c31b55ef554934354e5b7847d7cc147bb6c436d2cb5c2531b0000000000000000000000000000000000000000066c05541cc5cc1a23f500000000000000000000/f3692d2e/3576d18727a5977d5caf4ace6f6a6d8c",
            ["W0F0T2"] = "f37f3dbcdc434dd8/aa5660aa9824ac8e8f2e/aa562532b4a80428868e8d648f3c52ec2ad01a17f1d5278c0dd1a4300f3b18733d68920e6842cf4db612507ea5dde4558710470b7a32f91d6235163a82b97dd56f4ea81cc25f6aecd47a73cd8aa23b2102dae23500000000000000000000000000000000000000003cd4b5c18e4c233c84c000000000000000000000/2a5b3ca9/916e0544ba20a8d575824bca86e4628d",
            ["W0F1T0"] = "75f01b67c0efd995/2052bf325f3a/20523351ec871df78c3026aa36f0790fdbc3c8f742c30992a1e5e97ede719b383fbad14c7b8324b818da1dec7929b2d6ebc67bf3da9294f3f8f2143aad9774b62c5bc44b4cccbb9ca7de9029d3b1a2a579b7e24e80279f3f0f17142fc0a3000000000000000000000000000000000000000000000000000000000000/ce8b3793/c2bbe71287868c4e1b57684c3f790eab",
            ["W0F1T1"] = "8fc9cbb939c9fb23/06731a558cb9447d035b/067302e8a12deadc4a7796a0664b393af4891b1e744bc2b25cf8413ed48a28ad50fe8f388757161d2b6dc4d5a2a033ee743d6768146cc652cdccc3af5411c96e64c9087cffe6bdd7d311993c4e8b4eab6cc4d3c2d4767293c566ff58de1300000000000000000000a0725e455ef0a282224500000000000000000000/8a25f148/12f06978fdb764a32ebe914bd0658429",
            ["W0F1T2"] = "e47b0a5cf3ac04ab/454368d34724b95d223ffc5627e2/45439f4e6118df6df682fefdaf4a7fd68534daccaab92a3a544667f793b2c6cc9c4f1332e3a157b13a536d960a4e49111486cbeca7c29a22fdd7aed9d82c98faa34bc90264e1d046e413a6805e12341d77ced6db9d169c555f1554d1c54800000000000000000000a382ff1b604cf8a57c9d00000000000000000000/002999d4/99db40dd1d7453b932b8549cb4ba1f51",
            ["W0F2T0"] = "6a18a3ac1c0503d5/d46e8aa53b52505baba4/d46e321493f767db9d5dadfdb574ffeddac1f7d55434d42565d4e67ce1a26d37aae50f26e2097c304d6e0fcead60c8090131505ca392c3f3899f173e226927f5fa0193b81228676815fabbfb9a62daad576c226395a2132dea8e3aff31d6000000000000000000000000000000000000000000000000000000000000/9f1d2d12/1a40c0a93e25aeb4d01f4d10eb4c4b8d",
            ["W0F2T1"] = "cfdf5b409ad04b02/3b7dd382844eb79a172d64380d7f/3b7d69d7299406639f54694fc5aecb3b3e4633bdfe8b8ac16e36a242fbe5c266f32553d36c09b81f126daf8fed2aad1ade5204b52d891c3d8a94cd59728a83d232f8c0e8cf480227944ceacc35261114767144ed4360e6c57cf230a7275b000000000000000000003b240c62a97f2f9ba96700000000000000000000/6cc201ae/f9e509a2a4cb42eeab021b69d7765fab",
            ["W0F2T2"] = "8c9ed511af9b4d97/0a2db68e1beaa092eab537507cb70fc6a512/0a2d140a98d8d24d7852f09efb4b77482eabc5ac0ace66fe867fd4ca0d705be55a0f3f8e87112781fa09a15f89f25504d4ecb1bc197636d1437225451da716b97ad7962c7897e5a55d8556d85dc044a0c41ab84d76bb91f1e527d34061c600000000000000000000ea4a63a56299f0b94c3e00000000000000000000/1b77b031/fc3836a71509b9548475395694992c28",
            ["W0F3T0"] = "68e2a7925155e823/7f45e2b60cf1bf7e3c548f274a9b/7f45f658be15b3908c83b4cd519a22a166152c40dc62a8e1a600623e0c96b1af4a9d672068b7633b3a4965883924d4c112fa61d5069e00e8afcfb754a4c100c5826f44641daaf7b983b2cad4b825b6e603b6acf0e53cd50b25b137f8e4bd000000000000000000000000000000000000000000000000000000000000/e255d8d1/78e45e82c6c9fc17cab477e9c8f33702",
            ["W0F3T1"] = "215211e5dbc5df38/6c5c76bbe62a4e1cebac437a5450da08ae08/6c5ceefc8d3fc953a2a88b92de3e7633718dcc6bbbdcab6527188a4befcd6617474eaddab07ee59f898cc9645e25717a40240bf8634e3c0520c77e14d7741700729220c2e0c7d525447ee0fd15d02b1f7a4ebe45c04be8414c6c746987b3000000000000000000006cc6441b34a4417f918a00000000000000000000/f90ca3ec/1880c22dd82b3fe855d13ed79dce7a68",
            ["W0F3T2"] = "7f1e1239cd8d44fc/600b8e8cfde90a2ee264e27c5480f0403b6fc36d4f89/600b2067d4c73b2e142e099b2a831216ccce90eb406ee524efb35245c22ab50b43a29becbff13b1d50d06a68090993d13c1e4cab0e7bb0c1c066c014fbb0eec6ee790b1e987778089194cb7b117f0144366d4de39fbe9ae9e8aec4069562000000000000000000005676c8d6bec038f5b10b00000000000000000000/668e349f/7363ac1e5cfcc206b80833d7408bd3f0",
            ["W1F0T0"] = "20c216b15ace4287/89043ad7f2b9c9da7c620295/890417800a7a5faee5b1f2a798a7afae56f2e2760969a5cd73a6fcf84e25c1444e3c1418ab29caee5e16d5b8984e2ab41db991641916864b024a2f534b2c18a11aa1d64d384f034e8d3ed832e3fa68dd53ffd834000000000000000000005bc87b171fcf3a1386630000000000000000000000000000000000000000/cc6b5ca9/cdee24a65ee8be1f63ebfcdc5877088f",
            ["W1F0T1"] = "79bd7c3c5160f204/339de7f52e665214bd818c03ce44a02a/339dab7ff064df390fa662b1e761e922015f94851efb7e3b09c4dd007cd22f5cbd84f28904b2cb5509df213bb458c6ad6223bfa371bebd5d79a9dfe7a0b7688b518399fce30bee1ee875ce694bc72bba00b7dbb50000000000000000000067834838220d6dddc2368224e264f6fa5355a66b00000000000000000000/d257ded9/91d998d54613cba8cbbb9c7ddc848b79",
            ["W1F0T2"] = "0045f6ec106892e5/d6b7fa5152f6688509c579e7592f5396bb681bc3/d6b7c8a758fa4525e22c5a6d557cdba3328359c7500bd3379a03b079732dc60a279f324aef06b05fccec6c990da402638822ae71ee4a0303baeb23277652f61b81873a32be9d30e244466abebf238b6c349bf12c00000000000000000000eba0c14d1959be8992fa74e99f63f9fa4c965df500000000000000000000/66dde93e/072e6fec3704a6a6ad078ec012e1146d",
            ["W1F1T0"] = "03528e3c4a22c5bc/be827ee1d1f3825a796b78662d5f7da7/be82a9393a2f0d70915428b48220ed088a6f434e5a3a7e70cdac743bb502bc6b4f2c5daa62bb374a6a93f806ced363a55bc3cbb832223771349159a2e4208a3f9201a2bc85761ee431cc37dc2d356ed3b538d7820823686834f200db9574c7e5bb7e38006eaf8c6e0000000000000000000000000000000000000000/557d84ef/db1749ed676b1144ada99b449b3d7879",
            ["W1F1T1"] = "dcb566b5707f6d48/9a7fb26ab5ba5cca59d54683a19a07169add63cc/9a7f90d2e7610b4c72eab54b870eabf52bad3f5a87cb6237344a7ae69f29b227c2224d1901c680069af98ea5604c0ba1f11ced6f57362a84297ca62b39ff091008732a0b151cc9eebb49bee797766f365602a72ec8241084607353e5609e9c7f7b404fd1db195d72b3533e9937bda1d7c53d00000000000000000000/242d970e/7a27c3f3fb3dc11d802e0b5d5c2899a7",
            ["W1F1T2"] = "c5598ab0725775ba/0f7a193acbf8a1a0b9abe5b09988268d466cad014a83b99e/0f7a0350ff2f00ec00b29ee00878157922e008afec6a857c2a84ba6bb06e999fb1a3aaa46bf83b23faab8b59e9db7a2460a14feffbd0fbd155d91aa40b587d6689889cfd14680e9ebb28752fe0901c913ad8d483abe93ae00676f9752fab50169cbc3bf2f13ee43243be4467e3dcd7d410d500000000000000000000/df2501c5/3b0af94d1a491b6102cc10f71f6d0440",
            ["W1F2T0"] = "0542ed283267e374/2fc68e9a23ce1569b6f3176c90329685f88e49b2/2fc64157986b8558552379d73763360ebe47c01081a55f218d5a12e3f413f8b45245cd276a469bedd324bf043c691745c2a360775183f483508e26b278d8b92c359220ed07e30f6c4984c00b70f759b8f68cb19c579c289dcd9b03c0332c5b985d0d866144ad9c550000000000000000000000000000000000000000/890631ca/ea6e5af326a560f77dcaddc4a2a97f2b",
            ["W1F2T1"] = "d15221f4c2d56545/ce8a6d5bd27b9290854f2fd8acda78e979eed9e4302b4d54/ce8ae26c57902da6e53153c26fa36612c05b2b0527d505f34772d15dbd0a21c2a842d00b8a7713bf185f338aff9205631971127042bad176fd8c629442b2a5afc4cb2bd19ad31277f022c59eb789dbd98a58c62d6fdf00ce41bcbf35ddd53adb2dbc33906c7c5d8808ce0e2343a34a88ee4f00000000000000000000/b6998985/9fc4d575c8d44088ccd8b0a616b3180d",
            ["W1F2T2"] = "4a5a2da7da17e17f/23364ac6dbcbfef4a7add81c609b90fb45140d1f72065717b31e083b/23366a1bcaa49686fc506dddcfeb9831f856c216387d65dc60b28ddec002743d0ae87c3091e8e3d8ed61a51232c6e2dd941e38bf5c47867856715a7f683d5b231d54b8aaca593a013e51984f6823d634bd710e1e52226aa963c24710087a70e07efc0ad19c9ae918b6106ecfab5adfc8efc400000000000000000000/5be2e9eb/b3ab833130f3e9fc3c087bae041032b5",
            ["W1F3T0"] = "ea4d956c8bbb7e59/139466d4fbcf6b67b9d83ecaddf97171a38d0777a7d229b1/1394689ff76c268b818c35e0bc67a93425182941e91ca33a394c0f4f2e8f60354858ff157e6f213c2eb6ecec60d1ac4102fa8a5c665119a2d3b227f73956eac56fee65cbc85e831b10e2e5fac1147b17e87bc8be8bc2c269fcbe5b2744c3c19d4a8041b9261e01100000000000000000000000000000000000000000/db1eafcd/60f9cb3dd7a9d73cab286b0cffe95351",
            ["W1F3T1"] = "f186d358780a631e/b164ac5407b2dd4b1b647217f861d401155152b7a4206f6aefd9a38a/b164dd95e9fbfa1107cc16746acaa287c42c4225f5fad55fab518b907f865295d68be232ae065a404242f97e33be9a7afe177aa75dd3255c21591251ec3bf0ccc71749ab4e4ebf19218287fd58aff01c7e41185da8df2c83098fcb70dfce1b87461f22c9796fa431e8bcc3d8b92b6012305900000000000000000000/b57982bf/886484706207f4135fd66740a207998d",
            ["W1F3T2"] = "530b5464bc91cbfe/3da8cab91445c6b4d4f1b94fa74817220d28cfc69f63ec32ba04fb5b08907659/3da8f058af12e941deb59822b5b7bf6de98eb9efda1a29a2213125ea840d4d2a0e6a6024023a11a3a328a494a14abc73a8c928c14fa8a5a32e5269bc55f662749465694221cf33214d61ac183e6ec2fb511ee9832042cfaf9367fd7ab6bde036a6bab22fb83cbef90e876f7e14bbc555664100000000000000000000/fb737327/d6b6d1ee6625156d13e4cb9ef810401f",
            ["W2F0T0"] = "629400a50df2896f/7c93156b56bd482011caa5c21bdf7e3edb1e08acc484/7c93af0b6e1ac322e408153d67cc0f1b07a79b7eca91cc55fc4e47867192da3cfb148850dd19914327870d7a25a2e1e0909f5dec1dc4c9044c15de4acca32f4b472da5234c7f89886ec9602220c3feddb147c20f00000000000000000000e282dbb4b3d103c7c0470000000000000000000000000000000000000000/f5253e63/86f445243a94a822832408204658cdb0",
            ["W2F0T1"] = "9760101712d21cde/fe47f6a41f39e219f83a1cbee883973115f6c8df65e0588217bb/fe47c1166e423d2932997cf37284019ab1c23c9c7a2759355ffd772de849f9fe6060066f552e8e447d2a250b8e9d4f300f2cbabe4007ae11c8408213863375f379a90ddfe8956700c82f0b2ed5dfa576984624d7000000000000000000002607522a273c444eca38252870e82540d0d7923100000000000000000000/e6240372/c63b060792333a89f9fcd544c3d3b8e7",
            ["W2F0T2"] = "b76d674a7fbbb266/1ecd1f651803f3e07c6d7ef9e971cf7319d916918e8acc057200e6e788e4/1ecd7790e352dc392d9636dac329cc51da028f6ae0ed2266b69c433fd7db691fe8dd99cda66c4e8020322560ede99759192ce30c8b5bd5086ab7f07d616e5cb70dda9ba271a0f2b4d6c5c419f05c9069c94ff3b700000000000000000000317ca7e6ed132474b1c496aea14336a64ec6b3f900000000000000000000/1ebb7662/550904089347adb6ef2fbbd187db2115",
            ["W2F1T0"] = "b7956f802337d74a/fb9ce1e6cf8eacf4ee34d836c263e9ba320dd18bb7128dd77018/fb9c7451afb163f7f2dce8945362d56d1c40e1ec7f39c522124adfd83244adcea0f00ba18a4a3c23fe5325eecccebd4581b1f4d15c8771d3a186a9532a39905a4117d44bef61552b6b4d809c1652f36c4978e789baa7bfb89baec8684cd10da52a58d0ed91b821060000000000000000000000000000000000000000/8e22d35e/32da5cf32b7b3206b793378fd2f4c9ec",
            ["W2F1T1"] = "0855e85de1da09e7/27f54f3322d0f0c20908d9845e129a0c903a981b85e4e1bc5022bdd1cbe2/27f564f6451069b9ed9d2a1408a2e57eb828b3d49565252c857fcef9240cad70f94670c7dd3e3550447fef08c812c45f4e1c018cd387a7180b1b16c4629ebe063fb488c999ea4cfd38c9d7745dcfe73b66272e3a240ab4b1aeeb286a0027253e23eee52bf3e6a51279da6e0ca7a275706ad900000000000000000000/4d7c4adc/70cf2ac19a253700756810e67598fe5a",
            ["W2F1T2"] = "c11b45476992810b/4b9fa500ca1b8a0d09ae85b4ec3c0717fa0305be281b5d28e5a309a3737de11d7841/4b9fa0f92f123f5a7990efb1d88fc1ea3a846e6a7e8b66c2511a3cb939d98ce64985e3a53aa67cabc2fda196dfc1393c1a3b40e9829fe1cd103c06226445ad01b568540439a57f2959451b20773452f30ee03280b82883252491aa2e6b1e9e15177e72dbbcb84d5ca6cf9c1cc88559c7f7c800000000000000000000/6d562929/b91e7e50ffe55475fa819c5a895e26b1",
            ["W2F2T0"] = "e17f174d07ff3fcf/00249aeabd76f15556d9aa9c69281a12f644cf69103c41d9c0d3971361ee/0024925cd1b3a3ce70a8bb3db93136f77761566091b41625694bd833b5bfaf7609f58fb357d9d0f1b4dedbe9957137be038aa3af1ecb288098e557afda14b89a3926b4ee870b4db4fbeb7d299bdc6500f2f95cf5c39e7e36eeefffd4114b1554f2bdba1233ee06ce0000000000000000000000000000000000000000/760fe92b/7705bd7c80b6514a933aa7968fdcf6c0",
            ["W2F2T1"] = "59b79aa93c837f7a/c23bbb28f35b5cd1f06f3a2521d4c76048bb0e109ff584506d9e8e3b0ed3d03296eb/c23b323918259e8bd0ee63696827471fb196d686ef9ab17bf3f681699b5340697f47294cb9f6dec2712e3abd534b77475e937fde4c746ae4add129aa8b69c3827cd3c8306555f3529f7fcc287cb0bc6451cadb0d5a8702808209f1296cc81ead85a2b8d15e4dde519e62cd75186d385b531f00000000000000000000/2e1d7777/c8959459dcf5170e18c0146fadc4600c",
            ["W2F2T2"] = "a5d7a575b1b2cd0e/1d6423f0936297b6600d216b9a5d93301b5b8c1134c1244c4f077cf388752719c218a657ca9c/1d643b5887894e2daa3724cd631973b73b118435a6de7c92fb157bbefc71bf9aebb07fe500d4595af510a319a1e06d2c83f9708b970e937d478631789dfcaef58031e02d9ee206b9b1c8fadb4595d325d0b3f59408a527adc9c5eb5e1938899d5e37f6592324f8c3a8d69bcacd8243d4709100000000000000000000/a3d788af/a3ed839d2d96b7c6ba3a1deb8f13ac1b",
            ["W2F3T0"] = "74576366da1c1fba/faecb93be792f6a66cda241842f2fb3ec71ca88d98df93a3deb6204c085e0c197764/faec513e02342b03c3160971184c6dbd6c922ca345b591fa30dbd6749230df8e6661979e1503b35568bcbe9d185363bb5342680e70b8a923b84e7a55762504e8eb093df3c71eded4ecbdc6b08570822f6a55a25e34d1fe6e1cdc8000d21e30080d9b7bafc794b1f90000000000000000000000000000000000000000/41c5a365/227747a17ea25e6e8c56b205f9680bef",
            ["W2F3T1"] = "01ef54ce9b3f7630/f6fe3e5b25bc2c9ff470375a66b399cecd9ec79cdd8b4dbdb72eac8fb069523c021063df2fe0/f6fede3e97c6401a2fb1aae84e4c3222b0a8143024e53549d5c189665b967766a8a88c21a3e13f6cd7fed64a842ce6af4398b6d78ffe6a31164f52b6088aece9f5db3e62d3faea8eee34ce2901601f1ad7f6c454ff84af943f12156a9d88389de908c2d93efddd6e8795a5b3ab8ec2670ce400000000000000000000/287a17df/8ba1855d0bf664f4dfc7c774ef6f5ac4",
            ["W2F3T2"] = "bd595dacc9b086da/215598828f822b913259a0844e9b1c0809940de17057f93db1754864f3b5c826331e5b33182cef30f784/2155ea30ceb8be8b2ae53590796446336f83a4ec3638c2e1a24785c1f5e0df70dcac3ab9238ac16a024a2c04ea328447b5c08c2fcb381d0776e391680d926602f1ed65d0f54de1d4019c2e333e7edbc4a85725ab1cf6afe441b6595f7757d9be747f2255947748f62bcd3b46851701989b6c00000000000000000000/9d9b3774/f996f143dc21f7d960bd32438f8ff167",
            ["W3F0T0"] = "8eb9fcac0739e8c8/004db19ecc5aab638ece710cfcf25a85aa0712722b33612326054d725bb5cd18/004dea0dbb438b52a6b5056b90d8baf685386fc46b5ae28726cb805f1bd18110a7a71527d03ce4e601bdf7216d3a1dfe9578067e24e7f74d02c3464be04f98b8f24dff3659b892ce7cdcb73075b7cad8e61cb55e0000000000000000000013812f420f8546d03ced0000000000000000000000000000000000000000/e3e72120/eeb62327a9e4d2e833485274c92ea762",
            ["W3F0T1"] = "488bcfe65d8e5480/dd00686aa378c25b7c963797a52cb0c77724d38b48244d246970eecd66388291d8562981/dd00b1253e35e41671fc500115d962024684bc7703d6c1ed96473c5be94713a4d0161793eb26a33693566aea6ee6326a5c2ef027cab99ed503b7c502198d072e9252e227aa29f119fde3890f88d09fbf05403a810000000000000000000034a1b910161bdda4593540451149b4ec325d269e00000000000000000000/acede430/2c80b313bcd8941f4c28bc30dea01706",
            ["W3F0T2"] = "6b48e433f2e25bca/c05a93fb21c1cca53764c6d3a9f30ee978f34d28111ad24da306f73186e9e8f921420bc6ef26efaa/c05a510eb037cabb15972fc1a88ae089e94ccdde4d53b057a9eed5dfd550b4f0e7ce6adce26f6c40b06f75f55fcb79f169797cdb2a7da21663b899b51bc68d5ec19c2b0f7b0990ca61a4c2ef3984a1248ee3c534000000000000000000008a2be3afef3ac8fdd606b21e15e90f0d18d5c6d500000000000000000000/e9e36dc8/7aa95ca327a5f26bee46abeb0a7a074e",
            ["W3F1T0"] = "c787c15fb02847b2/f12d681ce8bd02969a45ad075800b370a6d649441ff13d18952fee59f3e5a6912e4f4671/f12d681e32fa46993a04589a36de5d5418aed1fa00de0b65b86e468325ecb32adb7be844d6c03370cc4ffa48a7f8972b77a01eba715da03da3cf18c597e162ef5a1e6109a60fefabc3c4baa90cf8165f99e341609984dea6920177f9ce4c363086b049ba3720c1090000000000000000000000000000000000000000/e17f71fe/01b6f306e40cdfb9a8f10e58e10a5d9a",
            ["W3F1T1"] = "dbb9e12b5a36140f/7e59ba12bd27d431b0ff813692f263b2d651834fea9c6956a1d319f53e1264bb11985a8205064d37/7e59eb7e6c21a117b0a612663a1d40c67917dc7cf1015ab58e05531fba57706e1952c0df52fc4d2229955cf2b08421283770a2d0f5edb722f02f49da3dbb13725ccfaec9e8f645ad0500ff9d0ba3b2b6ecad81ec6ea67b9c54267ddf60145e1957b3f0863fdcc5652df0373baffe16bdc63f00000000000000000000/cc11aa23/6a264cbb20dd1752648007aa198f6642",
            ["W3F1T2"] = "db830c4c5c937c5e/b97c5c45170059b9d30f0344c9bea9c317f21605c989b6b91a10d0cac3d8ff0a605985e0b24200128607bc55/b97ce2dbeef55293277d7383c09769763c7051e73b1db05d8d2331bbd8e9411f31e4c8eeb04f3b3095b7c840d7c4dad095ae013d8839602ef2a8a39dda730619334867b85e4eeb2981529a3da2bb18daeacc73a9861df506201a408a4512efb1c92771da1dde94c970a85c3bb7884f86db1300000000000000000000/9e229762/13ea171884774ccdf6839e711f545401",
            ["W3F2T0"] = "9fec065c08a80ad2/971af8bba559d31c1a15926a579ed90e4cdb8a4b8886aa6cfab18de54709c9335b98d5af9519a2ab/971aaf2bd13d8ea335cd69268af757d6477503ac14c38c49afd3f725dd1541dc58b20fd87fc5ef15bcf8d9ea29bb16e9ca25ab3262993cc531b491eaf1caf949826a9285abee839f0b8c9ba0159dc5f0f68d8c6345b737c98db1a02204eeec09b97bb16f433225af0000000000000000000000000000000000000000/6e63978c/dde0d823fabd3186eb98e8647a881e21",
            ["W3F2T1"] = "9b4d26f2886c96d6/77e6e4fb957284bb2cfbcec6f90abd489544469536443e788e1dd4e7e9259ce6279ed167b477bb12b4c8ea9a/77e6be689b1b4f9b08b87daade1c496e486dbc3fe5089c8c4bedb3029c8fb4ba335dc20b9514fae88ad7b2e9c9a6895c15d68666bb4810df7f8782760f08a7c1ef5ec2db1aa2b642cd7b8367e143d82e07623e6b2eb4597b25a5b3f6afce29943448290d09859f301590396c162772abfb8d00000000000000000000/e4e850ad/8e498934d24da4e782ad4a9f1e836082",
            ["W3F2T2"] = "e14dae5da7a328d1/65bcf44a85a6853971485a35472369341ed6e50f102c7d47d1d39b3b79745a657413df0c5fe5940d65daf93a0de56462/65bcafe30eef3a7bd561c36fd034ef24a70f5889569889f8134c7eed48dfb1c6d2d2e250ad399072841d97a0d2ae34dbf44ed43171d7655ddc0e874030c115eeb834f91203f6192e1b3b33ec5e5db17e20d73361f15138757835d6a5515384d197f0a1fdbbf680b9376cf2148890c53cde5a00000000000000000000/590d76d3/0bfa799b249458bfb4ea4872968f66c8",
            ["W3F3T0"] = "72179831befb565b/f7b1a7baec141cb6d668203a5f088e88002d8160a1a0c546352f248c29e0c24dc7769f01db2cbefd0cc4239d/f7b1350e5131eff3f126c28409246bcec4cd0fb05113e334adb4e7692b5d8769a02920e817cc84cb0270297d23ce8bd447c241d77f8d41b126fc288b199361c1be919980f89f3cb77358a94ffe97fab73a722cf80bac765a96fd24e326d7ebd4b942c9e70ca4da3f0000000000000000000000000000000000000000/0e3f071d/d3ddff30aeddb8a2fd874886404377ba",
            ["W3F3T1"] = "90d932fb52369395/af5bf3589c5f5c29c160a3036597059f8d9b397cabfbe2cc694e6f5f5dd14862a59cb962809ba2f53e0ce31a80135eb6/af5b88a3f1d8214de913e82c394806ab6a6ddfe2bf541fcbcb845249bea0b1d0d4fe78ec9ba0a543849ac21eb2c04a9eab3fa6d0f8de49604663aea5b1bf230d1b2e2c3abc65eecbc6a38f09a6c19516522cf81194af63f6753cc1323df81a5c90c9ec85ad4c4210151bcb79d1a65d5eddf000000000000000000000/ad1793e7/e2b0c3455e80cd9552a94ab856abc66d",
            ["W3F3T2"] = "d83374ceee0db718/0b5cee43e537e2716c4da8a6fea9415976fd6bef39ea583891107d2375aeacd6f8deef8636cd02ce07fe1ca4efdd2c021f3ac271/0b5c81b7c207c6125b4e96d8d43fec7c4736ba199b5647b2d540775e2c9f719240c1349d4834851841ad592a186b0909ffb5f4317c15b76781b48571b3fa4afd12b3f68d21e5c01a58fa88be1cda39aa2df9a722f2477f19986cf1813b6aec6ce831be28ac8a7ad9b5689d950414bceef51e00000000000000000000/03b1e2c2/21574d7e65d870cab40fb8392403799f",
            ["W0F0T0G1"] = "90f8e69d8b834997/5413b0a34ee1/5413b89ac451476fcf48137df57c84f46eef9c369b448b777c0a910195f9ec5b311e8ae732ce6792e06ca96380f774302746bbaf660611aabc8dcf797a7c535349269dc5252f7ca69987b826f92d2852207c8a82000000000000000000000000000000000000000000000000000000000000d12570f29ac580814a93/7488fda5/efd35a2fe99a85df03d3e4f905994860",
            ["W0F0T1G1"] = "52b677db363bb2ea/0b62ffd7df3a32ad770b/0b62ed3844f019d34afd928993db814684ece97a01353c3442cc4fb2b9b6cda4341f509ac45efc31c680643ff87df08e576564b5e21d2e98e764f9fa2e9b1caf042dd542cdc4838138dd77520258c5ac274f75df0000000000000000000000000000000000000000f18844357cd19eaecf374a4865664f590e7adb82/2ee7e674/464bb018fb8c152dc9233e8183e3b73b",
            ["W0F1T0G1"] = "1b5ef5cc826d004b/0ae6a2b8fabff09cb917/0ae6a414df1e504860527f10a5943215576ab4d81f0f7416030291b0034d617878586bf722a06098026d0c858698c864fcc8f74de5b3a650a40f584111444356f79b66857922c8807a3f7b678e4fc98dc07a6941bf5ac55fb0bf2f5de9080000000000000000000000000000000000000000437d8acc1ba3aeaf6c1f/c5a9926a/9c0dfa7b50df465434efaad6a5c7bf07",
            ["W0F1T1G1"] = "8f5422f2e22d656a/011e13b8025bbfb1b56e2f53c6c5/011e14e086b5ef4179ed86a2b765a8fd0ced9f61039feb05a3f2b6bfcd25f39226ee6f102b203a603493044600cddf73354db3f5aeab5b83b38fa3983ba1173c92f1acca7614247919d8857f7ac2606e1cb5575a4c49c3de24e8ee126ee000000000000000000000d21132fb603ced73a5efbbbd91eea825c3302df6/a9f0aebd/defab6a932c611d3eb7afb43e1f75842",
            ["W0F2T0G1"] = "ffe228b4af567a46/1defe10257b3ae3fd87d686060ff/1def8c6fc487e2dd10cc9b8c109f9ed0d3c136c7dc57aa79cee9b8c3724f3dcae124edcb58dba273b8e21e4a9df83bb062fdb6d1ffc6c1784c436a66205369b99f480a34746c12e618a79fa035076e453c61be0f43286b3baf41b9e22f530000000000000000000000000000000000000000bd180a60d4f9631c3b58/b2bb2b0d/66729dd8d830c969692acceaf8e6a8d1",
            ["W0F2T1G1"] = "2dfdee925e7fa2be/0a932d9a922a4bc57f5dd1188b97f7ae42eb/0a93877649762801e41eb88e643b1ed59624a103a99917e6be5dd8193e2d50813f94e587a4bc8f4224ad1506785305a96b2fbe71e77815b366a8d13cf4d74324c3ffbd9315c178f261ed4d1ecd51045143be5679c361d3f3367f5d323e17000000000000000000000ccb513feab564031ed51462d1503ef26b855b02/e2bcbe74/a09d15de0ccbedc7987ba8cf69886f36",
            ["W0F0T0G2"] = "38c1a5d4470a130b/cec01ecd6eec57f738bc/cec06ef7226396fbaa0ac021eb7cc77268579fb0b51529196063a4a3d3cc07608fbb566d947336995c502d612a269c36a232bd2c9a471c0899f6cc14b17e2151bfef46206594af8b12cf1b947dcef34bfd9a5eac000000000000000000000000000000000000000000000000000000000000b0fbac850b78e73fb0ab/a64f2a64/c7e63e1e708b26f1ff17523ed5b71edd",
            ["W0F1T0G2"] = "c91b7fb7b90cba57/22e5bbb7eb39b1b3e55a7313d488/22e5d90326da56767d5298555633210912b49a61e36e813ab76d400f069b657fc26788447334ff216275092c43404029a3c91fec5b6fc4ae5f0efd58a745dda138264146d85c57f786b20ffa0442dceeb520ba3eeac43d9a64377bfcbf650000000000000000000000000000000000000000a1a9070b8056bc29235d/f8fdc623/637471c4f1b1f493da949dee971699b4",
            ["W1F0T0G1"] = "c880381c9e25b3c0/5cad0908ad5cd3b4ea170185aa411003/5cad30b41d6b3d50e1c8d456deceb0d8bc3e55bf8d5fb9c03fb6e1f1287da6fe8ece949ec6e71b2b68f21fbeec177749f7fd35d00a8f522796c1c10f1403bc11c9c60226fa111b3bce4d09c0ec6f8a01314071b900000000000000000000224cd15e08c74bb28b5000000000000000000000e88d073102f0db70f072/67b200cc/e9e14f38d8a9282f9e085afd360def35",
            ["W1F0T1G1"] = "6db2268bad1c06ac/b4ee2e9bc5fe92581663bd1a19f7bb89dfef53a2/b4eee268ebe6c961e01cb426c29a7e8a608155abcea09790ac128b3d8c6aedf6de60e49d10be8eff076d7e5324276bd9e743e4b9ef598cdcc787d51c25e62dba1a4dd75af733aa6f4ad16972c0f232eb3ef8e6ae00000000000000000000e92b4b4ea1a30fd81eac8431be02587aed587d3ed36ce846925f6bc7f3f6/e1f9701b/d02a6acbeedc3d311c3252c06548e00a",
            ["W1F1T0G1"] = "77f0a5a564318c7b/4cc68983ce1a3b912544d58cb15a8d07937da6be/4cc66ccf7515a375064d6b50bc55feae439efa795dad0f7b20a9cd6ce944d9e4aadb43d05258504086fc095dfd71a98798611b42233360ff43cc5e9917bd97ea60a3b0222dbbd62dff716554dde4b1c94d0ccb133bbcd02c86368010c389d0e27782448fa950070f0000000000000000000023021a90c8009885f4f3/ac345409/3492d40e2c95b2c37278531a4a929ed0",
            ["W1F1T1G1"] = "cf7a1f9b36602bd7/bef913f9cd31c9dfc5f0b2d8bfd49e2161602c66f12879e6/bef97ed39bb1511f5c081dca92997a647f451e33ab25dfc10d3e4d2a2e87de3951134f8adcbc1d96adf2cef21030646010d7a7f75ca54b1a6fdd0d70fc83d5fa0a015e056ffbd1422edf36c17a7870b447bdf9134d07d0a6565778c5a5353231e583df23e847ac8e8605a089077f8d80430331a3b76fc7abf92a7da8/0e269aed/1cf7635a8959d7ba4a543ab02192a191",
            ["W1F2T0G1"] = "3bcae9b91fdb99f0/44e22eb0672151719b135ae28af060c46e7563c9eb236e23/44e2455c626ebe78c4d2ae9743232036296798c1de229855fadd9b63e630ca6d42b243974a0131d4ec930773d3a349163b5c69ac63416100758148bc1ec0c8fc5d19b3afe6cb4b880647b930ba7de1efde5648017a44bbcb8fd6d3bf69fbb6e8be04dac6e11ea1f900000000000000000000a9a7ef3bd9cddfbbcc7f/24f22d9d/6ef33fac750d27e3441a3ce8140e11d4",
            ["W1F2T1G1"] = "4d32233fe9185f67/9c00eed119390ced19e46479c149b06b9eb6284342c66d31a4f3e480/9c00a5a8f9244d123f96f3a27bf5aedbb8113028dbc26affa24eebb1f5e0edca18634a5b3619b63d22a29a17ba6e37ca777dc6b023c6da0e4b30a1c0ff3d3c342e1d9e7235a9f377db3bd8bbb1f2e2c7b44e5697f7ea14ef8e056b7c2086f9d2a506813d0efc5951cb5fd64e78514c13376721d37cdd9c46f35a6b77/d76f1824/0fa95da77e9fef0a66ea718b748a6934",
            ["W1F0T0G2"] = "4e725935736a6b2c/e859d2ed83abe38a625644d01337f1fc9a6b8833/e859d321c06a04bae51c1b610dcdab8c1b29c68839d453f87c927a8195b39b3988995679c99ff518e3f3e6b24a01d66d57597bd802a0761280b9f887ee6270cd7eb3743725644a75bfcb3ed1d3b232a7ceb5cfdd00000000000000000000dd192405caa113cbe2bc000000000000000000006c463f75bb031b3a2dde/296296d7/0106a177bb65488977d63a52bccbb656",
            ["W1F1T0G2"] = "e3d4d282e1b0b2d8/bfe0079b5deca84a367a95ff16c1895f60bff96eb6a31a4f/bfe05b4c6bdb25a69e069075c3d454a7faa219b3741fc7ff3ab43ec0cb8d595fbf27d900fbfb2852ab18ef9dbbeb87d93b8ef8f22dbd2e6eb824939786ead5ff15e92b3d1e087d44ae37ee9c8beac147e608d4301f0700fb5020cd39e6d7869d0ce1aaff13f1232000000000000000000000ab012111eb0ab897f779/555eef04/85e2bc764a33e00af83246dfef54a013",
            ["W2F0T0G1"] = "39df4d667c0fae09/61bd892ae9f839332ab76bc869f2b50335f7388b77f2c31d8ac8/61bdffba466524679d25a397e05fbee8cc045231f33416be044b92d16bc7b2f90ffbde47e6f8785c4e3838ad3240a7fba69834e16d91ad9d94478039772f762946d9c811124a9d024b94a2860b345f1dfbbfe1e800000000000000000000738e0968e7c105e6ef5000000000000000000000ebd01ebc1e562f5cd0e4/33356e8e/06376e81b440df44a2102879cf754cd6",
            ["W2F0T1G1"] = "f3473b490ab796da/cae7a667696470ef695f8d09d35ae518f71cc9ffd5b8e2ef853abad9ccfd/cae7b1c452d5d4f23a73efded37d804e2a0a95de25ced247cfe405cbe9446172282f5ccae6bb71b4116025ba56cc896f054b2828d9f468d8f47a63b142b53beb56b224bf8f6103de6c921a5cbe8463d1c6bebd4700000000000000000000d67a9c1dfcc1f9b531756444392dfbdf5d9878726ac6d1aab65b3df085dd/0f46c7d3/861ce968b43062535aaf22e2f6519a36",
            ["W2F1T0G1"] = "1eea522f31572605/48d5f0073d2670dd164c4e367496c848a925cd1b3a86db0dc88735d17251/48d5fc5582bdf681f89115c08446fff217c0fbc4dcf4fe68bea7c7f3408de83740b722d50780c46f43c3b33d37a7ceb4b9b66a8bf3d9af398c51668422a1a1b7048e49e7ce026f1eaca1949533df6ddb072661c760f4c6696fa4e2e7c865c7e408126b87ecf20a4500000000000000000000158e596548f63bd06c47/5c3b45de/b782ebd96fbb852cdeb67527050378af",
            ["W2F1T1G1"] = "5cb830edaf5ffa5f/5f79b6a35a8f351af04cb3ad7e7dde736f9377805c85fb7d883d79f7bc866aab3d10/5f79bb9d49a05d184dfebb80e71d3f7758a3a7ffb660654676b870217b3bd6ed9bed2c74066ad8c143ee7f727585d7a4d1820998122490d89581815d31441b80042f861ce60f4f6f22cec5d8b0234311803ad7c006aa4663db2e84fd0024dbbd1ffdb7e7bd4b2c3679a7805d163febcee2f54815ad28f40fbf47c292/0f4d551c/47575f4ef93c89709229097fd2237bd5",
            ["W2F2T0G1"] = "6ca3a7ef0861725a/9bdca40aac9f94da7b97299bc5a758d03c8659d0c523cb2fbddeeed6be6a8cd71b72/9bdcc1c52fa798ca6d3fe07c039c33fc85eb2912db6f6c339df559e14b9412a7efeec1935b41ae51d2ab9aa73a4de6a9a92251795b1ceb41e5aecb8f324e356f83e4944271aa3ea2855ddb05250aa0050b62d1aecdc1eb93cfd0098168f88f054c75c89af5ece064000000000000000000004b6196848b82877ccd0f/3e163ad9/22471a20dc1d37c4a018aa13cd91d438",
            ["W2F2T1G1"] = "92bcdedb11dc5946/158036ce16631e8616aafb69aab116d9dc9a9d0c4082b27453dfcd6a0ad1ce7e2f2934e7f008/158041eaa2e068f457afc9e3c56a688a2243bf67cb2b587a6c3297220fe44b0431d6df3e71c83bf40d7835ab767e7634aa480a259ee21351e1a69d9125ef0485103511ebb0c8221d14053b77bf1bbf4ddaa7f8daa1a017a4b64f444736c3117ddee701171a0736976afd8a848f0b6a0055e9434cbb0b3413371268ab/af28f67f/432537f4ba72f39d8aad83b4506450c7",
            ["W2F0T0G2"] = "5da7184a95e00e34/e6e1ab9d1799a6745fddfa5405de955c7d369cfc7f1bb1571e9f24fd64eb/e6e1de5c2dc920fba1434f5021f689ec53b1f7637ac2ccfdc9b65bb4e2d437ef64f549235cc7076561ec15db093aa8a99d351c891887254d4a71aa91fb9323af05cdd3c104027094ba5e8adcc300ef47550f7cc300000000000000000000d6fb363beafa1ad6095c000000000000000000008b25339579db442e82d2/7baa9f35/39ae1885a5f376eb5b12ed59bc99f36a",
            ["W2F1T0G2"] = "a58af3fd24972e26/bf49a8d95a764221b202e4f346be8ff23e119ff90f0f8331b116ef19010424469d64/bf493463da1ea0af624e2c24ad05d015af3f486b795ef07257149f4aa6239655534db0bc311f18980b09c98e55126158385b1c63df4ba11f258aaad1337837360687168b3dda47610ff7e487137967bbadac9b943a8f6ceb87aae4b2b96c99c3100c127a5c384887000000000000000000001cffd393815ffe52cd57/448ffdb7/2ef8494f40c6eb5f433da80d3f0562a0",
            ["W3F0T0G1"] = "df43142726fdadf0/f88541872259aa74502551f11abc2ca842bb1befd6e5d62e4eb5b0d9803066ef0e3c7a9a/f885c8e6333f381dbdbbfedf3df4c7b06238d22c70f69df02169d1dc3f1e45e41815c1b96aacd6024ea1cbea7279f9d0fb0420da5a657d79a1d8b0db9828a0a354b4b9830760474a19dc63ded45f3c0156119f2f00000000000000000000886e598e4655e4bb22dd00000000000000000000644b85e95a64a4ecb387/afdb36db/7860ede6a6747f2926f7108700390958",
            ["W3F0T1G1"] = "7258cefc4e58154a/f32c4cae6437ad0163d9bc9bf930ab84c98c5e8e0117f09dc44d6949fe9b353d74b0b7ec18a2fba5/f32c606dcee6a8e943c474370457c076fb4b127abe0ab8d5d090764a04072704cc288348df7716244c23ba46e37979ffd1f5445e572dc333c585422958496dd9649aa817109e6ccf47c9338b0bf411b72b17e37200000000000000000000cb45d3c0ccf58c1a501cb881e34ff8d5e2aff216608a6f1e07597fa568de/04ea5146/f77a6b78c77aa12e875a47e00856b85b",
            ["W3F1T0G1"] = "6a71ce79a9b6a2a3/102c2d360e62a7b6cd7f5dddb437d71e3351e9d69f3d130598a300cee9be731099abb7bae3cb05a4/102c020bbc1337fd20f96e5b20a31d3823b9964128b4e6d9791d1485b7abab6ea3bc9ffa89c6dbbe1fa44042d47be1d55d111afb3fc85e418334f2b605eab742c735619fc4160e6fa921025096aa81c26548297bdc6f32c7ff57c3a7808371f29c60beedb8b13d1f000000000000000000009d6cfad76603f5422cac/ae0961d6/5c806eee3217198e6e23984bbd507137",
            ["W3F1T1G1"] = "2488aa504d287079/b3e77afbae367f4348c959f4fa733143550b933a14cf4047e3b036d37edf77bc365f906399231606daead61f/b3e765d0e9403b39fd5b63f74d0ede3c8ccb2ed15ee166f74ff34aa6dd81ed603c65cdc6cafa012a9c6b587f1abf6e86d94724b1ec7ed6016ee0344dc7a46c318cb88d9ca5675b2ea0a791176eca72ce3eb02179d98df303d6b662fe010055884c9ec0455842ca8e195d5d774b9e9ee0f63805af1ab4a53e171b4ccb/1970f6de/e4e0545bf9d2feae9be9ec43c51b448d",
            ["W3F2T0G1"] = "60710c63a7da1beb/e77b3c379c925a6008e64b7e28cb7bc334ab5a5ef1cbf7ce4b9955ae9a8bc75f92319533e48c205dbf8ac797/e77bdc9c512d9eb2f4bda572c73c103daf9b7dd62d57a6d9cea404c3f8401b6ef922f7971fc7f0b73a6c8713ef294c5c6bbf32f3ec1e1038a3955e8786f8244ffa75f47ff352c68150669afe949774f40f15a54b6fcc802aedef23a755853a3f3dc4833e21dc88e400000000000000000000911d699f8c58622247f1/80f8a617/7aef367e4e23d7a246350341643486ed",
            ["W3F2T1G1"] = "70722c839e0e663c/4dc0f302176a2b860537c027a9a5c1beebf84f0eb58f0c63ebb6b418b4d7d7d3192328c26d89e3d46f3276189036d2a9/4dc06245e369d5353a4ee17658f3720ce29b8a930d4822e387159d4904b0c3e4ea85b0f1dd482bd6c533596a3abd3d949a7bc3bcac80da25136ab80e7b68cbd3889303b54641e1bcd82d0cf3c3f69cffcb188208673250c3ffae5a8746797e473495e6eba14d4caecfefff82a032ee478e885596e742df18b365f9d1/2ec84eb0/0d9f9ae7eeed19edab9e66685081b007",
            ["W3F0T0G2"] = "d0818a4656a08f4d/983a36b14df6f82bf5c4549bb73dc56277954c590d12868766192f5043f8aa4014dbf4f664650c50/983ab58296855119e08f1274f30ad2a1f7b1d75e9b3057b126559a507daddfee39309e7a481bcc190ba9a1080ff29bfe1d62bde1a37c88ff5deeb6a26bc38bd1f08e0a8df6cb72d13ff709432dab431b2005ac8600000000000000000000834d9fda74b0b4ae982f000000000000000000003ba867a51733ecb7f409/3c5cb1dd/e42598fc0982a6cbfe7d6d6fe99506eb",
            ["W3F1T0G2"] = "a72d37aec603fd7f/694e8760652c4a759198a051712a9e9904844d55ee2ec82da3f8c93e62707a56be9c97be99d955a02f6c44d0/694e500efb2fd5fcbf06471cde9e530366efa6af0a2c45018442f715db601f2fc01b2c79e69f58e4b0c811da55dcd2ca27043c45e7318089a94bc14202ebb4aa33e7ca0b05cb2e54b80651c62e3dc2d21053c066282b745884843c5cc075f44e56b1cfb4f11374b300000000000000000000c9a04f324df1cebb85db/b107fcf2/31c08fc98e595823934718d3c384b759",
#else
            ["W0F0T0"] = "eb89be3d896f34a6/2665/26650000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000/26650000/76c6f7b4398e08ee0b7eaeaffcb10f4f",
            ["W0F0T1"] = "1980c9f2db72c4cb/365cc8b5c3ca/365c4a7e90da7289e5affa667146d442976104fc892fd8534c681a50a37ea56f7e60757a7d82567f639d3ae07ae35cb449480e77a794412557fa2bb0c40e757b54c3b511471b170fc11caaff54e5344cadeab1eb0000000000000000000000000000000000000000c615b96bbe23e5b3081800000000000000000000/9b76a039/8b3be50fc8bc7d8ee1d50c2821169a60",
            ["W0F0T2"] = "e970313b3df473b2/fa371d77dcfbccc421b3/fa37d5481d6b2e6c739dcf6d45a347c8ed1388838e9b4efc23f0da1d12b3885b75a26ab36e6b1bec706949b9294203df3c1ed9d905e02ef6b15bb2ff5b5a10e9a2f11a0909a704878943bb02b7b7a09cde8119930000000000000000000000000000000000000000bb7e12f06ad0aa434aa500000000000000000000/110d4335/58b78400ad3337fef2005022f58d364e",
            ["W0F1T0"] = "3236536411534dc1/122791976d6c/1227f0a578bb2027d24e56d7bb7c180f4f0c8794e931abc84d761b8b935b5d9596e1b8bcac4adf71cbe0d21e6d9540115c033e3210f77c5c85b50a1f31027d22759078030bd1bda34d204ab90567a38d52d6ee57ef961531bf2d6248e2b5000000000000000000000000000000000000000000000000000000000000/65c90b6d/4e2a7a17bf0de42ce233bfacee0b737c",
            ["W0F1T1"] = "83a5ead7b4f74ed7/2ac5fd73847b5f272fa2/2ac56f67c2b510aef276ab109a059654cce14f175547c4d14db42801040ca83ec4358d6d5410ad6e055053bc949e80230e7b0ffd0e2a7b8896dba7832a994020612cc74322ab84f83ab21320532c22509c1be622eb8caca0d138051946280000000000000000000007c2e0cbc3676b7ac2c400000000000000000000/700ba3be/08a2ca611a3a13ab0c7b679b0e5999ff",
            ["W0F1T2"] = "da120f2af124864e/f6a8649881ce4d4cf92f3780c947/f6a80d8d135fb77eea051308bb665de8be1c48911fc504c998343248f2da1f0b2946b1642191e3a0e27f0bbc2263d262c6f439b883aa47f767cff9ad78d8fb1dc5671b4c8fabfc73db6e5eef5766c6a1b5b4c7bc9649fc51b3f28d9037e4000000000000000000001d17ff4b0701a44dbda200000000000000000000/0df6a371/54728255c5a5f7b0280b11496c96cd74",
            ["W0F2T0"] = "94c29c352600630d/ec25c8f001beca379994/ec25ac61d795225171c56c5f0494888d16bd61e0a349b08cbd7a60391d87301d490915c3ce2b55fcd0b80e847b506e775143ee81a00514e542957d6697f9eb6aba3f67b8995d1928f1cf113c27a14f77901b624f01a1c8e599404e31293e000000000000000000000000000000000000000000000000000000000000/60f7db3a/c16c2c9cb361b66f104bd8a0b55a3977",
            ["W0F2T1"] = "e6152696bf0a31e4/ca44b8a008997b0d4e5be42a9909/ca44c902b5ff91e71de8a169524a6b3cde25af512151c90f6586724a5f2f57ee5664f7c4aebbfcd0c7057d8cd69ac70064669e55653c925e394ad5255b1cbfc47e7b1d9f210af2a7aaed5d280926bef1ba5930c6bb3f0b9b2aa183015ed1000000000000000000001802ca6750c7369bba2a00000000000000000000/4c260d1c/307fc52adda64c12761e820d3fdb2ef1",
            ["W0F2T2"] = "847bf663b114f6f1/899178977c465d250f209f162fda0f5f721a/8991b51bee010c863f821a0588982b65fd13401e44ed815da4df5d14f2fecaec3e700b34a2ec0b0e1b128415f96960529dc90ad47bdb837225f862600864d6705fab9a754b65848eef17844da5208a8933b344df0fc65f20fcfea32bce4800000000000000000000cc422ce510af25edcfb800000000000000000000/43b1b59b/491d926a237836c0c0bedb564295220b",
            ["W0F3T0"] = "68bb27da423ef7ab/1694e531b6d34d294ddeeff6b026/169458b737a4248140847193b01e0ea9273663d8d5fc1fce39dd63f0244c5caf12ea4fa6868755c893eff850562cfc3b5a043ec1e3bb2d3f560e0b997d042870b352a962c4ed5e921440fa65c76fcc39eb804ea8bccd9b99d8a984b14499000000000000000000000000000000000000000000000000000000000000/7fa20b92/c78642e012c9d54b8e4940fb57265a52",
            ["W0F3T1"] = "152474efda1ebfa4/22044023cf61246c03220e1af3acd7498fb4/2204db71cb724c64a170916c1af500ca0e83a1f0224509b3dfaa191788f6efccdb58de85fcd0aafc5b67862499b11d3c3e4ba7d3ee441e9f18f6e6e74ea6ef231077fe9bfb813e1f5902053e74ce237152e751bcc58663580def914ad6ac0000000000000000000033dcee29c9920e5a327e00000000000000000000/7c7ab979/a85e4dca1ffa5ebdea586d14c30aaab7",
            ["W0F3T2"] = "fcfa60a6e87afe1b/96b4c05d0b8a52b83738c411f063defe814135949be5/96b4766d95eba4b827b05a072845e2bec7c5375fd61bf08a8492420b59229de68ad5bb6f9fb30aee246a3b70b4bcc64690a043759fec92cc6d4cfd591f6330e99a0c7cc328c17fa05f7e8af812777a7d9176d212eb93d2b9c07a8109f058000000000000000000009aef2b32c5da68afca1d00000000000000000000/1f207ed7/79fe7ccfda55a88bbae51cc6504fecd9",
            ["W1F0T0"] = "f144489dc8870939/eff3926d249e0009ff16ca37/eff35b94635b2d3c643918f92d9137d260b6915df09e9134e2a590fc992617fb1033d948c06a14c36531065bcda3596ca4b5283913e81f750dd5f4c93aa2a3ad1b123e53768016836a5fac634f2fe16cad4116f6000000000000000000009a80c4f7e63a1c3d27180000000000000000000000000000000000000000/26c54ebb/41f5f688ca9a1dc278ab3b13cecd4f04",
            ["W1F0T1"] = "5545e0906ee2ecb3/f4dfbd876f6fa797d2f4265ee43adc03/f4df9487a3d4588f4f2a800e909d8fa7d9dd08c98382c5744d20fa931a7f41c8d148f5978e017018f2fc6b2b9abb3140b0b31bac9c94c6c0a94eef25708c66358587a7a5525bb7932c3e020aadeeef31eaa690ba00000000000000000000bb059a1ed2b57ada28f8a55c32baad01174d9b3400000000000000000000/961b8438/40a90cfddce8df36733713254c471776",
            ["W1F0T2"] = "c10fba3eff07b141/b379a174c36725876f49b6674eabedf244bda312/b3797082601dddbb227d08db4a443ddac981eb14899d4c8a7a307092aa43c8ddbb858e412a4669de4b478d2280ce2d83e02e74ad62a32cb63788bc114a43ad393214f088f4a027cdff12e57b9634d6febc00dbad00000000000000000000ac76ec8e81bf137b8e32e1d42f1d4c70b17648ab00000000000000000000/b4943e58/aa606b821bf9184ffd2f875442b4245e",
            ["W1F1T0"] = "5019b7e0df2288f7/ce16446c288a7cd160497dfe72dc6993/ce1647f29371f0ee1280a6ad7a65dc1dc2bfad0868324e18d4fa1143795591ac8cb0c322a3039fdb29a7afc889ce889be5a12bc7879068dac2acbd34e44d089f25b263e0a01a02c20a213bad7e31734aef1f1e86aab62e355eac3ae0488367a2917dd89b1e1604e70000000000000000000000000000000000000000/2645301e/4f79831e36e5f2256ad6b71de2de6765",
            ["W1F1T1"] = "7b0cd79bcca637f1/894b1723ce0c437c9afcb1e3c56c76063699517d/894bfa1785e1aaa5901da74dad84d3ccde844b9b402ccf846ddc0d10060a73eecb32ccfbd98b79557a3557a7c19c991ab7e0ac1a25a91b851d238996689c52123ae9e6de599225be88ceaac2fcd2c54a52d61e2ca3675dfcff008b32e9dc8df02f5cd9be7d6d7bd2e72d1b04e78055eceab800000000000000000000/82b97130/7d98039bf9cf5f588f85fb963d40e336",
            ["W1F1T2"] = "753f2750973c6a21/8ce0e63322cb84b2786460a6fbda0bf06f697daf61154b34/8ce075c9b9294e73b6235b115806321226153c0e2467c971481e10db611ad48825dc4aac864461a1f5b46ac36bf43c6e27e31bddd6471671f69684a07616cce08b39ce4a9f42f09fb695cda33a1bbd08b426449064643ee0f7d95d88d814abe66f9d5828e80fb3b254e89225cf23d187246a00000000000000000000/89c48eb3/05cc94d85369d28401afa7b59b42d2d1",
            ["W1F2T0"] = "a0037da9199f1603/f118d67742010408ef952fdec6db0b91ebfb85c7/f1180a3e6b8b821c2e98d0e5ce722610c8f41c1da6e79f310f76c1e5bb23ae3856a0f6e01af93623512c3064a1e4d31e6d55d546fc0e7e5403b3ef25ac86678e60e0ca7d79ce8000f95b737be7c77ed79fc6d87034bb4f939ff596a3e5b65e69c234ad8c41b357110000000000000000000000000000000000000000/dc25ea0c/a017179820c678d8e007362bfd0ec55d",
            ["W1F2T1"] = "34978920d3afd5c3/72dd707b38cb1b542143839f76ed238677b589289277ca43/72dd55ff070db9675013d74e36078ed683aa207a67a2fee36b7dda58efaa8dc1c31903b7afad7c5f82b842128e4ff12172796383583ccf37cca093a5f2bddd58827971166fb78fde50573c1310b117eae2975d50d8afeb17045f5c6fd2703a858d76efee35cdbdb9686e0b7b31870f769b2f00000000000000000000/168f4218/250f127a296036b62111d42e1007292b",
            ["W1F2T2"] = "d61f92f7229a6b74/caf36beb0d4afc1a701e86a2edbbe0c7cf0605b144ee691cfbb6cd69/caf3756d995f779790c623865e9e65236ba8d4cab25b97c9e9e34ec89787604cec5023e1bb284c9ba60bae533d03092ec948d30234c6493cec7e0eaf7fed1521e7f14b3e3ad346ea18a9ac1bf6c055ac57afc0079bb060e6b5dbc204f2a2b29769d73238c637664481e5d2942a33ac9a976600000000000000000000/e5104074/6fcdf786a71ba53f8109df9bc108a519",
            ["W1F3T0"] = "017b924b25afab42/054a12076bb9d63f4dc4cfa83de3f5a33cbd0548f5d19229/054aeeeca6297c56c07a49054f290c5ec4d751e5d815985ba22aa4bfecfcff7b4dcf367d7c86f0a6d09a2ad2c5e4a65401cbf779631d4d85eb3a2d34593a9995c983860c74801210fa5368c5a5c8fb85f6acfe7f1c2254588ef7a7f9587c599cbb7bb7c8b1f769f70000000000000000000000000000000000000000/ecf9ae3b/356f4fa73e3078bb2d60cfafcccae800",
            ["W1F3T1"] = "f11863edbc7cbd8f/22eee95c103f3c37929605b4a43c69377456decc158f2554b9373130/22ee99e4317dd34f4de29c74fa09a6b550821747b7e74130c2f0197cadfdca0d122ea815c8a213f6a15e01fca8f08d92ab4f192af2ad9e711153cca8b87ee3b666fd10d4965785407600f405c1405eeb1f7971b516d15c02981ee83d827eb09d7c93f0c188f16038df10e674aaa8e161099100000000000000000000/2b31a2b2/b4c6ec8831649b2fa5ddfbbd45297613",
            ["W1F3T2"] = "3f8d5f3576c46de1/748a7bc7a36d15cc3d915b49246f03768463a81a40ff6881cfbbb8b7ca2a3c29/748a5f0531b9ebec299f16020e44bbc04e575f4fd09d563f22794cb494c9e79b8ce934be4c60c5aae680cd239778ada74e35a929cd1962bd03893cb041496b96cfc8afd08996383a3bb3c61c528ae0a252a69c584924bce3679434eae5ee40449c2e99ae3a9bf32bb2e72a280460801ee23300000000000000000000/a27357a5/047851a43f758ee4e1c9d3bf9f13f55e",
            ["W2F0T0"] = "449ec14eecceb6d7/af730bf1514a1ebeea703a29e486fb0c87073321dfe1/af73e952393169cd6c8ee31239044cf6e67a30ed9a684d07dc69af5bb67a87df3d66a995681dee1873421c5ad5649d502b1a036e1b6e0687326f15c1d642e9df43a665dbe5a90fa1c7a93eab77cb1ed6354567ee0000000000000000000090e87144d5f7fb46ea710000000000000000000000000000000000000000/e5ea0647/5dc434c567fe52da638b1d22693716c5",
            ["W2F0T1"] = "0bdc1270199fe82d/86e6d50bec94f1c315a8c9f1aa0d7aeece3ef4218ed301fa3050/86e66ae0280462c1f630cb5fd6744826086ffb98637994c03ef36be00ac95b1d6e9f43e46b53bd52586731adf12bc7c161728f77010864c0e2ba783c9114d639ac3b8ebfba1267a83b128cd639444edb1ba95269000000000000000000007e1068a544dcd1df08baa7a1c34a943b6233532900000000000000000000/7c18fb25/bf3ef8d102b0ee96cda0378fe307aa28",
            ["W2F0T2"] = "73319946dddeba62/196387036b22b47808ab5536d79d27fd95f1ccad9cfdf3ee36a9513db03c/1963bff9369bf1410e2bd0066f20d526f977d42d3811aa88423fd1a6bdaf29a5433755bbfd9d727875c166ab8b24ff71cd8f9b72878bd6481bd8b92825924394de3d62d329dcfdb20d5030b0a77b58e88f6092fc000000000000000000000225d05a64ceb0a9b320639d1fb2689d03c5b78800000000000000000000/c9550c7f/a89fdb9f684e0bf93e9315ddb37f6ef1",
            ["W2F1T0"] = "dd71936d4ea7ed0b/bb7c482231698ba10b35dae78b5747ee9fa25910f571beb3f9c4/bb7cb5f0ea9cbffbc7644dbc27067f3a406dd2d25350e316666d8b8df013abae2f0c3ffc1f896ee0a04d91253177828c2dc3003f3dd5da331f3abf3f3454755b6b17e0678072325bca9c0c084ffbb82263093973611032f242d98aa921924f49db0c5f8ba28b40940000000000000000000000000000000000000000/3f9c4b48/33c9d57f50ed50cad895e1ac3ba7fd3c",
            ["W2F1T1"] = "d1768414bae3267d/98a351b582165902ab2488b88562b31f35a9e7671869871597237b182361/98a3a4317c230531ce51f45cff41adfc340c27613bcdb77b74d8d4cdb04ca26ff408f3138ee742350323281303ac85625f307145779bf916f0986d86e30dfd69303105b3fbac7f69ba0af51746a82f0bd22d3c23c5ac81de4807d88e29c1e84aa8940a3698a67a49ed025abd2cecb1abe8a600000000000000000000/04bdda53/537222ce59f3cd5d3396034a5527c3ae",
            ["W2F1T2"] = "90d99d9372b155a9/bd742f5ce705f538bf90f9a175edfdb800fe330aff3cc05d07247d5b4024b5a7dbd0/bd746857799cdd444a8d6853ab4c350ffbb930b67fcfefbcd5637de198fa57eb4c78695dd6d821831768ee2e7240cfcbdd6f250bc6b483dd1ce1119b6fc1cad7986a8dad6c33a61a4caebe1c92ecc4f2e4986dfcf544323de8726ea34045ce32a8082a18720a5dddba39f3648f41a7c0392400000000000000000000/c40eb702/7aa6ff19e9831e0d4a75ffe0b3fc77d3",
            ["W2F2T0"] = "1e679afc816a621d/095bfdfcb9c0debce612020792f8850193fc8f0386630c6cb0682fdcd685/095b8a1db34a4e0f713ed7ce0ed4949a730fedb2e223f948b5172ddcba7c3df3ea2be35f04c65bf44b187692d85d781d789bd7395e712332ca5cdde0fa3c2f5025c9cc146c6a0a9c8edc1f4bcb724e61dd83761be5a924912d0339817833a7da40a24f4d5374c8570000000000000000000000000000000000000000/98baf719/228060e08c9b728f380fa6fa9f650e58",
            ["W2F2T1"] = "00240dcaf70c73db/8b9444b2acf8c0a951fd7daefbc81afc0649cf63568bbd5ff43f557eedb196711163/8b94ddaeb07c8f5e290e590d5a2fb70e405e8e1f68377f97eb4f78f0d3a92c2f5dc55647de43263ecc36c083272dbb31482403806206ad7d72f9d1f64274365eee13370fc7c2124130c22584a0895a51275b28d2cee00139cb554e688c1d24a02a41714882ff5f95031c56124ce1548d264e00000000000000000000/35f89eb5/1b97dea22df826979826e877a2b9073c",
            ["W2F2T2"] = "d4c395cc78677822/a7ad90ef4a40a4f896df442fdc8bea8c9b9c88fb44ad11289f997ad86b1d428360d8623dcf73/a7ad53e287948f90d33f3471053f69d0ec11f9810eb67a04218492f577c7f943901d8b1208af2aa5556e13f0753012d3cdb258486bae1f4c92937c37f29a2373c1eaa570532a3708ef96daaa0c7f7d298a6f95c85518df748ad7fe149c09f84e840a6dbbb60dbe05f4eb014adfd30cad746000000000000000000000/7d38f78d/775fcde79458beb055f69b4b2dfcf49f",
            ["W2F3T0"] = "84c98977cc77d499/01d8c66f27a93521b9c7a2c0ba8b7bb06e55faa8db1c9e78f7271183a922d1201b98/01d8c3ecc127b634c8a47644223de92ff344da53395b0416f621dc2cc59864bfc42dc86cb365f11c2580ac6dd94059105f5e0f2864e2f1fbc5b8fac656ad06f58fc3746656f4480261ad6661e558246afcc4d5dbf6a46220d6f9d78bb02bf54b4c1cb98df822f1d90000000000000000000000000000000000000000/596443e1/5838a7ee857efe99ced2f559e58f10f3",
            ["W2F3T1"] = "c0680c3776c7d61e/60bbb2c8ae5ee1bd94df8724e8a0a821dac176f5c4c697441496a0b656deec0346f446f97429/60bbb178ef4a2822ce00711f0091fb90f87ccfe764c261df493e900b0f62bb16255917f93939ad9d9218c40be2f011250ecdf004b735ff821b591631505c26e98745774cd6373c551477bd93a1f056d5a63da6ff4f618ba33103edf4aae761109112e040a3ee37fcabb2ae13713bc2c13b8f00000000000000000000/81646aea/944c214f561cffe73697aecc95edfe7c",
            ["W2F3T2"] = "20a4c90b9aaad44c/07eacec3717a31488d32b4dc09a6c7f3b21a2ec4702a576b3d0fd002a5f75bb1598075a909c75c30f970/07ea7e77bee74d1de56adf4b0b8587e0b2f4f6add041437d986bf9da7734e02c8425927cdeb302407ba9c6def056913a3d54dbb96ba538f25cc9e49d4fbd1a20ab956d87ee21df48623ddfb865cc9aafca19f5c82f4dd73b50851e1a7a87d380fa5cb64dd399e8d73fd252613264b6b61fe200000000000000000000/d1ed9a09/03537d052f7df5cbddade3bfbf4af347",
            ["W3F0T0"] = "71b3df0c3065309f/375939f1f08d4b6389cdd01f01adb4af9d8e17d53e742fb5588b33f97e08c59a/37591e5261c22810039f6897ab7ebaadafa570ba14b30e91b4c1fac01f04f3e3246a0167a67c57ad3b01689ec6d33992e5b4db5d363981271dea77e915cb305536213d3dab1aab5c7c1d3afbaf3f4d7eb2678572000000000000000000009ab8136954a02fab4d5e0000000000000000000000000000000000000000/7190f67a/17a1e36eaf7329a951775e2a39a3098b",
            ["W3F0T1"] = "2e9518bedb59b29d/c0d6378c342dd629f4ffae6f1ed0a96e2c08dad29827e314d9ad1f0e8b8fb68907928f34/c0d6d55a5aee833c4bb5bbcbfc867d532ac264fa9b3aef1f585a8beb3a53ba680c4c5324bdb193f8708641ee64df68ec81578b3e5d29cb23ce7b888e5ad4cb7160bc80e9cc71d4e206ce8fe2f6dd381e9d1289f6000000000000000000007264d03224723fd14642deea9be7a890812629b000000000000000000000/ef1b205a/9a3a10f00748c3c7adb3742312e89b1c",
            ["W3F0T2"] = "1b286df7bd599bc3/9acb4996bfb8391c83cf116465d2a76ce834faf4e726c5b9fec44460278c0ba5e232731af7d2e5c1/9acb19ac32e04b5df412826833ae8d84c24c5ecd4cd170f851e0886632db74b216fd8bcb7c8b706c6d7276fdde699103358ea06708e40282ad9cf43679dd1a3ab6bbebbf2dd8850d3c6a59e72820ff733144b06c00000000000000000000611a0b4a1f31dc34989a96f29b8b7839121af28e00000000000000000000/505ddfb8/a609ee2b9901769110a6b7237e5fd5a6",
            ["W3F1T0"] = "6ad4da6d1466ffab/7cabc2fd1260c78ee0fbacfdabbffb525af459abf500a489782b9d7baf9e4a07468bb117/7cabfddaad473c59c7033490f088a3dacc6354668159f0d0a2aab85c38d06cc061c5f588248555cba70e39b2fa8d9539ad845befded488a0a9f95f86ba2614b770b85e7ab8624bbbe43b6a2424443161362ccbe1e95e2c85d86b7f17d87f73f08c967a5ca5482e370000000000000000000000000000000000000000/3e62bf8c/faaba5193e4013fd19bbfc2a374d2f7e",
            ["W3F1T1"] = "7dfe92f718ab3f47/8a3efe931e43e858bfa40ac8e5ab0dde95acd18dd271511bc9f6c3249e6b7b4d7f692ca33e82c6ca/8a3e100a2f69dcd1b4aa494cb354ed5a0bc9e3cbd818692b5ab2f949b592697f48fa10a29b2cbc977df285fc88c2687cad127ef8dee8bed06bf2f71ea9084a720dee2be18b00b5e8c470a4f1fae9b6fa400b391965db08f382a3f4f52ae4832723f4b383232a61798daeea4d7c232efc7be500000000000000000000/6d9812e0/685f719ccab27a46c82a4ab02dfb06b5",
            ["W3F1T2"] = "645f345fcc82d373/8914e2c31c346e3655eae4750f25b186ab3939add55117caf34e689bdd85fca54d01b2bdb3d5dd508ae12256/89143df8dd15a5d97d99da1b1843d33ab0dec7073a4d6b062ce1716daf882d9539b001df3dea5d006fcda692e00c3978ef32123b7e5ce0e936b6c3091fa1a858498faaf0ddb60c1f04c264e6be9915229dc24bd17ccedd3645655c6a3209e7c2be44500a81104555aae7d7b40a1cdd908bf000000000000000000000/954baae5/fd34a5076502bc7009439d33b3b2abda",
            ["W3F2T0"] = "56c6ff5aecfa96fc/7703184274f17d0f6ce6fdf1a47d310e1d04b66cfe445fc06d47a7462ab59ea64d21a2cd0c8e2c1e/770370d15325996d31f74217db83bbd7d12bb7714a4d2b1a239273fb26a82a2adcecc6641a5b97d1fb49fc19478374d8cbea167bbc519bfe18d342047cabddcc19194900924cd0a94c0f8ec26b5f6053d3f8e53126b110de000998b939508fe65a69966c6d8246330000000000000000000000000000000000000000/a4656bd2/1dd9f0aee124a41de1446157ba2c2ed8",
            ["W3F2T1"] = "ee4a1e12079e6472/1112dee2aff52360726849b92aeaccd681659cef54724ba1217028f7ef07348eaeaeefee88fa294ff389decc/11124318910c79cf00aea77723ebadfced2a98e7b013d3bcd29d609a186cea39191399e2c006226ddaff0b3c4d8510d5eb51bcafb4027187cfd90482ccc70f3286fb9f6cc348212192ff7bd2b6bcd0917283a9e5a0b8a4d3985263ef84c2bbdc02d7bbf59a14c6573e58646e5ebe265a32e300000000000000000000/c800e011/20fbee36f11557f566ac8020cfa55ab2",
            ["W3F2T2"] = "fea83da9f9e35183/7795d2bd8713252b37428df033dd50d29ccbcc89657a177af53636ef772c5ff1d7519cfd5c657d62d318374e8aea18e1/7795c7263814d192704e0335688e0f781aa919717db94b9a8924819719e94193031a25fa77327020d6dcc8948a12e72c126f52e575e54a467ea624ac5136a0a375572c700f51c12c71f2f1ba606429d663d12181904b69fe68a36dfca1e9f477b1c4623dfa636eceddb8a58b088250ebf70400000000000000000000/2e8046ef/83ee538f9b1220efd5c95028611ff493",
            ["W3F3T0"] = "507133b6c52f2324/b055b9ff78ec746490e932f5f594dcd7de87b1d32d2e3d57b13265f3139ff15e4aeb9a17cca1ef173638d683/b0554c478946a2bd17ba835cfbd050621ebdc2b23b11ad5e2ad6f77fd307ec1c6522d5eb297ebd9ce64737da53904eb24ff4f12d3e05bc5570948936231980a38ea40cd6d43699af7140564a8b5e1e1ebeb01f8b38624fe41533bb9d771f77b334d4c7b845719a8e0000000000000000000000000000000000000000/dd1b366b/a03bff08fe11b2e81da90840bc81909a",
            ["W3F3T1"] = "fba9db519311eedb/d0d750ac68446cef9aafcc882735bcbb95e49bc3f37664db8d9263af8187e8445e04b5da73b9c43d9c895f728b47ae57/d0d71d18410420652d6dad28f5ef6ecf26853ad29fb9492ecdea61e32702aea2683a704dd27f01d4fb874dc0d8a7b2af715e4b5ac0a2d7d6da6b3e7f5d0c0046e575ed833f995abfca3999526f387d2cacf6b88ad835b3968b66fc99a07d7ac7cce0a3eb52ae3e2ed2501dc1cfa07d87f95900000000000000000000/e4291465/025ec760ce25920448deb10086834ff7",
            ["W3F3T2"] = "3966cf896b9227c9/1205b257a1aed1324bcdc79d4574403e0a8105188d98588178ffba82c9ff2371f3b2436aafbd2e1526ebfbd5db78089e392bfb15/1205aae1021b889a8e61f48e79094ed9886534cae684655f3b042a37a3e780aae916c070f3bbaa27a933c4a7073e2e15c7b37b0a177aeca08a0eb0bdf1739237fd8a8e612f50070c37816d8cc3f8ecbabe0979cf962b92ddea49dd09128a0c9aa212f2d77960706dedce4e3b49f5483f6c7900000000000000000000/cf5a40fd/6042c4d0c555fbcdb4e85670e6c82a92",
            ["W0F0T0G1"] = "3c2f16ef5ea50ece/df21104d5a4e/df21ef433e3295223608d71a998112d02e90e1dc62ee82224468f4c9ff821e2e56a9ba9fd1328f2ad515f2226f534807167c4085d5cbd48b99729870b869ff80c955202054a664a095692f368894b95979132f040000000000000000000000000000000000000000000000000000000000004ecb845cc70645b4f544/86f9ab06/3b746c464c6289cf2b3483adba6ab2b8",
            ["W0F0T1G1"] = "cfc58f3d050dd479/03917d3cf21b55d03a36/0391d4983eb517706727df4241297cc557b3471d2430debec3356e9b3e3ad2df61f1bac3f75801b144e95ea1cdd1710f9e7e049924fef767a1ecba568f0ebf26a041671c76d51760d493345707a17cc22b3e6ff40000000000000000000000000000000000000000e65d11d14eb33ec85aa64453cd65f9d08c08c80b/0a0d15b0/c7393b3694cd04303f7fa37979a4ffcb",
            ["W0F1T0G1"] = "0e27172a264296cd/e1d7af372cf24427224c/e1d7ab35fc681abc5a0a400ba551568e6e1fcf8ffae5b7f2a6607bd25aa48ad7dfe7656837c25e668ca366dadbd790cb4aa6b166e6e269f6982cc88d21e26f65f35d07af6559d12a728d14ae42af5c803d1e4d0a224ff9c19f3dfd35c4d00000000000000000000000000000000000000000d09c5c4150f2f14b2e16/d00a231e/58ce5ca342b47fa56297a53a6f901a39",
            ["W0F1T1G1"] = "b3f498e3deda27c2/32f22b3f365564390e27cde8ae57/32f25f3cf9194200c821df5c7bbd4e61c6638b58d91ff25c257ff0f2be3ae3d1682e3dea88d5603c478126b9f6a3b4a5f7cffbd485881c9b8afc054cb235e4347cccf5b75c0b93643024136715f9d62193cb6da9a13575b037add67efb2600000000000000000000db517f6c0b255a3054af2cc1e6e258ef072ba339/92e9e836/0194c7250177aadeed009bee3cd16cfc",
            ["W0F2T0G1"] = "a56dc4f1a19e06ef/4eb7ad8640f1fd021069738e0b09/4eb797f8d9762c431164e527b6c0535c7c35de42178148ae1c3251c6fb3608df285523cafdbe97f1b86dd3b10a5c3a4495d0076548f29bf44fbf39c11169724c24fe72eed1e586edad011f4a49cc6ab90be6812bafcd5147cec362e9db430000000000000000000000000000000000000000e8f8bb09a855c73ce873/693d7448/c2444719a61b39647dafcafa2ad4b3d3",
            ["W0F2T1G1"] = "febc4d9ce7fa3cb7/4e3f9d043992c033ba5e5782e22ede7f8e83/4e3fc731c91dec5511aeef7114a83b42a181a09ac4cd1d117d02c6cccdeb155ff1aedd8536e7a530701d06bc243d940e86aee90bb11efccb04f6ded4fa88f2c7e04584231e20cd952b96e60ee8322922983affbbb7dced2275fe20bb5e8100000000000000000000883b3adad29715303b1bd562fc962a44e64e4dd8/748cc068/69695b62f566b7894682c56e1e68b5d0",
            ["W0F0T0G2"] = "b0c84c90d7a8feed/d1fc2922454660959253/d1fc755533b4a704d53754179fc4fab9652abf1f3e3968405c0b1af31b72c54a7c888435782a66ffa7f5e254679cc8bfa57b7b3259d1608a451c715c2413de1188260fc1e58d34f1f85df4b7c64fb861265a3737000000000000000000000000000000000000000000000000000000000000f55b7a49b451d0477f88/7995a5fb/1f9d2fcafc364cbf58456fe6cab5a685",
            ["W0F1T0G2"] = "067ce28f1cbc59b7/dca94eb753878da091c084976c8b/dca9ca1ccf7c5f8dded0614f831eef9e017943796fe6ecbcf574f53691e3d87685a2ba9d4962d42dd2958367fed975227394b27b1ff16fd5897a77db80a54b863e4ff37e1e19584610465555f39837ad1733199ed2e41618bbf3be14dfa80000000000000000000000000000000000000000335c275fade3681e96e8/2d7c8bdc/448a15a4fa0927e8b79225ff7895d406",
            ["W1F0T0G1"] = "49ab2aadce3fe622/9195a8eb9fe8bd80a394158bab311af1/9195abdeb4e88c79657ae59773bd4f9e5a4f13692b47b9843705415998238cd8726fb4d092052a408e97e789e4a1f3403b9ac9191c80e46323ccc710c12df65e8b061fe69f22d30ec42d3f82345fef88df262cc200000000000000000000239950a5b9f81f4ad3e500000000000000000000b6852e4912b285f3c066/033d43e7/5f9f20fa452d41c4f408de00fb5ee022",
            ["W1F0T1G1"] = "74f2581020884a2d/3f0ce1e17385e44f4ce143b1008df19e9dea2606/3f0c0f9f501c45ce0aa99097858a506e34f88fc38ea71983e910d925389f4c238becaa71b2d1323c1e9f70b05537d0bba512b83f9723a6a2685fdba17ac6068c3c4a09f9d2bbdc3b56a8bd286da6271da05835a900000000000000000000f0774801562437312bbb64f25c2c58d27463011f287f5ff3821ce33d9c5a/35de54dd/d7f94291ebd4ce42f98f3c915de5d386",
            ["W1F1T0G1"] = "03d25b157af74c39/2c2958ac0085b4a00bd7cbe29742c7adec2dffe8/2c299e0345cb56096201657de62d8c5aaa358f22f3f5e346c9fb1c358b52e6a70d803403955ae07671ccc59d0b32b1881ce6f7587238e2cbfbdefec0a06cc63baf45d589b2223d03024133c018fd22a5c388fc4bc40fbd92ef7a422b8c7f4bccdd04bab39ba3c08300000000000000000000351d8077519e47104614/f95fede7/b47453c60be95e2820010fae7bc95823",
            ["W1F1T1G1"] = "cf7bead4c0a6ac43/0dd6538a50d9b1e660111a85e99739c4b5397e4578bceb20/0dd6ca135ea33129af7e97342e2c099410a6196aa2eba06b09a4b8f5e691bd86a54d8ff7b721f2df3990ae434dbe0d5c3d5c8ce499d476042fa6de401a231c29c99ac247f43dd6a43b3f8f1239d52c22cfdd6388f4cc7c468a55fd3d9ebcad7afb940967b2564a7424a0bb918e1b91955b71e954ca768da9e8f20712/afe35303/c73ded7f6cf6fb563a4cff67074471a0",
            ["W1F2T0G1"] = "887dbf52dac07587/008bead707131e7e1b65a1f0bf4c23f4c05b2bdabf44b92e/008beae6f4fdf6a29420621eda528967028a77e44cf90d78013e73c624198a5244afcb9a44fdbbecb7c88768f93fd9ecf18a96062409584e36af497a4e4a49e313cc940b0d4fac73cc5c29892b05f565bc9dda0968f0aaf9bcade91dd1be9f8416a46f143142aac7000000000000000000002bc579c2f8f1d834b911/1b8d1c21/4a7339d5bb8c65427d51b0b28094a1bd",
            ["W1F2T1G1"] = "bb8fb32144408ed1/4a785497f86997170dc6f058662dc623854c54798dc3816e83c4d861/4a7884e8157aaf36f2c1c8d4cbe9d17616f791b69db03d48396c1fa52014eb390ee2dac3616c168e165b2adca0bacd28343dc8da24d503022d114ee57a0073d27d412bc32f21c6f52b4eec6b4071f9075544891dc6cc511747834423b9a31df54e5844f09a74bed6b44a37e6bc389b2330eef0d1383ce926abb7ddfc/1e34ab48/5506e61333ec4d8942ba9f206c0270ff",
            ["W1F0T0G2"] = "417e22e0752ae750/635469c6e4831cf4af62777814915a164c891a30/635403963bb31593c00363920bbfdfe4505a0c0c9a80342d096ac2dc37e1883d25cd2835194e56c2746aeee543e3b70163c446d5e9c9ea85a8b7a2d763bc54336871a6cec044a4b5aa52a21ef44ef3c8bc21c38d00000000000000000000268228616515cfff009400000000000000000000461672243f8e370d8944/b968ea59/955a51ba317f28639d6c3914b614c26c",
            ["W1F1T0G2"] = "1064468bd15535ff/f3902e76f468e29f4cbda2760061c487d995d3e940705c38/f39089fe4ae49c6cbe9aacfa06cc9dd5431247d4c5e652ce36f2310e3d82022c6124b28a9ceb08b5ed4e7743442bb9dc0fb912a31b377cae8338809d37363561aea1892126620a04d51804896ab3dc70dd6f12b715b8c102bb75d4ac31b558932ac9453e9c1dd70500000000000000000000a8819b84c967f11c5ed9/54b111c7/59297ff012a5d27137365089116da14c",
            ["W2F0T0G1"] = "01121dedf0ac8b00/f4a016f33a01c0a0771202814ccc1c5eb55668715640edc2d3f2/f4a00e3cb68acfce62521ced6d575f1c7c50d65f3370e7321a1af74334f55d72d27beee30c0abdde108f9ca5f7938b3cdb48cc0b9a3cac3fec14401fb032be6a5422b0789eddf2d651b97b39a4108b5e2f4b985c000000000000000000005d1308aea74d9a813bad00000000000000000000ddb74ae926475bd5e90a/064e0be2/5fd8c2c0e9480e8f1bf4dc907b331960",
            ["W2F0T1G1"] = "f9a0b6b0c2bc9cba/2df61cfc6d8341604c645816a1d4842339e68c03ef0251ea29208e5af562/2df62ac2c8df01f36c02105ec9c046a05f503751e7c4c9726c1524b1df0602e3bed925fb6f066048bda9b0f498dc3c2ef07ea00842c4f2651d0515cf511aadc9b0cd9f50ae83bc08885e47ff8831737567ee9dd0000000000000000000004daf2f4e67cec41cccfec92c0006c83f98ca9990faa0217727bd709ec181/323150be/a8529d3798492b6e317bb5a204682264",
            ["W2F1T0G1"] = "5ea0ba0936953876/ab09f8e1d905fe1d360c68d74b80b6461563020dffaf60c7268ea48b40f0/ab09e57c85319c9e87f043562339d2097e98c819afb1392a919b99479a614acc966a47af160c6eb18f821fcc17825cab4496cfa37d4bb238322f41b59af6ebe229f3e8121657de13bfc0a8986d9a4e2425c2c0f0d6f07efa64012037e661baf004164e529728137c000000000000000000006b5c1b3e7217324dd5c3/26d9835b/477b5b9b9d6abb9dd75f0554d782576d",
            ["W2F1T1G1"] = "609454899dacc735/a79f7d0b4048fe5259f1224e4f3d1a6dfb2498692effe851308dd0d5785467260d1d/a79f59d9e8a0b116b1c952653e65b751e2825742ff8fc9812c74cf23c7ea673a940e52026da36a3dc25e4da9d3971dbf86df157e0fee6d852997bd4d0f04dfe5f83b601ae2d03eb9f66837748a8c1f2040d19b8b98f43d3426cbe71fce80fad807362dafc8a0109686d55d2a2274d88f78044f3905dfa0f6422da01e/5ce98d25/fc00ccc9478f4182adc45e31406db0c2",
            ["W2F2T0G1"] = "733a4cfedfd79947/5968df6751b35b5d66c43a314643b1f4ec8e2f840517fc8d6155e0ce864717b4e64e/5968eb760e4c1c71a1cd1f583f14b47605d711877d5816dbe1689b4248665198e74694077d690a6d58eb70537be89a2eb3fe9c76a31b91549660b942ae32181fc528c836e0930aaf7a6073388a34e944486398d5c6af3a9cb86c5d680758c1ddb6295fdad26e795d00000000000000000000793bc8059ea4249a12e1/daf063ba/3ad588b75d21334deabe20c1adbe8a53",
            ["W2F2T1G1"] = "c384206940c24ace/9ac6b5541db81f1ed211c9718bd12ea7c555c840e0d1e9516f5e5ca5ac085549c1b69ce40c06/9ac6374a97b8024c3d062b23ac985eaedf89630b9838291e178042d489e32f1247bf254c009607dc44b3b9df98fd4aeb86f2aa2f1ec8a4ae97f58a991934cec511b5dc155536f9397f784cac3aeacbf49c0b9efa7c69a178b21ee5f13e8b57d69c21b8a55fa0561b97e7afdd5726c3df1a4661186154437c8a8c22f4/07eb92e6/855dc4226de71db575d20ffa3aa1404b",
            ["W2F0T0G2"] = "581895ba04a68df2/0e70716e0bc274dac54b014fb3416155a5939663957ab5425d6eef7b1ea2/0e7002818170521e592e3ebe313b951984a836f0ac707e9a26803142de55ca236819d5dcfa5e431fd0eb25900e0a52b9af8135989eb49c6489739af780f09490257b9034a195d84bcdf194f93b9f66e1c2b7158f00000000000000000000bbebb10cedea1aadfdc500000000000000000000e911364a3e80ce395f8b/c50b15f1/af2746c42e80bd254d9be20c1bbb3b71",
            ["W2F1T0G2"] = "6bf05c7b54b9fb9b/2d0fbc00e8062734a37269c93e3f5dded8284ae7503188cb2b711e3c18eeddfe160f/2d0fdcaeeec10a94f9c9dba90abd6658d60d164508a9081db2fe75f6314fadb9e2f89138ae5cf5135a18f193560e59319086457083bcf271a7639e6c414dd8028e745d289964f3de7887dca9564666af961eb23e32c083868b6d7d5ee5e1ef4b3b44eebb28c47ac90000000000000000000059707604193ec08aef28/10082d14/2c224b45a0f6c9818c0e53c5392d479e",
            ["W3F0T0G1"] = "be38137a6248297f/112569f2bca61143b93aa227b10baacd94c41c8351e79921d2cd2f1bc5ab06e1c109c2af/11253307a1d1202482e91c837b690169c61c3d5a7ec742a07c48e9e79e97a6f9085bed04f5a7d553952cef51eae1ce3af24f82136ba0ba23c1d6f9b62171da96bcb18765d2c7761b1492d38eabbdaaa5c8e4538d00000000000000000000489b12c3a240de51fb7b00000000000000000000a795532661968587ecd2/004d3fca/f54abf0be760ae94dcfcbcb5a26bd24b",
            ["W3F0T1G1"] = "bdd2f430c5b9b1f1/85c2e29cb0d0c761a69acbdb47c13bac222cd60931f55ad0252d2a3e09608cac8d75a2149ccf8849/85c2e6f748b416c1545fdab6f4b17a3aedd680a7247230ef99d17f8dad8797b6a13efe747535763c1a6b4b214c685662a964345fd04adb1b14f83cbb5c91e2e4208848cacdb2908f3dfbff708f901bfdbb20b9d300000000000000000000921c0df2b61df9d3101ad51a0d5065a4371aa35c949b210f87983e8c3769/018afc50/23afe3cdc3d6dade3a85d67cb540d9ef",
            ["W3F1T0G1"] = "c7b837a6162b6a97/974b000db010984d33920b2020ee93ea536ce813807d6e4db73cf1c933cf42de1c703c8c742e5183/974ba5bbc638cf99a5f28e08d59bb55d94f1f456bbc3c38b6d1a6c5892099c04191d525c0d0dd7aec0161d4e28ce2e33e79d26d40d34f0bbb317baf60570c268cc4957684683c3074a69ef6eacbf27368071fee9a77c21543164c513e9681b3f1dc8bfe7c063fea700000000000000000000ea850faae303ed8ebfb4/a2a30bd8/7d4656c32bb508e31bf7aa57b8c7a430",
            ["W3F1T1G1"] = "e731fc009c762190/7863f16d2c2315fe445fe59d732ec1e9103a87fa2060a98486566c77e5168f574f557a300002432c421bfd91/7863a6158f515863c89773df0d7db0d8ce54092c95108bcaf7e053aaacc028603aa21e9cde9b37b5bb83f95adc884134c7cd1aafb10089fb0146557acc8bbd06b78dd6eb893039cd0f2454c4e821512fcdd908c2faf91a823a722972da49243140a7f2fb70cce15fb2d16aac74f3d5efe6678410d7616f853fe40c8d/689270f2/65502299a1c8679656a67b9d6654cd26",
            ["W3F2T0G1"] = "3ed3ea28fb7f9f9d/db40138b80eef59d98bf293f3b3e58e4977bbb069b13d1865dafab6c905412254748d7b3f4bd23312b0ed486/db40c8ae8c3faa9603ac40609de9675fbb94b4e1b7d9cddcca74938699eca0192ee35a2b29f20e7d2020a2abd18bc6d0252bad074aa628cb9f3f2f62b5e5a0028cd6edd536842b9d981de5b72ce6e7d96d032836ffb413d0b56443eece2895484e5e250e6f4928fd000000000000000000001579000fcccdaad374bf/e76f2377/6079ad1d7834e59b60f6fe0293b1b7f1",
            ["W3F2T1G1"] = "53a6ab9aa699729c/e8e2a5aceb0bebb21ab21bdb0fdaf660aab96196a9202f690d966af9488df1524cc98c07e31e7affeaf54e43650319db/e8e2ebc23c47d50b11ce6df19b95b6c0065099232a534547fb551e719151676115b46f0adcc1ec82c7a38736f19a5110677a1907c0ea72a91063bf9c98525b35e9d53ce0508fdae63d0ecbf6c506ec1c8021b9dbb7599c64e8020875aa72afd8cc0e566c172c082cb8af00794fd5590be41dc0991470cd750eecb131/9d59447b/d86c3b01400a0d1b7223863d9788940c",
            ["W3F0T0G2"] = "ff46ac248ffdf6e6/9539fe59a5fcd38e4ee4217bc59ea8d5eec65d379ebec1374ba8428c4d9878735ff1ea05707ed180/9539737e5318f6a355ef93e28b623e9fe9270b21324838b979b38201437ef28a8e1ac8f558e3aa5b6d6beb0876f00616959c3a8a70621ad98b291bedd0d148f81d07c2ccd96681d4634a63e492250318ae2f23ff00000000000000000000160336f506af4c8349c700000000000000000000c12f5c08f475e5fa73c2/7e6a497c/7aa5d57de62c581be1b7263786e6f2dd",
            ["W3F1T0G2"] = "aa090e75f7e32586/1bc074166b9934f7d01b592cc03f91b215b8ba6cc6882378f8ecdaff6f2257c44e28776580154113fea9a298/1bc0920397c2adb40912b79eeeb32fda2d6ee475a7caa4c9fb6f22bd227945deed2eb56393e1e1af3e5c13ce24201cd1265117d6a643842123e75411d1dea765f6d545726b7c5dd09c3188bc256ef6a536947e65a36a34bc2e7f1e84a3b36721ebe20be47d1d349600000000000000000000e37171c99c77eb8b3e19/edb0d25b/6980913cd0143e04fda4a41a610d3dcd",
#endif
        };
    }
}
