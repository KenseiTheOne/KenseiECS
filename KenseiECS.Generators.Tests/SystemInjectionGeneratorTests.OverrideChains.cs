using System;
using System.Linq;
using System.Reflection;
using KenseiECS.Generators;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace KenseiECS.Generators.Tests {
    // Hierarchies the generator stand found after 2.4.0: hand-written overrides between generated classes,
    // hooks over a generated base whose own Init calls no base, a base.Init call that an overload takes,
    // attribute arguments the compiler cannot bind.
    public partial class SystemInjectionGeneratorTests {
        private const string ChainPrelude = @"
using System.Collections.Generic;
using KenseiECS;
public struct A : IComponent { }
public struct B : IComponent { }
public struct W<T> : IComponent { }
";

        // ---- An override of a base OnInit hook over a generated base that calls no base Init

        [Test]
        public void HookOverride_OverGeneratedBaseOverNonSystemBase_RunsOnce() {
            const string source = ChainPrelude + @"
public class Helper {
    public List<string> Log = new List<string>();
    public void Init(World world, SharedData shared) { Log.Add(""Helper.Init""); OnInit(world, shared); }
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Helper.Hook""); }
}
public partial class Middle : Helper {
    [Pool] private ComponentPool<A> _a;
    public bool MiddleReady => _a != null;
}
public partial class Leaf : Middle, IInitSystem {
    [Pool] private ComponentPool<B> _b;
    protected override void OnInit(World world, SharedData shared) {
        base.OnInit(world, shared);
        Log.Add(""Leaf.Hook middle="" + MiddleReady + "" own="" + (_b != null));
    }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            AssertGeneratedCompilesCleanly(compilation, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            // Middle's generated Init calls no base (Helper is not a system) and no hook, so Leaf's must
            // call the override; up to 2.4.0 it was left to the base Init and never ran.
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Helper.Hook", "Leaf.Hook middle=True own=True" }), generated);
        }

        [Test]
        public void HookOverride_OverGeneratedBaseOverAbstractInit_RunsOnce() {
            const string source = ChainPrelude + @"
public abstract class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public abstract void Init(World world, SharedData shared);
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Root.Hook""); }
}
public partial class Middle : Root {
    [Pool] private ComponentPool<A> _a;
    public bool MiddleReady => _a != null;
}
public partial class Leaf : Middle {
    [Pool] private ComponentPool<B> _b;
    protected override void OnInit(World world, SharedData shared) {
        base.OnInit(world, shared);
        Log.Add(""Leaf.Hook middle="" + MiddleReady + "" own="" + (_b != null));
    }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            AssertGeneratedCompilesCleanly(compilation, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.Hook", "Leaf.Hook middle=True own=True" }), generated);
        }

        [Test]
        public void HookOverride_OverGeneratedBaseChainedToHandWrittenInit_IsLeftToThatInit() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public virtual void Init(World world, SharedData shared) { Log.Add(""Root.Init""); OnInit(world, shared); }
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Root.Hook""); }
}
public partial class Middle : Root {
    [Pool] private ComponentPool<A> _a;
    public bool MiddleReady => _a != null;
}
public partial class Leaf : Middle {
    [Pool] private ComponentPool<B> _b;
    protected override void OnInit(World world, SharedData shared) {
        base.OnInit(world, shared);
        Log.Add(""Leaf.Hook middle="" + MiddleReady + "" own="" + (_b != null));
    }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            AssertGeneratedCompilesCleanly(compilation, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            // Root.Init calls the hook once, through Middle's generated Init; Leaf's Init must not call it again.
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.Init", "Root.Hook", "Leaf.Hook middle=True own=True" }), generated);
        }

        [Test]
        public void HookOverride_OverGeneratedBaseThatCallsItsOwnOverride_RunsOnce() {
            const string source = ChainPrelude + @"
public class Helper {
    public List<string> Log = new List<string>();
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Helper.Hook""); }
}
public partial class Middle : Helper {
    [Pool] private ComponentPool<A> _a;
    protected override void OnInit(World world, SharedData shared) { base.OnInit(world, shared); Log.Add(""Middle.Hook""); }
}
public partial class Leaf : Middle {
    [Pool] private ComponentPool<B> _b;
    protected override void OnInit(World world, SharedData shared) { base.OnInit(world, shared); Log.Add(""Leaf.Hook own="" + (_b != null)); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            AssertGeneratedCompilesCleanly(compilation, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            // Middle's generated Init calls its own OnInit, a virtual call that lands in Leaf's override.
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Helper.Hook", "Middle.Hook", "Leaf.Hook own=True" }), generated);
        }

        [Test]
        public void HookOverride_OverGeneratedBaseInThe21Layout_IsLeftToItsBaseInitCall() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public void Init(World world, SharedData shared) { Log.Add(""Root.Init""); OnInit(world, shared); }
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Root.Hook""); }
}
public partial class Middle : Root, IInitSystem {
    [Pool] private ComponentPool<A> _a;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Middle.OnInit""); }
}
public partial class Leaf : Middle {
    [Pool] private ComponentPool<B> _b;
    protected override void OnInit(World world, SharedData shared) { base.OnInit(world, shared); Log.Add(""Leaf.Hook own="" + (_b != null)); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.Init", "Root.Hook", "Leaf.Hook own=True", "Middle.OnInit" }), generated);
        }

        private const string LeafOverLibraryMiddle = @"
using KenseiECS;
public struct B : IComponent { }
public partial class Leaf : Middle {
    [Pool] private ComponentPool<B> _b;
    protected override void OnInit(World world, SharedData shared) {
        base.OnInit(world, shared);
        Log.Add(""Leaf.Hook own="" + (_b != null));
    }
}";

        [Test]
        public void HookOverride_OverGeneratedBaseInAnotherAssemblyOverNonSystemBase_RunsOnce() {
            byte[] library = CompileLibrary(ChainPrelude + @"
public class Helper {
    public List<string> Log = new List<string>();
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Helper.Hook""); }
}
public partial class Middle : Helper, IRunSystem {
    [Pool] protected ComponentPool<A> _a;
    public void Run(World world) { }
}");
            var (compilation, diagnostics, generated) = RunGeneratorWithLibrary(LeafOverLibraryMiddle, library);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var assembly = EmitWithLibrary(compilation, library);
            var (type, system) = InitSystem(assembly, "Leaf");
            // The generated Init of Middle (a first declaration over a base that is not a system) calls no base
            // and no hook: seen from its metadata, since its injected field is visible.
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Helper.Hook", "Leaf.Hook own=True" }), generated);
        }

        [Test]
        public void HookOverride_OverGeneratedBaseInAnotherAssemblyChainedToHandWrittenInit_IsLeftToThatInit() {
            byte[] library = CompileLibrary(ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public virtual void Init(World world, SharedData shared) { Log.Add(""Root.Init""); OnInit(world, shared); }
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Root.Hook""); }
}
public partial class Middle : Root {
    [Pool] protected ComponentPool<A> _a;
}");
            var (compilation, diagnostics, generated) = RunGeneratorWithLibrary(LeafOverLibraryMiddle, library);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var assembly = EmitWithLibrary(compilation, library);
            var (type, system) = InitSystem(assembly, "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.Init", "Root.Hook", "Leaf.Hook own=True" }), generated);
        }

        [Test]
        public void HookOverride_OverGeneratedBaseInAnotherAssemblyOverAbstractInit_RunsOnce() {
            byte[] library = CompileLibrary(ChainPrelude + @"
public abstract class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public abstract void Init(World world, SharedData shared);
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Root.Hook""); }
}
public partial class Middle : Root {
    [Pool] protected ComponentPool<A> _a;
}");
            var (compilation, diagnostics, generated) = RunGeneratorWithLibrary(LeafOverLibraryMiddle, library);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var assembly = EmitWithLibrary(compilation, library);
            var (type, system) = InitSystem(assembly, "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.Hook", "Leaf.Hook own=True" }), generated);
        }

        [Test]
        public void HookOverride_OverGeneratedBaseInAnotherAssemblyInThe21Layout_IsLeftToItsBaseInitCall() {
            byte[] library = CompileLibrary(ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public void Init(World world, SharedData shared) { Log.Add(""Root.Init""); OnInit(world, shared); }
    protected virtual void OnInit(World world, SharedData shared) { Log.Add(""Root.Hook""); }
}
public partial class Middle : Root, IInitSystem {
    [Pool] protected ComponentPool<A> _a;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Middle.OnInit""); }
}");
            var (compilation, diagnostics, generated) = RunGeneratorWithLibrary(LeafOverLibraryMiddle, library);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var assembly = EmitWithLibrary(compilation, library);
            var (type, system) = InitSystem(assembly, "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.Init", "Root.Hook", "Leaf.Hook own=True", "Middle.OnInit" }), generated);
        }

        // ---- Hand-written overrides between generated classes

        [Test]
        public void TwoHandWrittenOverrides_OverGeneratedBase_AreChained() {
            const string source = ChainPrelude + @"
public partial class Root : IRunSystem {
    public List<string> Log = new List<string>();
    [Pool] private ComponentPool<A> _a;
    public bool RootReady => _a != null;
    partial void OnInit(World world, SharedData shared) { Log.Add(""Root.OnInit""); }
    public void Run(World world) { }
}
public class First : Root {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""First.Init""); }
}
public class Second : First {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Second.Init""); }
}
public partial class Leaf : Second {
    [Pool] private ComponentPool<B> _b;
    partial void OnInit(World world, SharedData shared) { Log.Add(""Leaf.OnInit root="" + RootReady + "" own="" + (_b != null)); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            // Up to 2.4.0: KECS006, 'Second.Init' overrides 'First.Init', which does not implement IInitSystem.Init.
            Assert.That(diagnostics.All, Is.Empty, generated);
            AssertGeneratedCompilesCleanly(compilation, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.OnInit", "First.Init", "Second.Init", "Leaf.OnInit root=True own=True" }), generated);
        }

        [Test]
        public void TwoHandWrittenOverrides_OverGeneratedBase_BaseInitInOnInitIsKecs012() {
            const string source = ChainPrelude + @"
public partial class Root : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public void Run(World world) { }
}
public class First : Root {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}
public class Second : First {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}
public partial class Leaf : Second {
    [Pool] private ComponentPool<B> _b;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            // Up to 2.4.0: KECS006 and, with no Init generated for Leaf, CS0759 on its OnInit.
            Assert.That(diagnostics.Errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS012" }), generated);
            Assert.That(generated, Does.Contain("partial class Leaf"), "the class is still emitted next to KECS012");
            Assert.That(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty, generated);
        }

        [Test]
        public void HandWrittenOverride_OverGeneratedInitOfThe21Layout_IsChained() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    void IInitSystem.Init(World world, SharedData shared) { Log.Add(""Root.Explicit""); }
    public virtual void Init(World world, SharedData shared) { Log.Add(""Root.Virtual""); }
}
public partial class Middle : Root, IInitSystem {
    [Pool] private ComponentPool<A> _a;
    public bool MiddleReady => _a != null;
}
public class Between : Middle {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Between.Init""); }
}
public partial class Leaf : Between {
    [Pool] private ComponentPool<B> _b;
    partial void OnInit(World world, SharedData shared) { Log.Add(""Leaf.OnInit middle="" + MiddleReady + "" own="" + (_b != null)); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            // Between.Init overrides the Init generated for Middle (declared new, the interface maps to it), not
            // Root.Init as the compilation without the generated code has it. Up to 2.4.0: KECS006 on Leaf.
            Assert.That(diagnostics.All, Is.Empty, generated);
            AssertGeneratedCompilesCleanly(compilation, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Between.Init", "Leaf.OnInit middle=True own=True" }), generated);
        }

        [Test]
        public void HandWrittenOverride_OverGeneratedInitOfThe21Layout_OverloadAboveTheGeneratedClassTakesNothing() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    void IInitSystem.Init(World world, SharedData shared) { }
    public virtual void Init(World world, SharedData shared) { }
}
public class Helper : Root {
    public void Init(World world, object context) { }
}
public partial class Middle : Helper, IInitSystem {
    [Pool] private ComponentPool<A> _a;
    public bool MiddleReady => _a != null;
}
public class Between : Middle {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}
public partial class Leaf : Between {
    [Pool] private ComponentPool<B> _b;
    public bool LeafReady => _b != null;
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            // The generated base.Init of Leaf is looked up at Middle, which declares the Init that Between
            // overrides: the overload in Helper, above Middle, is never asked.
            Assert.That(diagnostics.All, Is.Empty, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Get(type, system, "MiddleReady"), Is.True);
            Assert.That(Get(type, system, "LeafReady"), Is.True);
        }

        [Test]
        public void HandWrittenOverride_OverGeneratedBaseWithItsOwnError_GetsNoSecondError() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    public virtual void Init(World world, SharedData shared) { }
    void IInitSystem.Init(World world, SharedData shared) { }
}
public partial class Middle : Root {
    [Pool] private ComponentPool<A> _a;
}
public class First : Middle {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}
public class Second : First {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}
public partial class OverOne : First {
    [Pool] private ComponentPool<B> _b;
}
public partial class OverTwo : Second {
    [Pool] private ComponentPool<B> _b;
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            var errors = diagnostics.Errors.ToList();
            // Up to 2.4.0 OverOne and OverTwo got a KECS006 of their own.
            Assert.That(errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS006" }), string.Join("\n", errors));
            Assert.That(errors[0].GetMessage(), Does.StartWith("Class 'Middle'"));
            Assert.That(generated, Is.Empty);
        }

        // ---- A listing class over a hand-written override of an Init that hides a generated one

        private const string HiddenGeneratedRoot = ChainPrelude + @"
public partial class Root : IRunSystem {
    public List<string> Log = new List<string>();
    [Pool] protected ComponentPool<A> _a;
    public bool RootReady => _a != null;
    public void Run(World world) { }
}
public class Hiding : Root {
    public new virtual void Init(World world, SharedData shared) { Log.Add(""Hiding.Init""); base.Init(world, shared); }
}
public class Between : Hiding {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Between.Init""); }
}";

        [Test]
        public void ListingClass_OverOverrideOfAnInitThatHidesAGeneratedOne_NeedsTheBaseInitCall() {
            const string source = HiddenGeneratedRoot + @"
public partial class Leaf : Between, IInitSystem {
    [Pool] private ComponentPool<B> _b;
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            var errors = diagnostics.Errors.ToList();
            // Up to 2.4.0 Leaf was chained to Between.Init without a word; whether Root's fields were filled
            // was left to Hiding.Init, which the generator does not read.
            Assert.That(errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS006" }), generated);
            string message = errors[0].GetMessage();
            Assert.That(message, Does.Contain("'Between.Init' overrides 'Hiding.Init', which does not implement IInitSystem.Init"));
            Assert.That(message, Does.Contain("a base above it has injected fields"));
            Assert.That(message, Does.EndWith("add that call"));
        }

        [Test]
        public void ListingClass_OverOverrideOfAnInitThatHidesAGeneratedOne_WorksInThe21Layout() {
            const string source = HiddenGeneratedRoot + @"
public partial class Leaf : Between, IInitSystem {
    [Pool] private ComponentPool<B> _b;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Leaf.OnInit root="" + RootReady + "" own="" + (_b != null)); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            // Up to 2.4.0: KECS012 (the class was chained, so the call was one too many).
            Assert.That(diagnostics.All, Is.Empty, generated);
            AssertGeneratedCompilesCleanly(compilation, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Hiding.Init", "Between.Init", "Leaf.OnInit root=True own=True" }), generated);
        }

        [Test]
        public void ListingClass_OverOverrideOfAnUnrelatedInit_WithNoInjectedFieldsAbove_IsStillChained() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    void IInitSystem.Init(World world, SharedData shared) { Log.Add(""Root.Explicit""); }
}
public class Hidden : Root {
    public virtual void Init(World world, SharedData shared) { Log.Add(""Hidden.Init""); }
}
public class Between : Hidden {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Between.Init""); }
}
public partial class Leaf : Between, IInitSystem {
    [Pool] private ComponentPool<B> _b;
    partial void OnInit(World world, SharedData shared) { Log.Add(""Leaf.OnInit own="" + (_b != null)); }
}
public partial class Calls : Between, IInitSystem {
    [Pool] private ComponentPool<B> _b;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            // Chained like a class over overrides of a public Init next to the explicit one: the interface maps
            // to the generated Init, which calls base.Init, so a base.Init written in the class is KECS012.
            var errors = diagnostics.Errors.ToList();
            Assert.That(errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS012" }), generated);
            Assert.That(errors[0].GetMessage(), Does.StartWith("Class 'Calls'"));
            Assert.That(generated, Does.Contain("partial class Leaf {").And.Contain("public override void Init"));
        }

        // ---- 2.1 layout: the base.Init call that an overload takes

        [Test]
        public void Layout21_BaseInitCallTakenByOverload_IsKecs006() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public void Init(World world, SharedData shared) { Log.Add(""Root.Init""); }
}
public class Helper : Root {
    public void Init(in World world, SharedData shared) { Log.Add(""Helper.Init""); }
}
public partial class Leaf : Helper, IInitSystem {
    [Pool] private ComponentPool<A> _a;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); }
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            var errors = diagnostics.Errors.ToList();
            // Up to 2.4.0 this compiled, and Root.Init, the Init the runner used to reach, never ran.
            Assert.That(errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS006" }), generated);
            string message = errors[0].GetMessage();
            Assert.That(message, Does.Contain("'Root.Init' is not virtual"));
            Assert.That(message, Does.Contain("another Init overload, Helper.Init(in World, SharedData)"));
            Assert.That(message, Does.Contain("rename that overload"));
        }

        [TestCase("public void Init(World world, object context) { }", "Helper.Init(World, object)")]
        [TestCase("public void Init(World world, SharedData shared, int extra = 0) { }", "Helper.Init(World, SharedData, int)")]
        [TestCase("public void Init(World world, params SharedData[] shared) { }", "Helper.Init(World, params SharedData[])")]
        public void Layout21_BaseInitCallTakenByOverload_NamesTheOverload(string overload, string display) {
            string source = ChainPrelude + @"
public partial class Root : IRunSystem {
    [Pool] protected ComponentPool<B> _b;
    public void Run(World world) { }
}
public class Hidden : Root {
    public new void Init(World world, SharedData shared) { base.Init(world, shared); }
}
public class Helper : Hidden {
    " + overload + @"
}
public partial class Leaf : Helper, IInitSystem {
    [Pool] private ComponentPool<A> _a;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); }
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            var errors = diagnostics.Errors.ToList();
            Assert.That(errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS006" }), generated);
            Assert.That(errors[0].GetMessage(), Does.Contain("another Init overload, " + display));
        }

        [Test]
        public void Layout21_BaseInitCallNextToAnOverloadItDoesNotBindTo_Works() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public void Init(World world, SharedData shared) { Log.Add(""Root.Init""); }
}
public class Helper : Root {
    public void Init(World world, int seed) { Log.Add(""Helper.Init""); }
}
public partial class Leaf : Helper, IInitSystem {
    [Pool] private ComponentPool<A> _a;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Leaf.OnInit""); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.Init", "Leaf.OnInit" }), generated);
        }

        [Test]
        public void Layout21_OneBaseInitCallToTheBaseInitIsEnough() {
            const string source = ChainPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public void Init(World world, SharedData shared) { Log.Add(""Root.Init""); }
    public void Init(World world, int seed) { Log.Add(""Root.Seed""); }
}
public partial class Leaf : Root, IInitSystem {
    [Pool] private ComponentPool<A> _a;
    partial void OnInit(World world, SharedData shared) { base.Init(world, 3); base.Init(world, shared); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Root.Seed", "Root.Init" }), generated);
        }

        [Test]
        public void AbstractBaseInit_BaseInitCallToAnOverloadOfAClassBetween_IsAllowed() {
            const string source = ChainPrelude + @"
public abstract class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public abstract void Init(World world, SharedData shared);
}
public abstract class Helper : Root {
    public void Init(World world, object context) { Log.Add(""Helper.Init""); }
}
public partial class Leaf : Helper {
    [Pool] private ComponentPool<A> _a;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Leaf.OnInit own="" + (_a != null)); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            // An abstract Init has no body that the call could have been meant for: nothing is skipped, the
            // class calls a helper of its base, and the generated override has no base.Init of its own.
            Assert.That(diagnostics.All, Is.Empty, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Helper.Init", "Leaf.OnInit own=True" }), generated);
        }

        // ---- A filter attribute the compiler cannot bind

        private const string GoodAndPrelude = ChainPrelude + @"
public partial class Good : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public bool Ready => _a != null;
    partial void OnInit(World world, SharedData shared) { }
    public void Run(World world) { }
}
";

        private static string[] CompileErrorIds(Compilation compilation) {
            return compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct().OrderBy(id => id).ToArray();
        }

        [TestCase("[Inc(typeof(Postion))] private Filter _f;", ".Inc<Postion>()")]
        [TestCase("[Inc(typeof(A), typeof(Postion))] [Exc(typeof(Missing))] private Filter _f;", ".Inc<global::A>().Inc<Postion>().Exc<Missing>()")]
        [TestCase("[Any(typeof(Postion), typeof(A))] private Filter _f;", ".Any<Postion>().Any<global::A>()")]
        [TestCase("[Inc(typeof(A))] [Exc(typeof(Postion))] private Filter _f;", ".Inc<global::A>().Exc<Postion>()")]
        [TestCase("[Inc(new[] { typeof(Postion) })] private Filter _f;", ".Inc<Postion>()")]
        public void UnresolvedFilterType_InAnyForm_DoesNotStopTheGenerator(string field, string expectedCall) {
            string source = GoodAndPrelude + @"
public partial class Typo : IRunSystem {
    " + field + @"
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            // Up to 2.4.0 the params form threw (InvalidOperationException: TypedConstant is not an array), the
            // compiler dropped the generator with CS8785 and Good lost its Init as well.
            Assert.That(diagnostics.All.Select(d => d.Id), Is.Empty, "no generator diagnostic, neither CS8785 nor KECS: " + string.Join("; ", diagnostics.All));
            Assert.That(generated, Does.Contain("partial class Good"), "the other systems keep their Init");
            Assert.That(generated, Does.Contain(expectedCall), "the filter is written with the name as given: the type may come from another generator");
            Assert.That(CompileErrorIds(compilation), Is.EqualTo(new[] { "CS0246" }), "only the compiler's own error about the unknown type is left");
        }

        [TestCase("[Inc(typeof(] private Filter _f;")]
        [TestCase("[Inc(typeof())] private Filter _f;")]
        [TestCase("[Inc(Postion)] private Filter _f;")]
        [TestCase("[Inc(typeof(A), 5)] private Filter _f;")]
        [TestCase("[Inc(typeof(A)), Exc(nameof(Postion))] private Filter _f;")]
        [TestCase("[Shared(new[] { \"a\" })] private Cfg _c;")]
        [TestCase("[Shared(Missing.Key)] private Cfg _c;")]
        public void BrokenAttributeArguments_DoNotStopTheGenerator(string field) {
            string source = GoodAndPrelude + @"
public class Cfg { }
public partial class Broken : IRunSystem {
    " + field + @"
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All.Select(d => d.Id), Has.None.EqualTo("CS8785"), string.Join("; ", diagnostics.All));
            Assert.That(diagnostics.All.Select(d => d.Id), Has.None.EqualTo("KECS020"), string.Join("; ", diagnostics.All));
            Assert.That(generated, Does.Contain("partial class Good"), "the other systems keep their Init");
            Assert.That(CompileErrorIds(compilation), Is.Not.Empty, "the compiler reports the attribute");
        }

        [Test]
        public void UnresolvedFilterType_AddedByAnotherGeneratorLater_Works() {
            string source = GoodAndPrelude + @"
public partial class Late : IRunSystem {
    [Inc(typeof(A), typeof(GeneratedComponent))] [Exc(typeof(GeneratedOther))] private Filter _f;
    public bool Ready => _f != null;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var options = (Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)compilation.SyntaxTrees.First().Options;
            var withLate = compilation.AddSyntaxTrees(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                "public struct GeneratedComponent : KenseiECS.IComponent { } public struct GeneratedOther : KenseiECS.IComponent { }", options));
            var (type, system) = InitSystem(Emit(withLate), "Late");
            Assert.That(Get(type, system, "Ready"), Is.True);
        }

        // ---- The safety net: one class the generator fails on does not take the others with it

        private static void SetFault(Predicate<string> fault) {
            var field = typeof(SystemInjectionGenerator).GetField("s_faultForTests", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(field, Is.Not.Null, "the generator keeps its test fault hook in s_faultForTests");
            field!.SetValue(null, fault);
        }

        [TestCase("plan")]
        [TestCase("emit")]
        public void ExceptionOnOneClass_IsKecs020_AndTheOthersAreGenerated(string stage) {
            const string source = GoodAndPrelude + @"
public partial class Faulty : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public void Run(World world) { }
}
public partial class OverFaulty : Faulty {
    [Pool] private ComponentPool<B> _b;
}";
            SetFault(name => name == stage + ":Faulty");
            try {
                var (_, diagnostics, generated) = RunGenerator(source);
                var all = diagnostics.All.ToList();
                Assert.That(all.Select(d => d.Id), Is.EqualTo(new[] { "KECS020" }), "one error on the class, no CS8785: " + string.Join("; ", all));
                Assert.That(all[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
                Assert.That(all[0].GetMessage(), Does.StartWith("Class 'Faulty' gets no generated Init").And.Contain("InvalidOperationException"));
                Assert.That(generated, Does.Contain("partial class Good"), "the other systems keep their Init");
                Assert.That(generated, Does.Not.Contain("partial class Faulty"));
                if (stage == "plan") {
                    Assert.That(generated, Does.Not.Contain("partial class OverFaulty"), "a class derived from the failed one is left out without a second error");
                }
            } finally {
                SetFault(null);
            }
        }

        // ---- Names the generated members need

        [Test]
        public void TypeParameterNamedInit_IsKecs018() {
            const string source = ChainPrelude + @"
public partial class Generic<Init> : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            var errors = diagnostics.Errors.ToList();
            // Up to 2.4.0 (and without this check): CS0102 in the generated file.
            Assert.That(errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS018" }), generated);
            Assert.That(errors[0].GetMessage(), Does.Contain("it has a type parameter named Init").And.Contain("rename the type parameter"));
            Assert.That(generated, Is.Empty);
            Assert.That(CompileErrorIds(compilation), Has.None.EqualTo("CS0102"));
        }

        [Test]
        public void TypeParameterNamedOnInit_GetsInitWithoutTheHook() {
            const string source = ChainPrelude + @"
public partial class Generic<OnInit> : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public bool Ready => _a != null;
    public void Run(World world) { }
}
public class Closed : Generic<int> { }";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            Assert.That(generated, Does.Not.Contain("OnInit("));
            var (type, system) = InitSystem(Emit(compilation), "Closed");
            Assert.That(Get(type, system, "Ready"), Is.True);
        }

        [TestCase("[Inc(typeof(W<(int a, int b)>))] [Exc(typeof(W<(int x, int y)>))]")]
        [TestCase("[Inc(typeof(W<(int, int)>))] [Exc(typeof(W<(int x, int y)>))]")]
        [TestCase("[Any(typeof(W<W<(int a, string b)>>), typeof(A))] [Exc(typeof(W<W<(int, string)>>))]")]
        public void SameTypeUnderOtherTupleNames_InIncAndExc_IsKecs019(string attributes) {
            string source = ChainPrelude + @"
public partial class Tuples : IRunSystem {
    " + attributes + @" private Filter _f;
    public void Run(World world) { }
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            // The tuple element names exist only for the compiler: at run time both are one type, and
            // FilterBuilder.End throws. Without the check the build went through.
            Assert.That(diagnostics.Errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS019" }), generated);
        }

        [Test]
        public void DifferentTupleTypes_InIncAndExc_AreFine() {
            const string source = ChainPrelude + @"
public partial class Tuples : IRunSystem {
    [Inc(typeof(W<(int a, int b)>))] [Exc(typeof(W<(int a, long b)>), typeof(W<(int, int, int)>))] private Filter _f;
    public bool Ready => _f != null;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var (type, system) = InitSystem(Emit(compilation), "Tuples");
            Assert.That(Get(type, system, "Ready"), Is.True);
        }

        // ---- Attributes written through a using alias: recognised from 2.5.0, so these now get the errors of any
        // class with injected fields. The messages must say what to do.

        [Test]
        public void AliasedAttribute_NextToHandWrittenInit_IsKecs002WithTheRemedy() {
            const string source = @"
using KenseiECS;
using Inject = KenseiECS.PoolAttribute;
public struct A : IComponent { }
public partial class S : IRunSystem, IInitSystem {
    [Inject] private ComponentPool<A> _p;
    public void Init(World world, SharedData shared) { _p = world.Pool<A>(); }
    public void Run(World world) { }
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            var errors = diagnostics.Errors.ToList();
            Assert.That(errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS002" }), generated);
            Assert.That(errors[0].GetMessage(), Does.Contain("remove Init and put custom setup into 'partial void OnInit(World world, SharedData shared)'"));
        }

        [Test]
        public void AliasedAttribute_NextToMemberNamedInit_IsKecs018WithTheRemedy() {
            const string source = @"
using KenseiECS;
using Inject = KenseiECS.PoolAttribute;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [Inject] private ComponentPool<A> _p;
    public bool Init;
    public void Run(World world) { }
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            var errors = diagnostics.Errors.ToList();
            Assert.That(errors.Select(d => d.Id), Is.EqualTo(new[] { "KECS018" }), generated);
            Assert.That(errors[0].GetMessage(), Does.Contain("it declares a field named Init").And.Contain("rename the field"));
        }
    }
}
