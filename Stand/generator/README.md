# Stand/generator

Tester of the KenseiECS source generator (`KenseiECS.Generators`). It builds stand programs — system
hierarchies over generated, hand-written, cross-assembly and generic bases, composite interfaces,
`OnInit` hooks, nesting, keyword and case-only names, partial parts — runs the generator of the tree
under test through `CSharpGeneratorDriver`, compiles, emits into memory, loads the assemblies into a
collectible `AssemblyLoadContext` and calls `SystemsRunner.Init`. The oracle compares what happened
with a model of the documented contract. Every finding gets a minimized repro that is compiled again
in a clean form and checked.

```sh
Stand/generator/run.sh --quick                                   # the working copy
Stand/generator/run.sh --quick --src Stand/out/src/v2.2.0/KenseiECS
Stand/generator/run.sh --quick --baseline v2.2.0                 # the working copy against 2.2.0
Stand/generator/run.sh --selftest                                # mutation self-test
Stand/generator/run.sh --help                                    # every option
```

`Stand/run.sh` runs it in release and `KENSEI_DEBUG` and passes `--baseline`. The module needs a .NET
SDK 8 or newer: `dotnet` from `PATH`, `$DOTNET` or `$DOTNET_ROOT/dotnet`; without one it installs the
.NET 8 SDK into `Stand/out/tools/dotnet-sdk/` with the official `dotnet-install.sh`.

## What a run checks

1. **Programs.** The layout catalog (`src/GenStand/Catalog.cs`, about 380 layouts: every base kind ×
   assembly × the derived class listing `IInitSystem` × `OnInit` calling `base.Init`, feature probes —
   groups of two to four types, `[Shared]` of interface, abstract, generic and nested types, filter
   attributes in one list, a foreign attribute in front of the injection attribute, hand-written
   overrides without `base.Init` in one and in two assemblies, static marked fields, `[field: Pool]` on an
   auto-property or a field-like event, two kinds of attribute on one field, a class named `OnInit`, hand-written
   overrides between generated classes, a hook over a generated base that calls no base, component types that join the
   compilation after the generator ran —, the
   documented diagnostics) and random
   programs (`Fuzz.cs`; seed N+i for program i, 600 in `--quick`, 6000 in `--full`). A program that does
   not compile even without the generator is discarded, never reported.
2. **Pipeline** (`Pipeline.cs`). Lib and Main compilations, the generator, the compiler, the runtime;
   every hand-written `Init`, `OnInit` and hook records which injected fields were still null.
3. **Oracle** (`Oracle.cs`) against the contract model (`Contract.cs`). Universal rules: the generator
   does not throw, reports only KECS diagnostics, emits code that compiles, every injected field is
   filled, each `Init`/`OnInit` runs once and the base before the derived `OnInit`, a diagnostic names
   the class, field or type it is about. Contract rules: documented layouts work, documented errors are
   reported (with the reason KECS006 must name, `R-KECS-TEXT`), nothing else is; the order of a chained
   `Init` is the one of the tree's version (2.2.0/2.2.1: `base.Init` before the derived fields, 2.2.2:
   after them and before the derived `OnInit`); 2.2.2's warning KECS013 on a hand-written override
   without `base.Init` and 2.5.0's KECS014–KECS016 on marked fields the generated `Init` leaves out
   (`R-MISSING-WARNING` when one is missing); 2.5.0's errors KECS018 (a member or class named `Init`) and
   KECS019 (a type in `[Exc]` and in `[Inc]` or `[Any]`); the severity of every KECS id the documents list
   (`R-KECS-SEVERITY`: errors KECS001–KECS012 and KECS017–KECS019, warnings KECS013–KECS016).
4. **Injected values.** After `SystemsRunner.Init` every non-null injected field is compared with what
   the documented call returns on the same `World` and `SharedData` (docs/guides/source-generator.md,
   "Injected with"): the filter of its `[Inc]/[Exc]/[Any]` attributes (`End` returns the existing
   filter for identical constraints), `world.Pool<T>()`, `world.Group<...>()`, `shared.Get<T>(key)`.
   Another object is `R-WRONG-INJECTION`, with the mechanism (`exc-dropped`, `key-ignored`, ...).
5. **Cross-version rules** (`CrossVersion.cs`) against other trees, see below.

## Statuses

| status | meaning |
|---|---|
| defect | breaks a promise the documents of *this* tree make (`findings` in report.json) |
| regression | a change against another tree that no promise forbids (`regressions`) |
| question | behaviour the documents do not settle, or a promise this tree does not make yet (`questions`) |
| documented | behaviour the documents of this tree describe as it is, such as a lost signal they explain (`documented`) |

**Versioned contract profile.** `Contract.cs` has the layout rules of a version line (profile 2.1 for
2.1.x packages, 2.2 otherwise; the version comes from `package.json` of the tree). On top of that every
rule rests on a *claim* (`Claims.cs`): the document, the exact sentence and the first version whose
documents contain it. A claim is active when the tree's document contains the sentence (or, when the
document is not part of the tree, when the version is new enough). A violation of an inactive claim is
a question: a promise made later than the tree, or one its documents dropped (then the report says to
update `Claims.cs`). A rule may rest on the same promise in the words of two versions (`a|b`): one active
sentence is enough. A claim may also list the same promise in the words of a later version
(`Rewordings`): a tree whose document has one of them makes the promise, and the note names the wording
found, so a rewritten sentence does not switch the rule off (2.5.0 rewrote "All diagnostics are errors,
except the warning KECS013." into "KECS001 to KECS012 and KECS017 to KECS019 are errors. KECS013 to KECS016 are warnings", claim
`diagnostics-are-errors-222`). The report lists every claim and its state.

**2.2.2.** The rules 2.2.2 changed switch on the 2.2.2 sentences of the tree's own documents (also before
`package.json` is bumped), each with its quote in `Claims.cs`:

| claim (since 2.2.2) | what changes |
|---|---|
| `inheritance-order-222` | "The derived fields are filled first, then the base `Init` runs (...), then the derived `OnInit`": the chain target must see the derived fields filled (`ORDER-FIELDS-FIRST`); `order-chain-220` ("calls `base.Init` before its own fields") holds for 2.2.0/2.2.1 |
| `virtual-init-222` | "The generated `Init` is `public virtual` in every class that is not `sealed`": a generated base in another assembly is chained (KECS012 for a kept `base.Init`, works without it) |
| `generic-helper-allowed` | "A generic helper such as `Init<T>(World, SharedData)` whose type parameter the two arguments cannot infer does not take the call and is allowed" (no KECS006) |
| `layout21-kecs006-222`, `layout21-new-unrelated-222` | "A class in this layout without a `base.Init` call is `KECS006`", over any base `Init` but an explicit `IInitSystem.Init` and "a `new Init` in between that does not implement `IInitSystem.Init`, with no injected fields above it" (documented: the `Init` it hides does not run). On 2.2.0/2.2.1 the layout is documented ("the base runs only through your call"), the loss of the 2.1.1 KECS006 is `R-LOST-SIGNAL` (GN1); a defect there only with an `Init` overload in between over a chainable base (the KECS006 overload rule of CHANGELOG 2.2.0, which chains such a class too) |
| `kecs013`, `diagnostics-are-errors-222`, `kecs013-lib-visible` | the warning KECS013 on a hand-written override of a generated `Init` without `base.Init`; no lost signal where it is given; a documented miss over a base in another assembly whose injected fields are all private |
| `kecs006-lib-visible-222` | "of a base in another assembly only the `protected` and `public` ones are seen, as for `KECS013`, so a base there with only `private` injected fields is not reported": the 2.1 layout without `base.Init` over an unrelated `new Init` whose only injected fields above are private fields of a base in another assembly gets no KECS006, and those fields stay null: status documented (`R-FIELDS-NULL`, key `NULLD|...`), with the sentence (`quote` in report.json) |
| `chain-over-overrides-222` | "a derived class that lists `IInitSystem` itself is still chained over them, since the interface then maps to its generated `Init`": over hand-written overrides of a public `Init` that an explicit `IInitSystem.Init` next to it does not call, such a class is chained (KECS012 with `base.Init` in `OnInit`); on 2.2.0/2.2.1 the same layout is the 2.1 layout, and its KECS012 stays GN2 |
| `hook-222`, `hook-layout21-222` | "Override the hook, and it runs once, after the derived fields are filled" (CS0111/CS0108/CS0114 over the hook become defects; on 2.2.0/2.2.1 they are questions, GN4); KECS006 for such an override in the 2.1 layout |
| `upgrade-order-222` | after the documented upgrade from 2.1 the base still sees the derived fields (GN7). The 2.2.0/2.2.1 guide says both "makes the call before the derived fields" and "The order stays the same": a question there |

**2.5.0.** The rules 2.5.0 added switch on its sentences in the tree's own documents (the working copy before
`package.json` is bumped too):

| claim (since 2.5.0) | what changes |
|---|---|
| `kecs014-static-250` | "A static field is left alone (warning `KECS014`)": a static marked field gets KECS014 on its class, also on a class without another injected field (`F-static-field`, `F-static-only`); up to 2.4.0 ("Static fields are ignored.") silence is expected |
| `kecs015-field-target-250` | "the backing field of an auto-property marked `[field: Pool]` (warning `KECS015`)": KECS015 on the class, the property stays null, the other fields are injected (`F-field-target-only`, `F-field-target-next`; on 2.4.0 the second one is `R-GEN-ERROR` with the mechanism `backing-field`, known issue NF6, the bug the 2.5.0 CHANGELOG lists as fixed) |
| `kecs016-two-kinds-250` | "the first in that order is applied and the other is reported (warning `KECS016`)": KECS016 on a class with `[Pool] [Shared]`, `[Inc(...)] [Pool]` or `[Group] [Shared]` on one field, and the first kind injected (`F-two-kinds`) |
| `alias-injected-250` | "The attributes are recognised by their classes, not by how they are written": a class whose fields are all marked through a using alias is held to the contract like any other; up to 2.4.0 it is documented to get nothing (docs/architecture.md, the short names) and what follows is a question |
| `kecs015-event-250` | "The same holds for `[field: Pool]` on a field-like event (warning `KECS015`)": KECS015 on a class with `[field: Pool]` on an event, the other fields are injected (`F-field-target-event`, `F-field-target-event-next`); up to 2.4.0 silence is expected |
| `kecs018-init-name-250` | "a field, property, event or nested type named `Init`, and a class named `Init`, are the error `KECS018`": KECS018 on the class, no `Init` generated (`N-KECS018-field`, `N-KECS018-property`, `N-KECS018-class-name`); on 2.4.0 these are `R-GEN-ERROR` (CS0102, CS0542) with the mechanism `init-name`, known issue NF7. `F-class-named-oninit` (no claim: 2.5.0 leaves the hook out of a class named `OnInit`) must simply work; on 2.4.0 it is CS0542, NF7 too |
| `kecs019-inc-exc-250` | "A type in `[Exc]` that is also in `[Inc]` or `[Any]` is the error `KECS019`": KECS019 on the class (`N-KECS019-inc`, `N-KECS019-any`). Without it the build goes through and the filter throws in `Init`, so a missing KECS019 is `R-MISSING-KECS` as a defect (otherwise that rule only asks a question); on 2.4.0 the throw is documented (concepts/filters.md) and only a note |
| `kecs017-file-local-250` | "a file-local system class (...) are the error `KECS017`": listed in the claims, not modelled (see Limitations) |
| `chain-over-any-override-250` | "the same holds over hand-written overrides of a `public virtual void Init` that a class between declares itself (...): such a class is chained over them too": a class that lists `IInitSystem` over a hand-written override of any `Init` the runner does not reach, with no injected fields above that `Init`, is chained (works; KECS012 with `base.Init` in `OnInit`; with an `Init` overload in between the documents leave it open) (`F-list-over-override-of-hidden-virtual/*`). Up to 2.4.0 the documents describe the 2.1 layout there, and the generator's KECS012 / KECS006 stays GN2 |
| `layout21-hidden-fields-250` | "is this layout as well, not a chained one: without the `base.Init` call it is `KECS006`": the same class when a base above that `Init` has injected fields (the `Init` hides a generated one). The KECS006 was already expected from 2.2.2 (`layout21-kecs006-222`), but a missing one is only a question there; with this claim it is a defect (`R-MISSING-KECS`, `MISSINGKECS|KECS006|layout21:not-impl-...:nocall:visible-fields`), because without it the class is chained and the fields stay null (`F-list-over-override-of-hiding-init/*`, known issue NF11) |
| `layout21-call-diverted-250` | "does not run the base `Init` and is `KECS006` like a missing call": the 2.1 layout whose `base.Init(world, shared)` an `Init` overload of a class in between takes gets KECS006 where a missing call would (the base `Init` is the one the runner reaches, or a base has injected fields) (`N-KECS006-layout21-call-diverted*`); up to 2.4.0 the oracle asks a question (`NULLQ|diverted|...`, known issue NF10). Over an abstract base `Init` the same call loses nothing and is not even a question (`F-layout21-abstract-overload-call`) |
| `kecs013-call-diverted-250` | "when C# binds every `base.Init` call of such an override to another `Init` overload, the generated `Init` does not run either, and that is `KECS013` as well": a hand-written override of a generated `Init` whose `base.Init(world, shared)` an `Init` overload takes (an overload in a class between, declared below the first declaration of `Init(World, SharedData)`) gets KECS013 like one without the call; a missing one is `R-MISSING-WARNING` (`MISSINGWARN|KECS013|call-diverted`) (`F-hand-leaf-override-call-diverted/*`, `F-hand-mid-override-call-diverted`; the controls `F-hand-leaf-override-generic-helper`, `F-hand-leaf-override-overload-next-to-generated` and `F-hand-leaf-override-overload-above-generated` must stay silent, a KECS013 there is `R-FALSE-KECS` at `hand:calls-base`). Up to 2.4.0, whose KECS013 is "also syntactic", the null fields behind such a call are a question (`NULLQ|diverted|hand-override`) and against the 2.1 line a lost signal (`LOSTSIGNAL|drop-PublicOverride`); all three are known issue NF13 |
| `unresolved-type-250` | "is left to the compiler: the filter is written with the name as given, and every other system keeps its `Init`": recorded only; the rule behind it is universal (the generator must not throw). The layouts `F-late-type-inc` and `F-late-type-mixed` name component types from `StandLate`, declared in a file that joins the compilation after the generator ran (`ProgramModel.LateTypes`), like the output of another generator; 2.4.0 and older throw on them (`R-CRASH`, mechanism `unresolved-type`, known issue NF12) |

The warnings are expected on top of whatever the layout expects (`Expectation.Warnings`, "works (...), warning
KECS014" in the layout table); a missing one is `R-MISSING-WARNING` (`MISSINGWARN|KECS014|static-field`, ...), one
the contract does not expect is `R-FALSE-KECS`. They do not count as a diagnostic that leaves the class without its
`Init`. Programs model them with `FieldModel.Static`, `FieldModel.Property` and `FieldModel.Also`; fuzz programs do not
use them, so the same seeds give the same programs on every tree.

Warnings in generated code: CS0108/CS0114 where the generated `Init` hides an inherited `Init` break
the CHANGELOG 2.2.0 promise ("declared new, no more CS0108/CS0114") and are defects; CS0108/CS0114 on
`OnInit` and CS0109 are questions (over a base `OnInit` hook defects from 2.2.2, claim `hook-222`).
The error CS0111 of the same clash (the derived class overrides the hook and the generated code declares
its own `OnInit`) is a question up to 2.2.1 as well (GN4), not a defect of the universal rule.

**Known issues** (`KnownIssues.cs`) are recognised by mechanism and place: where one diagnostic code stands
for several mechanisms, the layout shape of the class decides (GN2's CS0114 only in the explicit layouts,
GN6's CS0108/CS0109 only over a member named `Init` or an `Init(in ...)`/`Init<T>` overload). A key whose
violations carry different labels makes one finding per label, so a known issue never claims the
signatures of a new mechanism with the same code.

**Minimization** keeps a repro valid C#: a reduction that gains an error without the generator (an
override whose virtual base was cut away, say) is rejected.

## Cross-version rules

`run.sh` builds the stand against other trees and runs them with `--observe`: the same programs (the
catalog and the same seeds), digested into `xobs/<label>.json` next to the report. The run on the tree
under test then compares program by program (by model hash):

- **Migration pairs** (`R-MIGRATION-ORDER`, a defect from 2.2.2, claim `upgrade-order-222`, a question
  on 2.2.0/2.2.1; GN7). Against the newest
  tree of the 2.1 line (`Stand/out/src/v2.1.*`, extracted with `git archive` if missing, or
  `--reference-src`): a program in the 2.1 layout (the derived class lists `IInitSystem` and calls
  `base.Init` from `OnInit`) that works there, upgraded as "Upgrading from 2.1" says (delete the line),
  must show every base `Init`/`OnInit`/hook the same derived fields and run it as often. "The order
  stays the same, the base Init runs first."
- **Lost compiler signal** (`R-LOST-SIGNAL`, a regression; GN8 for a hand-written override without
  `base.Init`, GN1 for the 2.1 layout without it). The other tree rejected the very class that now
  silently drops the base call (or a class between the run's leaf and the null fields), this tree builds
  the program and fields stay null. A KECS warning there (2.2.2: KECS013) is a signal: nothing is lost.
  A miss the documents describe (KECS013 over a base in another assembly with only private injected
  fields) is `documented`.
- **Fields null here, filled there** (`R-REGRESSION-NULL`, a regression) when no promise is broken.

With `--baseline LABEL` the baseline tree (`--baseline-src`, `Stand/out/src/LABEL/KenseiECS` or the
working copy for `wt`) is observed as well, so the regression rules also compare with it.

## Signatures and the baseline

A finding groups violations by rule and key (`GEN-xxxxxx`); its **signatures** add the place, the
contract shape of the class (`SIG-xxxxxx`, "mechanism + place"), with catalog and fuzz hits each.
report.json also maps every program to its signatures (`programs`). With `--baseline LABEL` the report
of the baseline (`Stand/out/reports/generator/LABEL-<cfg>/report.json`) is compared:

- new defect or regression signatures, also inside a known issue that was found before;
- hit spikes (at least twice the baseline and 5 more) when the program sets are the same;
- programs that gained a defect or regression signature;
- signatures gone, and new question signatures.

So a new bug does not hide in GN1–GN8: the known issues match by place, and the CS0108/CS0114 of
`rb-init-new-modifier` in layouts GN2 and GN6 do not cover make a finding of their own.

## Self-test

`run.sh --selftest [--src DIR] [--debug] [--only a,b] [--keep]` applies every patch of
`Stand/generator/mutants/` to a temporary copy of the tree (`Stand/out/selftest/generator/`; the tree
itself is never changed), runs the module on an unmutated copy and on each mutant with the same
programs, and compares the reports by signature and by program. Report:
`Stand/out/reports/generator/selftest-<flavor>-<cfg>/selftest.md` and `.json`; exit code 0 when every
bug mutant is killed and every fix mutant accepted.

A bug mutant counts as **killed** only with a new defect or regression signature of a rule its `Expect:`
names, outside the known issues the unmutated copy already shows, whose repro was verified (the clean
form compiled again and gave the recorded output). ABSORBED (every new signature inside a known issue of
the base), KILLED-OTHER-RULE, KILLED-NO-REPRO and SURVIVED are failures.

| mutant | kind | what it does | caught by |
|---|---|---|---|
| `nov-gen-no-kecs012` | bug | KECS012 is not reported, the base `Init` runs twice | R-ONINIT-TWICE, R-BASE-INIT-TWICE |
| `nov-gen-exc-dropped` | bug | `[Exc]` is not emitted, the filter gets Inc/Any only | R-WRONG-INJECTION |
| `nov-gen-shared-key-ignored` | bug | `[Shared("key")]` is injected with `shared.Get<T>()` | R-WRONG-INJECTION, R-RUNTIME-EXCEPTION |
| `rb-kecs006-overload` | bug | rollback of the 2.2.0 KECS006 for an `Init` overload in between | R-FIELDS-NULL, R-BASE-INIT-SKIPPED |
| `rb-init-new-modifier` | bug | rollback of the 2.2.0 `new` on a hiding `Init` | R-GEN-WARNING (outside GN2/GN6) |
| `diag-text-kecs006-sealed-reason` | bug | KECS006 over a sealed base `Init` says "is not virtual" | R-KECS-TEXT |
| `diag-args-kecs008-field-type` | bug | KECS008 names the field's type, not the type that is no component | R-KECS-TEXT |
| `uninjected-group4-field` | bug | a `[Group]` of four types is skipped without a diagnostic | R-FIELDS-NULL, R-FIELD-DROPPED, R-GEN-MISSING |
| `receiver-first-attribute-of-list` | bug | the receiver reads the first attribute of a list only (`[System.NonSerialized, Pool]`) | R-GEN-MISSING, R-FIELDS-NULL |
| `receiver-first-list-only` | bug | the receiver reads the first attribute list only (`[System.NonSerialized] [Pool]`) | R-GEN-MISSING, R-FIELDS-NULL |
| `shared-type-flat-name` | bug | a `[Shared]` type is written as namespace + simple name (nested and generic types break) | R-GEN-ERROR |
| `no-kecs014-static-250` | bug | a static marked field is skipped without KECS014 | R-MISSING-WARNING |
| `kecs016-silent-250` | bug | the second kind of attribute on a field is dropped without KECS016 | R-MISSING-WARNING |
| `kecs014-error-250` | bug | KECS014 is reported as an error, the build fails | R-KECS-SEVERITY |
| `backing-field-injected-250` | bug | rollback of the 2.5.0 fix: the backing field of a `[field: Pool]` property counts as injected again | R-GEN-ERROR |
| `alias-unresolved-250` | bug | rollback of the 2.5.0 fix: attributes written through a using alias are not resolved | R-GEN-MISSING, R-FIELDS-NULL |
| `kecs018-silent-250` | bug | a field or property named `Init` is not reported, the generated `Init` collides with it (CS0102) | R-GEN-ERROR |
| `kecs019-silent-250` | bug | a type in `[Exc]` and in `[Inc]` or `[Any]` is not reported, the filter throws in `Init` | R-MISSING-KECS |
| `kecs015-event-silent-250` | bug | `[field: Pool]` on a field-like event is left out without KECS015 | R-MISSING-WARNING |
| `hook-left-to-base-250` | bug | rollback of the 2.5.0 fix of NF8: an override of a base hook is left to a generated base whose `Init` calls no base, and never runs | R-HOOK-ONCE |
| `override-of-generated-unseen-250` | bug | rollback of the 2.5.0 fix of NF9: a hand-written override between generated classes is judged by what the compilation binds it to before the generated code exists | R-FALSE-KECS, R-OTHER-KECS, R-CASCADE |
| `diverted-call-silent-250` | bug | rollback of the 2.5.0 diagnostic (NF10): a `base.Init` that an `Init` overload takes counts as the call of the 2.1 layout | R-BASE-INIT-SKIPPED, R-FIELDS-NULL |
| `hidden-fields-chained-250` | bug | rollback of the 2.5.0 fix of NF11: a listing class is chained over an override of an `Init` that hides a generated one | R-MISSING-KECS, R-FALSE-KECS |
| `unresolved-type-throws-250` | bug | rollback of the 2.5.0 fix of NF12: an unresolved type in `[Inc(typeof(X))]` throws, and no safety net keeps the other classes | R-CRASH, R-FIELDS-NULL |
| `override-call-diverted-silent-250` | bug | rollback of the 2.5.0 diagnostic (NF13): a `base.Init` that an `Init` overload takes counts as the call of a hand-written override | R-MISSING-WARNING |
| `base-call-bound-before-generation-250` | bug | the `base.Init` calls are bound in the compilation the generator sees, without the generated code: a false KECS013 next to a generated first declaration, none where C# looks a hand-written override up at the generated base | R-FALSE-KECS, R-MISSING-WARNING |
| `fix-nf2-key-escape` | fix | emulated correction of NF2: NF2 must go, nothing new may appear | — |
| `fix-nf2-key-unicode-escape-222` | fix | 2.2.2 fixed NF2 itself: another correct form of the key literal (`\uXXXX` escapes) must give nothing new | — |

`nov-gen-exc-dropped`, `nov-gen-shared-key-ignored`, `rb-init-new-modifier`, `diag-text-kecs006-sealed-reason` and
`uninjected-group4-field` change code that 2.2.2 rewrote: they stop at 2.2.1 (`Until: 2.2.1`), and a `-222` twin
(`Since: 2.2.2`) makes the same change in the final 2.2.2 generator; `fix-nf2-key-escape` stops at 2.2.1 too, where
`fix-nf2-key-unicode-escape-222` takes over. The receiver mutants `receiver-first-attribute-of-list` and
`receiver-first-list-only` stop at 2.4.0 (`Until: 2.4.0`), whose receiver 2.5.0 rewrote (aliases, `[field: ...]`
properties); their `-250` twins make the same change there. `nov-gen-exc-dropped-222`, `diag-args-kecs008-field-type`
and `fix-nf2-key-unicode-escape-222` stop at 2.4.0 as well: 2.5.0 reads the types of a filter attribute into lists and
checks the kind of the `[Shared]` key constant, and `nov-gen-exc-dropped-250`, `diag-args-kecs008-field-type-250` and
`fix-nf2-key-unicode-escape-250` make the same changes there. The other `-250` mutants are for 2.5.0 and newer
(`Since: 2.5.0`; `no-kecs014-static-250` was re-cut when KECS015 learned field-like events): they roll back what 2.5.0
added or fixed, the last seven the fixes of NF8 to NF13.

A patch is a unified diff against the repository root with a header before the first `diff`/`---`
line: `Mutant:`, `Kind: bug|fix`, `Expect:` (rules a bug mutant should add), `Removes:` (known issues a
fix mutant removes), `Why:`, optionally `Since:` / `Until:` (the contract versions of the trees the patch
is for) and `Version-note:`. `git apply` and `patch -p1` accept the same files. The self-test applies
the hunks by exact context. A mutant outside its version range is n/a, listed with the reason; within it,
a patch that no longer matches the tree is not-applicable, a failure. The copies are fresh files and the
builds are labelled by the tree (`st-<flavor>-<mutant>`).

## Output

`Stand/out/reports/generator/<flavor>-<rel|dbg>/` (or `--report-dir`):

- `report.md`, `report.json` (format 2: `findings`, `regressions`, `questions`, `known` with a
  `status` per known issue, `claims`, `baseline`, `crossVersion`, `programs`, `layouts`, ...);
- `repro/<id>.cs` (the clean program with a header and the expected `ReproMain.Run()` output, which
  also names wrong injections), `<id>.model.json` (replayable with `--show FILE` or `--replay`),
  `<id>.generated.cs`, `<id>.observed.txt`;
- `xobs/` — digests of the other trees and their build logs.

## Extending

- A new documented promise: a claim in `Claims.cs` (document, sentence, since), the rule in
  `Oracle.cs` with `Claim = "<id>"`, and, for layouts, the expectation in `Contract.cs`.
- A new layout: `Catalog.cs` (the catalog runs in every mode); a known issue: `KnownIssues.cs` and an
  entry in `Stand/summary/catalog.json` with `{"module": "generator", "kind": "known", "key": ...}`.
- A new mutant: a patch in `mutants/` with the header above.

## Limitations

Programs come from the model (`Model.cs`): properties only as `[field: ...]` auto-properties and events only as
`[field: ...]` field-like events (catalog), members named `Init` only as a field or a property, using
aliases only as `using InjPool = KenseiECS.PoolAttribute;` in the same file (no `global using`: the stand compiles
C# 9, the language of Unity; no `[K::Pool]` namespace alias; no file-local types, so KECS017 is checked only by
`KenseiECS.Generators.Tests`), no other generators in the
same compilation (their output is imitated by a late file with component types, `ProgramModel.LateTypes`; a type that does
not exist at all, a typo, would make the program invalid and is tested by `KenseiECS.Generators.Tests`), no incremental IDE runs and no real Unity pipeline (asmdef, Bee); the driver is
Roslyn 4.8 or, with `--roslyn 3.8.0`, the generation Unity 2021.3 uses. The runtime check is
`SystemsRunner.Init` on a fresh `World`; `Run` and `Destroy` are not driven. Severity is an estimate.
