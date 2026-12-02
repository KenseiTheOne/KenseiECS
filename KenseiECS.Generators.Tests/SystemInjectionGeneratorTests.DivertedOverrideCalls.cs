using System.Linq;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace KenseiECS.Generators.Tests {
    // A hand-written override of a generated Init whose base.Init call C# binds to another Init overload: the
    // override looks right, the generated Init never runs and the injected fields stay null. Up to 2.4.0 nothing
    // was said (KECS013 only looked for a base.Init in the class); the stand found it against the 2.1 tree, which
    // rejected every override of a generated Init.
    public partial class SystemInjectionGeneratorTests {
        private const string DivertedPrelude = @"
using System.Collections.Generic;
using KenseiECS;
public struct A : IComponent { }
public struct B : IComponent { }
";

        private static Diagnostic AssertDivertedCallReported(string source, string leaf, string generatedBase, string overload) {
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.Errors, Is.Empty, generated);
            var reported = diagnostics.All.Where(d => d.Id == "KECS013").ToList();
            Assert.That(reported, Has.Count.EqualTo(1), "the base.Init call that an overload takes must be reported: " + string.Join("; ", diagnostics.All) + "\n" + generated);
            Assert.That(reported[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
            var userTree = compilation.SyntaxTrees.First();
            Assert.That(reported[0].Location.SourceTree, Is.SameAs(userTree));
            Assert.That(userTree.GetText().ToString(reported[0].Location.SourceSpan), Is.EqualTo("base.Init"), "KECS013 must point at the call that goes elsewhere");
            Assert.That(reported[0].GetMessage(), Does.Contain($"'{leaf}'").And.Contain($"'{generatedBase}'").And.Contain(overload), reported[0].GetMessage());
            AssertGeneratedCompilesCleanly(compilation, generated);
            return reported[0];
        }

        // ---- The overload sits in the generated base itself, whose Init is an override

        // C# looks an override up at the class that first declares the method (Root), so the overload declared in
        // Base, a more derived class, takes the call although Base.Init(World, SharedData) is in the same class.
        [Test]
        public void HandWrittenOverride_BaseInitTakenByOverloadOfTheGeneratedBase_ReportsKECS013() {
            const string source = DivertedPrelude + @"
public class Root : IInitSystem {
    public List<string> Log = new List<string>();
    public virtual void Init(World world, SharedData shared) { Log.Add(""Root.Init""); }
}
public partial class Base : Root {
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    public void Init(World world, SharedData shared, int extra = 0) { Log.Add(""Base.overload""); }
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Leaf.Init""); }
}";
            var diagnostic = AssertDivertedCallReported(source, "Leaf", "Base", "Base.Init(World, SharedData, int)");
            Assert.That(diagnostic.GetMessage(), Does.Contain("rename that overload"));

            // What the warning is about: the program builds, and the fields of Base stay null.
            var (compilation, _, generated) = RunGenerator(source);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Base.overload", "Leaf.Init" }), generated);
            Assert.That(Get(type, system, "HasPool"), Is.False, "the generated Init of Base never ran");
        }

        [TestCase("public void Init(World world, SharedData shared, int extra = 0) { }", "Base.Init(World, SharedData, int)")]
        [TestCase("public void Init(World world, params SharedData[] shared) { }", "Base.Init(World, params SharedData[])")]
        [TestCase("public void Init(World world, object context) { }", "Base.Init(World, object)")]
        [TestCase("public void Init(in World world, SharedData shared) { }", "Base.Init(in World, SharedData)")]
        [TestCase("public void Init<T>(World world, T context) { }", "Base.Init<SharedData>(World, SharedData)")]
        public void HandWrittenOverride_BaseInitTakenByOverloadOfTheGeneratedBase_NamesTheOverload(string overload, string display) {
            string source = DivertedPrelude + @"
public abstract class Root : IInitSystem {
    public abstract void Init(World world, SharedData shared);
}
public partial class Base : Root {
    [Pool] private ComponentPool<A> _a;
    " + overload + @"
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}";
            AssertDivertedCallReported(source, "Leaf", "Base", display);
        }

        [Test]
        public void HandWrittenOverride_BaseInitTakenByOverloadOfAGenericGeneratedBase_ReportsKECS013() {
            const string source = DivertedPrelude + @"
public class Root : IInitSystem {
    public virtual void Init(World world, SharedData shared) { }
}
public partial class PoolSystem<T> : Root where T : struct, IComponent {
    [Pool] protected ComponentPool<T> _pool;
    public void Init(World world, SharedData shared, int extra = 0) { }
}
public class Leaf : PoolSystem<A> {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}";
            AssertDivertedCallReported(source, "Leaf", "PoolSystem", "PoolSystem<A>.Init(World, SharedData, int)");
        }

        // ---- The overload sits in a hand-written class between the override and the generated base

        [TestCase("public void Init(World world, SharedData shared, int extra = 0) { }", "Mid.Init(World, SharedData, int)")]
        [TestCase("public void Init(World world, params SharedData[] shared) { }", "Mid.Init(World, params SharedData[])")]
        [TestCase("public void Init(World world, object context) { }", "Mid.Init(World, object)")]
        [TestCase("public void Init(in World world, SharedData shared) { }", "Mid.Init(in World, SharedData)")]
        public void HandWrittenOverride_BaseInitTakenByOverloadOfAClassBetween_ReportsKECS013(string overload, string display) {
            string source = DivertedPrelude + @"
public partial class Root : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    public void Run(World world) { }
}
public class Mid : Root {
    " + overload + @"
}
public class Leaf : Mid {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}";
            AssertDivertedCallReported(source, "Leaf", "Root", display);
        }

        // C# sees the override in Mid at the class that first declares Init (Root), below Helper: the overload of
        // Helper takes the call of Leaf as well, which never reaches Mid.Init.
        [Test]
        public void HandWrittenOverride_ThroughOverridingIntermediate_BaseInitTakenByOverload_ReportsKECS013OnEveryOverride() {
            const string source = DivertedPrelude + @"
public partial class Root : IRunSystem {
    public List<string> Log = new List<string>();
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    public void Run(World world) { }
}
public class Helper : Root {
    public void Init(World world, object context) { Log.Add(""Helper.overload""); }
}
public class Mid : Helper {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Mid.Init""); }
}
public class Leaf : Mid {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Leaf.Init""); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            var reported = diagnostics.All.Where(d => d.Id == "KECS013").ToList();
            Assert.That(reported, Has.Count.EqualTo(2), string.Join("; ", diagnostics.All) + "\n" + generated);
            Assert.That(reported.Select(d => d.GetMessage()), Has.Some.Contain("'Mid'").And.Some.Contain("'Leaf'"));
            Assert.That(reported.Select(d => d.GetMessage()), Has.All.Contain("'Root'").And.All.Contain("Helper.Init(World, object)"));
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Helper.overload", "Leaf.Init" }), generated);
            Assert.That(Get(type, system, "HasPool"), Is.False);
        }

        [Test]
        public void HandWrittenOverride_OfGeneratedBaseInOtherAssembly_BaseInitTakenByItsOverload_ReportsKECS013() {
            const string lib = @"
using KenseiECS;
namespace Lib {
    public struct A : IComponent { }
    public class Root : IInitSystem {
        public virtual void Init(World world, SharedData shared) { }
    }
    public partial class Base : Root {
        [Pool] protected ComponentPool<A> PoolA;
        public void Init(World world, SharedData shared, int extra = 0) { }
    }
}";
            var library = CompileLibrary(lib);
            const string source = @"
using KenseiECS;
public class Leaf : Lib.Base {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}";
            var (_, diagnostics, _) = RunGeneratorWithLibrary(source, library);
            var reported = diagnostics.All.Where(d => d.Id == "KECS013").ToList();
            Assert.That(reported, Has.Count.EqualTo(1), string.Join("; ", diagnostics.All));
            Assert.That(reported[0].GetMessage(), Does.Contain("'Leaf'").And.Contain("'Base'").And.Contain("Base.Init(World, SharedData, int)"));
        }

        // ---- Other ways to write the override and the call

        // An optional parameter in the override changes neither its signature nor what base.Init binds to.
        [Test]
        public void HandWrittenOverride_WithAnOptionalParameter_BaseInitTakenByOverload_ReportsKECS013() {
            const string source = DivertedPrelude + @"
public class Root : IInitSystem {
    public virtual void Init(World world, SharedData shared) { }
}
public partial class Base : Root {
    [Pool] private ComponentPool<A> _a;
    public void Init(World world, SharedData shared, int extra = 0) { }
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared = null) { base.Init(world, shared); }
}";
            AssertDivertedCallReported(source, "Leaf", "Base", "Base.Init(World, SharedData, int)");
        }

        // A call written for another overload (other arity) is not the call the generated Init needs either.
        [TestCase("base.Init(world, shared, 1);", "Base.Init(World, SharedData, int)")]
        [TestCase("base.Init(world);", "Base.Init(World)")]
        [TestCase("base.Init(extra: 2, shared: shared, world: world);", "Base.Init(World, SharedData, int)")]
        public void HandWrittenOverride_CallingOnlyAnotherOverload_ReportsKECS013(string call, string display) {
            string source = DivertedPrelude + @"
public partial class Base : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    public void Init(World world, SharedData shared, int extra) { }
    public void Init(World world) { }
    public void Run(World world) { }
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared) { " + call + @" }
}";
            var diagnostic = AssertDivertedCallReported(source, "Leaf", "Base", display);
            Assert.That(diagnostic.GetMessage(), Does.Contain("call base.Init(world, shared)"));
        }

        // ---- Calls that arrive: no warning, and the fields are filled

        private static void AssertBaseInitArrives(string source, string leaf = "Leaf") {
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            AssertGeneratedCompilesCleanly(compilation, generated);
            var (type, system) = InitSystem(Emit(compilation), leaf);
            Assert.That(Get(type, system, "HasPool"), Is.True, "the generated Init must have run: " + generated);
        }

        // The generated Init is the first declaration here, so it is looked up in the class of the overload and wins
        // as the better match. The compilation the generator sees has no generated Init yet and binds the call to
        // the overload: the answer must come from the code as it will be compiled.
        [TestCase("public void Init(World world, SharedData shared, int extra = 0) { }")]
        [TestCase("public void Init(World world, params SharedData[] shared) { }")]
        [TestCase("public void Init(World world, object context) { }")]
        [TestCase("public void Init(in World world, SharedData shared) { }")]
        [TestCase("public void Init<T>(World world, T context) { }")]
        public void HandWrittenOverride_OverloadNextToTheGeneratedFirstDeclaration_IsNotKECS013(string overload) {
            AssertBaseInitArrives(DivertedPrelude + @"
public partial class Base : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    " + overload + @"
    public void Run(World world) { }
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}");
        }

        // An overload above the generated first declaration loses to it as well.
        [Test]
        public void HandWrittenOverride_OverloadAboveTheGeneratedFirstDeclaration_IsNotKECS013() {
            AssertBaseInitArrives(DivertedPrelude + @"
public class Helper {
    public void Init(World world, object context) { }
}
public partial class Base : Helper, IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    public void Run(World world) { }
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}");
        }

        [TestCase("public void Init(World world, SharedData shared, int extra) { }")]
        [TestCase("public void Init(World world, int seed) { }")]
        [TestCase("protected void Init<T>(World world, SharedData shared) { }")]
        [TestCase("private void Init(World world, object context) { }")]
        public void HandWrittenOverride_OverloadThatDoesNotTakeTheCall_IsNotKECS013(string overload) {
            AssertBaseInitArrives(DivertedPrelude + @"
public class Root : IInitSystem {
    public virtual void Init(World world, SharedData shared) { }
}
public partial class Base : Root {
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    " + overload + @"
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}");
        }

        // One call that arrives is enough, as in the 2.1 layout.
        [Test]
        public void HandWrittenOverride_OneBaseInitCallToTheGeneratedInitIsEnough() {
            AssertBaseInitArrives(DivertedPrelude + @"
public partial class Base : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    public void Init(World world, int seed) { }
    public void Run(World world) { }
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared) { base.Init(world, 7); base.Init(world, shared); }
}");
        }

        // A hand-written `new Init` between that calls its base: the override overrides that Init, which is the
        // program's own code, and the chain reaches the generated one through it.
        [Test]
        public void HandWrittenOverride_OfANewInitThatForwards_IsNotKECS013() {
            AssertBaseInitArrives(DivertedPrelude + @"
public partial class Base : IRunSystem {
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    public void Run(World world) { }
}
public class Mid : Base, IInitSystem {
    public new virtual void Init(World world, SharedData shared) { base.Init(world, shared); }
}
public class Leaf : Mid {
    public override void Init(World world, SharedData shared) { base.Init(world, shared); }
}");
        }

        // base.Init named but not called (a delegate): what it runs is not judged.
        [Test]
        public void HandWrittenOverride_BaseInitAsAMethodGroup_IsNotJudged() {
            const string source = DivertedPrelude + @"
public class Root : IInitSystem {
    public virtual void Init(World world, SharedData shared) { }
}
public partial class Base : Root {
    [Pool] private ComponentPool<A> _a;
    public void Init(World world, SharedData shared, int extra = 0) { }
}
public class Leaf : Base {
    public override void Init(World world, SharedData shared) { System.Action<World, SharedData> call = base.Init; call(world, shared); }
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
        }

        // ---- The 2.1 layout over a hand-written override of a generated Init

        // Leaf cannot override the sealed Mid.Init, so it is the 2.1 layout and its OnInit calls base.Init. The
        // compilation the generator sees binds that call to Mid.Init(World, SharedData), the better match in Mid;
        // the compiler will look that override up at Root, where the generated Init is declared, and give the call
        // to the overload in Mid. Up to 2.4.0 nothing was said and the fields of Root stayed null.
        [Test]
        public void Layout21_OverSealedOverrideOfAGeneratedInit_BaseInitCallTakenByOverloadNextToIt_IsKecs006() {
            const string source = DivertedPrelude + @"
public partial class Root : IRunSystem {
    public List<string> Log = new List<string>();
    [Pool] private ComponentPool<A> _a;
    public void Run(World world) { }
}
public class Mid : Root {
    public sealed override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Mid.Init""); }
    public void Init(World world, object context) { Log.Add(""Mid.overload""); }
}
public partial class Leaf : Mid, IInitSystem {
    [Pool] private ComponentPool<B> _b;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); }
}";
            var diagnostic = AssertReportedOnUserCode(source, "KECS006", "Leaf");
            Assert.That(diagnostic.GetMessage(), Does.Contain("goes to another Init overload, Mid.Init(World, object)").And.Contain("rename that overload"));
        }

        [Test]
        public void Layout21_OverSealedOverrideOfAGeneratedInit_WithoutAnOverload_Works() {
            const string source = DivertedPrelude + @"
public partial class Root : IRunSystem {
    public List<string> Log = new List<string>();
    [Pool] private ComponentPool<A> _a;
    public bool HasPool => _a != null;
    public void Run(World world) { }
}
public class Mid : Root {
    public sealed override void Init(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Mid.Init""); }
    public void Init(World world, int seed) { Log.Add(""Mid.overload""); }
}
public partial class Leaf : Mid, IInitSystem {
    [Pool] private ComponentPool<B> _b;
    partial void OnInit(World world, SharedData shared) { base.Init(world, shared); Log.Add(""Leaf.OnInit""); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, generated);
            var (type, system) = InitSystem(Emit(compilation), "Leaf");
            Assert.That(Log(type, system), Is.EqualTo(new[] { "Mid.Init", "Leaf.OnInit" }), generated);
            Assert.That(Get(type, system, "HasPool"), Is.True);
        }

        // ---- The same overload under a generated class is an error, as before

        [Test]
        public void GeneratedLeaf_OverGeneratedOverrideWithItsOwnOverload_ReportsKECS006() {
            const string source = DivertedPrelude + @"
public class Root : IInitSystem {
    public virtual void Init(World world, SharedData shared) { }
}
public partial class Base : Root {
    [Pool] private ComponentPool<A> _a;
    public void Init(World world, SharedData shared, int extra = 0) { }
}
public partial class Leaf : Base {
    [Pool] private ComponentPool<B> _b;
}";
            var diagnostic = AssertReportedOnUserCode(source, "KECS006", "Leaf");
            Assert.That(diagnostic.GetMessage(), Does.Contain("'Base' declares another Init overload").And.Contain("rename it"));
        }
    }
}
