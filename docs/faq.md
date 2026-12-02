# FAQ

Short answers. The mechanisms behind them are in [architecture.md](architecture.md); the API is in the [guide](guide/introduction.md).

### Why no archetypes?

KenseiECS stores each component type in its own sparse set. Adding or removing a component is O(1) and touches only that type's pool, filters are sparse sets updated incrementally, a `ref T` survives changes to other component types (outside an [owning group](concepts/components.md#ref-lifetime)), and the number of optional components does not multiply storage layouts. Archetype ECSs (Arch, Unity Entities) keep entities with identical component sets in contiguous chunks, which makes pure iteration faster and every structural change more expensive, since the entity's whole component set moves between chunks.

The [benchmark table](guide/introduction.md#performance) shows the trade on 10,000 entities: Arch iterates two components through a filter roughly two and a half times faster than KenseiECS, while KenseiECS does add+remove several times faster than Arch and wins the mixed game-loop frame. Gameplay code with one-frame components and event entities is structural-change heavy, and that is what the framework is built for. Where a hot loop does need contiguous data, an owning group (`world.Group<Position, Velocity>()`) gives it for a chosen set of types; in the same table the group loop runs at archetype speed.

### Why must `CreateEntity` take a component?

Because an entity is alive if and only if it has at least one component. An empty entity would be invisible to every filter and every listener, and would be destroyed by the first `Remove` anyway. Requiring the first component at creation removes that state instead of detecting it later:

<<< @/snippets/Reference/Faq.cs#create-entity{csharp}

`OnEntityCreated` fires after the first component is stored, so listeners never observe an entity without components. `CommandBuffer.CreateEntity<T>(T)` follows the same rule. It does not fire for an entity that a listener of that component destroyed before `CreateEntity` returned. `CopyEntity` of an entity whose last component is being removed (from a listener of that removal) returns `Entity.Null` instead of making an empty copy.

### Why auto-destroy?

Same invariant from the other side: removing the last component destroys the entity. Nothing leaks, and event entities (an entity whose only component is a one-frame component) disappear in the one-frame cleanup with no bookkeeping. If you need an entity to outlive its data, give it a tag component. The one API where this was surprising, `Unsubscribe<T>`, keeps the empty `Listeners<T>` component so the entity stays alive.

### Is it thread-safe?

No. `World`, pools, filters, `CommandBuffer` and `SystemsRunner` must be used from one thread. Reading `RawData`/`RawEntities` from several threads is safe only while no structural change (`Add`, `Remove`, `CreateEntity`, `DestroyEntity`, `Clear`) happens on any thread. `ComponentType<T>.Index` registration is thread-safe. `EventBuffer<T>` uses a static per-type list pool shared by all worlds in the process, which is not thread-safe either.

### How do I store a reference to another entity in a component?

Store an `Entity`, never an `int`. Filters yield `int` slot indices, which are valid only until the end of the current iteration; the slot can be reused by a different entity later. `Entity` carries a generation and stays safe forever:

<<< @/snippets/Reference/Faq.cs#entity-reference{csharp}

Use `Entity.Null` for "no entity"; it never matches a real entity. `Entity` supports `==`, `!=` and `IEquatable<Entity>`.

### How do I safely destroy entities inside a loop?

Destroying the **current** entity is safe; iteration is reverse and swap-remove only moves already visited entities:

<<< @/snippets/Reference/Faq.cs#destroy-current{csharp}

Destroying or removing a required component from a **not-yet-visited** entity of the filter you are iterating is not safe (an already visited entity may be visited again; `KENSEI_DEBUG` throws). Record such changes in a `CommandBuffer` and play it back after the loop:

<<< @/snippets/Reference/Faq.cs#command-buffer{csharp}

Commands targeting an entity that is dead at playback are skipped, so "destroy if still alive" needs no check. The hit is added at once with [`world.AddEvent`](guides/one-frame.md#several-events-per-entity-per-frame), not recorded with `Set`: two projectiles can hit one target in a frame, and `Set` would keep only the last hit.

### Why does `Add` throw on a duplicate but `Remove` is a no-op?

Adding a component that is already there is almost always a logic error (two systems both think they own it), and silently overwriting would hide it, so `Add` throws in every build. Overwrite deliberately with `Get`, or use `CommandBuffer.Set` for add-or-overwrite. When a second value in the same frame is legitimate (two hits on one target), neither fits: collect the values in an `EventBuffer<T>` with [`world.AddEvent`](guides/one-frame.md#several-events-per-entity-per-frame). Removing a component that is absent expresses an intent ("make sure this is gone") that is already satisfied, so it is idempotent, mirrors `DestroyEntity` on a dead entity, and does not even create the pool.

### How many component types can I have?

There is no fixed limit. Type indices are assigned on first touch; the mask grows one 64-bit word per 64 types when the first pool in that range is created or a filter constrains it; the pool registry and the per-type filter tables grow to the highest index seen. Per-frame operations never loop over registered types. With about 1000 types the mask is 16 words, 128 bytes per entity slot, plus 8 bytes per slot for the summary of the words an entity uses (kept once the world has more than one word).

The cost to watch is per pool: every pool has a sparse `int` array that grows to cover the highest entity index that ever held that component (starting at `WorldConfig.InitialPoolSparseCapacity`, doubling), plus dense arrays proportional to the number of components. A type that lives on few, low-index entities stays small; a type touched by an entity at index N costs at least 4 × (N + 1) bytes of sparse array. `ComponentPoolBase.AllocatedBytes` and `World.ActivePools` show the actual numbers. Filters are cheaper: their sparse side is paged, 4 KB per touched block of 1024 entity slots.

### Does it work with IL2CPP? With Burst?

IL2CPP: yes. The hot types carry `Il2CppSetOption` to drop null and bounds checks, and the pool calls `IAutoReset`/`IAutoCopy` through the interface on one boxed `default(T)` rather than through runtime generic instantiation, which would fail under AOT. The dropped null checks have a price after `World.Destroy`: see [Destroy](./guides/world-lifecycle.md#destroy). Nothing uses `Reflection.Emit` or runtime code generation.

Managed code stripping: every **Managed Stripping Level** works: the pool calls `IAutoReset<T>.AutoReset` and `IAutoCopy<T>.AutoCopy` through the interface, with no reflection, so stripping keeps them together with your implementations; no `link.xml` is needed. Up to 2.4.0 the pool found them through reflection, and the levels **Medium** and **High** removed these methods (on Mono and on IL2CPP), and creating the pool of any component that implements `IAutoReset` or `IAutoCopy` then threw in the player; that includes the package's own `EventBuffer<T>` and `Listeners<T>`, so the first `world.AddEvent` or `world.Subscribe` failed. On those versions use **Minimal** or **Low**. [Snapshots](./guides/snapshots.md#registering-types) find component types by name: `Register<T>()` the types that no other code touches.

Burst: no. `World`, pools and filters are managed classes over managed arrays, and a Burst-compiled job cannot touch them. To run a Burst job over component data, copy the relevant `RawData` range into a `NativeArray<T>`, run the job, and copy the results back on the main thread while no structural change happens.

### How do I run the tests?

```
dotnet test KenseiECS.Tests -c Release
dotnet test KenseiECS.Tests -c Release -p:KenseiDebug=true
```

The second command compiles with `KENSEI_DEBUG` and additionally runs the tests of the validation layer. CI runs both on every push.

### How do I enable debug validation?

Unity: menu **KenseiECS -> Debug Mode**. It adds the `KENSEI_DEBUG` scripting define to the active Build Profile (Unity 6) or, without one, to the active build target's Player Settings, which turns on handle validation, the iteration guard, runner checks, the World Inspector, the Profiler window and per-system timings. Toggle it again to remove the define; release builds without it contain no validation code. A non-development player build that still has the define fails with an explanation (opt out with `KENSEI_ALLOW_DEBUG_RELEASE`).

.NET: add the define to the project that compiles the sources.

```xml
<PropertyGroup>
  <DefineConstants>$(DefineConstants);KENSEI_DEBUG</DefineConstants>
</PropertyGroup>
```

If you compile `KenseiECS/Core` and `KenseiECS/Systems` directly instead of referencing `KenseiECS.NET/KenseiECS.csproj`, also include `KenseiECS/DevTools`; `World` references `EcsProfiler` when the define is set. The test project shows the pattern with its `KenseiDebug` property.

### When should I use a Group instead of a Filter?

Use a `Filter` by default. Use an owning group for a hot loop over a fixed set of two to four component types where the per-entity sparse lookups are the measurable cost. `world.Group<Position, Velocity>()` keeps those pools' dense arrays aligned, so the loop reads `Data1[i]` and `Data2[i]` directly:

<<< @/snippets/Reference/Faq.cs#group-loop{csharp}

The constraints that make it a deliberate choice: a component type can be owned by one group only (a second group over `Position` throws), `Group<A, B>` and `Group<B, A>` are different requests, membership is exactly "has all owned types" with no `Exc`/`Any`, and adding or removing an owned component on a member costs one swap per owned pool. Filters over grouped types keep working. Iterate downward when destroying members inside the loop.

### How do I know a component changed?

Turn tracking on for the pool once, write through `Modify` (or call `MarkChanged` after writing another way), and compare against a bookmark:

<<< @/snippets/Reference/Faq.cs#change-consumer{csharp}

A producer, in another system:

<<< @/snippets/Reference/Faq.cs#change-producer{csharp}

`Get` never marks a change, so writes through `Get`, `RawData` or group spans are invisible unless you call `MarkChanged`. Versions come from one world-wide counter that every `Add`, `Modify` and `MarkChanged` advances, so the bookmark separates "before my last run" from "after" exactly, whatever the system order. A newly added component counts as changed. Tracking costs 4 bytes per component and one store per write; pools that do not call `TrackChanges` pay nothing.

### How do I save and load a world?

<<< @/snippets/Reference/Faq.cs#save-load{csharp}

`Save` writes every live entity that has components (index and generation) and its components, identifying types by name. `Load` needs an empty world (`Clear()` it or create a new one), restores the same indices and generations so stored `Entity` handles stay valid, and the generations of the free slots in the order they are reused, so a handle that was dead at `Save` stays dead after `Load` and the entities created after it get the slots and handles they would have got in the saved world (from 2.5.0; snapshots of 2.4.0 and earlier still load, without that guarantee). In a rollback (`Clear`, then `Load` into the same world) a free slot keeps the later of the two worlds' generations, so a handle of an entity that died after the snapshot was taken stays dead too. It goes through the normal `Add` path, so filters and groups that exist before `Load` are filled and pool and filter listeners fire; world event listeners and the profiler are not notified. A component that a listener already added is overwritten with the stored value (no second `OnAdded`), and the components of an entity a listener destroyed are skipped (see [Events during Load](guides/snapshots.md#events-during-load)). Unmanaged components are written bit-for-bit; a component holding a `List`, `string` or object needs an `IComponentFormatter<T>` with `Write(BinaryWriter, ref T)` and `Read(BinaryReader, out T)`, otherwise `Save` throws. `Register<T>()` without a formatter pre-resolves the pool accessor, which matters under IL2CPP for a type no code touches before loading. Not stored: listeners, debug names, filter and group registrations.

### Do I have to write Init by hand?

No. Make the system class `partial`, put attributes on the fields, and the source generator (`Plugins/KenseiECS.Generators.dll`, picked up by Unity 2021.2+; reference the generator as an analyzer in .NET) writes `Init`:

<<< @/snippets/Reference/Faq.cs#generator{csharp}

The generated part implements `IInitSystem`, builds the filter with the same `world.Filter()...End()` calls you would write (so it deduplicates like any other filter), fetches pools, groups and shared data, and calls `OnInit`. No reflection at runtime. Mistakes are compile errors (a few are warnings): KECS001 class not `partial`, KECS002 a hand-written `Init` next to injected fields, KECS003 attribute on a field of the wrong type, KECS004 `[Exc]` without `[Inc]`/`[Any]`, KECS005 a containing type not `partial`, KECS006 a derived system whose base `Init` cannot be overridden (not `public virtual`, or generated in another assembly by 2.2.1 or older) or, in the 2.1 layout, is never called, KECS007 a filter without `[Inc]`/`[Any]` types, KECS008 a non-component type in a filter attribute, KECS009 a `readonly` injected field, KECS010 a `record`/`struct` system, KECS011 a system nested in a `record` or `interface`, KECS012 a `base.Init` call in a derived system whose generated `Init` already calls the base, KECS017 a file-local system class or component type, KECS018 a member other than a method, or a type parameter, named `Init`, KECS019 a type in both `[Exc]` and `[Inc]`/`[Any]`, KECS020 a failure of the generator itself on one class (the others still get their `Init`), and the warnings KECS013 a hand-written override of a generated `Init` without a `base.Init` call that reaches it, KECS014 an injection attribute on a static field, KECS015 `[field: ...]` on an auto-property or event, KECS016 two kinds of injection attribute on one field. The full table with fixes is in [Generated Init](guides/source-generator.md#diagnostics). Derived systems work too, also across assemblies: the derived fields are filled first, then the base `Init` runs (the base fields and the base `OnInit`, which sees the derived fields), then the derived `OnInit`; the generated `Init` calls `base.Init` itself, so a 2.1-style `base.Init(world, shared)` in `OnInit` has to be deleted ([Inheritance](guides/source-generator.md#inheritance)). Hand-written `Init` keeps working for classes without injected fields.

### How do I set up a Unity scene?

1. Subclass `EcsBootstrap` and register systems in `Configure`; put the subclass on a GameObject:

   <<< @/snippets/Reference/Faq.cs#bootstrap{csharp}

   `Awake` creates the `World`, the `SharedData` and the three runners, so other scripts can read `bootstrap.World` and `bootstrap.Shared` from their `Start`. `Start` calls `Warmup()` (or `Init()` when "Warmup On Start" is off in the inspector). `Update`, `FixedUpdate` and `LateUpdate` drive the matching runner; `OnDestroy` destroys the systems, then the world.

2. To author entities in the inspector, declare one provider per component type and put providers on a prefab next to an `EcsEntityView`:

   <<< @/snippets/Reference/Faq.cs#provider{csharp}

   The component struct must be `[Serializable]`. Spawn with `view.Spawn(world)`: the first provider creates the entity, the rest add their components in component order, the view's `Entity Name` field becomes the debug name under `KENSEI_DEBUG`, and the view is bound. Set `Destroy Entity With GameObject` on the view if the entity should die with the object.

3. Editor windows: **KenseiECS -> Systems** (runner tree, enable toggles, timings under `KENSEI_DEBUG`) works in any build; **World Inspector** and **Profiler** need **KenseiECS -> Debug Mode**. They list every live world, the bootstrap's first (found through `IEcsWorldProvider`/`IEcsSystemsProvider`), then worlds created in code, and switch between them with a dropdown.

`Samples~/BasicGame` (Package Manager -> Samples) is a complete scene built this way.
