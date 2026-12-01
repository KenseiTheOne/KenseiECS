using System.Linq;
using KenseiECS.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace KenseiECS.Generators.Tests {
    // Classes for which 2.4.0 generated code that did not compile, or a filter that threw only at run time:
    // a file-local system or component type, a member named Init next to the generated Init, an injection
    // attribute on the backing field of an event, and a type both required and excluded by one filter.
    public partial class SystemInjectionGeneratorTests {
        // ---- KECS017: file-local types (C# 11) cannot be seen from the generated file

        [Test]
        public void FileLocalSystem_ReportsKECS017() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
file partial class S : IRunSystem {
    [Pool] private ComponentPool<A> _p;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGeneratorCSharp11(source);
            var reported = AssertErrorOnUserCode(compilation, diagnostics, generated, "KECS017", "S");
            Assert.That(reported.GetMessage(), Does.Contain("'S'").And.Contain("'file'"));
            Assert.That(generated, Is.Empty, "a file-local class gets no generated Init");
        }

        [Test]
        public void SystemNestedInFileLocalType_ReportsKECS017() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
file partial class Outer {
    public partial class S : IRunSystem {
        [Pool] private ComponentPool<A> _p;
        public void Run(World world) { }
    }
}";
            var (compilation, diagnostics, generated) = RunGeneratorCSharp11(source);
            var reported = AssertErrorOnUserCode(compilation, diagnostics, generated, "KECS017", "S");
            Assert.That(reported.GetMessage(), Does.Contain("'S'").And.Contain("'Outer'"));
            Assert.That(generated, Is.Empty);
        }

        // A file-local component type in a filter attribute is allowed by the compiler (typeof in an attribute is not a
        // member signature), but the generated Inc<T>/Exc<T>/Any<T> in another file cannot name it.
        [TestCase("[Inc(typeof(Hit))]", "Inc")]
        [TestCase("[Inc(typeof(A))] [Exc(typeof(Hit))]", "Exc")]
        [TestCase("[Any(typeof(A), typeof(Hit))]", "Any")]
        public void FileLocalComponentInFilter_ReportsKECS017(string attributes, string kind) {
            string source = $@"
using KenseiECS;
public struct A : IComponent {{ }}
file struct Hit : IComponent {{ }}
public partial class S : IRunSystem {{
    {attributes} private Filter _f;
    [Pool] private ComponentPool<A> _p;
    public void Run(World world) {{ }}
}}";
            var (compilation, diagnostics, generated) = RunGeneratorCSharp11(source);
            var reported = AssertErrorOnUserCode(compilation, diagnostics, generated, "KECS017", "_f");
            Assert.That(reported.GetMessage(), Does.Contain("'_f'").And.Contain("'Hit'").And.Contain($"[{kind}]"));
            Assert.That(generated, Does.Not.Contain("Hit"));
        }

        // Only the types the generated code names count: a file-local helper elsewhere in the file is fine.
        [Test]
        public void FileLocalTypeNotNamedByTheGeneratedCode_IsNotKECS017() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
file static class Helper { public static int Value => 1; }
public partial class S : IRunSystem {
    [Pool] private ComponentPool<A> _p;
    public bool Injected => _p != null && Helper.Value == 1;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGeneratorCSharp11(source);
            AssertInjected(compilation, diagnostics, generated);
        }

        // ---- KECS018: a member named Init next to the generated Init

        [TestCase("public bool Init;", "field")]
        [TestCase("public const int Init = 0;", "field")]
        [TestCase("public int Init { get; set; }", "property")]
        [TestCase("public event System.Action Init;", "event")]
        [TestCase("public class Init { }", "nested type")]
        [TestCase("public delegate void Init();", "nested type")]
        public void MemberNamedInit_ReportsKECS018(string member, string kind) {
            string source = $@"
using KenseiECS;
public struct A : IComponent {{ }}
public partial class S : IRunSystem {{
    [Pool] private ComponentPool<A> _p;
    {member}
    public void Run(World world) {{ }}
}}";
            var (_, _, generated) = RunGenerator(source);
            var reported = AssertReportedOnUserCode(source, "KECS018", "Init");
            Assert.That(reported.GetMessage(), Does.Contain("'S'").And.Contain($"declares a {kind} named Init"));
            Assert.That(generated, Is.Empty, "the class gets no generated Init");
        }

        // The member may sit in another partial part of the class.
        [Test]
        public void MemberNamedInit_InAnotherPart_ReportsKECS018() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [Pool] private ComponentPool<A> _p;
    public void Run(World world) { }
}
public partial class S {
    public bool Init { get; set; }
}";
            AssertReportedOnUserCode(source, "KECS018", "Init");
        }

        // A member cannot have the name of its class (CS0542), so a class named Init cannot get the generated Init.
        [Test]
        public void ClassNamedInit_ReportsKECS018() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class Init : IRunSystem {
    [Pool] private ComponentPool<A> _p;
    public void Run(World world) { }
}";
            var (_, _, generated) = RunGenerator(source);
            var reported = AssertReportedOnUserCode(source, "KECS018", "Init");
            Assert.That(reported.GetMessage(), Does.Contain("'Init'").And.Contain("rename the class"));
            Assert.That(generated, Is.Empty);
        }

        // The generated partial OnInit would have the name of the class (CS0542); a class named OnInit gets its Init
        // without the hook (it cannot declare a method named OnInit anyway).
        [Test]
        public void ClassNamedOnInit_IsInjected() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class OnInit : IRunSystem {
    [Pool] private ComponentPool<A> _p;
    public bool Injected => _p != null;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertGeneratedCompilesCleanly(compilation, generated);
            AssertInjected(compilation, diagnostics, generated, "OnInit");
        }

        // A method named Init is an overload (or KECS002), not a collision; an inherited member named Init is KECS006.
        [Test]
        public void InitOverload_IsNotKECS018() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [Pool] private ComponentPool<A> _p;
    public void Init(int value) { }
    public bool Injected => _p != null;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertInjected(compilation, diagnostics, generated);
        }

        // ---- KECS015 on a field-like event

        [Test]
        public void AttributeOnEventBackingField_ReportsKECS015() {
            const string source = @"
using KenseiECS;
public partial class S : IRunSystem {
    [field: Pool] public event System.Action Changed;
    public void Run(World world) { Changed?.Invoke(); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            var reported = AssertWarningOnUserCode(compilation, diagnostics, "KECS015", "Changed");
            Assert.That(reported.GetMessage(), Does.Contain("Event 'Changed'").And.Contain("[field: Pool]"));
            Assert.That(generated, Is.Empty, "a class whose only attribute is on the backing field of an event gets no Init");
        }

        [Test]
        public void EventBackingFieldNextToField_ReportsKECS015_AndInjectsTheField() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class S : IRunSystem {
    [field: Shared] public event System.Action Changed;
    [Pool] private ComponentPool<A> _a;
    public bool Injected => _a != null;
    public void Run(World world) { Changed?.Invoke(); }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertWarningOnUserCode(compilation, diagnostics, "KECS015", "Changed");
            Assert.That(generated, Does.Not.Contain("Changed"));
            AssertGeneratedCompilesCleanly(compilation, generated);
            AssertInjected(compilation, diagnostics, generated, expectNoDiagnostics: false);
        }

        // ---- KECS019: one type both required (or an alternative) and excluded

        [TestCase("[Inc(typeof(A))] [Exc(typeof(A))]", "A", "Inc")]
        [TestCase("[Inc(typeof(A), typeof(B))] [Exc(typeof(C), typeof(B))]", "B", "Inc")]
        [TestCase("[Inc(typeof(A)), Exc(typeof(A))]", "A", "Inc")]
        [TestCase("[Any(typeof(A), typeof(B))] [Exc(typeof(B))]", "B", "Any")]
        [TestCase("[Inc(typeof(C))] [Any(typeof(A), typeof(B))] [Exc(typeof(A))]", "A", "Any")]
        public void SameTypeInIncOrAnyAndExc_ReportsKECS019(string attributes, string type, string kind) {
            string source = $@"
using KenseiECS;
public struct A : IComponent {{ }}
public struct B : IComponent {{ }}
public struct C : IComponent {{ }}
public partial class S : IRunSystem {{
    {attributes} private Filter _f;
    public void Run(World world) {{ }}
}}";
            var reported = AssertReportedOnUserCode(source, "KECS019", "_f");
            Assert.That(reported.GetMessage(), Does.Contain("'_f'").And.Contain($"'{type}'").And.Contain($"[{kind}] and [Exc]"));
        }

        // The runtime behaviour KECS019 stands for: the filter throws when it is built.
        [Test]
        public void SameTypeInIncAndExc_ThrowsWhenBuilt() {
            Assert.Throws<System.InvalidOperationException>(() => new World().Filter().Inc<Probe>().Exc<Probe>().End());
            Assert.Throws<System.InvalidOperationException>(() => new World().Filter().Any<Probe>().Exc<Probe>().End());
        }

        public struct Probe : IComponent { }

        // [Inc] and [Any] may share a type: End() drops it from Any.
        [Test]
        public void SameTypeInIncAndAny_IsNotKECS019() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public struct B : IComponent { }
public partial class S : IRunSystem {
    [Inc(typeof(A))] [Any(typeof(A), typeof(B))] private Filter _f;
    public bool Injected => _f != null;
    public void Run(World world) { }
}";
            var (compilation, diagnostics, generated) = RunGenerator(source);
            AssertInjected(compilation, diagnostics, generated);
        }

        // ---- The DLL in the package

        // Catches a packaged DLL that was not rebuilt after these changes.
        [Test]
        public void PackagedDll_ReportsCollisions() {
            const string source = @"
using KenseiECS;
public struct A : IComponent { }
public partial class S1 : IRunSystem {
    [Pool] private ComponentPool<A> _p;
    public bool Init;
    public void Run(World world) { }
}
public partial class S2 : IRunSystem {
    [Inc(typeof(A))] [Exc(typeof(A))] private Filter _f;
    [field: Pool] public event System.Action Changed;
    public void Run(World world) { Changed?.Invoke(); }
}";
            var (_, diagnostics, _) = RunGenerator(source, LoadPackagedGenerator());
            Assert.That(diagnostics.All.Select(d => d.Id).OrderBy(id => id), Is.EqualTo(new[] { "KECS015", "KECS018", "KECS019" }),
                "packaged DLL must be rebuilt from KenseiECS.Generators (Release) and copied to KenseiECS/Plugins: " + string.Join("; ", diagnostics.All));

            const string fileLocal = @"
using KenseiECS;
public struct A : IComponent { }
file partial class S : IRunSystem {
    [Pool] private ComponentPool<A> _p;
    public void Run(World world) { }
}";
            var (_, fileDiagnostics, _) = RunGeneratorCSharp11(fileLocal, LoadPackagedGenerator());
            Assert.That(fileDiagnostics.All.Select(d => d.Id), Is.EqualTo(new[] { "KECS017" }), string.Join("; ", fileDiagnostics.All));
        }

        private static (Compilation compilation, ImmutableArrayWrapper diagnostics, string generated) RunGeneratorCSharp11(string source, ISourceGenerator generator = null) {
            var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp11);
            var compilation = CreateCompilation(new[] { source }, parseOptions);
            var driver = CSharpGeneratorDriver.Create(new[] { generator ?? new SystemInjectionGenerator() }, parseOptions: parseOptions);
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
            string generated = string.Join("\n\n", output.SyntaxTrees.Skip(1).Select(t => t.ToString()));
            return (output, new ImmutableArrayWrapper(diagnostics), generated);
        }

        // One error with this id on the named declaration in the user's code, and no compile errors anywhere.
        private static Diagnostic AssertErrorOnUserCode(Compilation compilation, ImmutableArrayWrapper diagnostics, string generated, string id, string locationText) {
            var reported = diagnostics.All.Where(d => d.Id == id).ToList();
            Assert.That(reported, Has.Count.EqualTo(1), $"{id} must be reported once; got: " + string.Join("; ", diagnostics.All) + "\n" + generated);
            Assert.That(reported[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
            var userTree = compilation.SyntaxTrees.First();
            Assert.That(reported[0].Location.SourceTree, Is.SameAs(userTree), $"{id} must point at the user's source");
            Assert.That(userTree.GetText().ToString(reported[0].Location.SourceSpan), Is.EqualTo(locationText), $"{id} must point at the offending declaration");
            var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
            Assert.That(errors, Is.Empty, "the code must compile apart from the generator's error: " + generated);
            return reported[0];
        }
    }
}
