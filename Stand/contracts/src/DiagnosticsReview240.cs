using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using KenseiECS;
using Stand.Contracts.Probe;

namespace Stand.Contracts {
    /// <summary>
    /// The findings of the 2.4.0 review of the core, as probes outside the matrix (catalog entries RV1-RV7):
    /// a snapshot and the generations of the slots without an entity; WorldSerializer.Load with listeners that
    /// destroy a restored entity or derive a stored component; a listener or AutoReset that throws in the middle
    /// of an Add or Remove; a listener that undoes the change the listeners after it are still being told about;
    /// the change counter past int.MaxValue; a CommandBuffer written by a listener during its Playback; the
    /// OneFrame cleanup of a Run whose system threw.
    /// And the findings of the review of the 2.5.0 work on listener dispatch and snapshots, in the same areas: a
    /// listener that undoes a change through a call that another listener makes throw and that it catches; a
    /// listener that saves the world during Load with the serializer that is loading it; an entity destroyed
    /// while it is created, with a handle a rollback has brought back, and an announced entity with such a
    /// handle, whose destroy is announced too.
    /// Every API used here exists since 2.1.1, so the probes run on every tree the stand builds. Each probe prints
    /// one line; its C# (Code) prints the same line, for the repro. Whether a violated promise is a defect or a
    /// question is decided by the documents of the tree (the claims in Program.DiagClaims).
    /// </summary>
    public static class DiagnosticsReview240 {
        public static void Run(DiagResult d) {
            Snapshot(d.Review240);
            LoadListeners(d.Review240);
            ListenerThrows(d.Review240);
            ListenerUndoes(d.Review240);
            ChangeVersion(d.Review240);
            Playback(d.Review240);
            Cleanup(d.Review240);
            Rollback(d.Review240);
            CreationsInProgress(d.Review240);
        }

        private static Exception Unwrap(Exception e) => e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e;

        private static void Add(List<ContractProbe> list, string id, string area, string expected, string expectedLine, string code, Func<string> probe) {
            string observed;
            bool threw = false;
            try {
                observed = probe();
            } catch (Exception e) {
                threw = true;
                observed = "ex:" + Unwrap(e).GetType().Name;
            }
            list.Add(new ContractProbe {
                Id = id, Area = area, Expected = expected + " (prints: " + expectedLine + ")", Observed = observed, Code = code,
                Status = !threw && observed == expectedLine ? "ok" : "violated"
            });
        }

        private static string B(bool b) => b ? "True" : "False";

        // =====================================================================
        // RV1: a snapshot keeps the generations of the slots without an entity
        // =====================================================================

        private static void Snapshot(List<ContractProbe> list) {
            Add(list, "snapshot/dead-handle-stays-dead", "snapshot",
                "a handle that was dead when the world was saved stays dead in the restored world, also once a new entity takes its slot",
                "sameSlot=True | deadHandleAlive=False",
                "var w = new World();\nw.CreateEntity(new CA { V = 1 });\nvar gone = w.CreateEntity(new CA { V = 2 });\nw.DestroyEntity(gone);\n"
                + "var s = new WorldSerializer();\nvar ms = new MemoryStream();\ns.Save(w, ms);\nms.Position = 0;\n"
                + "var w2 = new World();\ns.Load(w2, ms);\nvar next = w2.CreateEntity(new CA { V = 3 });\n"
                + "return \"sameSlot=\" + (next.Index == gone.Index) + \" | deadHandleAlive=\" + w2.IsAlive(gone);\n",
                () => {
                    var w = new World();
                    w.CreateEntity(new CA { V = 1 });
                    var gone = w.CreateEntity(new CA { V = 2 });
                    w.DestroyEntity(gone);
                    var s = new WorldSerializer();
                    var ms = new MemoryStream();
                    s.Save(w, ms);
                    ms.Position = 0;
                    var w2 = new World();
                    s.Load(w2, ms);
                    var next = w2.CreateEntity(new CA { V = 3 });
                    return "sameSlot=" + B(next.Index == gone.Index) + " | deadHandleAlive=" + B(w2.IsAlive(gone));
                });
        }

        // =====================================================================
        // RV2: Load and the pool listeners that react to the restored components
        // =====================================================================

        private static void LoadListeners(List<ContractProbe> list) {
            // A listener on each of the two pools, so the probe does not depend on which pool the snapshot lists first.
            Add(list, "load/listener-destroys-entity", "load-listeners",
                "a pool listener that destroys an entity being restored ends its restore: the components not restored yet go neither to the freed slot nor to another entity",
                "load=ok | EntityCount=0 | components=0",
                "var a = new World();\nvar e = a.CreateEntity(new CA { V = 1 });\na.Add(e, new CB { V = 2 });\n"
                + "var s = new WorldSerializer();\nvar ms = new MemoryStream();\ns.Save(a, ms);\nms.Position = 0;\n"
                + "var w = new World();\n"
                + "w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => w.DestroyEntity(w.GetEntity(i)) });\n"
                + "w.Pool<CB>().AddListener(new HookListener<CB> { Added = i => w.DestroyEntity(w.GetEntity(i)) });\n"
                + "string load;\ntry { s.Load(w, ms); load = \"ok\"; } catch (Exception x) { load = \"ex:\" + x.GetType().Name; }\n"
                + "return \"load=\" + load + \" | EntityCount=\" + w.EntityCount + \" | components=\" + (w.Pool<CA>().Count + w.Pool<CB>().Count);\n",
                () => {
                    var a = new World();
                    var e = a.CreateEntity(new CA { V = 1 });
                    a.Add(e, new CB { V = 2 });
                    var s = new WorldSerializer();
                    var ms = new MemoryStream();
                    s.Save(a, ms);
                    ms.Position = 0;
                    var w = new World();
                    w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => w.DestroyEntity(w.GetEntity(i)) });
                    w.Pool<CB>().AddListener(new HookListener<CB> { Added = i => w.DestroyEntity(w.GetEntity(i)) });
                    string load;
                    try {
                        s.Load(w, ms);
                        load = "ok";
                    } catch (Exception x) {
                        load = "ex:" + x.GetType().Name;
                    }
                    return "load=" + load + " | EntityCount=" + w.EntityCount + " | components=" + (w.Pool<CA>().Count + w.Pool<CB>().Count);
                });

            // The same wiring in both worlds: a CA brings a CB and a CB brings a CA (again whichever pool comes first).
            const string wire = "void Wire(World x) {\n"
                + "    x.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { if (!x.Pool<CB>().Has(i)) x.Pool<CB>().Add(i, new CB { V = 1 }); } });\n"
                + "    x.Pool<CB>().AddListener(new HookListener<CB> { Added = i => { if (!x.Pool<CA>().Has(i)) x.Pool<CA>().Add(i, new CA { V = 1 }); } });\n}\n";
            Add(list, "load/listener-derives-component", "load-listeners",
                "a component that a listener has already added to a restored entity when its stored value arrives is overwritten with that value: Load does not fail on a world wired like the saved one",
                "load=ok | CA=5 | CB=42",
                wire + "var a = new World();\nWire(a);\nvar e = a.CreateEntity(new CA { V = 5 });\na.Get<CB>(e).V = 42;\n"
                + "var s = new WorldSerializer();\nvar ms = new MemoryStream();\ns.Save(a, ms);\nms.Position = 0;\n"
                + "var w = new World();\nWire(w);\n"
                + "string load;\ntry { s.Load(w, ms); load = \"ok\"; } catch (Exception x) { load = \"ex:\" + x.GetType().Name; }\n"
                + "return \"load=\" + load + \" | CA=\" + (w.Has<CA>(e) ? w.Get<CA>(e).V : -1) + \" | CB=\" + (w.Has<CB>(e) ? w.Get<CB>(e).V : -1);\n",
                () => {
                    void Wire(World x) {
                        x.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { if (!x.Pool<CB>().Has(i)) x.Pool<CB>().Add(i, new CB { V = 1 }); } });
                        x.Pool<CB>().AddListener(new HookListener<CB> { Added = i => { if (!x.Pool<CA>().Has(i)) x.Pool<CA>().Add(i, new CA { V = 1 }); } });
                    }
                    var a = new World();
                    Wire(a);
                    var e = a.CreateEntity(new CA { V = 5 });
                    a.Get<CB>(e).V = 42;
                    var s = new WorldSerializer();
                    var ms = new MemoryStream();
                    s.Save(a, ms);
                    ms.Position = 0;
                    var w = new World();
                    Wire(w);
                    string load;
                    try {
                        s.Load(w, ms);
                        load = "ok";
                    } catch (Exception x) {
                        load = "ex:" + x.GetType().Name;
                    }
                    return "load=" + load + " | CA=" + (w.Has<CA>(e) ? w.Get<CA>(e).V : -1) + " | CB=" + (w.Has<CB>(e) ? w.Get<CB>(e).V : -1);
                });

            // A listener that only saves: the Load goes on with what it read. One on each pool, saving once, with the
            // serializer that is loading, at the first component of the pool that comes second in the stream (the
            // 65th restored): every entity has a component by then, and the rest of that pool is still to come.
            Add(list, "load/listener-saves-world", "load-listeners",
                "a pool listener that saves the world during Load, with the serializer that is loading it, changes nothing: the restored world is the saved one",
                "load=ok | EntityCount=64 | sum=68032",
                "var a = new World();\nfor (int i = 0; i < 64; i++) { var e = a.CreateEntity(new CA { V = i }); a.Add(e, new CB { V = 1000 + i }); }\n"
                + "var s = new WorldSerializer();\nvar ms = new MemoryStream();\ns.Save(a, ms);\nms.Position = 0;\n"
                + "var w = new World();\nint seen = 0;\n"
                + "w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { if (++seen == 65) s.Save(w, new MemoryStream()); } });\n"
                + "w.Pool<CB>().AddListener(new HookListener<CB> { Added = i => { if (++seen == 65) s.Save(w, new MemoryStream()); } });\n"
                + "string load;\ntry { s.Load(w, ms); load = \"ok\"; } catch (Exception x) { load = \"ex:\" + x.GetType().Name; }\n"
                + "long sum = 0;\nfor (int i = 0; i < 64; i++) { sum += (w.Pool<CA>().Has(i) ? w.Pool<CA>().Get(i).V : -1) + (w.Pool<CB>().Has(i) ? w.Pool<CB>().Get(i).V : -1); }\n"
                + "return \"load=\" + load + \" | EntityCount=\" + w.EntityCount + \" | sum=\" + sum;\n",
                () => {
                    var a = new World();
                    for (int i = 0; i < 64; i++) {
                        var e = a.CreateEntity(new CA { V = i });
                        a.Add(e, new CB { V = 1000 + i });
                    }
                    var s = new WorldSerializer();
                    var ms = new MemoryStream();
                    s.Save(a, ms);
                    ms.Position = 0;
                    var w = new World();
                    int seen = 0;
                    w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { if (++seen == 65) s.Save(w, new MemoryStream()); } });
                    w.Pool<CB>().AddListener(new HookListener<CB> { Added = i => { if (++seen == 65) s.Save(w, new MemoryStream()); } });
                    string load;
                    try {
                        s.Load(w, ms);
                        load = "ok";
                    } catch (Exception x) {
                        load = "ex:" + x.GetType().Name;
                    }
                    long sum = 0;
                    for (int i = 0; i < 64; i++) {
                        sum += (w.Pool<CA>().Has(i) ? w.Pool<CA>().Get(i).V : -1) + (w.Pool<CB>().Has(i) ? w.Pool<CB>().Get(i).V : -1);
                    }
                    return "load=" + load + " | EntityCount=" + w.EntityCount + " | sum=" + sum;
                });
        }

        // =====================================================================
        // RV3: a listener or AutoReset throws in the middle of an Add or Remove
        // =====================================================================

        private static void ListenerThrows(List<ContractProbe> list) {
            const string area = "listener-throws";

            Add(list, "throw/filter-listener-on-remove", area,
                "a filter listener that throws in OnEntityRemoved leaves the world consistent: the component is removed and no filter of its type keeps the entity",
                "call=threw | hasCA=False | first=False | second=False",
                "var w = new World();\nvar first = w.Filter().Inc<CA>().End();\nvar second = w.Filter().Inc<CA>().Exc<CC>().End();\n"
                + "var e = w.CreateEntity(new CA { V = 1 });\nw.Add(e, new CB { V = 2 });\n"
                + "first.AddListener(new HookFilterListener { Removed = i => throw new InvalidOperationException(\"listener\") });\n"
                + "string call;\ntry { w.Remove<CA>(e); call = \"returned\"; } catch (InvalidOperationException) { call = \"threw\"; }\n"
                + "return \"call=\" + call + \" | hasCA=\" + w.Has<CA>(e) + \" | first=\" + first.Contains(e.Index) + \" | second=\" + second.Contains(e.Index);\n",
                () => {
                    var w = new World();
                    var first = w.Filter().Inc<CA>().End();
                    var second = w.Filter().Inc<CA>().Exc<CC>().End();
                    var e = w.CreateEntity(new CA { V = 1 });
                    w.Add(e, new CB { V = 2 });
                    first.AddListener(new HookFilterListener { Removed = i => throw new InvalidOperationException("listener") });
                    string call;
                    try {
                        w.Remove<CA>(e);
                        call = "returned";
                    } catch (InvalidOperationException) {
                        call = "threw";
                    }
                    return "call=" + call + " | hasCA=" + B(w.Has<CA>(e)) + " | first=" + B(first.Contains(e.Index)) + " | second=" + B(second.Contains(e.Index));
                });

            Add(list, "throw/filter-listener-on-add", area,
                "a filter listener that throws in OnEntityAdded leaves the world consistent: the component is added and a filter that excludes it does not keep the entity",
                "call=threw | hasCA=True | inc=True | exc=False",
                "var w = new World();\nvar inc = w.Filter().Inc<CA>().End();\nvar exc = w.Filter().Inc<CB>().Exc<CA>().End();\n"
                + "var e = w.CreateEntity(new CB { V = 2 });\n"
                + "inc.AddListener(new HookFilterListener { Added = i => throw new InvalidOperationException(\"listener\") });\n"
                + "string call;\ntry { w.Add(e, new CA { V = 1 }); call = \"returned\"; } catch (InvalidOperationException) { call = \"threw\"; }\n"
                + "return \"call=\" + call + \" | hasCA=\" + w.Has<CA>(e) + \" | inc=\" + inc.Contains(e.Index) + \" | exc=\" + exc.Contains(e.Index);\n",
                () => {
                    var w = new World();
                    var inc = w.Filter().Inc<CA>().End();
                    var exc = w.Filter().Inc<CB>().Exc<CA>().End();
                    var e = w.CreateEntity(new CB { V = 2 });
                    inc.AddListener(new HookFilterListener { Added = i => throw new InvalidOperationException("listener") });
                    string call;
                    try {
                        w.Add(e, new CA { V = 1 });
                        call = "returned";
                    } catch (InvalidOperationException) {
                        call = "threw";
                    }
                    return "call=" + call + " | hasCA=" + B(w.Has<CA>(e)) + " | inc=" + B(inc.Contains(e.Index)) + " | exc=" + B(exc.Contains(e.Index));
                });

            Add(list, "throw/world-listener-last-component", area,
                "a world listener that throws in OnComponentRemoved of an entity's last component leaves the world consistent: the entity is destroyed, none is left alive without components",
                "call=threw | alive=False | EntityCount=0",
                "var w = new World();\nvar e = w.CreateEntity(new CA { V = 1 });\n"
                + "var l = new HookWorldListener { Removed = (i, t) => throw new InvalidOperationException(\"listener\") };\nw.AddEventListener(l);\n"
                + "string call;\ntry { w.Remove<CA>(e); call = \"returned\"; } catch (InvalidOperationException) { call = \"threw\"; }\n"
                + "w.RemoveEventListener(l);\nreturn \"call=\" + call + \" | alive=\" + w.IsAlive(e) + \" | EntityCount=\" + w.EntityCount;\n",
                () => {
                    var w = new World();
                    var e = w.CreateEntity(new CA { V = 1 });
                    var l = new HookWorldListener { Removed = (i, t) => throw new InvalidOperationException("listener") };
                    w.AddEventListener(l);
                    string call;
                    try {
                        w.Remove<CA>(e);
                        call = "returned";
                    } catch (InvalidOperationException) {
                        call = "threw";
                    }
                    w.RemoveEventListener(l);
                    return "call=" + call + " | alive=" + B(w.IsAlive(e)) + " | EntityCount=" + w.EntityCount;
                });

            Add(list, "throw/autoreset-group-member", area,
                "an AutoReset that throws in Remove leaves the component in place, and the entity, which still has every owned component, a member of its owning group",
                "call=threw | has=True | members=1",
                "var w = new World();\nvar g = w.Group<CThrowReset, CB>();\n"
                + "var e = w.CreateEntity(new CThrowReset { Throw = true });\nw.Add(e, new CB { V = 2 });\n"
                + "string call;\ntry { w.Remove<CThrowReset>(e); call = \"returned\"; } catch (InvalidOperationException) { call = \"threw\"; }\n"
                + "return \"call=\" + call + \" | has=\" + w.Has<CThrowReset>(e) + \" | members=\" + g.Count;\n",
                () => {
                    var w = new World();
                    var g = w.Group<CThrowReset, CB>();
                    var e = w.CreateEntity(new CThrowReset { Throw = true });
                    w.Add(e, new CB { V = 2 });
                    string call;
                    try {
                        w.Remove<CThrowReset>(e);
                        call = "returned";
                    } catch (InvalidOperationException) {
                        call = "threw";
                    }
                    return "call=" + call + " | has=" + B(w.Has<CThrowReset>(e)) + " | members=" + g.Count;
                });
        }

        // =====================================================================
        // RV4: a listener undoes the change the listeners after it are still being told about
        // =====================================================================

        private static void ListenerUndoes(List<ContractProbe> list) {
            const string area = "listener-undoes";

            Add(list, "undo/filter-listener-removes-on-enter", area,
                "a filter listener that removes the component in OnEntityAdded ends the Add for the listeners after it: they hear of neither the entry nor the removal, so every listener hears enter and leave alternately and last what the filter holds",
                "second= | inFilter=False",
                "var w = new World();\nvar f = w.Filter().Inc<CA>().End();\nvar second = new HookFilterListener();\n"
                + "f.AddListener(new HookFilterListener { Added = i => w.Pool<CA>().Remove(i) });\nf.AddListener(second);\n"
                + "var e = w.CreateEntity(new CB { V = 2 });\nw.Add(e, new CA { V = 1 });\n"
                + "return \"second=\" + string.Join(\",\", second.Log) + \" | inFilter=\" + f.Contains(e.Index);\n",
                () => {
                    var w = new World();
                    var f = w.Filter().Inc<CA>().End();
                    var second = new HookFilterListener();
                    f.AddListener(new HookFilterListener { Added = i => w.Pool<CA>().Remove(i) });
                    f.AddListener(second);
                    var e = w.CreateEntity(new CB { V = 2 });
                    w.Add(e, new CA { V = 1 });
                    return "second=" + string.Join(",", second.Log) + " | inFilter=" + B(f.Contains(e.Index));
                });

            Add(list, "undo/world-listener-removes-on-added", area,
                "a world listener that removes the component in OnComponentAdded ends the Add for the listeners after it: they hear of neither the Add nor the removal, so every listener hears added and removed alternately and last what the world holds",
                "second= | hasCA=False",
                "var w = new World();\nvar e = w.CreateEntity(new CB { V = 2 });\nint ca = ComponentType<CA>.Index;\nvar second = new HookWorldListener();\n"
                + "w.AddEventListener(new HookWorldListener { Added = (i, t) => { if (t == ca) w.Pool<CA>().Remove(i); } });\nw.AddEventListener(second);\n"
                + "w.Add(e, new CA { V = 1 });\n"
                + "return \"second=\" + string.Join(\",\", second.Log) + \" | hasCA=\" + w.Has<CA>(e);\n",
                () => {
                    var w = new World();
                    var e = w.CreateEntity(new CB { V = 2 });
                    int ca = ComponentType<CA>.Index;
                    var second = new HookWorldListener();
                    w.AddEventListener(new HookWorldListener { Added = (i, t) => { if (t == ca) w.Pool<CA>().Remove(i); } });
                    w.AddEventListener(second);
                    w.Add(e, new CA { V = 1 });
                    return "second=" + string.Join(",", second.Log) + " | hasCA=" + B(w.Has<CA>(e));
                });

            Add(list, "undo/filter-listener-adds-back-on-leave", area,
                "a filter listener that adds the component back in OnEntityRemoved ends the Remove for the listeners after it: they hear of neither the leave nor the entity entering again, so every listener hears enter and leave alternately and last what the filter holds",
                "second= | inFilter=True",
                "var w = new World();\nvar f = w.Filter().Inc<CA>().End();\nvar e = w.CreateEntity(new CB { V = 2 });\nw.Add(e, new CA { V = 1 });\n"
                + "var second = new HookFilterListener();\n"
                + "f.AddListener(new HookFilterListener { Removed = i => w.Pool<CA>().Add(i, new CA { V = 3 }) });\nf.AddListener(second);\n"
                + "w.Remove<CA>(e);\n"
                + "return \"second=\" + string.Join(\",\", second.Log) + \" | inFilter=\" + f.Contains(e.Index);\n",
                () => {
                    var w = new World();
                    var f = w.Filter().Inc<CA>().End();
                    var e = w.CreateEntity(new CB { V = 2 });
                    w.Add(e, new CA { V = 1 });
                    var second = new HookFilterListener();
                    f.AddListener(new HookFilterListener { Removed = i => w.Pool<CA>().Add(i, new CA { V = 3 }) });
                    f.AddListener(second);
                    w.Remove<CA>(e);
                    return "second=" + string.Join(",", second.Log) + " | inFilter=" + B(f.Contains(e.Index));
                });

            // The undoing call does not return: another callback of the filter listener throws inside it, and the
            // listener that made the call catches the exception. The change is undone all the same.
            Add(list, "undo/filter-listener-removes-interrupted", area,
                "a filter listener removes the component in OnEntityAdded through a Remove that a throwing OnEntityRemoved interrupts, and catches the exception: the component is gone, so world listeners hear nothing of the Add",
                "caught=InvalidOperationException | hasCA=False | world=",
                "var w = new World();\nvar e = w.CreateEntity(new CB { V = 2 });\nstring caught = \"none\";\n"
                + "w.Filter().Inc<CA>().End().AddListener(new HookFilterListener {\n"
                + "    Added = i => { try { w.Pool<CA>().Remove(i); } catch (Exception x) { caught = x.GetType().Name; } },\n"
                + "    Removed = i => throw new InvalidOperationException(\"listener\") });\n"
                + "var world = new HookWorldListener();\nw.AddEventListener(world);\nw.Add(e, new CA { V = 1 });\n"
                + "return \"caught=\" + caught + \" | hasCA=\" + w.Has<CA>(e) + \" | world=\" + string.Join(\",\", world.Log);\n",
                () => {
                    var w = new World();
                    var e = w.CreateEntity(new CB { V = 2 });
                    string caught = "none";
                    w.Filter().Inc<CA>().End().AddListener(new HookFilterListener {
                        Added = i => { try { w.Pool<CA>().Remove(i); } catch (Exception x) { caught = x.GetType().Name; } },
                        Removed = i => throw new InvalidOperationException("listener") });
                    var world = new HookWorldListener();
                    w.AddEventListener(world);
                    w.Add(e, new CA { V = 1 });
                    return "caught=" + caught + " | hasCA=" + B(w.Has<CA>(e)) + " | world=" + string.Join(",", world.Log);
                });

            Add(list, "undo/filter-listener-adds-back-interrupted", area,
                "a filter listener adds the component back in OnEntityRemoved through an Add that a throwing OnEntityAdded interrupts, and catches the exception: the entity has the component, so world listeners hear nothing of the removal",
                "caught=InvalidOperationException | hasCA=True | world=",
                "var w = new World();\nvar e = w.CreateEntity(new CB { V = 2 });\nw.Add(e, new CA { V = 1 });\nbool armed = false;\nstring caught = \"none\";\n"
                + "w.Filter().Inc<CA>().End().AddListener(new HookFilterListener {\n"
                + "    Removed = i => { try { w.Pool<CA>().Add(i, new CA { V = 3 }); } catch (Exception x) { caught = x.GetType().Name; } },\n"
                + "    Added = i => { if (armed) throw new InvalidOperationException(\"listener\"); } });\n"
                + "var world = new HookWorldListener();\nw.AddEventListener(world);\narmed = true;\nw.Remove<CA>(e);\n"
                + "return \"caught=\" + caught + \" | hasCA=\" + w.Has<CA>(e) + \" | world=\" + string.Join(\",\", world.Log);\n",
                () => {
                    var w = new World();
                    var e = w.CreateEntity(new CB { V = 2 });
                    w.Add(e, new CA { V = 1 });
                    bool armed = false;
                    string caught = "none";
                    w.Filter().Inc<CA>().End().AddListener(new HookFilterListener {
                        Removed = i => { try { w.Pool<CA>().Add(i, new CA { V = 3 }); } catch (Exception x) { caught = x.GetType().Name; } },
                        Added = i => { if (armed) throw new InvalidOperationException("listener"); } });
                    var world = new HookWorldListener();
                    w.AddEventListener(world);
                    armed = true;
                    w.Remove<CA>(e);
                    return "caught=" + caught + " | hasCA=" + B(w.Has<CA>(e)) + " | world=" + string.Join(",", world.Log);
                });
        }

        // =====================================================================
        // RV5: the change counter past int.MaxValue
        // =====================================================================

        private static void ChangeVersion(List<ContractProbe> list) {
            var counter = typeof(World).GetField("_changeVersion", BindingFlags.NonPublic | BindingFlags.Instance);
            if (counter == null || counter.FieldType != typeof(int)) {
                list.Add(new ContractProbe { Id = "change-version/wrap", Area = "change-version", Status = "not-available",
                    Note = "World has no int field _changeVersion in this version: the probe cannot bring the counter to int.MaxValue" });
                return;
            }
            // The counter is put two writes before int.MaxValue; the component is written once before the bookmark, so
            // no stored version is older than the counter allows.
            Add(list, "change-version/wrap", "change-version",
                "ChangedSince sees a write made after the bookmark when the world's change counter passes int.MaxValue in between, and nothing after a bookmark taken later",
                "changedSinceBookmark=True | changedSinceNewBookmark=False",
                "var w = new World();\nvar p = w.Pool<CA>();\np.TrackChanges();\nvar e = w.CreateEntity(new CA { V = 1 });\n"
                + "typeof(World).GetField(\"_changeVersion\", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(w, int.MaxValue - 1);\n"
                + "p.MarkChanged(e.Index);\nint bookmark = w.ChangeVersion;\np.MarkChanged(e.Index);\n"
                + "return \"changedSinceBookmark=\" + p.ChangedSince(e.Index, bookmark) + \" | changedSinceNewBookmark=\" + p.ChangedSince(e.Index, w.ChangeVersion);\n",
                () => {
                    var w = new World();
                    var p = w.Pool<CA>();
                    p.TrackChanges();
                    var e = w.CreateEntity(new CA { V = 1 });
                    counter.SetValue(w, int.MaxValue - 1);
                    p.MarkChanged(e.Index);
                    int bookmark = w.ChangeVersion;
                    p.MarkChanged(e.Index);
                    return "changedSinceBookmark=" + B(p.ChangedSince(e.Index, bookmark)) + " | changedSinceNewBookmark=" + B(p.ChangedSince(e.Index, w.ChangeVersion));
                });
        }

        // =====================================================================
        // RV6: commands a listener records into a CommandBuffer during its Playback
        // =====================================================================

        private static void Playback(List<ContractProbe> list) {
            Add(list, "playback/recorded-during-playback", "command-buffer",
                "commands that a listener records into a CommandBuffer while it is played back are applied by the same Playback, however many entities they create",
                "playback=ok | created=20",
                "var w = new World();\nvar cb = new CommandBuffer();\n"
                + "w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { for (int k = 0; k < 20; k++) cb.CreateEntity(new CB { V = k }); } });\n"
                + "cb.CreateEntity(new CA { V = 1 });\n"
                + "string playback;\ntry { cb.Playback(w); playback = \"ok\"; } catch (Exception x) { playback = \"ex:\" + x.GetType().Name; }\n"
                + "return \"playback=\" + playback + \" | created=\" + w.Pool<CB>().Count;\n",
                () => {
                    var w = new World();
                    var cb = new CommandBuffer();
                    w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { for (int k = 0; k < 20; k++) cb.CreateEntity(new CB { V = k }); } });
                    cb.CreateEntity(new CA { V = 1 });
                    string playback;
                    try {
                        cb.Playback(w);
                        playback = "ok";
                    } catch (Exception x) {
                        playback = "ex:" + x.GetType().Name;
                    }
                    return "playback=" + playback + " | created=" + w.Pool<CB>().Count;
                });
        }

        // =====================================================================
        // RV7: the OneFrame cleanup of a Run whose system threw
        // =====================================================================

        private static void Cleanup(List<ContractProbe> list) {
            Add(list, "run/cleanup-after-system-throws", "runner-cleanup",
                "the OneFrame cleanup runs even if a system throws: every OneFrame type is cleaned, also when the cleanup of an earlier type throws too, and Run reports the system's exception",
                "run=system | leftOfSecondType=0",
                "var w = new World();\nw.Pool<CA>().AddListener(new HookComponentListener { Removed = i => throw new InvalidOperationException(\"cleanup\") });\n"
                + "var r = new SystemsRunner(w);\nr.Add(new HookSystem { OnRun = x => throw new InvalidOperationException(\"system\") });\n"
                + "r.OneFrame<CA>();\nr.OneFrame<CB>();\nr.Init();\n"
                + "w.CreateEntity(new CA { V = 1 });\nw.CreateEntity(new CB { V = 2 });\n"
                + "string run;\ntry { r.Run(); run = \"returned\"; } catch (InvalidOperationException x) { run = x.Message; }\n"
                + "return \"run=\" + run + \" | leftOfSecondType=\" + w.Pool<CB>().Count;\n",
                () => {
                    var w = new World();
                    w.Pool<CA>().AddListener(new HookComponentListener { Removed = i => throw new InvalidOperationException("cleanup") });
                    var r = new SystemsRunner(w);
                    r.Add(new HookSystem { OnRun = x => throw new InvalidOperationException("system") });
                    r.OneFrame<CA>();
                    r.OneFrame<CB>();
                    r.Init();
                    w.CreateEntity(new CA { V = 1 });
                    w.CreateEntity(new CB { V = 2 });
                    string run;
                    try {
                        r.Run();
                        run = "returned";
                    } catch (InvalidOperationException x) {
                        run = x.Message;
                    }
                    return "run=" + run + " | leftOfSecondType=" + w.Pool<CB>().Count;
                });
        }

        // =====================================================================
        // An entity destroyed while it is created, whose handle a rollback has brought back
        // =====================================================================

        private static void Rollback(List<ContractProbe> list) {
            // The world remembers the entity a CreateEntity is making without world listeners. Here a listener
            // inside that CreateEntity (in a creation nested in it) calls NextTick, which drops what the world
            // remembers (outside a runner), rolls the world back, subscribes a world listener and creates an
            // entity that the snapshot gives the same handle; the world listener destroys it while it is
            // created. The NextTick keeps the load from emptying the entry the nested creation puts back.
            Add(list, "rollback/destroyed-while-created", "rollback",
                "an entity that a world listener destroys in the OnComponentAdded of its first component gets no OnEntityCreated, also when a rollback (NextTick, Clear, Load) made by a listener inside a CreateEntity gave it the handle of that CreateEntity's entity",
                "sameHandle=True | alive=False | created=False",
                "var w = new World();\nvar s = new WorldSerializer();\nvar first = w.CreateEntity(new CA { V = 1 });\n"
                + "var ms = new MemoryStream();\ns.Save(w, ms);\nw.DestroyEntity(first);\n"
                + "var world = new HookWorldListener();\nbool armed = false;\n"
                + "world.Added = (i, t) => { if (armed) { armed = false; w.DestroyEntity(w.GetEntity(i)); } };\n"
                + "Entity again = default;\n"
                + "w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {\n"
                + "    int v = w.Pool<CA>().Get(i).V;\n"
                + "    if (v == 2) {\n        w.CreateEntity(new CA { V = 3 });\n        w.AddEventListener(world);\n"
                + "        w.DestroyEntity(w.GetEntity(first.Index));\n        armed = true;\n        again = w.CreateEntity(new CA { V = 4 });\n"
                + "    } else if (v == 3) {\n        w.NextTick();\n        w.Clear();\n        ms.Position = 0;\n        s.Load(w, ms);\n    }\n} });\n"
                + "var outer = w.CreateEntity(new CA { V = 2 });\n"
                + "return \"sameHandle=\" + (again == outer) + \" | alive=\" + w.IsAlive(again) + \" | created=\" + world.Log.Contains(\"created\");\n",
                () => {
                    var w = new World();
                    var s = new WorldSerializer();
                    var first = w.CreateEntity(new CA { V = 1 });
                    var ms = new MemoryStream();
                    s.Save(w, ms);
                    w.DestroyEntity(first);
                    var world = new HookWorldListener();
                    bool armed = false;
                    world.Added = (i, t) => {
                        if (armed) {
                            armed = false;
                            w.DestroyEntity(w.GetEntity(i));
                        }
                    };
                    Entity again = default;
                    w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {
                        int v = w.Pool<CA>().Get(i).V;
                        if (v == 2) {
                            w.CreateEntity(new CA { V = 3 });
                            w.AddEventListener(world);
                            w.DestroyEntity(w.GetEntity(first.Index));
                            armed = true;
                            again = w.CreateEntity(new CA { V = 4 });
                        } else if (v == 3) {
                            w.NextTick();
                            w.Clear();
                            ms.Position = 0;
                            s.Load(w, ms);
                        }
                    } });
                    var outer = w.CreateEntity(new CA { V = 2 });
                    return "sameHandle=" + B(again == outer) + " | alive=" + B(w.IsAlive(again)) + " | created=" + B(world.Log.Contains("created"));
                });

            // The record of an entity a CreateEntity was making and never announced must not outlive a rollback:
            // the restored generations give the next entity in that slot the same handle, and it is announced,
            // so its destroy is too. First the record a CreateEntity left that a typed listener made throw (no
            // world listener then); then, inside a CreateEntity, a listener of a creation nested in it rolls the
            // world back, and the entity that gets the outer creation's handle is destroyed before that
            // creation ends.
            Add(list, "rollback/announced-entity-destroyed", "rollback",
                "an entity that world listeners were told of (OnEntityCreated) gets its OnEntityDestroyed, also when a rollback (Clear, Load) gave it the handle of an entity whose CreateEntity threw before it was announced, or of the entity of a CreateEntity still running",
                "sameHandle=True | destroyedAfterRollback=True | destroyedInsideCreation=True",
                "var w = new World();\nvar s = new WorldSerializer();\nvar first = w.CreateEntity(new CA { V = 1 });\n"
                + "var ms = new MemoryStream();\ns.Save(w, ms);\nw.DestroyEntity(first);\n"
                + "var thrower = new HookListener<CA> { Added = i => throw new InvalidOperationException(\"thrown by OnAdded\") };\n"
                + "w.Pool<CA>().AddListener(thrower);\n"
                + "try { w.CreateEntity(new CA { V = 2 }); } catch (InvalidOperationException) { }\n"
                + "w.Pool<CA>().RemoveListener(thrower);\nvar failed = w.GetEntity(first.Index);\n"
                + "w.Clear();\nms.Position = 0;\ns.Load(w, ms);\nw.DestroyEntity(w.GetEntity(first.Index));\n"
                + "var world = new HookWorldListener();\nw.AddEventListener(world);\n"
                + "var again = w.CreateEntity(new CA { V = 3 });\nw.DestroyEntity(again);\n"
                + "bool destroyedAfterRollback = world.Log.Contains(\"destroyed\");\n"
                + "var w2 = new World();\nvar s2 = new WorldSerializer();\nvar first2 = w2.CreateEntity(new CA { V = 1 });\n"
                + "var ms2 = new MemoryStream();\ns2.Save(w2, ms2);\nw2.DestroyEntity(first2);\n"
                + "var world2 = new HookWorldListener();\nEntity again2 = default;\n"
                + "w2.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {\n"
                + "    int v = w2.Pool<CA>().Get(i).V;\n"
                + "    if (v == 2) {\n        w2.CreateEntity(new CA { V = 3 });\n        w2.AddEventListener(world2);\n"
                + "        w2.DestroyEntity(w2.GetEntity(first2.Index));\n        again2 = w2.CreateEntity(new CA { V = 4 });\n        w2.DestroyEntity(again2);\n"
                + "    } else if (v == 3) {\n        w2.Clear();\n        ms2.Position = 0;\n        s2.Load(w2, ms2);\n    }\n} });\n"
                + "var outer = w2.CreateEntity(new CA { V = 2 });\n"
                + "int created = world2.Log.IndexOf(\"created\");\n"
                + "bool destroyedInsideCreation = created >= 0 && world2.Log.LastIndexOf(\"destroyed\") > created;\n"
                + "return \"sameHandle=\" + (again == failed && again2 == outer) + \" | destroyedAfterRollback=\" + destroyedAfterRollback + \" | destroyedInsideCreation=\" + destroyedInsideCreation;\n",
                () => {
                    var w = new World();
                    var s = new WorldSerializer();
                    var first = w.CreateEntity(new CA { V = 1 });
                    var ms = new MemoryStream();
                    s.Save(w, ms);
                    w.DestroyEntity(first);
                    var thrower = new HookListener<CA> { Added = i => throw new InvalidOperationException("thrown by OnAdded") };
                    w.Pool<CA>().AddListener(thrower);
                    try {
                        w.CreateEntity(new CA { V = 2 });
                    } catch (InvalidOperationException) {
                    }
                    w.Pool<CA>().RemoveListener(thrower);
                    var failed = w.GetEntity(first.Index);
                    w.Clear();
                    ms.Position = 0;
                    s.Load(w, ms);
                    w.DestroyEntity(w.GetEntity(first.Index));
                    var world = new HookWorldListener();
                    w.AddEventListener(world);
                    var again = w.CreateEntity(new CA { V = 3 });
                    w.DestroyEntity(again);
                    bool destroyedAfterRollback = world.Log.Contains("destroyed");

                    var w2 = new World();
                    var s2 = new WorldSerializer();
                    var first2 = w2.CreateEntity(new CA { V = 1 });
                    var ms2 = new MemoryStream();
                    s2.Save(w2, ms2);
                    w2.DestroyEntity(first2);
                    var world2 = new HookWorldListener();
                    Entity again2 = default;
                    w2.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {
                        int v = w2.Pool<CA>().Get(i).V;
                        if (v == 2) {
                            w2.CreateEntity(new CA { V = 3 });
                            w2.AddEventListener(world2);
                            w2.DestroyEntity(w2.GetEntity(first2.Index));
                            again2 = w2.CreateEntity(new CA { V = 4 });
                            w2.DestroyEntity(again2);
                        } else if (v == 3) {
                            w2.Clear();
                            ms2.Position = 0;
                            s2.Load(w2, ms2);
                        }
                    } });
                    var outer = w2.CreateEntity(new CA { V = 2 });
                    int created = world2.Log.IndexOf("created");
                    bool destroyedInsideCreation = created >= 0 && world2.Log.LastIndexOf("destroyed") > created;
                    return "sameHandle=" + B(again == failed && again2 == outer) + " | destroyedAfterRollback=" + B(destroyedAfterRollback)
                        + " | destroyedInsideCreation=" + B(destroyedInsideCreation);
                });
        }

        // =====================================================================
        // 2.5.1: the entities still being created, and what a rollback ends
        // =====================================================================

        private static void CreationsInProgress(List<ContractProbe> list) {
            // The rollback probe of 2.5.0 with a NextTick (outside a runner) before the rollback, called by a
            // listener of the creation nested in the outer one: 2.5.0 forgot the records of both creations there,
            // and the outer one's came back when the inner one returned, so the announced entity the snapshot
            // gave its handle had its destroy told to no one.
            Add(list, "rollback/next-tick-inside-creations", "rollback",
                "an entity that world listeners were told of (OnEntityCreated) gets its OnEntityDestroyed, also when a NextTick outside a runner, called by a listener inside nested creations, came before the rollback (Clear, Load) that gave it the handle of the outer creation's entity",
                "sameHandle=True | created=True | destroyedAfterCreated=True",
                "var w = new World();\nvar s = new WorldSerializer();\nvar first = w.CreateEntity(new CA { V = 1 });\n"
                + "var ms = new MemoryStream();\ns.Save(w, ms);\nw.DestroyEntity(first);\n"
                + "var world = new HookWorldListener();\nEntity again = default;\n"
                + "w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {\n"
                + "    int v = w.Pool<CA>().Get(i).V;\n"
                + "    if (v == 2) {\n        w.CreateEntity(new CA { V = 3 });\n        w.AddEventListener(world);\n"
                + "        w.DestroyEntity(w.GetEntity(first.Index));\n        again = w.CreateEntity(new CA { V = 4 });\n        w.DestroyEntity(again);\n"
                + "    } else if (v == 3) {\n        w.NextTick();\n        w.Clear();\n        ms.Position = 0;\n        s.Load(w, ms);\n    }\n} });\n"
                + "var outer = w.CreateEntity(new CA { V = 2 });\n"
                + "int created = world.Log.IndexOf(\"created\");\n"
                + "return \"sameHandle=\" + (again == outer) + \" | created=\" + (created >= 0) + \" | destroyedAfterCreated=\" + (created >= 0 && world.Log.LastIndexOf(\"destroyed\") > created);\n",
                () => {
                    var w = new World();
                    var s = new WorldSerializer();
                    var first = w.CreateEntity(new CA { V = 1 });
                    var ms = new MemoryStream();
                    s.Save(w, ms);
                    w.DestroyEntity(first);
                    var world = new HookWorldListener();
                    Entity again = default;
                    w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {
                        int v = w.Pool<CA>().Get(i).V;
                        if (v == 2) {
                            w.CreateEntity(new CA { V = 3 });
                            w.AddEventListener(world);
                            w.DestroyEntity(w.GetEntity(first.Index));
                            again = w.CreateEntity(new CA { V = 4 });
                            w.DestroyEntity(again);
                        } else if (v == 3) {
                            w.NextTick();
                            w.Clear();
                            ms.Position = 0;
                            s.Load(w, ms);
                        }
                    } });
                    var outer = w.CreateEntity(new CA { V = 2 });
                    int created = world.Log.IndexOf("created");
                    return "sameHandle=" + B(again == outer) + " | created=" + B(created >= 0)
                        + " | destroyedAfterCreated=" + B(created >= 0 && world.Log.LastIndexOf("destroyed") > created);
                });

            // A NextTick outside a runner, or a SystemsRunner.Run, called by a listener of the component of an
            // entity being created (no world listener when the creation began): the creation is still in
            // progress. A world listener subscribed afterwards is not told the destroy of that entity.
            Add(list, "creation/next-tick-keeps-unannounced", "creation",
                "an entity that a listener of its component destroys while CreateEntity builds it gets no OnEntityDestroyed, also from a world listener subscribed after a NextTick outside a runner or a SystemsRunner.Run that a listener called inside the creation",
                "destroyedAfterNextTick=False | destroyedAfterRun=False",
                "var w = new World();\nvar l = new HookWorldListener();\n"
                + "w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { w.NextTick(); w.AddEventListener(l); w.DestroyEntity(w.GetEntity(i)); } });\n"
                + "w.CreateEntity(new CA { V = 1 });\n"
                + "var w2 = new World();\nvar r = new SystemsRunner(w2);\nr.Add(new HookSystem());\nr.Init();\nvar l2 = new HookWorldListener();\n"
                + "w2.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { r.Run(); w2.AddEventListener(l2); w2.DestroyEntity(w2.GetEntity(i)); } });\n"
                + "w2.CreateEntity(new CA { V = 1 });\n"
                + "return \"destroyedAfterNextTick=\" + l.Log.Contains(\"destroyed\") + \" | destroyedAfterRun=\" + l2.Log.Contains(\"destroyed\");\n",
                () => {
                    var w = new World();
                    var l = new HookWorldListener();
                    w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {
                        w.NextTick();
                        w.AddEventListener(l);
                        w.DestroyEntity(w.GetEntity(i));
                    } });
                    w.CreateEntity(new CA { V = 1 });
                    var w2 = new World();
                    var r = new SystemsRunner(w2);
                    r.Add(new HookSystem());
                    r.Init();
                    var l2 = new HookWorldListener();
                    w2.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {
                        r.Run();
                        w2.AddEventListener(l2);
                        w2.DestroyEntity(w2.GetEntity(i));
                    } });
                    w2.CreateEntity(new CA { V = 1 });
                    return "destroyedAfterNextTick=" + B(l.Log.Contains("destroyed")) + " | destroyedAfterRun=" + B(l2.Log.Contains("destroyed"));
                });

            // A CreateEntity that a typed listener makes throw while a world listener is subscribed: the entity
            // stays, never announced. Its destroy is not told before the next NextTick, and is told after it.
            Add(list, "creation/cut-with-world-listeners", "creation",
                "an entity whose CreateEntity throws before it is announced gets neither OnEntityCreated nor OnEntityDestroyed until the next NextTick, also when world listeners were subscribed when the creation began",
                "alive=True | toldBeforeNextTick=False | destroyedAfterNextTick=True",
                "var w = new World();\nvar l = new HookWorldListener();\nw.AddEventListener(l);\nint slot = -1;\nbool armed = true;\n"
                + "w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { slot = i; if (armed) { armed = false; throw new InvalidOperationException(\"thrown by OnAdded\"); } } });\n"
                + "try { w.CreateEntity(new CA { V = 1 }); } catch (InvalidOperationException) { }\n"
                + "bool alive = w.IsAlive(w.GetEntity(slot));\nw.DestroyEntity(w.GetEntity(slot));\n"
                + "bool toldBefore = l.Log.Contains(\"created\") || l.Log.Contains(\"destroyed\");\n"
                + "armed = true;\ntry { w.CreateEntity(new CA { V = 2 }); } catch (InvalidOperationException) { }\n"
                + "w.NextTick();\nl.Log.Clear();\nw.DestroyEntity(w.GetEntity(slot));\n"
                + "return \"alive=\" + alive + \" | toldBeforeNextTick=\" + toldBefore + \" | destroyedAfterNextTick=\" + l.Log.Contains(\"destroyed\");\n",
                () => {
                    var w = new World();
                    var l = new HookWorldListener();
                    w.AddEventListener(l);
                    int slot = -1;
                    bool armed = true;
                    w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {
                        slot = i;
                        if (armed) {
                            armed = false;
                            throw new InvalidOperationException("thrown by OnAdded");
                        }
                    } });
                    try {
                        w.CreateEntity(new CA { V = 1 });
                    } catch (InvalidOperationException) {
                    }
                    bool alive = w.IsAlive(w.GetEntity(slot));
                    w.DestroyEntity(w.GetEntity(slot));
                    bool toldBefore = l.Log.Contains("created") || l.Log.Contains("destroyed");
                    armed = true;
                    try {
                        w.CreateEntity(new CA { V = 2 });
                    } catch (InvalidOperationException) {
                    }
                    w.NextTick();
                    l.Log.Clear();
                    w.DestroyEntity(w.GetEntity(slot));
                    return "alive=" + B(alive) + " | toldBeforeNextTick=" + B(toldBefore) + " | destroyedAfterNextTick=" + B(l.Log.Contains("destroyed"));
                });

            // A listener rolls the world back (Save, Clear, Load) in the middle of an operation, and the snapshot
            // gives the handles back: a CreateEntity made without world listeners (a world listener is
            // subscribed after the rollback), a CopyEntity of an entity with two components (rolled back when the
            // first one is copied), and an Add whose OnComponentAdded the first of two world listeners rolls
            // back, and a CopyEntity whose AutoCopy rolls back. Nothing more of them reaches the restored entities.
            Add(list, "rollback/ends-work-in-progress", "rollback",
                "a Clear or a Load that a listener (or an AutoCopy) calls ends what is still running about the entities it removes: a CreateEntity or CopyEntity in progress announces nothing and copies nothing more, and the world listeners not told yet of a change in progress are not told of it",
                "createdAgain=False | copiedAfter=False | toldAfter=False | autoCopiedAfter=False",
                "var w = new World();\nvar s = new WorldSerializer();\nvar l = new HookWorldListener();\nbool armed = true;\n"
                + "w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { if (armed) { armed = false; var ms = new MemoryStream(); s.Save(w, ms); w.Clear(); ms.Position = 0; s.Load(w, ms); w.AddEventListener(l); } } });\n"
                + "w.CreateEntity(new CA { V = 1 });\nbool createdAgain = l.Log.Contains(\"created\");\n"
                + "var w2 = new World();\nvar s2 = new WorldSerializer();\nvar src = w2.CreateEntity(new CA { V = 1 });\nw2.Add(src, new CB { V = 2 });\nbool armed2 = true;\n"
                + "int atSave = -1;\n"
                + "w2.Pool<CA>().AddListener(new HookListener<CA> { Added = i => { if (armed2 && i != src.Index) { armed2 = false; atSave = w2.GetComponentCount(w2.GetEntity(i)); var ms = new MemoryStream(); s2.Save(w2, ms); w2.Clear(); ms.Position = 0; s2.Load(w2, ms); } } });\n"
                + "var copy = w2.CopyEntity(src);\nbool copiedAfter = w2.IsAlive(copy) && w2.GetComponentCount(copy) != atSave;\n"
                + "var w3 = new World();\nvar s3 = new WorldSerializer();\nvar first = new HookWorldListener();\nvar second = new HookWorldListener();\nbool armed3 = true;\n"
                + "first.Added = (i, t) => { if (armed3) { armed3 = false; var ms = new MemoryStream(); s3.Save(w3, ms); w3.Clear(); ms.Position = 0; s3.Load(w3, ms); } };\n"
                + "w3.AddEventListener(first);\nw3.AddEventListener(second);\nw3.CreateEntity(new CA { V = 1 });\n"
                + "bool toldAfter = second.Log.Count > 0;\n"
                + "var w4 = new World();\nvar s4 = new WorldSerializer();\nvar src4 = w4.CreateEntity(new CA { V = 1 });\nw4.Add(src4, new CAutoCopy { V = 2 });\n"
                + "CAutoCopy.OnCopy = () => { CAutoCopy.OnCopy = null; var ms = new MemoryStream(); s4.Save(w4, ms); w4.Clear(); ms.Position = 0; s4.Load(w4, ms); };\n"
                + "var copy4 = w4.CopyEntity(src4);\nCAutoCopy.OnCopy = null;\nbool autoCopiedAfter = w4.IsAlive(copy4) && w4.Has<CAutoCopy>(copy4);\n"
                + "return \"createdAgain=\" + createdAgain + \" | copiedAfter=\" + copiedAfter + \" | toldAfter=\" + toldAfter + \" | autoCopiedAfter=\" + autoCopiedAfter;\n",
                () => {
                    var w = new World();
                    var s = new WorldSerializer();
                    var l = new HookWorldListener();
                    bool armed = true;
                    w.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {
                        if (armed) {
                            armed = false;
                            var ms = new MemoryStream();
                            s.Save(w, ms);
                            w.Clear();
                            ms.Position = 0;
                            s.Load(w, ms);
                            w.AddEventListener(l);
                        }
                    } });
                    w.CreateEntity(new CA { V = 1 });
                    bool createdAgain = l.Log.Contains("created");

                    var w2 = new World();
                    var s2 = new WorldSerializer();
                    var src = w2.CreateEntity(new CA { V = 1 });
                    w2.Add(src, new CB { V = 2 });
                    bool armed2 = true;
                    int atSave = -1;
                    w2.Pool<CA>().AddListener(new HookListener<CA> { Added = i => {
                        if (armed2 && i != src.Index) {
                            armed2 = false;
                            atSave = w2.GetComponentCount(w2.GetEntity(i));
                            var ms = new MemoryStream();
                            s2.Save(w2, ms);
                            w2.Clear();
                            ms.Position = 0;
                            s2.Load(w2, ms);
                        }
                    } });
                    var copy = w2.CopyEntity(src);
                    bool copiedAfter = w2.IsAlive(copy) && w2.GetComponentCount(copy) != atSave;

                    var w3 = new World();
                    var s3 = new WorldSerializer();
                    var first = new HookWorldListener();
                    var second = new HookWorldListener();
                    bool armed3 = true;
                    first.Added = (i, t) => {
                        if (armed3) {
                            armed3 = false;
                            var ms = new MemoryStream();
                            s3.Save(w3, ms);
                            w3.Clear();
                            ms.Position = 0;
                            s3.Load(w3, ms);
                        }
                    };
                    w3.AddEventListener(first);
                    w3.AddEventListener(second);
                    w3.CreateEntity(new CA { V = 1 });
                    bool toldAfter = second.Log.Count > 0;

                    var w4 = new World();
                    var s4 = new WorldSerializer();
                    var src4 = w4.CreateEntity(new CA { V = 1 });
                    w4.Add(src4, new CAutoCopy { V = 2 });
                    CAutoCopy.OnCopy = () => {
                        CAutoCopy.OnCopy = null;
                        var ms = new MemoryStream();
                        s4.Save(w4, ms);
                        w4.Clear();
                        ms.Position = 0;
                        s4.Load(w4, ms);
                    };
                    Entity copy4;
                    try {
                        copy4 = w4.CopyEntity(src4);
                    } finally {
                        CAutoCopy.OnCopy = null;
                    }
                    bool autoCopiedAfter = w4.IsAlive(copy4) && w4.Has<CAutoCopy>(copy4);
                    return "createdAgain=" + B(createdAgain) + " | copiedAfter=" + B(copiedAfter) + " | toldAfter=" + B(toldAfter) + " | autoCopiedAfter=" + B(autoCopiedAfter);
                });
        }
    }
}
