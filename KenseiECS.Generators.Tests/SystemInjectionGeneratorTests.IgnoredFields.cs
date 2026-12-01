using System;
using System.Collections.Generic;
using System.Linq;
using KenseiECS.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace KenseiECS.Generators.Tests {
    // Fields with an injection attribute that the generator used to leave out without a word
    // (2.4.0): attributes written through a using alias, static fields, backing fields of
    // auto-properties, two kinds of attribute on one field, and an unrelated Init overload that
    // was taken for a hand-written Init.
    public partial class SystemInjectionGeneratorTests {
        // ---- Attributes under another name

        [TestCase("using Req = KenseiECS.IncAttribute; using Inject = KenseiECS.PoolAttribute;", "Req", "Inject",
            TestName = "AliasedAttributes_AreInjected(using alias)")]
        [TestCase("using ReqAttribute = KenseiECS.IncAttribute; using InjectAttribute = KenseiECS.PoolAttribute;", "Req", "Inject",
            TestName = "AliasedAttributes_AreInjected(alias with the Attribute suffix, written without it)")]
        [TestCase("using Req = global::KenseiECS.IncAttribute; using Inject = global::KenseiECS.PoolAttribute;", "Req", "Inject",
            TestName = "AliasedAttributes_AreInjected(alias of a global:: name)")]
        [TestCase("using K = KenseiECS;", "K::Inc", "K::Pool",
            TestName = "AliasedAttributes_AreInjected(namespace alias with ::)")]
        [TestCase("using K = KenseiECS;", "K.Inc", "K.Pool",
            TestName = "AliasedAttributes_AreInjected(namespace alias with a dot)")]
        public void AliasedAttributes_AreInjected(string usings, string inc, string pool) {
            string source = $@"
using KenseiECS;
{usings}
public struct A : IComponent {{ }}
public partial class S : IRunSystem {{
    [{inc}(typeof(A))] private Filter _f;
    [{pool}] private ComponentPool<A> _p;
    public bool Injected => _f != null && _p != null;
    public void Run(World world) {{ }}
}}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertInjected(compilation, diagnostics, generated);
        }

        [Test]
        public void AliasDeclaredInsideNamespace_IsInjected() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
namespace Game {
    using Inject = KenseiECS.PoolAttribute;
    public partial class S : IRunSystem {
        [Inject] private ComponentPool<A> _p;
        public bool Injected => _p != null;
        public void Run(World world) { }
    }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertInjected(compilation, diagnostics, generated, "Game.S");
        }

        // The alias is in a file the generator visits after the one with the field.
        [Test]
        public void GlobalUsingAlias_InALaterFile_IsInjected() {
            string[] sources = {
                @"
using KenseiECS;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [Inject] private ComponentPool<A> _p;
    public bool Injected => _p != null;
    public void Run(World world) { }
}",
                "global using Inject = KenseiECS.PoolAttribute;"
            };
            var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp10);
            var compilation = CreateCompilation(sources, parseOptions);
            var driver = CSharpGeneratorDriver.Create(new ISourceGenerator[] { new SystemInjectionGenerator() }, parseOptions: parseOptions);
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
            string generated = string.Join("\n\n", output.SyntaxTrees.Skip(sources.Length).Select(t => t.ToString()));
            AssertInjected(output, new ImmutableArrayWrapper(diagnostics), generated);
        }

        // An alias makes the class a candidate by name only; the attribute class decides.
        [Test]
        public void AliasOfAnotherAttributeWithTheSameName_GeneratesNothing() {
            const string source = @"
using KenseiECS;
using Inject = Other.PoolAttribute;
namespace Other { public sealed class PoolAttribute : System.Attribute { } }
public partial class S : IRunSystem {
    [Inject] private object _p;
    public void Run(World world) { }
}";
            var (_, diagnostics, generated) = RunGenerator(source);
            Assert.That(diagnostics.All, Is.Empty, "an attribute that is not KenseiECS.PoolAttribute must not be reported");
            Assert.That(generated, Is.Empty, "an attribute that is not KenseiECS.PoolAttribute must not be injected");
        }

        // ---- KECS014: static fields

        [Test]
        public void StaticInjectedField_ReportsKECS014() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [Pool] private static ComponentPool<A> _p;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            var reported = AssertWarningOnUserCode(compilation, diagnostics, "KECS014", "_p");
            Assert.That(reported.GetMessage(), Does.Contain("'_p'").And.Contain("[Pool]").And.Contain("static"));
            Assert.That(generated, Is.Empty, "a class whose only injected field is static gets no Init");
        }

        [Test]
        public void StaticFieldNextToInstanceField_ReportsKECS014_AndInjectsTheInstanceField() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public struct B : IComponent { }
public partial class S : IRunSystem {
    [Inc(typeof(A))] private static Filter _shared;
    [Pool] private ComponentPool<B> _b;
    public bool Injected => _b != null && _shared == null;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            var reported = AssertWarningOnUserCode(compilation, diagnostics, "KECS014", "_shared");
            Assert.That(reported.GetMessage(), Does.Contain("[Inc]"));
            Assert.That(generated, Does.Not.Contain("_shared"), "the static field must not be assigned by Init");
            AssertInjected(compilation, diagnostics, generated, expectNoDiagnostics: false);
        }

        // Only the field is at fault: no KECS001 (not partial) or KECS010 (struct) on top of it.
        [TestCase("public static class Holder")]
        [TestCase("public struct Holder")]
        [TestCase("public class Holder")]
        public void StaticInjectedField_InATypeWithoutInjection_ReportsOnlyKECS014(string declaration) {
            string source = $@"
using KenseiECS;
public struct A : IComponent {{ }}
{declaration} {{
    [Pool] private static ComponentPool<A> _p;
}}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertWarningOnUserCode(compilation, diagnostics, "KECS014", "_p");
            Assert.That(diagnostics.All.Select(d => d.Id), Is.EqualTo(new[] { "KECS014" }));
            Assert.That(generated, Is.Empty);
        }

        // ---- KECS015: [field: ...] on an auto-property

        [Test]
        public void AttributeOnBackingField_ReportsKECS015() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [field: Pool] public ComponentPool<A> Positions { get; private set; }
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            var reported = AssertWarningOnUserCode(compilation, diagnostics, "KECS015", "Positions");
            Assert.That(reported.GetMessage(), Does.Contain("'Positions'").And.Contain("[field: Pool]"));
            Assert.That(generated, Is.Empty, "a class whose only attribute is on a backing field gets no Init");
        }

        // 2.4.0 emitted `this.<Positions>k__BackingField = ...`, which does not compile.
        [Test]
        public void BackingFieldNextToField_ReportsKECS015_AndInjectsTheField() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public struct B : IComponent { }
public partial class S : IRunSystem {
    [field: Pool] public ComponentPool<A> Positions { get; private set; }
    [Pool] private ComponentPool<B> _b;
    public bool Injected => _b != null && Positions == null;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertWarningOnUserCode(compilation, diagnostics, "KECS015", "Positions");
            Assert.That(generated, Does.Not.Contain("BackingField"));
            AssertGeneratedCompilesCleanly(compilation, generated);
            AssertInjected(compilation, diagnostics, generated, expectNoDiagnostics: false);
        }

        // ---- KECS016: two kinds of attribute on one field

        [TestCase("[Pool] [Shared] private ComponentPool<A> _x;", "Pool", "Shared")]
        [TestCase("[Shared] [Pool] private ComponentPool<A> _x;", "Pool", "Shared")]
        [TestCase("[Inc(typeof(A))] [Pool] private Filter _x;", "Inc", "Pool")]
        [TestCase("[Any(typeof(A))] [Group] private Filter _x;", "Any", "Group")]
        [TestCase("[Group] [Shared] private Group<A, B> _x;", "Group", "Shared")]
        public void TwoKindsOfAttributeOnOneField_ReportsKECS016(string field, string applied, string ignored) {
            string source = $@"
using KenseiECS;
public struct A : IComponent {{ }}
public struct B : IComponent {{ }}
public partial class S : IRunSystem {{
    {field}
    public bool Injected => _x != null;
    public void Run(World world) {{ }}
}}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            var reported = AssertWarningOnUserCode(compilation, diagnostics, "KECS016", "_x");
            Assert.That(reported.GetMessage(), Does.Contain($"[{applied}] is applied and [{ignored}] is ignored"));
            AssertInjected(compilation, diagnostics, generated, expectNoDiagnostics: false);
        }

        [Test]
        public void ThreeKindsOfAttributeOnOneField_ReportsEveryIgnoredOne() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [Inc(typeof(A))] [Pool] [Shared] private Filter _x;
    public void Run(World world) { }
}";
            var (_, diagnostics, _) = RunGenerator(source);
            var messages = diagnostics.All.Where(d => d.Id == "KECS016").Select(d => d.GetMessage()).ToList();
            Assert.That(messages, Has.Count.EqualTo(2), string.Join("; ", diagnostics.All));
            Assert.That(messages[0], Does.Contain("[Pool] is ignored"));
            Assert.That(messages[1], Does.Contain("[Shared] is ignored"));
        }

        // [Inc], [Exc] and [Any] describe one filter together.
        [Test]
        public void FilterAttributesTogether_AreNotKECS016() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public struct B : IComponent { }
public struct C : IComponent { }
public struct D : IComponent { }
public partial class S : IRunSystem {
    [Inc(typeof(A))] [Exc(typeof(B))] [Any(typeof(C), typeof(D))] private Filter _f;
    public bool Injected => _f != null;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertInjected(compilation, diagnostics, generated);
        }

        // ---- KECS002 is about Init(World, SharedData) only

        // 2.4.0 reported any Init with two parameters as a hand-written Init(World, SharedData)
        // and generated nothing for the class.
        [TestCase("public void Init(int a, int b) { }")]
        [TestCase("public void Init(World world, object context) { }")]
        [TestCase("public void Init(SharedData shared, World world) { }")]
        [TestCase("public void Init<T>(World world, SharedData shared) { }")]
        [TestCase("public void Init(ref World world, SharedData shared) { }")]
        public void InitOverloadWithAnotherSignature_IsNotKECS002(string overload) {
            string source = $@"
using KenseiECS;
public struct A : IComponent {{ }}
public partial class S : IRunSystem {{
    [Pool] private ComponentPool<A> _p;
    {overload}
    public bool Injected => _p != null;
    public void Run(World world) {{ }}
}}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertInjected(compilation, diagnostics, generated);
        }

        // These collide with the generated Init, whatever their modifiers or return type.
        [TestCase("public static void Init(World world, SharedData shared) { }")]
        [TestCase("public int Init(World world, SharedData shared) => 0;")]
        [TestCase("private void Init(World w, SharedData s) { }")]
        public void InitWithTheGeneratedSignature_IsStillKECS002(string init) {
            string source = $@"
using KenseiECS;
public struct A : IComponent {{ }}
public partial class S : IRunSystem {{
    [Pool] private ComponentPool<A> _p;
    {init}
    public void Run(World world) {{ }}
}}";
            AssertReportedOnUserCode(source, "KECS002", "Init");
        }

        // ---- The DLL in the package

        // Catches a packaged DLL that was not rebuilt after these changes.
        [Test]
        public void PackagedDll_ReportsIgnoredFields_AndFollowsAliases() {
            const string ignored = @"
using KenseiECS;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [Pool] private static ComponentPool<A> _static;
    [field: Pool] public ComponentPool<A> Property { get; private set; }
    [Pool] [Shared] private ComponentPool<A> _both;
    public void Init(int a, int b) { }
    public void Run(World world) { }
}";
            var (_, diagnostics, _) = RunGenerator(ignored, LoadPackagedGenerator());
            Assert.That(diagnostics.All.Select(d => d.Id).OrderBy(id => id), Is.EqualTo(new[] { "KECS014", "KECS015", "KECS016" }),
                "packaged DLL must be rebuilt from KenseiECS.Generators (Release) and copied to KenseiECS/Plugins: " + string.Join("; ", diagnostics.All));

            const string aliased = @"
using KenseiECS;
using Inject = KenseiECS.PoolAttribute;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [Inject] private ComponentPool<A> _p;
    public bool Injected => _p != null;
    public void Run(World world) { }
}";
            var (compilation, aliasDiagnostics, generated) = RunGenerator(aliased, LoadPackagedGenerator());
            AssertInjected(compilation, aliasDiagnostics, generated);
        }

        // The generator version is the package version (it used to be the default 1.0.0).
        [Test]
        public void GeneratorAssemblyVersion_IsThePackageVersion() {
            string dir = TestContext.CurrentContext.TestDirectory;
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "KenseiECS", "package.json"))) {
                dir = System.IO.Path.GetDirectoryName(dir);
            }
            Assert.That(dir, Is.Not.Null, "KenseiECS/package.json must be found above the test directory");
            string json = System.IO.File.ReadAllText(System.IO.Path.Combine(dir!, "KenseiECS", "package.json"));
            string packageVersion = System.Text.RegularExpressions.Regex.Match(json, "\"version\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
            Assert.That(packageVersion, Is.Not.Empty);

            foreach (var assembly in new[] { typeof(SystemInjectionGenerator).Assembly, LoadPackagedGenerator().GetType().Assembly }) {
                var informational = (System.Reflection.AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                    assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
                Assert.That(informational?.InformationalVersion, Is.EqualTo(packageVersion),
                    "the generator must carry the version of KenseiECS/package.json and no commit hash: " + assembly.Location);
                Assert.That(assembly.GetName().Version!.ToString(3), Is.EqualTo(packageVersion.Split('-')[0]));
            }
        }

        private static void AssertInjected(Compilation compilation, ImmutableArrayWrapper diagnostics, string generated, string typeName = "S", bool expectNoDiagnostics = true) {
            if (expectNoDiagnostics) {
                Assert.That(diagnostics.All, Is.Empty, "the generator must report nothing: " + generated);
            } else {
                Assert.That(diagnostics.Errors, Is.Empty, generated);
            }
            var assembly = Emit(compilation);
            var type = assembly.GetType(typeName)!;
            var system = (ISystem)Activator.CreateInstance(type)!;
            Assert.That(system, Is.InstanceOf<IInitSystem>(), "an Init must be generated for the class: " + generated);
            new SystemsRunner(new World()).Add(system).Init();
            Assert.That(type.GetProperty("Injected")!.GetValue(system), Is.True, "the generated Init must fill the fields: " + generated);
        }

        // One warning with this id, on the named declaration in the user's code, and no errors.
        private static Diagnostic AssertWarningOnUserCode(Compilation compilation, ImmutableArrayWrapper diagnostics, string id, string locationText) {
            Assert.That(diagnostics.Errors, Is.Empty, "no errors expected: " + string.Join("; ", diagnostics.All));
            var reported = diagnostics.All.Where(d => d.Id == id).ToList();
            Assert.That(reported, Has.Count.EqualTo(1), $"{id} must be reported once; got: " + string.Join("; ", diagnostics.All));
            Assert.That(reported[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
            var userTree = compilation.SyntaxTrees.First();
            Assert.That(reported[0].Location.SourceTree, Is.SameAs(userTree), $"{id} must point at the user's source");
            Assert.That(userTree.GetText().ToString(reported[0].Location.SourceSpan), Is.EqualTo(locationText), $"{id} must point at the offending declaration");
            return reported[0];
        }
    }
}
