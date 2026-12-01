#if UNITY_2018_1_OR_NEWER
using UnityEngine;

namespace KenseiECS {
    /// <summary>
    /// Scene entry point that owns a World, its SharedData and three SystemsRunners
    /// driven by Update, FixedUpdate and LateUpdate. Subclass it, register systems in
    /// Configure and put the subclass on a GameObject; the editor windows discover it
    /// automatically.
    ///
    /// Lifecycle: Awake creates the world and the runners, calls Configure, then registers
    /// FixedUpdateSystems and LateUpdateSystems in Systems as the phases "fixed" and "late",
    /// so World and Shared are usable from other scripts' Start. Start calls Warmup (or only
    /// Init when "Warmup On Start" is off). Update, FixedUpdate and LateUpdate each run their
    /// runner only while it is initialized. OnDestroy destroys the systems, then the world.
    ///
    /// The names "fixed" and "late" are reserved in the update runner: see Configure.
    ///
    /// Awake, Start, Update, FixedUpdate, LateUpdate and OnDestroy are protected virtual. A
    /// subclass that needs one of these Unity messages overrides it and calls the base method:
    /// Unity calls only the most derived method with that name, so a subclass method that merely
    /// has the same name (without override) replaces the bootstrap's one. The compiler warns
    /// about such a method (CS0114), and the bootstrap reports it in the Console: see Awake.
    /// A subclass method with one of these names and with parameters (`void Update(float dt)`)
    /// compiles without a warning and stops the message altogether; the bootstrap reports it too.
    ///
    /// Usage:
    /// <code>
    ///   public sealed class GameBootstrap : EcsBootstrap {
    ///       [SerializeField] private GameConfig _config;
    ///
    ///       protected override void Configure(SystemsRunner update, SystemsRunner fixedUpdate, SystemsRunner lateUpdate, SharedData shared) {
    ///           shared.Add(_config);
    ///
    ///           update
    ///               .Add(new InputSystem())
    ///               .Add(new MovementSystem(), "movement")
    ///               .OneFrame&lt;DamageEvent&gt;();
    ///
    ///           fixedUpdate.Add(new PhysicsSystem());
    ///           lateUpdate.Add(new SyncTransformSystem());
    ///       }
    ///   }
    /// </code>
    /// </summary>
    [DisallowMultipleComponent]
    public abstract class EcsBootstrap : MonoBehaviour, IEcsWorldProvider, IEcsSystemsProvider {
        // The names of the FixedUpdateSystems and LateUpdateSystems phases in Systems. Code finds
        // the phases by them (GetRunner, SetActive, IsActive), so they never change.
        private const string FixedPhase = "fixed";
        private const string LatePhase = "late";

        [SerializeField] private bool _warmupOnStart = true;

        // One report per bootstrap, whichever message notices first that Awake did not run.
        private bool _awakeMissingReported;

        /// <summary> The world this bootstrap owns. Created in Awake. </summary>
        public World World { get; private set; }

        /// <summary> Root runner, driven by Update. FixedUpdateSystems and LateUpdateSystems are its "fixed" and "late" phases. </summary>
        public SystemsRunner Systems { get; private set; }

        /// <summary> Shared data passed to every system's Init. </summary>
        public SharedData Shared { get; private set; }

        /// <summary> Runner driven by FixedUpdate. </summary>
        public SystemsRunner FixedUpdateSystems { get; private set; }

        /// <summary> Runner driven by LateUpdate. </summary>
        public SystemsRunner LateUpdateSystems { get; private set; }

        /// <summary> World configuration. Override to tune initial capacities. </summary>
        protected virtual WorldConfig CreateConfig() =>
            WorldConfig.Default();

        /// <summary>
        /// Register systems, one-frame components and shared data. Called once from Awake.
        /// The names "fixed" and "late" are reserved in update: after Configure, Awake registers
        /// fixedUpdate and lateUpdate in update under them as phases. Do not register a system,
        /// group or phase in update under either name: under KENSEI_DEBUG Awake then throws
        /// InvalidOperationException naming that system, and the phases are not registered (so
        /// they never run); in release nothing checks it, and the name refers to both
        /// registrations, so SetActive, IsActive and IndexOf with it may reach your system
        /// instead of the phase. Runners nested in update have names of their own and may use
        /// these. Do not register fixedUpdate or lateUpdate in another runner here: a runner can
        /// be registered only once, so registering it as a phase would then throw.
        /// </summary>
        protected abstract void Configure(SystemsRunner update, SystemsRunner fixedUpdate, SystemsRunner lateUpdate, SharedData shared);

        /// <summary>
        /// Unity message. Creates the world, the shared data and the runners, calls Configure and
        /// registers the fixed and late runners as phases. An override must call base.Awake()
        /// before it uses World, Shared or the runners.
        /// A subclass method named Awake that is not an override replaces this one (Unity calls
        /// only the most derived method): the world is never created. Start and the update
        /// messages then do nothing, and the first of them to run logs an error that names the
        /// cause; OnDestroy has nothing to destroy. In the editor and under KENSEI_DEBUG, Awake
        /// also logs an error for every other message of this class (Start, Update, FixedUpdate,
        /// LateUpdate, OnDestroy) that a subclass replaces the same way, unless the replacing
        /// method calls the one it hides (base.Update() from a `new` method passes the message on).
        /// A subclass method with the name of one of these messages and with parameters
        /// (`void Update(float dt)`) is reported there too: Unity finds a message by name alone,
        /// does not call a method that takes parameters and looks no further, so the bootstrap's
        /// own method is never called.
        /// </summary>
        protected virtual void Awake() {
#if UNITY_EDITOR || KENSEI_DEBUG
            ReportReplacedMessages();
#endif
            World = new World(CreateConfig());
            Shared = new SharedData();
            Systems = new SystemsRunner(World, Shared);
            FixedUpdateSystems = new SystemsRunner(World);
            LateUpdateSystems = new SystemsRunner(World);

            Configure(Systems, FixedUpdateSystems, LateUpdateSystems, Shared);

            // The phases come after Configure, so they are initialized after the update systems
            // and destroyed before them.
#if KENSEI_DEBUG
            ThrowIfPhaseNameTaken(FixedPhase, nameof(FixedUpdateSystems));
            ThrowIfPhaseNameTaken(LatePhase, nameof(LateUpdateSystems));
#endif
            Systems
                .AddPhase(FixedPhase, FixedUpdateSystems)
                .AddPhase(LatePhase, LateUpdateSystems);
        }

#if KENSEI_DEBUG
        // AddPhase throws for a used name too, but its message cannot say that the name belongs to
        // EcsBootstrap, which registers the phase after Configure.
        private void ThrowIfPhaseNameTaken(string phase, string runner) {
            int index = Systems.IndexOfExplicitName(phase);
            if (index < 0) {
                return;
            }
            var info = Systems.GetSystemInfo(index);
            string taken = info.ChildRunner == null ? info.System.GetType().Name
                : info.IsSeparatePhase ? "a phase" : "a group";
            throw new System.InvalidOperationException(
                $"EcsBootstrap: Configure registered {taken} in the update runner under the name \"{phase}\" (index {index}). " +
                $"EcsBootstrap reserves \"{FixedPhase}\" and \"{LatePhase}\" there: after Configure it registers {runner} under \"{phase}\" " +
                "as a phase, and GetRunner, SetActive and IsActive find the phase by that name. Register the system under another name");
        }
#endif

#if UNITY_EDITOR || KENSEI_DEBUG
        // What stops working when a subclass method replaces the message of that name.
        private static readonly string[] ReplaceableMessages = { "Start", "Update", "FixedUpdate", "LateUpdate", "OnDestroy" };
        private static readonly string[] ReplacedConsequences = {
            "the systems are never initialized and none of them runs",
            "the update systems never run",
            "the fixed-update systems never run",
            "the late-update systems never run",
            "the systems and the world are never destroyed"
        };

        // A subclass method with the name of a Unity message of this class that is not an override
        // of it (declared without a modifier, or with `new`): Unity calls only the most derived
        // method of that name. Such a method that calls the one it hides (base.Update()) passes the
        // message on and is not reported; neither is an override, which is expected to call base. A
        // replaced Awake cannot be found here, since this code then never runs: see IsCreated.
        // A method of that name with parameters is worse: when it is the one Unity finds, the
        // message is not sent at all (see MessageWithParameters).
        private void ReportReplacedMessages() {
            const System.Reflection.BindingFlags declared = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            for (int i = 0; i < ReplaceableMessages.Length; i++) {
                string message = ReplaceableMessages[i];
                var withParameters = MessageWithParameters(message);
                if (withParameters != null) {
                    // Nothing receives the message, so whether a parameterless method below passes
                    // it on no longer matters.
                    Debug.LogError(
                        $"EcsBootstrap: {Signature(withParameters)} has the name of the Unity message {message} and takes parameters. " +
                        $"Unity does not call a message method that takes parameters and looks no further, so EcsBootstrap.{message}() is never called " +
                        $"and {ReplacedConsequences[i]} (the editor also logs \"Script error ({GetType().Name}): {message}() can not take parameters.\"). " +
                        $"Rename {withParameters.DeclaringType.Name}.{message}: a MonoBehaviour method named {message} must have no parameters", this);
                    continue;
                }
                for (var type = GetType(); type != null && type != typeof(EcsBootstrap); type = type.BaseType) {
                    var method = type.GetMethod(message, declared, null, System.Type.EmptyTypes, null);
                    if (method == null || method.GetBaseDefinition().DeclaringType == typeof(EcsBootstrap) || CallsHiddenMessage(method)) {
                        continue;
                    }
                    Debug.LogError(
                        $"EcsBootstrap: {type.Name}.{message}() replaces EcsBootstrap.{message}() instead of overriding it. " +
                        $"Unity calls only the most derived method with that name, so {ReplacedConsequences[i]}. " +
                        $"Declare it as 'protected override void {message}()' and call base.{message}() from it", this);
                }
            }
        }

        // The method with parameters that Unity takes for the message `message`, or null. Unity looks
        // for a message by name alone: in the most derived class that declares an instance method of
        // that name it takes the first one declared, and if that one has parameters it calls nothing
        // (in the editor it logs "Script error: Update() can not take parameters"). So
        // `public void Update(float dt)` in a subclass stops EcsBootstrap.Update() from being called,
        // although it overrides and hides nothing for the compiler. An overload declared after a
        // parameterless method of the same class, or in a base of the class that declares the
        // parameterless one, is never looked at and is not reported.
        private System.Reflection.MethodInfo MessageWithParameters(string message) {
            const System.Reflection.BindingFlags declared = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            for (var type = GetType(); type != null && type != typeof(EcsBootstrap); type = type.BaseType) {
                System.Reflection.MethodInfo first = null;
                try {
                    var methods = type.GetMethods(declared);
                    for (int i = 0; i < methods.Length; i++) {
                        // Declaration order is the order of the metadata tokens.
                        if (methods[i].Name == message && (first == null || methods[i].MetadataToken < first.MetadataToken)) {
                            first = methods[i];
                        }
                    }
                } catch (System.Exception) {
                    // No metadata to read (a stripped player under KENSEI_DEBUG): nothing is reported.
                    return null;
                }
                if (first != null) {
                    return first.GetParameters().Length > 0 ? first : null;
                }
            }
            return null;
        }

        // "GameBootstrap.Update(Single dt)"
        private static string Signature(System.Reflection.MethodInfo method) {
            var parameters = method.GetParameters();
            var text = new System.Text.StringBuilder();
            text.Append(method.DeclaringType.Name).Append('.').Append(method.Name).Append('(');
            for (int i = 0; i < parameters.Length; i++) {
                if (i > 0) {
                    text.Append(", ");
                }
                text.Append(parameters[i].ParameterType.Name).Append(' ').Append(parameters[i].Name);
            }
            return text.Append(')').ToString();
        }

        // The method calls a parameterless method of the same name declared on a base class of its own
        // (base.Update(), compiled as `call`): it passes the message on. The call may sit in a method
        // the compiler made: the state machine of an iterator (IEnumerator Start) or of an async
        // method, a lambda or local function, and the proxy through which those reach base.Start().
        // Such methods are followed (calls and delegates made of them). True also when the IL cannot
        // be read (an IL2CPP player under KENSEI_DEBUG): nothing is reported then rather than a
        // replacement that may not be one.
        private static bool CallsHiddenMessage(System.Reflection.MethodInfo method) {
            System.Reflection.MethodBase body = method;
            var stateMachine = (System.Runtime.CompilerServices.StateMachineAttribute)System.Attribute.GetCustomAttribute(
                method, typeof(System.Runtime.CompilerServices.StateMachineAttribute));
            if (stateMachine != null) {
                body = stateMachine.StateMachineType.GetMethod("MoveNext",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (body == null) {
                    return true;
                }
            }
            return CallsHiddenMessage(body, method.DeclaringType, method.Name, 0) != false;
        }

        // `type` derives from `baseType`. A generic class compares by its definition: the IL of a generic
        // class (and of its state machines) names its base class open, B<T>, where the subclass has B<int>.
        private static bool DerivesFrom(System.Type type, System.Type baseType) {
            var definition = baseType.IsGenericType ? baseType.GetGenericTypeDefinition() : baseType;
            for (var t = type.BaseType; t != null; t = t.BaseType) {
                if (t == baseType || (t.IsGenericType && t.GetGenericTypeDefinition() == definition)) {
                    return true;
                }
            }
            return false;
        }

        // null when the IL of `body` cannot be read.
        private static bool? CallsHiddenMessage(System.Reflection.MethodBase body, System.Type owner, string name, int depth) {
            byte[] il;
            try {
                il = body.GetMethodBody()?.GetILAsByteArray();
            } catch (System.Exception) {
                return null;
            }
            if (il == null) {
                return null;
            }
            var declaring = body.DeclaringType;
            var typeArguments = declaring != null && declaring.IsGenericType ? declaring.GetGenericArguments() : null;
            const byte call = 0x28;
            // A byte equal to an opcode inside another instruction's operand resolves to no method, or
            // to one that does not match.
            for (int i = 0; i + 4 < il.Length; i++) {
                int at;
                if (il[i] == call) {
                    at = i + 1;
                } else if (il[i] == 0xFE && il[i + 1] == 0x06 && i + 5 < il.Length) {
                    // ldftn: a delegate of a lambda or local function.
                    at = i + 2;
                } else {
                    continue;
                }
                System.Reflection.MethodBase called;
                try {
                    called = body.Module.ResolveMethod(System.BitConverter.ToInt32(il, at), typeArguments, null);
                } catch (System.Exception) {
                    continue;
                }
                if (called == null || called.DeclaringType == null) {
                    continue;
                }
                if (called.Name == name && called.GetParameters().Length == 0 && DerivesFrom(owner, called.DeclaringType)) {
                    return true;
                }
                // A compiler-generated method (its name has angle brackets): look into it.
                if (depth < 4 && called.Name.IndexOf('<') >= 0 && CallsHiddenMessage(called, owner, name, depth + 1) == true) {
                    return true;
                }
            }
            return false;
        }
#endif

        // False when Awake did not create the world: a subclass method named Awake replaced it,
        // or it threw before the world existed (an exception in CreateConfig). The messages then
        // have nothing to work with; without this check they would throw NullReferenceException,
        // the update ones on every frame.
        private bool IsCreated() {
            if (Systems != null) {
                return true;
            }
            if (!_awakeMissingReported) {
                _awakeMissingReported = true;
                string type = GetType().Name;
#if UNITY_EDITOR || KENSEI_DEBUG
                var withParameters = MessageWithParameters("Awake");
                if (withParameters != null) {
                    Debug.LogError(
                        $"EcsBootstrap: {type} has no world, because {Signature(withParameters)} has the name of the Unity message Awake and takes parameters. " +
                        "Unity does not call a message method that takes parameters and looks no further, so EcsBootstrap.Awake() is never called " +
                        $"and no system is initialized or run (the editor also logs \"Script error ({type}): Awake() can not take parameters.\"). " +
                        $"Rename {withParameters.DeclaringType.Name}.Awake: a MonoBehaviour method named Awake must have no parameters", this);
                    return false;
                }
#endif
                Debug.LogError(
                    $"EcsBootstrap: {type} has no world, because EcsBootstrap.Awake() did not run or failed before it created one, " +
                    "so no system is initialized or run. " +
                    $"If {type} (or a class between it and EcsBootstrap) declares a method named Awake, that method replaces EcsBootstrap.Awake(): " +
                    "Unity calls only the most derived method with that name. Declare it as 'protected override void Awake()' and call base.Awake() first", this);
            }
            return false;
        }

        /// <summary>
        /// Unity message. Initializes the systems: Warmup, or only Init when "Warmup On Start" is
        /// off. An override must call base.Start().
        /// </summary>
        protected virtual void Start() {
            if (!IsCreated()) {
                return;
            }
            if (_warmupOnStart) {
                Systems.Warmup();
            } else {
                Systems.Init();
            }
        }

        // Each runner runs only while it is initialized. Start can fail part-way through Init
        // (the rollback leaves every runner uninitialized), and when Awake failed before the
        // phases were registered, Init never reaches them: without these guards they would run
        // systems that never initialized (or throw every frame under KENSEI_DEBUG), and a phase
        // that is not registered would advance the world tick on every call, like a root runner.

        /// <summary> Unity message. Runs Systems while it is initialized. An override must call base.Update(). </summary>
        protected virtual void Update() {
            if (IsCreated() && Systems.IsInitialized) {
                Systems.Run();
            }
        }

        /// <summary> Unity message. Runs FixedUpdateSystems while it is initialized. An override must call base.FixedUpdate(). </summary>
        protected virtual void FixedUpdate() {
            if (IsCreated() && FixedUpdateSystems.IsInitialized) {
                FixedUpdateSystems.Run();
            }
        }

        /// <summary> Unity message. Runs LateUpdateSystems while it is initialized. An override must call base.LateUpdate(). </summary>
        protected virtual void LateUpdate() {
            if (IsCreated() && LateUpdateSystems.IsInitialized) {
                LateUpdateSystems.Run();
            }
        }

        /// <summary>
        /// Unity message. Destroys the systems, then the world, also when the Destroy of a system
        /// throws. When both throw, the systems' exception is the one that leaves (the first one, as
        /// everywhere in the lifecycle), and the world's is logged as an error instead of replacing it.
        /// An override must call base.OnDestroy(), after its own code that still needs the world.
        /// </summary>
        protected virtual void OnDestroy() {
            // Nothing to destroy, and nothing new to report: the object is going away.
            if (Systems == null) {
                return;
            }
            try {
                Systems.Destroy();
            } catch (System.Exception) {
                // A `finally` would let an exception of World.Destroy replace the one in flight.
                try {
                    World.Destroy();
                } catch (System.Exception later) {
                    Debug.LogError(
                        $"EcsBootstrap: World.Destroy of {GetType().Name} threw after the Destroy of a system had thrown. " +
                        $"The systems' exception is rethrown; this is the world's one: {later}", this);
                }
                throw;
            }
            World.Destroy();
        }
    }
}
#endif
