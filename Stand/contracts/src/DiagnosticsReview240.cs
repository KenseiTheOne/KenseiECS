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
    }
}
