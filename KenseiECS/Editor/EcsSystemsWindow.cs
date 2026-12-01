#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEngine;

namespace KenseiECS.Editor {
    /// <summary>
    /// Editor window that shows the system tree of the root SystemsRunner in play mode
    /// and enables or disables systems at runtime. Under KENSEI_DEBUG it also shows
    /// the last and peak run time of every run system.
    ///
    /// Open via menu: KenseiECS → Systems
    /// Lists every live root runner (see EcsWorldPicker): those of MonoBehaviours implementing
    /// IEcsSystemsProvider (EcsBootstrap does) first, then root runners initialized in code. It binds
    /// the first one when none is picked; the dropdown in the toolbar switches between them. A runner
    /// of a world left alive by a previous play session is listed last and is never bound automatically.
    /// </summary>
    public class EcsSystemsWindow : EditorWindow {
        private const float IndentWidth = 16f;
        private const float ToggleWidth = 18f;
        private const float PhaseWidth = 44f;
        private const float TypeWidth = 180f;
        private const float MinTypeWidth = 70f;
        private const float MinNameWidth = 60f;
        private const float TimingWidth = 64f;
        private const float ResetPeaksWidth = 90f;
        // What the toolbar style and the control margins take from a row.
        private const float ToolbarPadding = 12f;

        // Held weakly, like every runner the windows list: showing a runner does not keep it (or its
        // world) alive. OnGUI holds it for the length of one call (see _guiRoot).
        private static WeakReference<SystemsRunner> _rootReference;

        private static SystemsRunner Root {
            get { return _rootReference != null && _rootReference.TryGetTarget(out var runner) ? runner : null; }
            set {
                if (value == null) {
                    _rootReference = null;
                } else if (value != Root) {
                    _rootReference = new WeakReference<SystemsRunner>(value);
                }
            }
        }

        // The width of the Type column in this OnGUI: the same in the header and in every row.
        private static float _typeWidth = TypeWidth;
        private static readonly GUIContent TickContent = new GUIContent();
        private static readonly GUIContent StateContent = new GUIContent();
        private static readonly GUIContent NameContent = new GUIContent();
        private static readonly GUIContent TypeContent = new GUIContent();

        private static GUIStyle _typeStyle;
        private static GUIStyle _disabledStyle;
        private static GUIStyle _phaseStyle;
        private static GUIStyle _numberStyle;

        private Vector2 _scrollPos;
        private double _lastRepaintTime;
        private double _lastAutoBindTime;
        // The shown runner for the length of one OnGUI: the collector cannot take it mid-draw.
        private SystemsRunner _guiRoot;

        private static GUIStyle TypeStyle {
            get {
                if (_typeStyle == null) {
                    _typeStyle = new GUIStyle(EditorStyles.miniLabel);
                    _typeStyle.normal.textColor = Color.gray;
                }
                return _typeStyle;
            }
        }

        private static GUIStyle DisabledStyle {
            get {
                if (_disabledStyle == null) {
                    _disabledStyle = new GUIStyle(EditorStyles.label);
                    _disabledStyle.normal.textColor = Color.gray;
                }
                return _disabledStyle;
            }
        }

        private static GUIStyle PhaseStyle {
            get {
                if (_phaseStyle == null) {
                    _phaseStyle = new GUIStyle(EditorStyles.miniLabel) {
                        fontStyle = FontStyle.Italic
                    };
                    _phaseStyle.normal.textColor = new Color(0.3f, 0.6f, 1f);
                }
                return _phaseStyle;
            }
        }

        private static GUIStyle NumberStyle {
            get {
                if (_numberStyle == null) {
                    _numberStyle = new GUIStyle(EditorStyles.label) {
                        alignment = TextAnchor.MiddleRight
                    };
                }
                return _numberStyle;
            }
        }

        [MenuItem("KenseiECS/Systems")]
        private static void Open() {
            var window = GetWindow<EcsSystemsWindow>("KenseiECS Systems");
            window.Show();
        }

        // Statics survive Enter Play Mode without domain reload, so the hook lives
        // outside any window instance: a runner from a previous session must never
        // be shown in the next one.
        [InitializeOnLoadMethod]
        private static void HookPlayModeChanges() {
            EditorApplication.playModeStateChanged += ClearRoot;
        }

        private static void ClearRoot(PlayModeStateChange state) {
            if (state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.ExitingPlayMode) {
                Root = null;
            }
        }

        private void OnEnable() {
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable() {
            EditorApplication.update -= OnEditorUpdate;
        }

        private void OnEditorUpdate() {
            if (!EditorApplication.isPlaying) {
                return;
            }

            double now = EditorApplication.timeSinceStartup;

            // Auto-bind at most once per second
            if (!IsRootValid()) {
                Root = null;
                if (now - _lastAutoBindTime > 1.0) {
                    _lastAutoBindTime = now;
                    TryAutoBind();
                }
            }

            // Repaint at most ~10 times per second
            if (now - _lastRepaintTime > 0.1) {
                _lastRepaintTime = now;
                Repaint();
            }
        }

        private static bool IsRootValid() {
            return IsLive(Root);
        }

        private static bool IsLive(SystemsRunner runner) {
            return EcsWorldPicker.IsLive(runner);
        }

        // The first live root runner: a provider's, else the first initialized in code. A provider
        // that still hands out the runner of a world it has destroyed is skipped, so the live runner
        // of another one is found.
        private static void TryAutoBind() {
            var runner = EcsWorldPicker.FirstRunner();
            if (runner != null) {
                Root = runner;
            }
        }

        private void OnGUI() {
            if (!EditorApplication.isPlaying) {
                EditorGUILayout.HelpBox("Enter play mode to see the systems.", MessageType.Info);
                return;
            }

            if (!IsRootValid()) {
                Root = null;
                // Nothing is bound automatically to a runner left from a previous play session, and
                // for up to a second to any other: what is listed can be picked meanwhile.
                bool hasRunners = EcsWorldPicker.HasRunners();
                if (hasRunners) {
                    EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
                    Root = EcsWorldPicker.RunnerPopup(null, position.width - ToolbarPadding);
                    GUILayout.FlexibleSpace();
                    EditorGUILayout.EndHorizontal();
                }
                EditorGUILayout.HelpBox(
                    hasRunners
                        ? "Pick a root runner in the dropdown above."
                        : "No SystemsRunner found.\nAdd an EcsBootstrap (or another MonoBehaviour implementing IEcsSystemsProvider) to your scene, or Init a SystemsRunner in code.",
                    MessageType.Info);
                return;
            }

            _guiRoot = Root;
            try {
                // A narrow window takes the room from the Type column, down to MinTypeWidth, and
                // then from the names: the timings stay in the window.
                float fixedWidth = ToggleWidth + 3 * IndentWidth + PhaseWidth + MinNameWidth + 32f;
#if KENSEI_DEBUG
                fixedWidth += 2 * TimingWidth;
#endif
                _typeWidth = Mathf.Clamp(position.width - fixedWidth, MinTypeWidth, TypeWidth);

                _guiRoot = DrawToolbar(position.width);
                if (_guiRoot == null) {
                    return;
                }
                DrawHeader();

                _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos);
                DrawRootRow(_guiRoot);
                DrawRunner(_guiRoot, 1);
                EditorGUILayout.EndScrollView();
            } finally {
                _guiRoot = null;
            }
        }

        // =================================================================
        // Toolbar and header
        // =================================================================

        // One row when the window has room for it; else the dropdown takes the first row and the
        // tick, the state and Reset peaks the second, so nothing is cut or pushed out.
        // Returns the runner to draw: the picked one.
        private static SystemsRunner DrawToolbar(float windowWidth) {
            var root = Root;
            if (root == null) {
                return null;
            }
            TickContent.text = $"Tick: {root.World.Tick}";
            StateContent.text = root.IsInitialized ? "Initialized" : "Not initialized";
            // The tick grows by a digit now and then: its room is that of a longer number.
            float tickWidth = Mathf.Max(80f, EditorStyles.label.CalcSize(TickContent).x + 8f);
            float stateWidth = EditorStyles.label.CalcSize(StateContent).x + 8f;
            float restWidth = tickWidth + stateWidth + ToolbarPadding;
#if KENSEI_DEBUG
            restWidth += ResetPeaksWidth;
#endif
            float available = windowWidth - ToolbarPadding;
            bool oneRow = EcsWorldPicker.RunnerPopupWidth(available) + restWidth <= windowWidth;

            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            var picked = EcsWorldPicker.RunnerPopup(root, available);
            if (picked != root) {
                Root = picked;
                root = picked;
            }
            if (!oneRow) {
                GUILayout.FlexibleSpace();
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            }
            GUILayout.Label(TickContent, EditorStyles.label, GUILayout.Width(tickWidth));
            GUILayout.Label(StateContent, EditorStyles.label, GUILayout.Width(stateWidth));

            GUILayout.FlexibleSpace();

#if KENSEI_DEBUG
            if (GUILayout.Button("Reset peaks", EditorStyles.toolbarButton, GUILayout.Width(ResetPeaksWidth))) {
                ResetTimings(root);
            }
#endif

            EditorGUILayout.EndHorizontal();
            return root;
        }

        private static void DrawHeader() {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Space(ToggleWidth);
            GUILayout.Label("System", EditorStyles.miniLabel, GUILayout.MinWidth(MinNameWidth), GUILayout.ExpandWidth(true));
            GUILayout.Label("Type", EditorStyles.miniLabel, GUILayout.Width(_typeWidth));
#if KENSEI_DEBUG
            GUILayout.Label("Last ms", NumberStyle, GUILayout.Width(TimingWidth));
            GUILayout.Label("Peak ms", NumberStyle, GUILayout.Width(TimingWidth));
#endif
            EditorGUILayout.EndHorizontal();
        }

        // =================================================================
        // System tree
        // =================================================================

        private static void DrawRootRow(SystemsRunner root) {
            EditorGUILayout.BeginHorizontal();
            GUILayout.Space(ToggleWidth);
            GUILayout.Label("Root", EditorStyles.boldLabel, GUILayout.MinWidth(MinNameWidth), GUILayout.ExpandWidth(true));
            TypeLabel(EditorTypeNames.Of(root.GetType()));
#if KENSEI_DEBUG
            GUILayout.Space(TimingWidth * 2);
#endif
            EditorGUILayout.EndHorizontal();
        }

        private static void DrawRunner(SystemsRunner runner, int depth) {
            for (int i = 0; i < runner.SystemCount; i++) {
                var info = runner.GetSystemInfo(i);
                DrawSystemRow(runner, i, info, depth);
                if (info.ChildRunner != null) {
                    DrawRunner(info.ChildRunner, depth + 1);
                }
            }
        }

        private static void DrawSystemRow(SystemsRunner runner, int index, SystemsRunner.SystemInfo info, int depth) {
            bool canToggle = info.IsRunnable || info.ChildRunner != null;

            EditorGUILayout.BeginHorizontal();
            GUILayout.Space(depth * IndentWidth);

            if (canToggle) {
                bool enabled = EditorGUILayout.Toggle(info.IsEnabled, GUILayout.Width(ToggleWidth));
                if (enabled != info.IsEnabled) {
                    runner.SetActive(index, enabled);
                }
            } else {
                GUILayout.Space(ToggleWidth);
            }

            GUIStyle nameStyle;
            if (canToggle && !info.IsEnabled) {
                nameStyle = DisabledStyle;
            } else if (info.ChildRunner != null) {
                nameStyle = EditorStyles.boldLabel;
            } else {
                nameStyle = EditorStyles.label;
            }
            // A name or type longer than its column is cut; the tooltip has all of it.
            NameContent.text = info.Name;
            NameContent.tooltip = info.Name;
            GUILayout.Label(NameContent, nameStyle, GUILayout.MinWidth(MinNameWidth), GUILayout.ExpandWidth(true));

            if (info.IsSeparatePhase) {
                GUILayout.Label("phase", PhaseStyle, GUILayout.Width(PhaseWidth));
            }

            TypeLabel(EditorTypeNames.Of(info.System.GetType()));

#if KENSEI_DEBUG
            if (info.IsRunnable) {
                GUILayout.Label(info.LastRunMs.ToString("F2"), NumberStyle, GUILayout.Width(TimingWidth));
                GUILayout.Label(info.PeakRunMs.ToString("F2"), NumberStyle, GUILayout.Width(TimingWidth));
            } else {
                GUILayout.Label("-", NumberStyle, GUILayout.Width(TimingWidth));
                GUILayout.Label("-", NumberStyle, GUILayout.Width(TimingWidth));
            }
#endif

            EditorGUILayout.EndHorizontal();
        }

        private static void TypeLabel(string type) {
            TypeContent.text = type;
            TypeContent.tooltip = type;
            GUILayout.Label(TypeContent, TypeStyle, GUILayout.Width(_typeWidth));
        }

#if KENSEI_DEBUG
        private static void ResetTimings(SystemsRunner runner) {
            runner.ResetTimings();
            for (int i = 0; i < runner.SystemCount; i++) {
                var child = runner.GetSystemInfo(i).ChildRunner;
                if (child != null) {
                    ResetTimings(child);
                }
            }
        }
#endif
    }
}
#endif
