using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Nexus.Core;
using Nexus.Editor;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace NexusBench
{
    // ─── Dedicated codegen fixtures ───
    // These live in the harness assembly so the (stubbed) AssemblyCatalog scan — which mirrors
    // the real editor predicate — discovers them exactly like game code inside Unity.

    public sealed class CodeGenDep { }

    /// <summary>Single public ctor → the generator must emit a constructor factory; readonly ctor state.</summary>
    public sealed class CodeGenTarget
    {
        public readonly CodeGenDep Dep;
        public CodeGenTarget(CodeGenDep dep) { Dep = dep; }
    }

    /// <summary>Two public ctors, one [Construct]-marked → the generator must pick the marked one.</summary>
    public sealed class CodeGenMulti
    {
        public readonly CodeGenDep Dep;
        public bool ParameterlessUsed;
        public CodeGenMulti() { ParameterlessUsed = true; }

        [Construct]
        public CodeGenMulti(CodeGenDep dep) { Dep = dep; }
    }

    /// <summary>Never bound: an [OptionalInject] member of this type must stay null instead of throwing.</summary>
    public sealed class CodeGenUnbound { }

    /// <summary>[Inject] field → the generator must emit an injector; the [OptionalInject] one must use TryResolve.</summary>
    public sealed class CodeGenInjected
    {
        [Inject] public CodeGenDep Dep;
        [OptionalInject] public CodeGenUnbound Missing;
    }

    /// <summary>[Inject] field + [PostConstruct]: a generated injector REPLACES the reflection
    /// member injection, and Injector.Inject must still run [PostConstruct] afterwards —
    /// regression for the silent-skip gap that would break on the AOT path.</summary>
    public sealed class CodeGenPostConstruct
    {
        [Inject] public CodeGenDep Dep;
        public bool PostRan;

        [PostConstruct]
        public void OnPostConstruct() => PostRan = Dep != null;
    }

    /// <summary>Single public ctor (factory-eligible) so the WithParameter override-vs-factory
    /// precedence can be proven through the ACTUAL generated binder output.</summary>
    public sealed class CodeGenOverride
    {
        public readonly CodeGenDep Dep;
        public CodeGenOverride(CodeGenDep dep) { Dep = dep; }
    }

    /// <summary>[Inject(Name)] on a field, a property (one optional) and a method parameter: the generated
    /// injector must resolve the named binding as the reflection path does (issue #81).</summary>
    public sealed class CodeGenNamed
    {
        [Inject(Name = "special")] public CodeGenDep Field;
        [Inject(Name = "special")] public CodeGenDep Property { get; private set; }
        [Inject(Name = "special"), OptionalInject] public CodeGenDep Optional { get; set; }
        public CodeGenDep FromMethod;

        [Inject]
        public void Take([Inject(Name = "special")] CodeGenDep dep) => FromMethod = dep;
    }

    /// <summary>Value-type ctor param → the generator must SKIP the factory (reflection handles it).</summary>
    public sealed class CodeGenSkippedValueParam
    {
        public readonly int Count;
        public readonly CodeGenDep Dep;
        public CodeGenSkippedValueParam(int count, CodeGenDep dep) { Count = count; Dep = dep; }
    }

    /// <summary>MonoBehaviour: Unity owns its instantiation, so a constructor factory (`new T()`) is never
    /// valid — but the [Inject] member must still get a generated injector.</summary>
    public sealed class CodeGenUnityBehaviour : UnityEngine.MonoBehaviour
    {
        [Inject] public CodeGenDep Dep;
    }

    /// <summary>ScriptableObject: created via ScriptableObject.CreateInstance, never `new`.</summary>
    public sealed class CodeGenUnityAsset : UnityEngine.ScriptableObject { }

    /// <summary>Mediator with a single public ctor: ViewBinder resolves mediators through DI, so the
    /// constructor factory must stay.</summary>
    public sealed class CodeGenMediator : Mediator<CodeGenDep>
    {
        public readonly CodeGenDep Dep;
        public CodeGenMediator(CodeGenDep dep) { Dep = dep; }
    }

    // CG16 (#290): constructors whose parameters the binder writes next to the factory and NexusDI compares at first use.
    public interface ICgSigDep { }
    public static class CgSigHolder { public sealed class Inner { } }
    public sealed class CgSigPlain { public CgSigPlain(ICgSigDep dep) { } }
    public sealed class CgSigNamed { public CgSigNamed([Inject("x")] ICgSigDep dep) { } }
    public sealed class CgSigOptional { public CgSigOptional([OptionalInject] ICgSigDep dep, ICgSigDep other = null) { } }
    public sealed class CgSigGeneric { public CgSigGeneric(IList<int> list) { } }
    public sealed class CgSigNested { public CgSigNested(CgSigHolder.Inner inner) { } }
    public sealed class CgSigMixed
    {
        public CgSigMixed(ICgSigDep a, [Inject("n")] ICgSigDep b, [OptionalInject, Inject("m")] ICgSigDep c, IList<int> d, CgSigHolder.Inner e, ICgSigDep f = null) { }
    }

    /// <summary>Created only through Activator (a convention lifecycle, an unbound AddSignalFilter type) and
    /// carrying no [Inject] member: link.xml must still keep them (issue #37).</summary>
    public sealed class CodeGenConventionLifecycle : IContextLifecycle
    {
        public void OnConfigure(IContextBuilder builder) { }
        public System.Threading.Tasks.ValueTask OnInitializeAsync(System.Threading.CancellationToken ct) => default;
        public System.Threading.Tasks.ValueTask OnStartAsync(System.Threading.CancellationToken ct) => default;
        public void OnDispose() { }
    }

    public struct CodeGenFilteredSignal { }

    public sealed class CodeGenUnboundFilter : ISignalFilter<CodeGenFilteredSignal>
    {
        public bool OnFilter(ref CodeGenFilteredSignal signal) => true;
    }

    /// <summary>Injection-hierarchy fixtures. CodeGenVisibleBase carries a PRIVATE [Inject]
    /// field (the chain walk must surface it and the generated injector must handle it via
    /// cached FieldInfo on the base type). CodeGenNonEmittableMember's [Inject] member type is
    /// INTERNAL (non-visible) — not referenceable from the generated binder (CS0122) — so the
    /// WHOLE injector must be skipped (all-or-nothing) and the reflection path must still
    /// inject the member. A public type cannot derive from a private nested base (CS0060), so
    /// the non-emittable case is exercised through the member type instead.</summary>
    public static class CodeGenHierarchy
    {
#pragma warning disable 0649 // [Inject] fields: assigned by injection at resolve time
        public class CodeGenVisibleBase
        {
            [Inject] private CodeGenDep _dep;
            public CodeGenDep ReadDep() => _dep;
        }

        public sealed class CodeGenDerivedWithVisibleBase : CodeGenVisibleBase { }

        internal sealed class InternalDep { }

        public sealed class CodeGenEmittableMember
        {
            [Inject] private CodeGenDep _dep;
            public bool HasDep => _dep != null;
        }

        public sealed class CodeGenNonEmittableMember
        {
            [Inject] private InternalDep _dep;
            public bool HasDep => _dep != null;
        }
#pragma warning restore 0649
    }

    /// <summary>CG10 (#191): a base class in another assembly than the type it serves. The source generator reads the harness as
    /// metadata, where a private setter and a private field are visible only when it imports every member.</summary>
    public abstract class ParityExternalBase
    {
#pragma warning disable 0649, 0169 // the generated injector writes _hidden; no source reads it
        [Inject] public CodeGenDep Dep { get; private set; }
        [Inject] private CodeGenDep _hidden;
#pragma warning restore 0649, 0169
    }

    /// <summary>
    /// Runs the REAL NexusCodeGenerator (editor code compiled into the harness with UnityEditor
    /// stubs), then compiles the emitted binder with Roslyn and boots it. This closes the gap
    /// the roadmap flags as an open acceptance gate ("Unity IL2CPP build doğrulaması"): the CF
    /// tests only prove the runtime factory mechanism, while this suite proves the codegen's
    /// OUTPUT is valid, compiling C# that actually wires NexusDI end to end.
    /// Runs LAST (after ServiceGraphSuite): the generated binder registers typed command
    /// dispatchers and injectors for every harness type, and CodeGenSuite resets them in
    /// teardown, so no other suite can observe the registration.
    /// </summary>
    public static partial class CodeGenSuite
    {
        private static int _failures;

        public static int Run()
        {
            _failures = 0;
            Console.WriteLine();
            Console.WriteLine("===============================================================================");
            Console.WriteLine("[CodeGen] REAL NexusCodeGenerator → EMITTED BINDER → ROSLYN COMPILE → BOOT");
            Console.WriteLine("===============================================================================");

            Test_Codegen_Emits_Compiles_And_Boots();
            Test_Naming_ArrayRanks_CompileAndBoot();
            Test_Naming_KeywordTypes_CompileAndBoot();
            Test_Naming_KeywordMembers_CompileAndBoot();
            Test_Naming_CacheCollisions_CompileAndBoot();
            Test_Naming_UnicodeSeparators_CompileAndBoot();
            Test_Naming_TopLevelCoreNamespace_CompileAndBoot();
            // Before CG2: CG2 deletes its stub's file, and an editor binder that names the stub's types no longer compiles.
            Test_Reflection_EditorBinder_SourceGenerator_Agree();
            Test_Generator_Emits_Compiles_And_Boots();
            Test_Codegen_Skips_Factories_For_UnityObjects();
            Test_ConstructorFactoryPolicy_Decisions();
            Test_GeneratedConstructorParameters_MatchTheRuntimeSignature();
            Test_LinkXml_Keeps_ActivatorCreatedTypes();
            Test_SourceGenerator_On_Writes_Only_LinkXml();
            Test_PackageAssemblies_Recognized_And_Preserved();
            Test_ArityOverloadImplementations_Preserved();
            // Last: they load an assembly named like a package, which every later scan would see.
            Test_Binders_Register_No_Package_Assembly_Type();
            Test_Binders_Name_No_BinderExcluded_Type();
            Test_Shipped_SourceGenerator_Matches_Source();
            Test_Binder_Leaves_Unknown_Conditions_To_Reflection();
            Test_Binder_Names_Only_Referenced_Assemblies();
            Test_SourceGenerator_Runs_Only_In_Game_Assemblies();
            // Last of all: with its fixture loaded every editor generation throws.
            Test_Unsettable_Inject_Members_Rejected();

            Console.WriteLine();
            Console.WriteLine(_failures == 0
                ? "[CodeGen] ALL CODEGEN TESTS PASSED ✓"
                : $"[CodeGen] {_failures} CODEGEN TEST(S) FAILED ✗");
            return _failures;
        }

        // ─── CG2: Roslyn Source Generator path ─────────────────────────────────
        // Source fixtures live in the GENERATOR'S CURRENT COMPILATION (the stub source tree),
        // which is the primary path in Unity (game asmdef = current compilation); the harness
        // assembly is a referenced "game assembly" (the secondary path). The same content gates
        // proven by CG1 (factory/[Construct]/injector/value-param skip/visibility/all-or-nothing/
        // WithParameter precedence) must hold for the generator's output, and that output must
        // compile and boot end to end.

        private const string GeneratorStubSource = @"
using Nexus.Core;
using NexusBench;

namespace NexusBench.CG2Source
{
    public sealed class SrcFixture
    {
        [Inject] public CodeGenDep Dep;
        public bool HasDep => Dep != null;
    }

    public sealed class SrcCtorTarget
    {
        public readonly CodeGenDep Dep;
        public SrcCtorTarget(CodeGenDep dep) { Dep = dep; }
    }

    public sealed class SrcValueCtor
    {
        public readonly int Count;
        public readonly CodeGenDep Dep;
        public SrcValueCtor(int count, CodeGenDep dep) { Count = count; Dep = dep; }
    }

    public sealed class SrcOverrideTarget
    {
        public readonly CodeGenDep Dep;
        public SrcOverrideTarget(CodeGenDep dep) { Dep = dep; }
    }

    // Chain-walk fixture IN THE CURRENT COMPILATION: the SG sees all members for source
    // types, so a public base with a private [Inject] field must produce an injector that
    // injects it (parity with the editor generator / CG1).
    public static class SrcHierarchy
    {
        public class SrcVisibleBase
        {
            [Inject] private CodeGenDep _dep;
            public CodeGenDep ReadDep() => _dep;
        }

        public sealed class SrcDerived : SrcVisibleBase { }
    }

    // A MonoBehaviour: Unity creates it, so no constructor factory, but its [Inject] member gets an injector (#249)
    public sealed class SrcView : UnityEngine.MonoBehaviour
    {
        [Inject] public CodeGenDep Dep;
    }

    // [PostConstruct] must run after the GENERATED injector (runtime guarantee).
    public sealed class SrcPostConstruct
    {
        [Inject] public CodeGenDep Dep;
        public bool PostRan;

        [PostConstruct]
        public void OnPostConstruct() => PostRan = Dep != null;
    }
}";

        private static void Test_Generator_Emits_Compiles_And_Boots()
        {
            bool ok = false;
            string detail;
            NexusDI container = null;
            // Dedicated scratch dir for the stub assembly (persisted so it loads via LoadFrom).
            string cg2Dir = Path.Combine(Program.TempRoot, "nexus-sg-cg2");
            try
            {
                // Clear stale factories/injectors so the generated binder is authoritative.
                NexusRuntime.Reset();
                NexusDI.ClearGeneratedRegistrations();

                // 1) Compile + load the stub source assembly FIRST so the emitted binder can
                //    reference its types when it is compiled afterwards. Byte-loaded assemblies
                //    (Assembly.Load) have an empty Location and are NOT resolvable by name from
                //    other byte-loaded assemblies, so the stub is persisted to disk and loaded
                //    via LoadFrom — then the AppDomain scan picks it up as a file reference and
                //    the runtime name-based resolution finds it too.
                Directory.CreateDirectory(cg2Dir);
                string[] stubErrors = CompileSource(GeneratorStubSource, "NexusBench.CodeGenSourceStub", out Assembly stubAssembly, out byte[] stubPe);
                if (stubErrors.Length == 0 && stubAssembly != null)
                {
                    string stubPath = Path.Combine(cg2Dir, "NexusBench.CodeGenSourceStub.dll");
                    File.WriteAllBytes(stubPath, stubPe);
                    stubAssembly = Assembly.LoadFrom(stubPath);
                }
                if (stubErrors.Length > 0 || stubAssembly == null)
                {
                    detail = "stub source FAILED to compile: " + string.Join(" | ", stubErrors.Take(3));
                    Report("CG2. SourceGenerator_Emits_Compiles_And_Boots", false, detail);
                    return;
                }

                // 2) Drive the REAL shipping generator over a synthetic compilation whose CURRENT
                //    assembly is the stub (source path) and which references the harness assembly
                //    (referenced game-assembly path).
                var references = LoadedAssemblyReferences();
                var stubTree = CSharpSyntaxTree.ParseText(GeneratorStubSource);
                var compilation = CSharpCompilation.Create(
                    "NexusBench.CodeGenSourceStub",
                    new[] { stubTree },
                    references,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

                var generator = new Nexus.Generator.NexusBinderGenerator();
                CSharpGeneratorDriver.Create(generator)
                    .RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var genDiags);

                var genTree = outputCompilation.SyntaxTrees.FirstOrDefault(t => t.FilePath.EndsWith("NexusGeneratedBinder.g.cs"));
                if (genTree == null)
                {
                    detail = "generator produced no NexusGeneratedBinder.g.cs (driver diagnostics: " +
                             string.Join(" | ", genDiags.Select(d => d.ToString()).Take(3)) + ")";
                    Report("CG2. SourceGenerator_Emits_Compiles_And_Boots", false, detail);
                    return;
                }
                string source = genTree.ToString();

                // 3) Content gates for the GENERATOR's emitted binder. The SG emits fully-qualified
                //    names (with a `global::` prefix), so registrations are matched by
                //    "RegisterX<[global::]Type": a type named by one registration may be absent
                //    from another, so the prefix matters.
                //    Injectors exist ONLY for current-compilation types (complete member
                //    visibility); referenced (metadata) types get ctor factories + dispatchers
                //    only — emitting a partial injector would silently break invisible members.
                bool srcFactory = HasRegistration(source, "RegisterConstructorFactory", "NexusBench.CG2Source.SrcCtorTarget");
                bool srcInjector = HasRegistration(source, "RegisterInjector", "NexusBench.CG2Source.SrcFixture");
                bool srcValueSkipped = !HasRegistration(source, "RegisterConstructorFactory", "NexusBench.CG2Source.SrcValueCtor");
                //    Source chain-walk: a public base with a PRIVATE [Inject] field in the current
                //    compilation must produce an injector (SG sees all members for source types).
                bool srcChainInjector = HasRegistration(source, "RegisterInjector", "NexusBench.CG2Source.SrcHierarchy.SrcDerived");
                bool srcPostInjector = HasRegistration(source, "RegisterInjector", "NexusBench.CG2Source.SrcPostConstruct");
                //    Referenced game-assembly path: factories yes, injectors NO (metadata contract).
                bool harnessFactory = HasRegistration(source, "RegisterConstructorFactory", "NexusBench.CodeGenTarget");
                bool harnessMarked = HasRegistration(source, "RegisterConstructorFactory", "NexusBench.CodeGenMulti");
                bool harnessValueSkipped = !HasRegistration(source, "RegisterConstructorFactory", "NexusBench.CodeGenSkippedValueParam");
                bool harnessInjectorAbsent = !HasRegistration(source, "RegisterInjector", "NexusBench.CodeGenInjected");
                bool metadataInjectorAbsent = !HasRegistration(source, "RegisterInjector", "NexusBench.CodeGenHierarchy.CodeGenDerivedWithVisibleBase");
                bool nonEmittableInjectorAbsent = !HasRegistration(source, "RegisterInjector", "NexusBench.CodeGenHierarchy.CodeGenNonEmittableMember");
                //    UnityEngine.Object types, in the compilation and referenced: no `new T()` factory, as the editor scan (#249)
                bool unityFactoriesAbsent = !HasRegistration(source, "RegisterConstructorFactory", "NexusBench.CG2Source.SrcView")
                    && !HasRegistration(source, "RegisterConstructorFactory", "NexusBench.CodeGenUnityBehaviour")
                    && !HasRegistration(source, "RegisterConstructorFactory", "NexusBench.CodeGenUnityAsset");
                bool unityInjector = HasRegistration(source, "RegisterInjector", "NexusBench.CG2Source.SrcView");

                // 4) Compile + boot the generated binder, resolve through it end to end (the stub
                //    is file-loaded, so it is already among the AppDomain-wide references).
                string[] compileErrors = CompileSource(source, "NexusGeneratedBinderHarness", out Assembly binderAssembly, out _);
                if (compileErrors.Length > 0 || binderAssembly == null)
                {
                    detail = "generator output FAILED to compile: " +
                             string.Join(" | ", compileErrors.Take(3)) +
                             $" (total {compileErrors.Length} errors)";
                    Report("CG2. SourceGenerator_Emits_Compiles_And_Boots", false, detail);
                    return;
                }

                Type binderType = binderAssembly.GetType("Nexus.Generated.NexusGeneratedBinder");
                if (binderType == null)
                {
                    detail = "generator output compiled but Nexus.Generated.NexusGeneratedBinder type not found";
                    Report("CG2. SourceGenerator_Emits_Compiles_And_Boots", false, detail);
                    return;
                }
                binderType.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);

                // The CG2Source fixtures only exist in the runtime-compiled stub assembly, so
                // bind/resolve them through the non-generic API + reflection (no static types).
                Type srcCtorT = stubAssembly.GetType("NexusBench.CG2Source.SrcCtorTarget");
                Type srcFixtureT = stubAssembly.GetType("NexusBench.CG2Source.SrcFixture");
                Type srcOverrideT = stubAssembly.GetType("NexusBench.CG2Source.SrcOverrideTarget");
                Type srcDerivedT = stubAssembly.GetType("NexusBench.CG2Source.SrcHierarchy+SrcDerived"); // nested: '+' in metadata name
                Type srcPostT = stubAssembly.GetType("NexusBench.CG2Source.SrcPostConstruct");
                if (srcCtorT == null || srcFixtureT == null || srcOverrideT == null || srcDerivedT == null || srcPostT == null)
                {
                    detail = "stub assembly is missing CG2Source fixture types";
                    Report("CG2. SourceGenerator_Emits_Compiles_And_Boots", false, detail);
                    return;
                }

                container = new NexusDI();
                container.Bind<CodeGenDep>(Lifetime.Scoped);
                container.Bind(srcFixtureT, Lifetime.Transient);
                container.Bind(srcCtorT, Lifetime.Transient);
                container.Bind(srcOverrideT, Lifetime.Transient);
                container.Bind(srcDerivedT, Lifetime.Transient);
                container.Bind(srcPostT, Lifetime.Transient);
                container.Bind<CodeGenTarget>(Lifetime.Transient);
                container.Bind<CodeGenMulti>(Lifetime.Transient);
                container.Bind<CodeGenInjected>(Lifetime.Transient);
                container.Bind<CodeGenPostConstruct>(Lifetime.Transient);
                container.Bind<CodeGenHierarchy.CodeGenDerivedWithVisibleBase>(Lifetime.Transient);
                container.Bind<CodeGenHierarchy.CodeGenEmittableMember>(Lifetime.Transient);
                container.Bind<CodeGenHierarchy.CodeGenNonEmittableMember>(Lifetime.Transient);
                container.Bind<CodeGenHierarchy.InternalDep>(Lifetime.Scoped);

                var srcCtor = container.Resolve(srcCtorT);       // generated factory (source path)
                var srcFixture = container.Resolve(srcFixtureT); // generated injector (source path)
                var shared = container.Resolve<CodeGenDep>();
                var manual = new CodeGenDep();

                // Fluent WithParameter override (fluent chain is generic — drive it via reflection)
                // must beat the generated factory for the source-path type.
                var diType = typeof(NexusDI);
                object fluentBinder = diType.GetMethod("BindFluent").MakeGenericMethod(srcOverrideT).Invoke(container, null);
                var fluentType = fluentBinder.GetType();
                fluentType.GetMethod("To").MakeGenericMethod(srcOverrideT).Invoke(fluentBinder, null);
                fluentType.GetMethod("AsTransient").Invoke(fluentBinder, null);
                fluentType.GetMethod("WithParameter", new[] { typeof(Type), typeof(object) })
                    .Invoke(fluentBinder, new object[] { typeof(CodeGenDep), manual });
                var srcOverridden = container.Resolve(srcOverrideT); // override beats generated factory

                var target = container.Resolve<CodeGenTarget>();                               // generated factory (referenced path)
                var multi = container.Resolve<CodeGenMulti>();                                 // generated [Construct] factory
                var injected = container.Resolve<CodeGenInjected>();                           // reflection injector (no SG injector for metadata)
                var visibleBase = container.Resolve<CodeGenHierarchy.CodeGenDerivedWithVisibleBase>();
                var emittableMember = container.Resolve<CodeGenHierarchy.CodeGenEmittableMember>();
                var nonEmittableMember = container.Resolve<CodeGenHierarchy.CodeGenNonEmittableMember>(); // reflection injector

                // Source-path fixtures: generated chain-walk injector (base private field) and
                // generated injector + [PostConstruct] (must still run after the AOT injector).
                var srcDerived = container.Resolve(srcDerivedT);
                var srcPost = container.Resolve(srcPostT);
                var srcCtorDep = (CodeGenDep)srcCtorT.GetField("Dep").GetValue(srcCtor);
                var srcFixtureDep = (CodeGenDep)srcFixtureT.GetField("Dep").GetValue(srcFixture);
                var srcOverrideDep = (CodeGenDep)srcOverrideT.GetField("Dep").GetValue(srcOverridden);
                bool srcFixtureInjected = (bool)srcFixtureT.GetProperty("HasDep").GetValue(srcFixture);
                bool srcDerivedInjected = srcDerivedT.GetMethod("ReadDep").Invoke(srcDerived, null) != null;
                bool srcPostRan = (bool)srcPostT.GetField("PostRan").GetValue(srcPost);
                bool srcPostInjected = srcPostT.GetField("Dep").GetValue(srcPost) != null;

                ok = srcFactory && srcInjector && srcValueSkipped
                     && srcChainInjector && srcPostInjector
                     && harnessFactory && harnessMarked && harnessValueSkipped
                     && harnessInjectorAbsent && metadataInjectorAbsent && nonEmittableInjectorAbsent
                     && unityFactoriesAbsent && unityInjector
                     && srcCtorDep != null && ReferenceEquals(srcCtorDep, shared)
                     && srcFixtureInjected && ReferenceEquals(srcFixtureDep, shared)
                     && ReferenceEquals(srcOverrideDep, manual)
                     && srcDerivedInjected && srcPostRan && srcPostInjected
                     && target.Dep != null && !multi.ParameterlessUsed && injected.Dep != null
                     && visibleBase.ReadDep() != null && emittableMember.HasDep && nonEmittableMember.HasDep;
                detail = $"srcFactory={srcFactory} srcInjector={srcInjector} srcValueSkipped={srcValueSkipped} " +
                         $"srcChainInjector={srcChainInjector} srcPostInjector={srcPostInjector} " +
                         $"harnessFactory={harnessFactory} harnessMarked={harnessMarked} harnessValueSkipped={harnessValueSkipped} " +
                         $"harnessInjectorAbsent={harnessInjectorAbsent} metadataInjectorAbsent={metadataInjectorAbsent} " +
                         $"nonEmittableInjectorAbsent={nonEmittableInjectorAbsent} " +
                         $"unityFactoriesAbsent={unityFactoriesAbsent} unityInjector={unityInjector} " +
                         $"srcCtor={srcCtorDep != null} srcInjected={srcFixtureInjected} " +
                         $"srcOverrideWins={ReferenceEquals(srcOverrideDep, manual)} " +
                         $"srcChainInjected={srcDerivedInjected} srcPostRan={srcPostRan} srcPostInjected={srcPostInjected} " +
                         $"targetReadonly={target.Dep != null} markedCtorWon={!multi.ParameterlessUsed} injected={injected.Dep != null} " +
                         $"visibleBaseInjected={visibleBase.ReadDep() != null} emittableInjected={emittableMember.HasDep} " +
                         $"nonEmittableInjected={nonEmittableMember.HasDep}";
            }
            catch (Exception ex)
            {
                string inner = ex.InnerException != null
                    ? $" → {ex.InnerException.GetType().Name}: {ex.InnerException.Message}"
                    : string.Empty;
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}{inner}";
            }
            finally
            {
                try { container?.Dispose(); } catch (Exception ex) { Console.WriteLine($"[CodeGen] container.Dispose teardown: {ex.Message}"); }
                container = null;
                try { NexusRuntime.Reset(); NexusDI.ClearGeneratedRegistrations(); } catch (Exception ex) { Console.WriteLine($"[CodeGen] NexusRuntime.Reset teardown: {ex.Message}"); }
                try { if (Directory.Exists(cg2Dir)) Directory.Delete(cg2Dir, true); } catch { }
            }
            Report("CG2. SourceGenerator_Emits_Compiles_And_Boots", ok, detail);
        }

        // ─── CG3/CG4: constructor-factory gate ─────────────────────────────────
        // A constructor factory is `new T(...)`, which is only valid for plain C# types:
        // UnityEngine.Object types (MonoBehaviour, ScriptableObject...) are instantiated by Unity.
        // The generator must emit no factory for them, while plain DI types and mediators (ViewBinder
        // resolves mediators through DI) keep theirs and Unity objects keep their [Inject] injectors.
        // The packages' own types get no registration at all (CG6).

        private static void Test_Codegen_Skips_Factories_For_UnityObjects()
        {
            string rootDir = NexusEditorSettings.OutputRoot;
            string binderPath = Path.Combine(rootDir, "NexusGeneratedBinder.g.cs");
            bool ok = false;
            string detail;
            try
            {
                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                NexusCodeGenerator.GenerateBinder();
                string source = File.ReadAllText(binderPath);

                bool behaviourSkipped = !source.Contains("RegisterConstructorFactory<global::NexusBench.CodeGenUnityBehaviour>");
                bool assetSkipped = !source.Contains("RegisterConstructorFactory<global::NexusBench.CodeGenUnityAsset>");
                bool behaviourInjector = source.Contains("RegisterInjector<global::NexusBench.CodeGenUnityBehaviour>");
                bool plainFactory = source.Contains("RegisterConstructorFactory<global::NexusBench.CodeGenTarget>");
                bool mediatorFactory = source.Contains("RegisterConstructorFactory<global::NexusBench.CodeGenMediator>");

                ok = behaviourSkipped && assetSkipped && behaviourInjector && plainFactory && mediatorFactory;
                detail = $"behaviourFactorySkipped={behaviourSkipped} assetFactorySkipped={assetSkipped} " +
                         $"behaviourInjectorKept={behaviourInjector} plainFactoryKept={plainFactory} mediatorFactoryKept={mediatorFactory}";
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report("CG3. Codegen_Skips_Factories_For_UnityObjects", ok, detail);
        }

        // ─── CG16: the binder's constructor parameters equal the runtime's signature (#290) ───
        // The editor writes the second argument of RegisterConstructorFactory and NexusDI builds the string it compares it with:
        // two code paths, so one difference silently drops every factory of that shape on the first resolve (reflection from then on).
        private static void Test_GeneratedConstructorParameters_MatchTheRuntimeSignature()
        {
            const string name = "CG16. GeneratedConstructorParameters_MatchTheRuntimeSignature";
            string rootDir = NexusEditorSettings.OutputRoot;
            var problems = new List<string>();
            var shown = new List<string>();
            try
            {
                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                NexusCodeGenerator.GenerateBinder();
                string source = File.ReadAllText(Path.Combine(rootDir, "NexusGeneratedBinder.g.cs"));
                var metadataCache = typeof(NexusDI).GetNestedType("MetadataCache", BindingFlags.NonPublic);
                var getMetadata = metadataCache.GetMethod("GetOrCreateInjectMetadata", BindingFlags.NonPublic | BindingFlags.Static);
                foreach (var type in new[] { typeof(CgSigPlain), typeof(CgSigNamed), typeof(CgSigOptional), typeof(CgSigGeneric), typeof(CgSigNested), typeof(CgSigMixed) })
                {
                    var meta = getMetadata.Invoke(null, new object[] { type });
                    string runtime = (string)meta.GetType().GetProperty("ConstructorSignature").GetValue(meta);
                    var emitted = Regex.Match(source, @"RegisterConstructorFactory<global::NexusBench\." + type.Name + @">\(.*\), (""[^""\r\n]*"")\);");
                    if (!emitted.Success) problems.Add($"{type.Name}: the binder has no constructor factory with parameters");
                    else if (emitted.Groups[1].Value != NexusCodeGenerator.Literal(runtime))
                        problems.Add($"{type.Name}: binder wrote {emitted.Groups[1].Value}, runtime builds {NexusCodeGenerator.Literal(runtime)}");
                    else shown.Add($"{type.Name}={emitted.Groups[1].Value}");
                }
            }
            catch (Exception ex)
            {
                problems.Add($"EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report(name, problems.Count == 0, problems.Count == 0
                ? "binder and runtime agree: " + string.Join(" ", shown)
                : string.Join(" || ", problems));
        }

        private static void Test_LinkXml_Keeps_ActivatorCreatedTypes()
        {
            string rootDir = NexusEditorSettings.OutputRoot;
            bool ok = false;
            string detail;
            try
            {
                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                NexusCodeGenerator.GenerateBinder();
                string linkXml = File.ReadAllText(Path.Combine(rootDir, "link.xml"));
                bool lifecycleKept = linkXml.Contains("fullname=\"NexusBench.CodeGenConventionLifecycle\"");
                bool filterKept = linkXml.Contains("fullname=\"NexusBench.CodeGenUnboundFilter\"");
                // #241: an assembly the player lacks (editor-only, define- or platform-gated) failed the linker without it.
                int assemblies = Regex.Matches(linkXml, "<assembly ").Count;
                int tolerant = Regex.Matches(linkXml, "<assembly fullname=\"[^\"]+\" ignoreIfMissing=\"true\">").Count;
                ok = lifecycleKept && filterKept && assemblies > 0 && tolerant == assemblies;
                detail = $"convention lifecycle kept={lifecycleKept}, unbound signal filter kept={filterKept} (pre-fix: neither, they carry no [Inject]); " +
                         $"assembly elements with ignoreIfMissing={tolerant}/{assemblies}";
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report("CG5. LinkXml_Keeps_ActivatorCreatedTypes", ok, detail);
        }

        /// <summary>
        /// #242: with the source generator switched on by a csc.rsp (Mode B), generation, which the build guard runs before
        /// every player build, wrote the editor binder again beside the compiler's, and the build failed with CS0101. It now
        /// writes only link.xml, and an editor binder left beside the generator stops it with the reason.
        /// </summary>
        private static void Test_SourceGenerator_On_Writes_Only_LinkXml()
        {
            const string name = "CG14. SourceGenerator_On_Writes_Only_LinkXml";
            string rootDir = NexusEditorSettings.OutputRoot;
            string rsp = Path.Combine(UnityEngine.Application.dataPath, "csc.rsp");
            bool ok = false;
            string detail;
            try
            {
                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                Directory.CreateDirectory(UnityEngine.Application.dataPath);
                File.WriteAllText(rsp, "-nullable:enable\n-analyzer:Packages/com.nexus.core/SourceGenerators~/Nexus.SourceGenerator.dll\n");
                string binder = Path.Combine(rootDir, "NexusGeneratedBinder.g.cs");
                NexusCodeGenerator.GenerateBinder();
                bool binderWritten = File.Exists(binder);
                bool linkXml = File.Exists(Path.Combine(rootDir, "link.xml"));
                bool current = NexusCodeGenerator.IsBinderCurrent();

                File.WriteAllText(binder, "// <auto-generated> an editor binder from before the switch </auto-generated>\n");
                string refused = null;
                try { NexusCodeGenerator.GenerateBinder(); }
                catch (InvalidOperationException ex) { refused = ex.Message; }
                bool besideCurrent = NexusCodeGenerator.IsBinderCurrent();

                // An assembly definition above the binder: Assets/csc.rsp governs it too, unless it has a csc.rsp of its own.
                File.Delete(binder);
                File.WriteAllText(Path.Combine(rootDir, "Game.asmdef"), "{ \"name\": \"Game\" }");
                NexusCodeGenerator.GenerateBinder();
                bool asmdefWritten = File.Exists(binder);
                File.WriteAllText(Path.Combine(rootDir, "csc.rsp"), "-nullable:enable\n");
                NexusCodeGenerator.GenerateBinder();
                bool ownRspWritten = File.Exists(binder);

                ok = !binderWritten && linkXml && current && refused != null && refused.Contains("CS0101") && !besideCurrent && !asmdefWritten && ownRspWritten;
                detail = $"binder written={binderWritten} (pre-fix: True, a second NexusGeneratedBinder) link.xml written={linkXml} current={current}; " +
                         $"an editor binder beside the generator: refused={refused != null} current={besideCurrent}; " +
                         $"under an asmdef: written={asmdefWritten}, with its own csc.rsp lacking the analyzer: written={ownRspWritten}";
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                try { File.Delete(rsp); } catch { }
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report(name, ok, detail);
        }

        // ─── CG6: a game's binder registers no type of a Nexus package (#110) ───
        // A package type registered by a game's binder breaks that game's compile when the package removes it
        // (FloatingTextService #91, AdMobAdapter #14). The harness runtime compiles as NexusBenchmark, which no
        // package-name rule matches, so the rule is proven on a fixture assembly that carries a package's NAME:
        // neither generator may register, preserve or list its types, while the game assembly keeps its own. The same
        // source under a game's name must be registered by both, or the check would pass for a generator that skipped
        // every loaded fixture (#116).

        private const string PackageFixtureAssembly = "com.nexus.harnessfixture";
        private const string GameFixtureAssembly = "NexusBench.GameFixture";
        private const string PlainLibraryAssembly = "NexusBench.PlainLibrary";
        private static string[] _fixtureErrors;

        private const string PackageFixtureSource = @"
using Nexus.Core;
using NexusBench;

namespace NexusBench.PackageFixture
{
    public sealed class PackageInjected
    {
        [Inject] public CodeGenDep Dep;
    }

    public sealed class PackageCtorService
    {
        public readonly CodeGenDep Dep;
        public PackageCtorService(CodeGenDep dep) { Dep = dep; }
    }

    public struct PackageSignal { }

    public sealed class PackageCommand : ICommand<PackageSignal>
    {
        public void Execute(PackageSignal signal) { }
    }

    public struct PackageNetworkSignal : Nexus.Netcode.INetworkSignal { }
}";

        // The game fixture: the package fixture's types under a game's name, plus SDK-like types it keeps out of the binder (#158).
        private static readonly string GameFixtureSource = PackageFixtureSource
            .Replace("NexusBench.PackageFixture", "NexusBench.GameFixture")
            .Replace("using NexusBench;", "using NexusBench;\n[assembly: BinderExclude(\"NexusBench.GameFixture.Sdk.\", \"SdkGlobal\")]")
            + @"
namespace NexusBench.GameFixture.Sdk
{
    public sealed class SdkCtorService { public SdkCtorService(CodeGenDep dep) { } }
    public sealed class SdkInjected { [Inject] public CodeGenDep Dep; }
    public struct SdkSignal { }
    public sealed class SdkCommand : ICommand<SdkSignal> { public void Execute(SdkSignal signal) { } }
}

public sealed class SdkGlobalIntegration { public SdkGlobalIntegration() { } }
";

        private static void Test_Binders_Register_No_Package_Assembly_Type()
        {
            const string name = "CG6. Binders_Register_No_Package_Assembly_Type";
            const string fixtureNamespace = "NexusBench.PackageFixture.";
            string rootDir = NexusEditorSettings.OutputRoot;
            bool ok = false;
            string detail;
            try
            {
                string[] errors = LoadPackageAndGameFixtures();
                if (errors.Length > 0)
                {
                    Report(name, false, "fixtures FAILED to compile: " + string.Join(" | ", errors));
                    return;
                }

                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                NexusCodeGenerator.GenerateBinder();
                string binder = File.ReadAllText(Path.Combine(rootDir, "NexusGeneratedBinder.g.cs"));
                string linkXml = File.ReadAllText(Path.Combine(rootDir, "link.xml"));
                bool editorBinderClean = !binder.Contains(fixtureNamespace);
                bool editorLinkClean = !linkXml.Contains(fixtureNamespace) && !linkXml.Contains($"fullname=\"{PackageFixtureAssembly}\"");
                bool editorGameKept = binder.Contains("RegisterConstructorFactory<global::NexusBench.CodeGenTarget>");
                bool editorGameFixture = binder.Contains("RegisterConstructorFactory<global::NexusBench.GameFixture.PackageCtorService>") &&
                                         binder.Contains("RegisterInjector<global::NexusBench.GameFixture.PackageInjected>") &&
                                         binder.Contains("typeof(global::NexusBench.GameFixture.PackageCommand)") &&
                                         linkXml.Contains("NexusBench.GameFixture.PackageNetworkSignal");

                string generated = GenerateBinderSource(new Nexus.Generator.NexusBinderGenerator(), "NexusBench.CG6Game", "namespace NexusBench.CG6Game { public sealed class Marker { } }");
                bool generatorClean = generated.Length > 0 && !generated.Contains(fixtureNamespace);
                bool generatorGameKept = HasRegistration(generated, "RegisterConstructorFactory", "NexusBench.CodeGenTarget");
                // A referenced assembly gets factories and dispatchers only (CG2: Roslyn metadata hides non-public members).
                bool generatorGameFixture = HasRegistration(generated, "RegisterConstructorFactory", "NexusBench.GameFixture.PackageCtorService") &&
                                            generated.Contains("typeof(global::NexusBench.GameFixture.PackageCommand)");
                bool plainLibrarySkipped = !binder.Contains("NexusBench.PlainLibrary") && !generated.Contains("NexusBench.PlainLibrary");

                ok = editorBinderClean && editorLinkClean && editorGameKept && editorGameFixture &&
                     generatorClean && generatorGameKept && generatorGameFixture && plainLibrarySkipped;
                detail = $"editorBinderClean={editorBinderClean} editorLinkXmlClean={editorLinkClean} editorGameKept={editorGameKept} " +
                         $"editorGameFixtureRegistered={editorGameFixture} sourceGeneratorClean={generatorClean} " +
                         $"sourceGeneratorGameKept={generatorGameKept} sourceGeneratorGameFixtureRegistered={generatorGameFixture} " +
                         $"libraryWithoutNexusSkipped={plainLibrarySkipped}";
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report(name, ok, detail);
        }

        // ─── CG15: a game keeps SDK sources compiled into its own assembly out of the binder (#158) ───
        // Gigawatt's binder registered 44 factories for Voodoo, Adjust and GameAnalytics types (7 of them in the global
        // namespace) that sit in Assembly-CSharp beside the game. [assembly: BinderExclude] names prefixes of the declaring
        // assembly's types: neither generator may name one in code (factory, injector, dispatcher), an injectable one is
        // listed with the reason and kept in link.xml, and the same assembly's other types stay registered.

        private const string ExcludingGameSource = @"
using Nexus.Core;
using NexusBench;
[assembly: BinderExclude(""NexusBench.CG15Game.Sdk."", ""SdkLocal"")]

namespace NexusBench.CG15Game
{
    public sealed class Kept { [Inject] public CodeGenDep Dep; }
}

namespace NexusBench.CG15Game.Sdk
{
    public sealed class SdkLocalInjected { [Inject] public CodeGenDep Dep; }
    public sealed class SdkLocalCtor { public SdkLocalCtor(CodeGenDep dep) { } }
}

public sealed class SdkLocalIntegration { [Inject] public CodeGenDep Dep; }
";

        private static void Test_Binders_Name_No_BinderExcluded_Type()
        {
            const string name = "CG15. Binders_Name_No_BinderExcluded_Type";
            string rootDir = NexusEditorSettings.OutputRoot;
            bool ok = false;
            string detail;
            try
            {
                string[] errors = LoadPackageAndGameFixtures();
                if (errors.Length > 0)
                {
                    Report(name, false, "fixtures FAILED to compile: " + string.Join(" | ", errors));
                    return;
                }
                bool NamesInCode(string binder, params string[] names) =>
                    binder.Split('\n').Any(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && names.Any(l.Contains));
                string Listed(string type) => $"//   {type}: {NexusCodeGenerator.BinderExcludedReason}";

                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                NexusCodeGenerator.GenerateBinder();
                string editor = File.ReadAllText(Path.Combine(rootDir, "NexusGeneratedBinder.g.cs"));
                string linkXml = File.ReadAllText(Path.Combine(rootDir, "link.xml"));
                bool editorExcluded = !NamesInCode(editor, "GameFixture.Sdk.", "SdkGlobal");
                bool editorListed = editor.Contains(Listed("NexusBench.GameFixture.Sdk.SdkInjected"));
                bool editorLinkKept = linkXml.Contains("NexusBench.GameFixture.Sdk.SdkInjected");
                bool editorRestKept = editor.Contains("RegisterConstructorFactory<global::NexusBench.GameFixture.PackageCtorService>");

                var generator = new Nexus.Generator.NexusBinderGenerator();
                string referenced = GenerateBinderSource(generator, "NexusBench.CG6Game", "namespace NexusBench.CG6Game { public sealed class Marker { } }");
                bool referencedExcluded = referenced.Length > 0 && !NamesInCode(referenced, "GameFixture.Sdk.", "SdkGlobal");
                bool referencedRestKept = HasRegistration(referenced, "RegisterConstructorFactory", "NexusBench.GameFixture.PackageCtorService");

                string current = GenerateBinderSource(generator, "NexusBench.CG15Game", ExcludingGameSource);
                bool currentExcluded = current.Length > 0 && !NamesInCode(current, "CG15Game.Sdk.", "SdkLocal");
                bool currentListed = current.Contains(Listed("NexusBench.CG15Game.Sdk.SdkLocalInjected")) && current.Contains(Listed("SdkLocalIntegration"));
                bool currentRestKept = HasRegistration(current, "RegisterInjector", "NexusBench.CG15Game.Kept");

                ok = editorExcluded && editorListed && editorLinkKept && editorRestKept
                     && referencedExcluded && referencedRestKept && currentExcluded && currentListed && currentRestKept;
                detail = $"editorNamesNone={editorExcluded} editorListsInjectable={editorListed} editorLinkXmlKeeps={editorLinkKept} " +
                         $"editorKeepsOthers={editorRestKept} sourceGeneratorReferencedNamesNone={referencedExcluded} " +
                         $"sourceGeneratorReferencedKeepsOthers={referencedRestKept} sourceGeneratorCurrentNamesNone={currentExcluded} " +
                         $"sourceGeneratorCurrentListsInjectables={currentListed} sourceGeneratorCurrentKeepsOthers={currentRestKept}";
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report(name, ok, detail);
        }

        /// <summary>Compiles the CG6 fixture under the package's and the game's name and loads both from disk (as in
        /// CG2) so a source generator's compilation can reference them; once per run, a loaded file stays locked.</summary>
        private static string[] LoadPackageAndGameFixtures()
        {
            if (_fixtureErrors != null) return _fixtureErrors;
            string fixtureDir = Path.Combine(Program.TempRoot, "nexus-cg6");
            Directory.CreateDirectory(fixtureDir);
            var errors = new List<string>();
            var fixtures = new[]
            {
                (Assembly: PackageFixtureAssembly, Source: PackageFixtureSource),
                (Assembly: GameFixtureAssembly, Source: GameFixtureSource),
                // a library that does not use Nexus (Newtonsoft, DOTween, an SDK): no binder names its types (#191)
                (Assembly: PlainLibraryAssembly, Source: "namespace NexusBench.PlainLibrary { public sealed class PlainService { public PlainService(System.Text.StringBuilder log) { } } }"),
            };
            foreach (var fixture in fixtures)
            {
                string[] compileErrors = CompileSource(fixture.Source, fixture.Assembly, out _, out byte[] pe);
                if (compileErrors.Length > 0)
                {
                    errors.Add($"{fixture.Assembly}: {string.Join(" | ", compileErrors.Take(3))}");
                    continue;
                }
                string fixturePath = Path.Combine(fixtureDir, fixture.Assembly + ".dll");
                File.WriteAllBytes(fixturePath, pe);
                Assembly.LoadFrom(fixturePath);
            }
            return _fixtureErrors = errors.ToArray();
        }

        /// <summary>The binder a source generator emits for a compilation of <paramref name="source"/> that references
        /// every file-backed assembly loaded in the harness; empty when it emits none.</summary>
        private static string GenerateBinderSource(IIncrementalGenerator generator, string assemblyName, string source)
        {
            var compilation = CSharpCompilation.Create(
                assemblyName,
                new[] { CSharpSyntaxTree.ParseText(source) },
                LoadedAssemblyReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            CSharpGeneratorDriver.Create(generator).RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
            return output.SyntaxTrees.FirstOrDefault(t => t.FilePath.EndsWith("NexusGeneratedBinder.g.cs"))?.ToString() ?? string.Empty;
        }

        // ─── CG9: the shipped source generator is built from its source (#116) ───
        // Unity runs SourceGenerators~/Nexus.SourceGenerator.dll, while CG2 and CG6 prove NexusBinderGenerator.cs compiled
        // into the harness. A source change committed without the rebuilt DLL ships the old generator, so the DLL must emit
        // the same binder on CG2's compilation (types in the current compilation) and CG6's (referenced game and package
        // assemblies).

        private static void Test_Shipped_SourceGenerator_Matches_Source()
        {
            const string name = "CG9. Shipped_SourceGenerator_Matches_Source";
            bool ok = false;
            string detail;
            try
            {
                string packages = PackagesDirectory();
                if (packages == null)
                {
                    Report(name, false, "Nexus/Packages not found from the working directory");
                    return;
                }
                string[] errors = LoadPackageAndGameFixtures();
                if (errors.Length > 0)
                {
                    Report(name, false, "fixtures FAILED to compile: " + string.Join(" | ", errors));
                    return;
                }
                string dll = Path.GetFullPath(Path.Combine(packages, "com.nexus.core/SourceGenerators~/Nexus.SourceGenerator.dll"));
                Type shippedType = Assembly.LoadFrom(dll).GetType("Nexus.Generator.NexusBinderGenerator", throwOnError: true);

                var differences = new List<string>();
                int compared = 0;
                int compilations = 0;
                foreach (var (assemblyName, source) in new[]
                         {
                             ("NexusBench.CodeGenSourceStub", GeneratorStubSource),
                             ("NexusBench.CG6Game", "namespace NexusBench.CG6Game { public sealed class Marker { } }"),
                             ("NexusBench.NamingArrays", ArrayNamingSource),
                             ("NexusBench.NamingTypes", KeywordTypeNamingSource),
                             ("NexusBench.NamingMembers", KeywordMemberNamingSource),
                             ("NexusBench.NamingCaches", CacheCollisionNamingSource),
                             ("NexusBench.NamingLiterals", UnicodeLiteralNamingSource),
                         })
                {
                    compilations++;
                    string fromSource = GenerateBinderSource(new Nexus.Generator.NexusBinderGenerator(), assemblyName, source);
                    string fromDll = GenerateBinderSource((IIncrementalGenerator)Activator.CreateInstance(shippedType), assemblyName, source);
                    if (fromSource.Length == 0)
                    {
                        differences.Add($"{assemblyName}: the source generator emitted no binder");
                        continue;
                    }
                    compared += fromSource.Length;
                    if (fromDll == fromSource) continue;
                    int at = 0;
                    while (at < fromSource.Length && at < fromDll.Length && fromSource[at] == fromDll[at]) at++;
                    differences.Add($"{assemblyName}: source {fromSource.Length} chars, DLL {fromDll.Length} chars, first difference at {at}");
                }

                ok = differences.Count == 0;
                detail = ok
                    ? $"the DLL emits the source's binder on {compilations} compilations ({compared} chars)"
                    : string.Join("; ", differences) + " — rebuild the DLL (SourceGenerators~/README.md)";
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            Report(name, ok, detail);
        }

        // ─── CG7: every Nexus package assembly is recognized and preserves itself (#110) ───
        // Read from the repository's asmdefs, so a new package is covered the day it is added. A runtime assembly
        // the two package predicates (editor and source generator) miss would be registered by games again; one
        // that references the core without an <assembly> element preserving something in its package's link.xml would
        // lose its reflection-constructed types to IL2CPP stripping above the default level (the editor's
        // NexusPackagesLinkXml hands those files to the linker); one compiled only under a define or on some platforms
        // needs ignoreIfMissing, or a project without it fails to build. A package link.xml that does not parse is
        // skipped by the editor, so it fails here. Every game's linker reads the core's file, so each <type> it names
        // must exist and each <namespace> must hold a type (#115).

        private static void Test_PackageAssemblies_Recognized_And_Preserved()
        {
            const string name = "CG7. PackageAssemblies_Recognized_And_Preserved";
            bool ok = false;
            string detail;
            try
            {
                string packages = PackagesDirectory();
                if (packages == null)
                {
                    Report(name, false, "Nexus/Packages not found from the working directory");
                    return;
                }
                string coreGuid = File.ReadAllLines(Path.Combine(packages, "com.nexus.core/Runtime/com.nexus.core.asmdef.meta"))
                    .First(l => l.StartsWith("guid: ", StringComparison.Ordinal)).Substring(6).Trim();

                var problems = new List<string>();
                foreach (string linkXml in Directory.GetFiles(packages, "link.xml", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (System.Xml.Linq.XDocument.Load(linkXml).Root?.Name != "linker") problems.Add($"{linkXml}: the root is not <linker>");
                    }
                    catch (Exception ex)
                    {
                        problems.Add($"{linkXml}: {ex.Message}");
                    }
                }

                int checkedAssemblies = 0;
                foreach (string asmdef in Directory.GetFiles(packages, "*.asmdef", SearchOption.AllDirectories))
                {
                    // Unity never compiles a "~" folder (Samples~): its asmdef is not a package assembly.
                    if (Path.GetRelativePath(packages, asmdef).Split('/', '\\').Any(part => part.EndsWith("~", StringComparison.Ordinal))) continue;
                    using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(asmdef));
                    var root = json.RootElement;
                    string assembly = root.GetProperty("name").GetString();
                    if (NexusAssemblyPolicy.IsTestAssembly(assembly) || NexusAssemblyPolicy.IsEditorAssembly(assembly)) continue;
                    checkedAssemblies++;

                    if (!NexusAssemblyPolicy.IsNexusPackageAssembly(assembly) || !Nexus.Generator.NexusBinderGenerator.IsNexusPackageAssembly(assembly))
                        problems.Add($"{assembly}: not recognized as a package assembly");

                    bool referencesCore = assembly == "com.nexus.core"
                        || (root.TryGetProperty("references", out var refs)
                            && refs.EnumerateArray().Any(r => r.GetString() == "com.nexus.core" || r.GetString() == "GUID:" + coreGuid));
                    if (!referencesCore) continue;
                    // An assembly constrained to UNITY_EDITOR never reaches a player, so no linker reads a link.xml for it (com.nexus.capture, #428).
                    if (root.TryGetProperty("defineConstraints", out var constraints) && constraints.EnumerateArray().Any(c => c.GetString() == "UNITY_EDITOR")) continue;

                    string package = Path.Combine(packages, Path.GetRelativePath(packages, asmdef).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0]);
                    var elements = LinkerAssemblyElements(package).Where(e => (string)e.Attribute("fullname") == assembly).ToList();
                    bool preserves = elements.Any(e => (string)e.Attribute("preserve") == "all" || e.Elements().Any(m => (string)m.Attribute("preserve") == "all"));
                    bool gated = new[] { "defineConstraints", "includePlatforms", "excludePlatforms" }
                        .Any(p => root.TryGetProperty(p, out var values) && values.GetArrayLength() > 0);
                    if (!preserves) problems.Add($"{assembly}: no <assembly> element preserving it in a link.xml of its package");
                    else if (gated && !elements.Any(e => (string)e.Attribute("ignoreIfMissing") == "true"))
                        problems.Add($"{assembly}: compiled under a define or on some platforms, but its link.xml element has no ignoreIfMissing");

                    if (assembly != "com.nexus.core") continue;
                    Assembly runtime = typeof(ContextBuilder).Assembly;
                    foreach (var named in elements.SelectMany(e => e.Elements()))
                    {
                        string fullName = (string)named.Attribute("fullname");
                        if (named.Name == "type" && runtime.GetType(fullName) == null) problems.Add($"{assembly}: link.xml names the type {fullName}, which does not exist");
                        if (named.Name == "namespace" && !runtime.GetTypes().Any(t => t.Namespace == fullName)) problems.Add($"{assembly}: link.xml names the namespace {fullName}, which holds no type");
                    }
                }

                // Game assemblies the name policy took for framework, third-party, editor or test code (#191): a dropped game
                // assembly loses its binder registrations and link.xml entries in silence (#37, #113). The editor policy and
                // the source generator, which cannot reference it, give the same answer for every name.
                string[] gameAssemblies = { "Systems.Gameplay", "BeeKeeper.Core", "Contests.Runtime", "Monopoly.Core", "Plasticity.Core",
                    "Game.Editorial", "Unityville", "Assembly-CSharp", "ChipCrisis.Game", "PixelFlow" };
                string[] otherAssemblies = { "System", "System.Core", "Microsoft.CSharp", "Unity.Mathematics", "UnityEngine.CoreModule",
                    "UnityEditor.UI", "Mono.Cecil", "nunit.framework", "netstandard", "Newtonsoft.Json", "Bee.BeeDriver", "Assembly-CSharp-Editor",
                    "Assembly-CSharp-Editor-firstpass", "ChipCrisis.Editor", "Game.EditorTools", "Game.Tests", "Gigawatt.FrameworkTests",
                    "ChipCrisis.Tests.EditMode", "PixelFlow.Editor.Tests", "com.nexus.core.testing", "PlayerBuildProgramLibrary.Data",
                    "UnityPipeline.System.Reflection.Metadata", "SystemWebTestShim", "monodoc" };
                foreach (string game in gameAssemblies.Concat(otherAssemblies))
                {
                    bool expected = gameAssemblies.Contains(game);
                    bool policy = !NexusAssemblyPolicy.IsFrameworkAssembly(game) && !NexusAssemblyPolicy.IsThirdPartyAssembly(game)
                        && !NexusAssemblyPolicy.IsEditorAssembly(game) && !NexusAssemblyPolicy.IsTestAssembly(game);
                    if (policy != expected) problems.Add($"'{game}': the policy {(policy ? "takes" : "does not take")} it for game code");
                    if (Nexus.Generator.NexusBinderGenerator.IsGameAssembly(game) != expected)
                        problems.Add($"'{game}': the source generator {(expected ? "does not take" : "takes")} it for game code");
                }

                // Game assemblies, the harness runtime and empty names stay game code for both predicates.
                string[] gameNames = { "Assembly-CSharp", "Gigawatt", "Wickling.Monetization", "ChipCrisis.Game", "NexusBenchmark", "Nexus.Starter", string.Empty, null };
                foreach (string game in gameNames)
                    if (NexusAssemblyPolicy.IsNexusPackageAssembly(game) || Nexus.Generator.NexusBinderGenerator.IsNexusPackageAssembly(game))
                        problems.Add($"'{game}': taken for a package assembly");

                ok = checkedAssemblies > 0 && problems.Count == 0;
                detail = $"{checkedAssemblies} package runtime assemblies checked; " + (problems.Count == 0 ? "no problems" : string.Join(" | ", problems));
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            Report(name, ok, detail);
        }

        // ─── CG8: an interface method overloaded by generic arity keeps its implementation through stripping (#113) ───
        // At Medium and High stripping UnityLinker removed ContextBuilder.BindReactiveModel<T>() and kept the IModelBinder
        // method it implements, which has an overload of the same name and parameters with two type parameters; the
        // game's call threw EntryPointNotFoundException. A class implementing such a method keeps the implementation by a
        // <type> or <namespace> element with preserve="all" under com.nexus.core in the core's link.xml, the fix measured
        // on the phone ([Preserve] on the method was never built). Only the runtime the harness compiles is seen here;
        // tools/unity-verify/check-stripped.ps1 covers the adapter packages on a player build.

        private static void Test_ArityOverloadImplementations_Preserved()
        {
            const string name = "CG8. ArityOverloadImplementations_Preserved";
            bool ok = false;
            string detail;
            try
            {
                string packages = PackagesDirectory();
                if (packages == null)
                {
                    Report(name, false, "Nexus/Packages not found from the working directory");
                    return;
                }
                var preserved = new HashSet<string>(LinkerAssemblyElements(Path.Combine(packages, "com.nexus.core"))
                    .Where(a => (string)a.Attribute("fullname") == "com.nexus.core")
                    .SelectMany(a => a.Elements())
                    .Where(e => (e.Name == "type" || e.Name == "namespace") && (string)e.Attribute("preserve") == "all")
                    .Select(e => e.Name.LocalName + ":" + (string)e.Attribute("fullname")));

                var problems = new List<string>();
                int checkedMethods = 0;
                foreach (Type type in typeof(ContextBuilder).Assembly.GetTypes())
                {
                    if (!type.IsClass || type.IsAbstract || type.Namespace == null || !type.Namespace.StartsWith("Nexus.", StringComparison.Ordinal)) continue;
                    bool typePreserved = preserved.Contains("type:" + type.FullName) || preserved.Contains("namespace:" + type.Namespace);
                    foreach (Type contract in type.GetInterfaces())
                    {
                        var overloaded = contract.GetMethods()
                            .GroupBy(m => (m.Name, m.GetParameters().Length))
                            .Where(g => g.Select(m => m.GetGenericArguments().Length).Distinct().Count() > 1)
                            .SelectMany(g => g)
                            .ToHashSet();
                        if (overloaded.Count == 0) continue;

                        InterfaceMapping map = type.GetInterfaceMap(contract);
                        for (int i = 0; i < map.InterfaceMethods.Length; i++)
                        {
                            if (!overloaded.Contains(map.InterfaceMethods[i])) continue;
                            checkedMethods++;
                            MethodInfo target = map.TargetMethods[i];
                            if (typePreserved) continue;
                            problems.Add($"{type.FullName}.{target.Name}`{target.GetGenericArguments().Length} ({contract.Name})");
                        }
                    }
                }

                ok = checkedMethods > 0 && problems.Count == 0;
                detail = $"{checkedMethods} implementations checked; " + (problems.Count == 0 ? "all preserved" : "not preserved: " + string.Join(", ", problems));
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            Report(name, ok, detail);
        }

        private static string PackagesDirectory() => new[] { "../../Nexus/Packages", "Nexus/Packages" }.FirstOrDefault(Directory.Exists);

        /// <summary>
        /// The &lt;assembly&gt; elements the editor's NexusPackagesLinkXml hands to the linker from one package: its link.xml
        /// files outside folders ending in '~', which Unity does not import. CG7 reports a file that does not parse.
        /// </summary>
        private static IEnumerable<System.Xml.Linq.XElement> LinkerAssemblyElements(string package)
        {
            foreach (string file in Directory.GetFiles(package, "link.xml", SearchOption.AllDirectories))
            {
                if (Path.GetRelativePath(package, file).Split('/', '\\').Any(part => part.EndsWith("~", StringComparison.Ordinal))) continue;
                System.Xml.Linq.XElement root;
                try { root = System.Xml.Linq.XDocument.Load(file).Root; }
                catch (System.Xml.XmlException) { continue; }
                foreach (var assembly in root.Elements("assembly")) yield return assembly;
            }
        }

        private static void Test_ConstructorFactoryPolicy_Decisions()
        {
            bool ok = false;
            string detail;
            try
            {
                bool behaviourSkipped = !NexusCodeGenerator.CanEmitConstructorFactory(typeof(CodeGenUnityBehaviour));
                bool assetSkipped = !NexusCodeGenerator.CanEmitConstructorFactory(typeof(CodeGenUnityAsset));
                bool plainKept = NexusCodeGenerator.CanEmitConstructorFactory(typeof(CodeGenTarget));
                bool mediatorKept = NexusCodeGenerator.CanEmitConstructorFactory(typeof(CodeGenMediator));

                ok = behaviourSkipped && assetSkipped && plainKept && mediatorKept;
                detail = $"behaviourSkipped={behaviourSkipped} assetSkipped={assetSkipped} plainKept={plainKept} " +
                         $"mediatorKept={mediatorKept}";
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            Report("CG4. ConstructorFactoryPolicy_Decisions", ok, detail);
        }

        private static void Test_Codegen_Emits_Compiles_And_Boots()
        {
            string rootDir = NexusEditorSettings.OutputRoot;
            string binderPath = Path.Combine(rootDir, "NexusGeneratedBinder.g.cs");
            bool ok = false;
            string detail;
            NexusDI container = null;
            try
            {
                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                // Clear any stale factories/injectors so the generated binder is authoritative.
                NexusRuntime.Reset();
                NexusDI.ClearGeneratedRegistrations();

                NexusCodeGenerator.GenerateBinder();

                if (!File.Exists(binderPath))
                {
                    detail = $"generated binder file missing at {binderPath}";
                    Report("CG1. Codegen_Emits_Compiles_And_Boots", false, detail);
                    return;
                }

                string source = File.ReadAllText(binderPath);
                bool hasTargetFactory = source.Contains("RegisterConstructorFactory<global::NexusBench.CodeGenTarget>");
                bool hasMarkedFactory = source.Contains("RegisterConstructorFactory<global::NexusBench.CodeGenMulti>");
                bool hasInjector = source.Contains("RegisterInjector<global::NexusBench.CodeGenInjected>");
                bool skippedValueParam = !source.Contains("RegisterConstructorFactory<global::NexusBench.CodeGenSkippedValueParam>");
                // Base-class chain walk: a public base with a private [Inject] field IS emittable
                // (visible declaring+member types) so the derived injector must exist and inject it;
                // a PRIVATE nested base is NOT referenceable, so the derived injector must be
                // skipped entirely (all-or-nothing) and the reflection path serves it.
                bool visibleBaseInjector = source.Contains("RegisterInjector<global::NexusBench.CodeGenHierarchy.CodeGenDerivedWithVisibleBase>");
                bool emittableMemberInjector = source.Contains("RegisterInjector<global::NexusBench.CodeGenHierarchy.CodeGenEmittableMember>");
                bool nonEmittableInjectorAbsent = !source.Contains("RegisterInjector<global::NexusBench.CodeGenHierarchy.CodeGenNonEmittableMember>");
                bool postConstructInjector = source.Contains("RegisterInjector<global::NexusBench.CodeGenPostConstruct>");
                // Every member resolves through TryResolve with its name; an unbound required member goes to the runtime (#191).
                bool namedEmitted = source.Contains("di.TryResolve<global::NexusBench.CodeGenDep>(\"special\")")
                                    && source.Contains("di.ReportMissingMember(instance, typeof(global::NexusBench.CodeGenNamed), \"Field\")")
                                    && !source.Contains("di.Resolve<");
                // [OptionalInject] mirrors the runtime: an unbound member is left as it is (no report), and the clearer nulls it.
                bool optionalEmitted = source.Contains("di.TryResolve<global::NexusBench.CodeGenUnbound>()")
                                       && source.Contains("instance.Missing = null;")
                                       && !source.Contains("\"Missing\")");

                string[] compileErrors = CompileGeneratedBinder(source, out Assembly binderAssembly);
                if (compileErrors.Length > 0)
                {
                    detail = "emitted binder FAILED to compile: " +
                             string.Join(" | ", compileErrors.Take(3)) +
                             $" (total {compileErrors.Length} errors)";
                    Report("CG1. Codegen_Emits_Compiles_And_Boots", false, detail);
                    return;
                }

                // Boot the generated binder: registers factories/injectors/dispatchers into the
                // SAME NexusDI statics the harness uses (default ALC, type identity is shared).
                Type binderType = binderAssembly.GetType("Nexus.Generated.NexusGeneratedBinder");
                if (binderType == null)
                {
                    detail = "emitted binder compiled but Nexus.Generated.NexusGeneratedBinder type not found";
                    Report("CG1. Codegen_Emits_Compiles_And_Boots", false, detail);
                    return;
                }
                binderType.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);

                container = new NexusDI();
                container.Bind<CodeGenDep>(Lifetime.Scoped);
                container.Bind<CodeGenTarget>(Lifetime.Transient);
                container.Bind<CodeGenMulti>(Lifetime.Transient);
                container.Bind<CodeGenInjected>(Lifetime.Transient);
                container.Bind<CodeGenPostConstruct>(Lifetime.Transient);
                container.Bind<CodeGenHierarchy.CodeGenDerivedWithVisibleBase>(Lifetime.Transient);
                container.Bind<CodeGenHierarchy.CodeGenEmittableMember>(Lifetime.Transient);
                container.Bind<CodeGenHierarchy.CodeGenNonEmittableMember>(Lifetime.Transient);
                container.Bind<CodeGenHierarchy.InternalDep>(Lifetime.Scoped);
                var special = new CodeGenDep();
                container.BindInstance<CodeGenDep>("special", special);
                container.Bind<CodeGenNamed>(Lifetime.Transient);

                var target = container.Resolve<CodeGenTarget>();      // generated factory
                var multi = container.Resolve<CodeGenMulti>();        // generated [Construct] factory
                var injected = container.Resolve<CodeGenInjected>();  // generated injector
                var postConstruct = container.Resolve<CodeGenPostConstruct>(); // generated injector + [PostConstruct]
                var shared = container.Resolve<CodeGenDep>();
                var visibleBase = container.Resolve<CodeGenHierarchy.CodeGenDerivedWithVisibleBase>();  // generated injector, base member
                var emittableMember = container.Resolve<CodeGenHierarchy.CodeGenEmittableMember>();      // generated injector
                var nonEmittableMember = container.Resolve<CodeGenHierarchy.CodeGenNonEmittableMember>(); // reflection injector (all-or-nothing skip)
                var named = container.Resolve<CodeGenNamed>();                                          // generated injector, named members
                bool namedResolved = ReferenceEquals(named.Field, special) && ReferenceEquals(named.Property, special)
                                     && ReferenceEquals(named.Optional, special) && ReferenceEquals(named.FromMethod, special);

                // WithParameter override must beat the generated factory (regression for the
                // silent-drop bug) — proves the fix through the REAL emitted binder.
                var manual = new CodeGenDep();
                container.BindFluent<CodeGenOverride>().To<CodeGenOverride>().AsTransient().WithParameter<CodeGenDep>(manual);
                var overridden = container.Resolve<CodeGenOverride>();

                ok = hasTargetFactory && hasMarkedFactory && hasInjector && skippedValueParam
                     && visibleBaseInjector && emittableMemberInjector && nonEmittableInjectorAbsent
                     && postConstructInjector && namedEmitted && namedResolved && optionalEmitted
                     && target.Dep != null && ReferenceEquals(target.Dep, shared)
                     && multi.Dep != null && !multi.ParameterlessUsed
                     && injected.Dep != null && injected.Missing == null
                     && postConstruct.PostRan
                     && visibleBase.ReadDep() != null && emittableMember.HasDep && nonEmittableMember.HasDep
                     && ReferenceEquals(overridden.Dep, manual);
                detail = $"emittedFactory={hasTargetFactory} markedCtorFactory={hasMarkedFactory} injector={hasInjector} " +
                         $"valueParamSkipped={skippedValueParam} visibleBaseInjector={visibleBaseInjector} " +
                         $"emittableMemberInjector={emittableMemberInjector} nonEmittableInjectorAbsent={nonEmittableInjectorAbsent} " +
                         $"postConstructInjector={postConstructInjector} namedEmitted={namedEmitted} namedResolved={namedResolved} " +
                         $"optionalEmitted={optionalEmitted} optionalUnboundNull={injected.Missing == null} " +
                         $"targetReadonly={target.Dep != null} markedCtorWon={!multi.ParameterlessUsed} injected={injected.Dep != null} " +
                         $"postConstructRan={postConstruct.PostRan} " +
                         $"visibleBaseInjected={visibleBase.ReadDep() != null} emittableInjected={emittableMember.HasDep} " +
                         $"nonEmittableInjected={nonEmittableMember.HasDep} " +
                         $"withParamOverrideWins={ReferenceEquals(overridden.Dep, manual)}";
            }
            catch (Exception ex)
            {
                detail = $"EXCEPTION: {ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                try { container?.Dispose(); } catch (Exception ex) { Console.WriteLine($"[CodeGen] container.Dispose teardown: {ex.Message}"); }
                container = null;
                try { NexusRuntime.Reset(); NexusDI.ClearGeneratedRegistrations(); } catch (Exception ex) { Console.WriteLine($"[CodeGen] NexusRuntime.Reset teardown: {ex.Message}"); }
                // Keep the emitted binder on failure so the failing output can be inspected.
                if (ok)
                {
                    try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
                }
            }
            Report("CG1. Codegen_Emits_Compiles_And_Boots", ok, detail);
        }

        // ─── CG10: reflection, the editor binder and the source generator agree (#191) ───
        // Both generators replace the reflection path, so a difference changes what a game does depending on whether its
        // binder was regenerated. Every case runs through the three paths under both injection modes: the outcomes, logs
        // included, must be equal and must be the reflection path's documented semantic. The fixtures load from a file so
        // the editor generator scans them and the source generator reads the same text as its own compilation (CG2's
        // pattern); the file stays until the next run because later CodeGen tests reference the loaded assembly.
        private const string ParityAssemblyName = "NexusBench.ParityFixtures";
        private const string ParitySource = @"
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Nexus.Core;

namespace NexusBench.Parity
{
#pragma warning disable 0649, 0169, 0414
    public sealed class PDep { }
    public sealed class POther { }
    public sealed class PUnbound { }

    // item 1: a virtual [Inject] method runs once, through its override
    public class PVirtualBase
    {
        public int BaseCalls;
        [Inject] public virtual void Construct(PDep dep) { BaseCalls++; }
    }
    public sealed class PVirtual : PVirtualBase
    {
        public int OverrideCalls;
        public override void Construct(PDep dep) { OverrideCalls++; }
    }
    public class PVirtualMarkedBase
    {
        public int Calls;
        [Inject] public virtual void Construct(PDep dep) { Calls += 1; }
    }
    public sealed class PVirtualMarked : PVirtualMarkedBase
    {
        [Inject] public override void Construct(PDep dep) { Calls += 10; }
    }
    // an [Inject] declared on the override of a property its base did not mark
    public class PPropertyBase { public virtual PDep Dep { get; set; } }
    public sealed class PProperty : PPropertyBase { [Inject] public override PDep Dep { get; set; } }
    // a public field hidden by a derived field: both are injected
    public class PHiddenBase { [Inject] public PDep Value; }
    public sealed class PHidden : PHiddenBase { [Inject] public new PDep Value; }
    // item 11: same-named private fields at two levels, overloaded [Inject] methods
    public class PShadowBase { [Inject] private PDep _dep; }
    public sealed class PShadow : PShadowBase { [Inject] private PDep _dep; }
    public sealed class POverloads
    {
        public int One, Two;
        [Inject] public void Construct(PDep dep) { One++; }
        [Inject] public void Construct(PDep dep, POther other) { Two++; }
    }
    // item 2: [Inject(Name)] on every member kind and on an optional constructor parameter
    public sealed class PNamed
    {
        [Inject(Name = ""special"")] public PDep Field;
        [Inject(Name = ""special"")] public PDep Property { get; set; }
        [Inject(Name = ""special"")] private PDep _private;
        public PDep FromMethod;
        public readonly PDep FromConstructor;
        public PNamed([OptionalInject, Inject(Name = ""special"")] PDep dep) { FromConstructor = dep; }
        [Inject] public void Construct([Inject(Name = ""special"")] PDep dep) { FromMethod = dep; }
    }
    // the constructor form [Inject(""name"")], which the source generator dropped (#240), on a required constructor parameter
    public sealed class PNamedPositional
    {
        [Inject(""special"")] public PDep Field;
        [Inject(""special"")] public PDep Property { get; set; }
        [Inject(""special"")] private PDep _private;
        public PDep FromMethod;
        public readonly PDep FromConstructor;
        public PNamedPositional([Inject(""special"")] PDep dep) { FromConstructor = dep; }
        [Inject] public void Construct([Inject(""special"")] PDep dep) { FromMethod = dep; }
    }
    // a framework member type and a framework generic over a game type, which the editor generator left to reflection (#245)
    public sealed class PFrameworkMember
    {
        [Inject] public Random Rng;
        [Inject] public IReadOnlyList<PDep> Deps { get; set; }
    }
    // item 3: [OptionalInject] and C# defaults on constructor parameters
    public sealed class PCtorOptional
    {
        public readonly PUnbound Unbound;
        public readonly PDep Dep;
        public PCtorOptional([OptionalInject] PUnbound unbound, PDep dep) { Unbound = unbound; Dep = dep; }
    }
    public sealed class PCtorDefaultNull
    {
        public readonly PUnbound Unbound;
        public readonly PDep Dep;
        public PCtorDefaultNull(PDep dep, PUnbound unbound = null) { Unbound = unbound; Dep = dep; }
    }
    public sealed class PCtorDefaultString
    {
        public readonly string Label;
        public readonly PDep Dep;
        public PCtorDefaultString(PDep dep, string label = ""parity"") { Label = label; Dep = dep; }
    }
    // item 4: a required member the container cannot supply
    public sealed class PMissingField
    {
        [Inject] public PUnbound Missing;
        [Inject] public PDep Dep;
    }
    public sealed class PMissingProperty
    {
        [Inject] public PUnbound Missing { get; set; }
        [Inject] public PDep Dep { get; set; }
    }
    public sealed class PMissingMethod
    {
        public int Calls;
        [Inject] public void Construct(PDep dep, PUnbound unbound) { Calls++; }
    }
    // an unbound optional member keeps its initializer, as the reflection path leaves it
    public sealed class PKeepsInitializer
    {
        public static readonly PUnbound Sentinel = new PUnbound();
        [OptionalInject] public PUnbound Optional = Sentinel;
        [OptionalInject] private PUnbound _private = Sentinel;
    }
    // LazyInjection<T> members
    public sealed class PLazy
    {
        [Inject] public LazyInjection<PDep> Lazy;
        [Inject(Name = ""special"")] private LazyInjection<PDep> _named;
    }
    // an init-only [Inject] property
    public sealed class PInitOnly { [Inject] public PDep Dep { get; init; } }
    // a base class in another assembly (the harness) with a private setter and a private field
    public sealed class PExternal : NexusBench.ParityExternalBase { }
    // [Inject, OptionalInject] on one property (Pixel-Flow-Clone's shape)
    public sealed class PBothAttributes { [Inject, OptionalInject] public PUnbound Config { get; set; } }
#pragma warning restore 0649, 0169, 0414

    public static class ParityCases
    {
        public static readonly string[] Names =
        {
            ""PVirtual"", ""PVirtualMarked"", ""PProperty"", ""PHidden"", ""PShadow"", ""POverloads"", ""PNamed"", ""PNamedPositional"", ""PFrameworkMember"",
            ""PCtorOptional"", ""PCtorDefaultNull"", ""PCtorDefaultString"", ""PMissingField"", ""PMissingProperty"",
            ""PMissingMethod"", ""PKeepsInitializer"", ""PLazy"", ""PInitOnly"", ""PExternal"", ""PBothAttributes""
        };
        public static readonly PDep Shared = new PDep();
        public static readonly PDep Special = new PDep();

        public static string Run(string name, bool strict)
        {
            var di = new NexusDI();
            di.StrictInjection = strict;
            di.BindInstance(Shared);
            di.BindInstance(""special"", Special);
            di.BindInstance(new POther());
            di.BindInstance(new NexusBench.CodeGenDep());
            di.BindInstance(new Random(7));
            di.BindInstance<IReadOnlyList<PDep>>(new List<PDep> { Shared });
            var type = typeof(ParityCases).Assembly.GetType(""NexusBench.Parity."" + name);
            di.Bind(type, Lifetime.Transient);
            object instance = di.Resolve(type);
            string result = Dump(instance);
            if (name.StartsWith(""PMissing"", StringComparison.Ordinal))
            {
                di.BindInstance(new PUnbound());
                di.ReInjectAll();
                result += "" | after: "" + Dump(instance);
            }
            di.Dispose();
            return result;
        }

        public static string Dump(object instance)
        {
            var chain = new List<Type>();
            for (var t = instance.GetType(); t != null && t != typeof(object); t = t.BaseType) chain.Insert(0, t);
            var sb = new StringBuilder();
            foreach (var level in chain)
                foreach (var f in level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    sb.Append(level.Name).Append('.').Append(f.Name).Append('=').Append(Label(f.GetValue(instance))).Append(' ');
            return sb.ToString().TrimEnd();
        }

        private static string Label(object value)
        {
            if (value == null) return ""null"";
            if (ReferenceEquals(value, Shared)) return ""shared"";
            if (ReferenceEquals(value, Special)) return ""special"";
            if (ReferenceEquals(value, PKeepsInitializer.Sentinel)) return ""sentinel"";
            var type = value.GetType();
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(LazyInjection<>))
                return ""lazy("" + Label(type.GetProperty(""Value"").GetValue(value)) + "")"";
            if (value is int || value is string) return value.ToString();
            return type.Name;
        }
    }
}
";

        // Fixture types whose binder registration must survive the run: an injector the runtime drops as stale is a
        // generator that disagrees with the reflection metadata.
        private static readonly string[] ParityInjectorTypes =
        {
            "PVirtual", "PVirtualMarked", "PProperty", "PHidden", "PShadow", "POverloads", "PNamed", "PNamedPositional", "PFrameworkMember", "PMissingField",
            "PMissingProperty", "PMissingMethod", "PKeepsInitializer", "PLazy", "PInitOnly", "PExternal", "PBothAttributes"
        };
        private static readonly string[] ParityFactoryTypes = { "PCtorOptional", "PCtorDefaultNull", "PNamed", "PNamedPositional" };
        // A constructor default the binder does not repeat: no factory, and the binder's header says why.
        private static readonly string[] ParityReflectionFactoryTypes = { "PCtorDefaultString" };

        private static readonly (string Key, string[] Contains)[] ParityExpectations =
        {
            ("PVirtual", new[] { "PVirtualBase.BaseCalls=0", "PVirtual.OverrideCalls=1" }),
            ("PVirtualMarked", new[] { "PVirtualMarkedBase.Calls=10" }),
            ("PProperty", new[] { "PProperty.<Dep>k__BackingField=shared" }),
            ("PHidden", new[] { "PHiddenBase.Value=shared", "PHidden.Value=shared" }),
            ("PShadow", new[] { "PShadowBase._dep=shared", "PShadow._dep=shared" }),
            ("POverloads", new[] { "POverloads.One=1", "POverloads.Two=1" }),
            ("PNamed", new[] { "PNamed.Field=special", "PNamed.<Property>k__BackingField=special", "PNamed._private=special",
                               "PNamed.FromMethod=special", "PNamed.FromConstructor=special" }),
            ("PNamedPositional", new[] { "PNamedPositional.Field=special", "PNamedPositional.<Property>k__BackingField=special",
                "PNamedPositional._private=special", "PNamedPositional.FromMethod=special", "PNamedPositional.FromConstructor=special" }),
            ("PFrameworkMember", new[] { "PFrameworkMember.Rng=Random", "PFrameworkMember.<Deps>k__BackingField=List`1" }),
            ("PCtorOptional", new[] { "PCtorOptional.Unbound=null", "PCtorOptional.Dep=shared" }),
            ("PCtorDefaultNull", new[] { "PCtorDefaultNull.Unbound=null", "PCtorDefaultNull.Dep=shared" }),
            ("PCtorDefaultString", new[] { "PCtorDefaultString.Label=parity" }),
            ("PMissingField", new[] { "PMissingField.Missing=null PMissingField.Dep=shared | after: PMissingField.Missing=PUnbound",
                "[Error] [Nexus] [Inject] dependency 'NexusBench.Parity.PUnbound' for field 'NexusBench.Parity.PMissingField.Missing' is not registered; the field was left null." }),
            ("PMissingField (strict)", new[] { "throws InvalidOperationException: Strict injection failed: [Inject] field 'NexusBench.Parity.PMissingField.Missing'" }),
            ("PMissingProperty", new[] { "| after: PMissingProperty.<Missing>k__BackingField=PUnbound",
                "[Error] [Nexus] [Inject] dependency 'NexusBench.Parity.PUnbound' for property 'NexusBench.Parity.PMissingProperty.Missing' is not registered; the property was left null." }),
            ("PMissingProperty (strict)", new[] { "throws InvalidOperationException: Strict injection failed: [Inject] property 'NexusBench.Parity.PMissingProperty.Missing'" }),
            ("PMissingMethod", new[] { "PMissingMethod.Calls=0 | after: PMissingMethod.Calls=1",
                "[Error] [Nexus] [Inject] dependency 'NexusBench.Parity.PUnbound' for method 'NexusBench.Parity.PMissingMethod.Construct' is not registered; method invocation deferred." }),
            ("PMissingMethod (strict)", new[] { "throws InvalidOperationException: Strict injection failed: [Inject] method 'NexusBench.Parity.PMissingMethod.Construct' parameter 1" }),
            ("PKeepsInitializer", new[] { "PKeepsInitializer.Optional=sentinel", "PKeepsInitializer._private=sentinel" }),
            ("PLazy", new[] { "PLazy.Lazy=lazy(shared)", "PLazy._named=lazy(special)" }),
            ("PInitOnly", new[] { "PInitOnly.<Dep>k__BackingField=shared" }),
            ("PExternal", new[] { "ParityExternalBase.<Dep>k__BackingField=CodeGenDep", "ParityExternalBase._hidden=CodeGenDep" }),
            ("PBothAttributes", new[] { "PBothAttributes.<Config>k__BackingField=null" }),
        };

        private static void Test_Reflection_EditorBinder_SourceGenerator_Agree()
        {
            const string name = "CG10. Reflection_EditorBinder_SourceGenerator_Agree";
            string rootDir = NexusEditorSettings.OutputRoot;
            string dir = Path.Combine(Program.TempRoot, "nexus-parity");
            var problems = new List<string>();
            int compared = 0;
            try
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
                Directory.CreateDirectory(dir);
                string[] errors = EmitSource(ParitySource, ParityAssemblyName, out byte[] pe);
                if (errors.Length > 0)
                {
                    Report(name, false, "fixtures FAILED to compile: " + string.Join(" | ", errors.Take(3)));
                    return;
                }
                string path = Path.Combine(dir, ParityAssemblyName + ".dll");
                File.WriteAllBytes(path, pe);
                var fixtures = Assembly.LoadFrom(path);
                var cases = fixtures.GetType("NexusBench.Parity.ParityCases");
                var run = cases.GetMethod("Run");
                var names = (string[])cases.GetField("Names").GetValue(null);

                NexusRuntime.Reset();
                NexusDI.ClearGeneratedRegistrations();
                var reflection = RunParityCases(run, names);

                NexusRuntime.Reset();
                NexusDI.ClearGeneratedRegistrations();
                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                NexusCodeGenerator.GenerateBinder();
                string editorSource = File.ReadAllText(Path.Combine(rootDir, "NexusGeneratedBinder.g.cs"));
                var editor = RunThroughBinder("editor binder", editorSource, "NexusParityEditorBinder", fixtures, run, names, problems);

                NexusRuntime.Reset();
                NexusDI.ClearGeneratedRegistrations();
                string generatorSource = GenerateBinderSource(new Nexus.Generator.NexusBinderGenerator(), ParityAssemblyName, ParitySource);
                var generator = RunThroughBinder("source generator", generatorSource, "NexusParitySourceBinder", fixtures, run, names, problems);

                foreach (var key in reflection.Keys)
                {
                    string r = reflection[key];
                    var expectation = ParityExpectations.FirstOrDefault(x => x.Key == key);
                    if (expectation.Contains == null && key.EndsWith(" (strict)"))
                        expectation = ParityExpectations.FirstOrDefault(x => x.Key == key.Substring(0, key.Length - " (strict)".Length));
                    if (expectation.Contains == null) problems.Add($"{key}: no expectation");
                    else foreach (var part in expectation.Contains)
                        if (!r.Contains(part)) problems.Add($"{key}: reflection gave '{r}', expected '{part}'");
                    bool logsExpected = key.StartsWith("PMissing") && !key.EndsWith(" (strict)");
                    if (!logsExpected && r.Contains(" logs: ")) problems.Add($"{key}: reflection logged: {r}");
                    if (editor != null && editor.TryGetValue(key, out var e))
                    {
                        compared++;
                        if (e != r) problems.Add($"{key}: editor binder gave '{e}', reflection '{r}'");
                    }
                    if (generator != null && generator.TryGetValue(key, out var g))
                    {
                        compared++;
                        if (g != r) problems.Add($"{key}: source generator gave '{g}', reflection '{r}'");
                    }
                }
            }
            catch (Exception ex)
            {
                problems.Add($"EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try { NexusRuntime.Reset(); NexusDI.ClearGeneratedRegistrations(); } catch { }
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report(name, problems.Count == 0, problems.Count == 0
                ? $"{compared} generated outcomes equal the reflection path's, every outcome its documented semantic"
                : $"{problems.Count} problem(s): " + string.Join(" || ", problems.Take(14)));
        }

        /// <summary>Each case under non-strict then strict injection: its outcome (an exception unwrapped to its cause) and every Unity log line it wrote.</summary>
        private static Dictionary<string, string> RunParityCases(MethodInfo run, string[] names)
        {
            var results = new Dictionary<string, string>();
            foreach (bool strict in new[] { false, true })
                foreach (var caseName in names)
                {
                    var logs = new List<string>();
                    Action<string, string> listener = (level, text) => logs.Add("[" + level + "] " + text);
                    UnityEngine.Debug.Logged += listener;
                    string outcome;
                    try { outcome = (string)run.Invoke(null, new object[] { caseName, strict }); }
                    catch (TargetInvocationException ex)
                    {
                        Exception cause = ex;
                        while (cause is TargetInvocationException && cause.InnerException != null) cause = cause.InnerException;
                        outcome = "throws " + cause.GetType().Name + ": " + cause.Message;
                    }
                    finally { UnityEngine.Debug.Logged -= listener; }
                    results[caseName + (strict ? " (strict)" : "")] = outcome + (logs.Count > 0 ? " logs: " + string.Join(" ; ", logs) : "");
                }
            return results;
        }

        private static Dictionary<string, string> RunThroughBinder(string label, string source, string assemblyName, Assembly fixtures,
            MethodInfo run, string[] names, List<string> problems)
        {
            if (string.IsNullOrEmpty(source))
            {
                problems.Add(label + ": no binder emitted");
                return null;
            }
            string[] errors = CompileSource(source, assemblyName, out Assembly binder, out _);
            if (errors.Length > 0)
            {
                problems.Add($"{label} FAILED to compile ({errors.Length} errors): " + string.Join(" | ", errors.Take(4)));
                return null;
            }
            binder.GetType("Nexus.Generated.NexusGeneratedBinder").GetMethod("Initialize").Invoke(null, null);
            foreach (var t in ParityFactoryTypes)
                if (!NexusDI.HasRegisteredConstructorFactory(fixtures.GetType("NexusBench.Parity." + t))) problems.Add($"{label}: no constructor factory for {t}");
            foreach (var t in ParityReflectionFactoryTypes)
            {
                if (NexusDI.HasRegisteredConstructorFactory(fixtures.GetType("NexusBench.Parity." + t))) problems.Add($"{label}: {t} has a constructor factory");
                if (!source.Contains("//   NexusBench.Parity." + t + ": ")) problems.Add($"{label}: the binder's header does not say why {t} takes the reflection path");
            }
            var registered = GeneratedInjectorTypes();
            foreach (var t in ParityInjectorTypes)
                if (!registered.Contains(fixtures.GetType("NexusBench.Parity." + t))) problems.Add($"{label}: no injector for {t}");
            var results = RunParityCases(run, names);
            var kept = GeneratedInjectorTypes();
            foreach (var t in ParityInjectorTypes)
            {
                var type = fixtures.GetType("NexusBench.Parity." + t);
                if (registered.Contains(type) && !kept.Contains(type)) problems.Add($"{label}: the injector for {t} was dropped as stale");
            }
            return results;
        }

        private static HashSet<Type> GeneratedInjectorTypes()
            => new HashSet<Type>(((System.Collections.IDictionary)typeof(NexusDI)
                .GetField("s_customInjectors", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null)).Keys.Cast<Type>());

        // ─── CG11: an [Inject] member no path can set is rejected by all three (#191) ───
        // A get-only property, a static field and a static method were skipped in silence by the reflection path and both
        // generators. Runs last: once the fixture is loaded every editor generation throws, as it must.
        private const string InvalidInjectSource = @"
using Nexus.Core;

namespace NexusBench.InvalidInject
{
#pragma warning disable 0649
    public sealed class IDep { }
    public sealed class GetOnlyProperty { [Inject] public IDep Dep { get; } }
    public sealed class StaticField { [Inject] public static IDep Dep; }
    public sealed class StaticMethod { [Inject] public static void Construct(IDep dep) { } }
#pragma warning restore 0649
}
";

        /// <summary>
        /// #264: Unity applies Assets/csc.rsp to every assembly that has no csc.rsp of its own, and the generator emitted a
        /// binder into each one that references the runtime (the Nexus packages, a game's editor and test assemblies) and
        /// failed a test assembly on a fixture with an invalid [Inject] member. Only a game's runtime assembly gets a binder.
        /// </summary>
        private static void Test_SourceGenerator_Runs_Only_In_Game_Assemblies()
        {
            const string name = "CG13. SourceGenerator_Runs_Only_In_Game_Assemblies";
            const string injectable = "namespace NexusBench.Scope { public sealed class Dep { } public sealed class User { [Nexus.Core.Inject] public Dep D; } }";
            var problems = new List<string>();
            try
            {
                foreach (string assembly in new[] { "com.nexus.core", "com.nexus.fsm", "Nexus.Ads.Bridge.Nexus", "com.nexus.core.editor.tests", "MyGame.Tests", "Assembly-CSharp-Editor", "MyGame.Editor" })
                {
                    if (GenerateBinderSource(new Nexus.Generator.NexusBinderGenerator(), assembly, injectable).Length > 0) problems.Add(assembly + ": a binder");
                    var diagnostics = GenerateBinderDiagnostics(new Nexus.Generator.NexusBinderGenerator(), assembly, InvalidInjectSource);
                    if (diagnostics.Count > 0) problems.Add($"{assembly}: {string.Join(", ", diagnostics.Select(d => d.Id))}");
                }
                foreach (string assembly in new[] { "Assembly-CSharp", "MyGame" })
                    if (GenerateBinderSource(new Nexus.Generator.NexusBinderGenerator(), assembly, injectable).Length == 0) problems.Add(assembly + ": no binder");
            }
            catch (Exception ex)
            {
                problems.Add($"EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }
            Report(name, problems.Count == 0, problems.Count == 0
                ? "a Nexus package, editor or test compilation gets no binder and no diagnostic; Assembly-CSharp and a game asmdef get their binder"
                : string.Join(" || ", problems));
        }

        private static void Test_Unsettable_Inject_Members_Rejected()
        {
            const string name = "CG11. Unsettable_Inject_Members_Rejected";
            var problems = new List<string>();
            string rootDir = NexusEditorSettings.OutputRoot;
            string[] members = { "GetOnlyProperty.Dep", "StaticField.Dep", "StaticMethod.Construct" };
            try
            {
                var diagnostics = GenerateBinderDiagnostics(new Nexus.Generator.NexusBinderGenerator(), "NexusBench.InvalidInject", InvalidInjectSource);
                int sg003 = diagnostics.Count(d => d.Id == "NEXUS_SG003");
                if (sg003 != members.Length) problems.Add($"source generator reported {sg003} NEXUS_SG003 errors for {members.Length} members ({string.Join(" | ", diagnostics.Select(d => d.Id + " " + d.GetMessage()))})");

                string dir = Path.Combine(Program.TempRoot, "nexus-invalid-inject");
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
                Directory.CreateDirectory(dir);
                string[] errors = EmitSource(InvalidInjectSource, "NexusBench.InvalidInject", out byte[] pe);
                if (errors.Length > 0) { Report(name, false, "fixtures FAILED to compile: " + string.Join(" | ", errors.Take(3))); return; }
                string path = Path.Combine(dir, "NexusBench.InvalidInject.dll");
                File.WriteAllBytes(path, pe);
                var fixtures = Assembly.LoadFrom(path);

                NexusRuntime.Reset();
                NexusDI.ClearGeneratedRegistrations();
                foreach (var member in members)
                {
                    var type = fixtures.GetType("NexusBench.InvalidInject." + member.Split('.')[0]);
                    var container = new NexusDI();
                    try
                    {
                        container.Inject(Activator.CreateInstance(type));
                        problems.Add($"reflection injected {member} without an error");
                    }
                    catch (InvalidOperationException ex) when (ex.Message.Contains(member)) { }
                    catch (Exception ex) { problems.Add($"reflection threw for {member}: {ex.GetType().Name}: {ex.Message}"); }
                    finally { container.Dispose(); }
                }

                try
                {
                    if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                    NexusCodeGenerator.GenerateBinder();
                    problems.Add("the editor generator wrote a binder for the unsettable members");
                }
                catch (InvalidOperationException ex)
                {
                    foreach (var member in members)
                        if (!ex.Message.Contains(member)) problems.Add($"the editor generator's error does not name {member}: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                problems.Add($"EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try { NexusRuntime.Reset(); NexusDI.ClearGeneratedRegistrations(); } catch { }
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report(name, problems.Count == 0, problems.Count == 0
                ? "reflection, the editor generator and the source generator reject a get-only property, a static field and a static method"
                : string.Join(" || ", problems));
        }

        private const string ConditionsSource = @"
using Nexus.Core;
namespace NexusBench.Conditions
{
    public interface IDep { }
    public sealed class PlainType { [Inject] public IDep Dep; }
    public sealed class PlainWithUnknownDep { [Inject] public UnknownIfType Other; }
    public sealed class MemberIfType { [Inject] public IDep Dep; }
    public sealed class UnknownIfType { [Inject] public IDep Dep; }
    public sealed class UnknownCtorOnly { public UnknownCtorOnly(IDep dep) { } }
    internal sealed class InternalInjected { [Inject] public IDep Dep; }
    internal sealed class InternalCtorOnly { public InternalCtorOnly(IDep dep) { } }
    public sealed class OpenGeneric<T> { [Inject] public IDep Dep; }
    public sealed class ValueCtor { [Inject] public IDep Dep; public ValueCtor(int count) { } }
    public sealed class DefaultCtor { public DefaultCtor(string name = ""main"") { } }
    public struct PlainSignal { }
    internal sealed class HiddenCommand : ICommand<PlainSignal> { public void Execute(PlainSignal signal) { } }
}
";

        // What the binder's #if reading sees on disk for the fixture types above.
        private static readonly (string File, string Text)[] ConditionsFiles =
        {
            ("Plain.cs", "namespace NexusBench.Conditions\n{\n    public interface IDep { }\n    public sealed class PlainType { [Inject] public IDep Dep; }\n"
                + "    public sealed class PlainWithUnknownDep { [Inject] public UnknownIfType Other; }\n}\n"),
            ("MemberIf.cs", "namespace NexusBench.Conditions\n{\n    public sealed class MemberIfType\n    {\n#if UNITY_EDITOR\n        [Inject] public IDep Dep;\n#endif\n    }\n}\n"),
            // Simulate source edited into an unparsable condition after the fixture assembly
            // compiled. Comment-contained directives are now correctly ignored (#354).
            ("UnknownIf.cs", "namespace NexusBench.Conditions\n{\n#if an invalid expression\n#if UNITY_EDITOR\n"
                + "    public sealed class UnknownIfType { [Inject] public IDep Dep; }\n    public sealed class UnknownCtorOnly { public UnknownCtorOnly(IDep dep) { } }\n#endif\n}\n"),
        };

        // The types each generator leaves to the reflection path, and the reason it gives at the top of the binder.
        private static readonly (string Type, string Reason)[] FallbackReasons =
        {
            ("InternalInjected", "not visible from the binder (internal or private)"),
            ("OpenGeneric", "an open generic type: the binder names closed types only"),
            ("ValueCtor", "constructor parameter 'count' is a value type, which only an explicit value supplies"),
            ("DefaultCtor", "constructor parameter 'name' has a default value the binder does not repeat"),
            ("HiddenCommand", "its ICommand<PlainSignal> is dispatched through MethodInfo.Invoke: the binder cannot name the command or the signal"),
        };

        /// <summary>
        /// #191 items 7 and 9. Both generators left most shapes they cannot emit to the reflection path in silence (an
        /// internal or open generic injectable, a constructor they cannot repeat, a command they cannot name); each is now
        /// listed with its reason at the top of the binder. An #if the editor generator's reading could not parse counted
        /// as "always", so a type under it was named in players without it (CS0234), and an [Inject] member under an #if
        /// of its own was set through a FieldInfo the player does not have (an NRE only in release). Both now leave the
        /// binder and keep the reflection path, listed with the reason; the unparsable #if is logged.
        /// </summary>
        private static void Test_Binder_Leaves_Unknown_Conditions_To_Reflection()
        {
            const string name = "CG12. Binder_Lists_Every_Type_It_Leaves_To_Reflection";
            var problems = new List<string>();
            string rootDir = NexusEditorSettings.OutputRoot;
            string dir = Path.Combine(Program.TempRoot, "nexus-conditions");
            string rsp = Path.Combine(UnityEngine.Application.dataPath, "csc.rsp");
            var warnings = new List<string>();
            Action<string, string> listener = (level, text) => { if (level == "Warning") warnings.Add(text); };
            try
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
                Directory.CreateDirectory(dir);
                string[] errors = EmitSource(ConditionsSource, "NexusBench.Conditions", out byte[] pe);
                if (errors.Length > 0) { Report(name, false, "fixtures FAILED to compile: " + string.Join(" | ", errors.Take(3))); return; }
                string path = Path.Combine(dir, "NexusBench.Conditions.dll");
                File.WriteAllBytes(path, pe);
                Assembly.LoadFrom(path);
                var files = new List<string>();
                foreach (var (file, text) in ConditionsFiles)
                {
                    string filePath = Path.Combine(dir, file);
                    File.WriteAllText(filePath, text);
                    files.Add(filePath);
                }
                Nexus.Editor.AssemblyCatalog.TestSources = new Dictionary<string, (string[] Files, string[] Defines)>
                {
                    ["NexusBench.Conditions"] = (files.ToArray(), new[] { "UNITY_EDITOR" }),
                    ["NexusBench.ConditionsBinder"] = (new string[0], new[] { "UNITY_EDITOR" }),
                };
                Nexus.Editor.AssemblyCatalog.TestBinderAssembly = "NexusBench.ConditionsBinder";

                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                UnityEngine.Debug.Logged += listener;
                try { NexusCodeGenerator.GenerateBinder(); }
                finally { UnityEngine.Debug.Logged -= listener; }
                string binder = File.ReadAllText(Path.Combine(rootDir, "NexusGeneratedBinder.g.cs"));
                string linkXml = File.ReadAllText(Path.Combine(rootDir, "link.xml"));
                var code = binder.Split('\n').Where(l => !l.TrimStart().StartsWith("//")).ToArray();
                string header = string.Join("\n", binder.Split('\n').Where(l => l.StartsWith("//   ")));

                foreach (var emitted in new[] { "RegisterInjector<global::NexusBench.Conditions.PlainType>", "RegisterConstructorFactory<global::NexusBench.Conditions.PlainWithUnknownDep>" })
                    if (!code.Any(l => l.Contains(emitted))) problems.Add($"the binder lost {emitted}");
                if (code.Any(l => l.Contains("RegisterInjector<global::NexusBench.Conditions.PlainWithUnknownDep>")))
                    problems.Add("the injector of a type whose member type has an unknown #if was written");
                foreach (var left in new[] { "MemberIfType", "UnknownIfType", "UnknownCtorOnly" })
                {
                    var named = code.Where(l => l.Contains("NexusBench.Conditions." + left)).ToArray();
                    if (named.Length > 0) problems.Add($"the binder names {left}: {named[0].Trim()}");
                }
                if (!header.Contains($"NexusBench.Conditions.MemberIfType: an [Inject] member in {Path.Combine(dir, "MemberIf.cs")} (line 6) is declared under #if UNITY_EDITOR"))
                    problems.Add("the header does not give the member #if reason: " + header);
                if (!header.Contains("NexusBench.Conditions.UnknownIfType: every binder line that names it is left out: could not parse '#if (an invalid expression) && (UNITY_EDITOR)'"))
                    problems.Add("the header does not give the unparsable #if reason: " + header);
                if (warnings.Count(w => w.Contains("could not parse '#if (an invalid expression) && (UNITY_EDITOR)'")) != 1)
                    problems.Add("the unparsable #if was not logged once: " + string.Join(" | ", warnings));
                if (!linkXml.Contains("<type fullname=\"NexusBench.Conditions.UnknownCtorOnly\" preserve=\"nothing\"><method name=\".ctor\" /></type>"))
                    problems.Add("link.xml does not keep the constructor the factory no longer calls");
                // NexusDI resolves a public constructor of an internal class by reflection (#493): link.xml keeps it and the header lists the type.
                if (!linkXml.Contains("<type fullname=\"NexusBench.Conditions.InternalCtorOnly\" preserve=\"nothing\"><method name=\".ctor\" /></type>"))
                    problems.Add("link.xml does not keep the constructor of an internal constructor-only type");
                if (!header.Split('\n').Any(l => l.Contains("NexusBench.Conditions.InternalCtorOnly") && l.Contains("not visible from the binder")))
                    problems.Add("the header does not list an internal constructor-only type: " + header);
                foreach (var kept in new[] { "MemberIfType", "UnknownIfType" })
                    if (!linkXml.Contains($"<type fullname=\"NexusBench.Conditions.{kept}\" preserve=\"all\" />")) problems.Add($"link.xml does not keep {kept}");

                string sourceGenerator = GenerateBinderSource(new Nexus.Generator.NexusBinderGenerator(), "NexusBench.Conditions", ConditionsSource);
                string sourceHeader = string.Join("\n", sourceGenerator.Split('\n').Where(l => l.StartsWith("//   ")));
                foreach (var (type, reason) in FallbackReasons)
                {
                    if (!header.Split('\n').Any(l => l.Contains("NexusBench.Conditions." + type) && l.Contains(reason)))
                        problems.Add($"the editor binder does not list {type}: {reason}");
                    if (!sourceHeader.Split('\n').Any(l => l.Contains("NexusBench.Conditions." + type) && l.Contains(reason)))
                        problems.Add($"the source generator does not list {type}: {reason}");
                }
                // #493 on the generator path: the source generator names no internal constructor-only type (no `new`, no [Preserve]),
                // so with it on the editor step still has to write the constructor into link.xml.
                if (sourceGenerator.Split('\n').Any(l => !l.TrimStart().StartsWith("//") && l.Contains("NexusBench.Conditions.InternalCtorOnly")))
                    problems.Add("the source generator names an internal constructor-only type");
                File.WriteAllText(rsp, "-analyzer:Packages/com.nexus.core/SourceGenerators~/Nexus.SourceGenerator.dll\n");
                File.Delete(Path.Combine(rootDir, "NexusGeneratedBinder.g.cs"));
                NexusCodeGenerator.GenerateBinder();
                if (!File.ReadAllText(Path.Combine(rootDir, "link.xml")).Contains("<type fullname=\"NexusBench.Conditions.InternalCtorOnly\" preserve=\"nothing\"><method name=\".ctor\" /></type>"))
                    problems.Add("with the source generator on, link.xml does not keep the constructor of an internal constructor-only type");
            }
            catch (Exception ex)
            {
                problems.Add($"EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Nexus.Editor.AssemblyCatalog.TestSources = null;
                Nexus.Editor.AssemblyCatalog.TestBinderAssembly = null;
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
                try { File.Delete(rsp); } catch { }
            }
            Report(name, problems.Count == 0, problems.Count == 0
                ? $"both generators list {FallbackReasons.Length} shapes with their reason; an unparsable #if and an [Inject] member under its own #if keep their types on the reflection path, listed, logged and preserved"
                : string.Join(" || ", problems));
        }

        // --- CG22: the binder names only assemblies its own assembly references ---
        // A constructor parameter or [Inject] member type from an assembly the binder's assembly does not reference (a Unity
        // package such as TMPro, or a game assembly the binder's asmdef leaves out) is CS0246/CS0012 in the binder: the type
        // keeps the reflection path, listed in the header.

        private static void Test_Binder_Names_Only_Referenced_Assemblies()
        {
            const string name = "CG22. Binder_Names_Only_Referenced_Assemblies";
            var problems = new List<string>();
            string rootDir = NexusEditorSettings.OutputRoot;
            string dir = Path.Combine(Program.TempRoot, "nexus-refs");
            try
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
                Directory.CreateDirectory(dir);
                var fixtures = new[]
                {
                    ("NexusBench.RefLib", "namespace NexusBench.RefLib { public sealed class LibWidget { } }"),
                    ("NexusBench.RefOther", "using Nexus.Core; namespace NexusBench.RefOther { public sealed class OtherDep { [Inject] public object Any; } }"),
                    ("NexusBench.RefGame", @"using Nexus.Core;
namespace NexusBench.RefGame
{
    public interface IRefDep { }
    public sealed class Panel { public Panel(IRefDep dep) { } }
    public sealed class Hud { public Hud(NexusBench.RefLib.LibWidget widget) { } }
    public sealed class Holder { [Inject] public NexusBench.RefOther.OtherDep Other; }
    public sealed class Keeper { [Inject] public IRefDep Dep; }
}"),
                };
                foreach (var (assembly, source) in fixtures)
                {
                    string[] errors = EmitSource(source, assembly, out byte[] pe);
                    if (errors.Length > 0) { Report(name, false, "fixtures FAILED to compile: " + string.Join(" | ", errors.Take(3))); return; }
                    string path = Path.Combine(dir, assembly + ".dll");
                    File.WriteAllBytes(path, pe);
                    Assembly.LoadFrom(path);
                }
                // the binder's assembly references the game assembly and Nexus, not the library or the other game assembly
                Nexus.Editor.AssemblyCatalog.TestBinderReferences = new HashSet<string>
                    { "NexusBench.RefGame", typeof(NexusDI).Assembly.GetName().Name };

                if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
                NexusCodeGenerator.GenerateBinder();
                string binder = File.ReadAllText(Path.Combine(rootDir, "NexusGeneratedBinder.g.cs"));
                var code = binder.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)).ToArray();
                string header = string.Join("\n", binder.Split('\n').Where(l => l.StartsWith("//   ")));

                if (!code.Any(l => l.Contains("RegisterConstructorFactory<global::NexusBench.RefGame.Panel>")))
                    problems.Add("the binder lost the factory of a type whose parameter is in a referenced assembly");
                if (!code.Any(l => l.Contains("RegisterInjector<global::NexusBench.RefGame.Keeper>")))
                    problems.Add("the binder lost the injector of a type whose member is in a referenced assembly");
                foreach (var left in new[] { "NexusBench.RefLib.LibWidget", "NexusBench.RefOther.OtherDep" })
                {
                    var named = code.Where(l => l.Contains(left)).ToArray();
                    if (named.Length > 0) problems.Add($"the binder names {left}, an assembly it does not reference: {named[0].Trim()}");
                }
                foreach (var left in new[] { "NexusBench.RefGame.Hud", "NexusBench.RefGame.Holder" })
                    if (!header.Contains(left + ":")) problems.Add($"the header does not list {left} as left to reflection: " + header);
            }
            catch (Exception ex)
            {
                problems.Add($"EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Nexus.Editor.AssemblyCatalog.TestBinderReferences = null;
                try { if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true); } catch { }
            }
            Report(name, problems.Count == 0, problems.Count == 0
                ? "a constructor parameter and an [Inject] member type from an assembly the binder does not reference keep their types on the reflection path, listed; referenced ones are still emitted"
                : string.Join(" || ", problems));
        }

        /// <summary>Compiles without loading: a fixture loaded both from bytes and from its file is scanned twice by the editor generator.</summary>
        private static string[] EmitSource(string source, string assemblyName, out byte[] peBytes)
        {
            peBytes = null;
            var compilation = CSharpCompilation.Create(
                assemblyName,
                new[] { CSharpSyntaxTree.ParseText(source) },
                LoadedAssemblyReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using (var pe = new MemoryStream())
            {
                var emit = compilation.Emit(pe);
                if (!emit.Success)
                    return emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray();
                peBytes = pe.ToArray();
            }
            return Array.Empty<string>();
        }

        private static IReadOnlyList<Diagnostic> GenerateBinderDiagnostics(IIncrementalGenerator generator, string assemblyName, string source)
        {
            var compilation = CSharpCompilation.Create(
                assemblyName,
                new[] { CSharpSyntaxTree.ParseText(source) },
                LoadedAssemblyReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            CSharpGeneratorDriver.Create(generator).RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
            return diagnostics;
        }

        /// <summary>
        /// Compiles the emitted binder source with the Roslyn that ships inside the .NET SDK
        /// (no NuGet restore needed). References = every assembly already loaded in the harness,
        /// so the binder sees the exact same System + NexusBenchmark surface it would see in
        /// Unity's compilation. Returns the error diagnostics when compilation fails.
        /// </summary>
        private static string[] CompileGeneratedBinder(string source, out Assembly assembly)
            => CompileSource(source, "NexusGeneratedBinderHarness", out assembly, out _);

        /// <summary>Compiles a source string to an in-memory assembly (byte-loaded: empty
        /// Location), returning the emitted PE so callers can build explicit references to it.
        /// <paramref name="extraReferences"/> are appended after the AppDomain-wide scan.</summary>
        private static string[] CompileSource(string source, string assemblyName, out Assembly assembly, out byte[] peBytes, params MetadataReference[] extraReferences)
        {
            assembly = null;
            peBytes = null;
            var references = LoadedAssemblyReferences();
            if (extraReferences != null) references.AddRange(extraReferences);

            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var compilation = CSharpCompilation.Create(
                assemblyName,
                new[] { syntaxTree },
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            using (var pe = new MemoryStream())
            {
                var emit = compilation.Emit(pe);
                if (!emit.Success)
                {
                    return emit.Diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Select(d => d.ToString())
                        .ToArray();
                }
                pe.Position = 0;
                peBytes = pe.ToArray();
                assembly = Assembly.Load(peBytes);
            }
            return Array.Empty<string>();
        }

        /// <summary>Every file-backed assembly loaded in the harness: the surface the binder sees in Unity's compilation.
        /// Byte-loaded assemblies have no Location and are skipped.</summary>
        private static List<MetadataReference> LoadedAssemblyReferences()
        {
            var references = new List<MetadataReference>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                try
                {
                    string location = asm.Location;
                    if (string.IsNullOrEmpty(location)) continue;
                    references.Add(MetadataReference.CreateFromFile(location));
                }
                catch { }
            }
            return references;
        }

        /// <summary>True when the emitted binder contains a registration of the form
        /// <c>Kind&lt;[global::]Type</c> (the SG emits fully-qualified names with a `global::`
        /// prefix; the editor generator emits plain full names).</summary>
        private static bool HasRegistration(string source, string kind, string typeName)
            => source.Contains($"{kind}<global::{typeName}") || source.Contains($"{kind}<{typeName}");

        private static void Report(string name, bool ok, string detail)
        {
            Console.WriteLine($"[CodeGen] {(ok ? "PASS" : "FAIL")}  {name}: {detail}");
            ResultSink.Capture("CodeGen", name, ok, detail);
            if (!ok) _failures++;
        }
    }
}
