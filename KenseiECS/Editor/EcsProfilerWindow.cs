#if UNITY_EDITOR && KENSEI_DEBUG
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace KenseiECS.Editor {
    /// <summary>
    /// Editor window for viewing ECS profiler events.
    /// Shows entity lifecycle history with timestamps and call stacks.
    /// Supports clicking on entities to view their history,
    /// with back/forward navigation.
    ///
    /// Open via menu: KenseiECS → Profiler
    /// Enable profiling: EcsProfiler.Enable(world);
    /// Entity debug names come from the world being recorded (the one passed to EcsProfiler.Enable);
    /// the "Names" dropdown in the toolbar shows it and can switch to another world until recording
    /// starts for a different one.
    /// </summary>
    public class EcsProfilerWindow : EditorWindow {
        private const int EventsPerPage = 200;
        private const int MaxNavHistory = 50;

        // A snapshot copies the whole ring buffer (up to MaxEvents structs), so it is
        // refreshed at most this often while recording instead of on every OnGUI.
        private const double SnapshotInterval = 0.5;

        private Vector2 _scrollPos;
        private Vector2 _stackScrollPos;
        private string _searchFilter = "";
        private int _selectedEvent = -1;
        private ProfileEventType? _typeFilter;

        // Entity navigation — back/forward history
        private int? _focusedEntity;
        private readonly List<int> _navHistory = new();
        private int _navIndex = -1;
        private int _currentPage;
        private bool _hasNextPage;

        private IReadOnlyList<ProfileEvent> _events;
        private bool _snapshotWhileEnabled;
        private bool _snapshotStale;
        private double _lastSnapshotTime;
        private double _lastRepaintTime;

        // The world whose debug names label the entities, and the world the profiler was last seen
        // recording. Both weak: the window does not keep a world alive. The names follow the
        // recorded world: the events come from it alone, so the names of another world would be
        // missing or, where an index and a generation coincide, those of an unrelated entity.
        private WeakReference<World> _namesWorld;
        private WeakReference<World> _recordedWorld;

        // What the toolbar style and the control margins take from a row.
        private const float ToolbarPadding = 12f;
        private const float EventsLabelWidth = 86f;
        private const float MinSearchWidth = 100f;
        private const float MaxSearchWidth = 200f;
        private const float ClearWidth = 50f;

        private static readonly GUIContent NamesLabel = new GUIContent("Names",
            "World whose debug names label the entities: the one being recorded (EcsProfiler.Enable). A world picked here is used until recording starts for another world");
        private static readonly GUIContent[] FilterLabels = {
            new GUIContent("All"),
            new GUIContent("Created", "Show only entity creation events"),
            new GUIContent("Destroyed", "Show only entity destruction events"),
            new GUIContent("+Comp", "Show only component added events"),
            new GUIContent("-Comp", "Show only component removed events"),
            new GUIContent("Grow", "Show only storage that grew during play: past its reserve, or not reserved")
        };
        private static readonly ProfileEventType?[] FilterTypes = {
            null, ProfileEventType.Created, ProfileEventType.Destroyed, ProfileEventType.ComponentAdded,
            ProfileEventType.ComponentRemoved, ProfileEventType.StorageGrown
        };
        private static readonly float[] FilterWidths = new float[6];
        private static readonly GUIContent EventsContent = new GUIContent();

        // Generation of the entity each event belongs to, parallel to _events (see ResolveGenerations).
        private int[] _eventGenerations = Array.Empty<int>();
        private readonly Dictionary<int, int> _slotGenerations = new();

        // Cached GUIStyles
        private static GUIStyle _entityLinkStyle;
        private static GUIStyle _stackTraceStyle;

        private static GUIStyle EntityLinkStyle {
            get {
                if (_entityLinkStyle == null) {
                    _entityLinkStyle = new GUIStyle(EditorStyles.miniButton) {
                        alignment = TextAnchor.MiddleLeft,
                        fontStyle = FontStyle.Bold
                    };
                }
                return _entityLinkStyle;
            }
        }

        private static GUIStyle StackTraceStyle {
            get {
                if (_stackTraceStyle == null) {
                    _stackTraceStyle = new GUIStyle(EditorStyles.label) {
                        wordWrap = true,
                        richText = false
                    };
                }
                return _stackTraceStyle;
            }
        }

        [MenuItem("KenseiECS/Profiler")]
        private static void Open() {
            var window = GetWindow<EcsProfilerWindow>("KenseiECS Profiler");
            window.Show();
        }

        private void OnEnable() {
            EditorApplication.update += ThrottledRepaint;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        private void OnDisable() {
            EditorApplication.update -= ThrottledRepaint;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
        }

        // Without domain reload the window instance survives into the next play session,
        // where the old selection and navigation would index into a fresh event list.
        private void OnPlayModeChanged(PlayModeStateChange state) {
            // The profiler drops the previous session's events when play mode starts;
            // retake the snapshot so they do not linger in the window.
            if (state == PlayModeStateChange.EnteredPlayMode) {
                _events = null;
                return;
            }

            if (state != PlayModeStateChange.ExitingEditMode) {
                return;
            }

            _namesWorld = null;
            _recordedWorld = null;
            _events = null;
            _selectedEvent = -1;
            _currentPage = 0;
            ClearNavigation();
        }

        private void ThrottledRepaint() {
            double now = EditorApplication.timeSinceStartup;

            // While stopped the buffer changes only through Enable and Clear, so one
            // snapshot taken after recording stops stays valid.
            bool enabled = EcsProfiler.IsEnabled;
            if (_events == null || _snapshotStale || enabled != _snapshotWhileEnabled
                || (enabled && now - _lastSnapshotTime > SnapshotInterval)) {
                RefreshSnapshot();
                Repaint();
            }

            FollowRecordedWorld();

            if (!EditorApplication.isPlaying) {
                return;
            }

            if (now - _lastRepaintTime > 0.1) {
                _lastRepaintTime = now;
                Repaint();
            }
        }

        // The names follow the recording: when the profiler records a world it was not recording
        // when last looked at, that world names the entities, whatever was picked before. While
        // recording is stopped the last recorded world keeps naming them (its events are still shown).
        private void FollowRecordedWorld() {
            var recorded = EcsProfiler.RecordedWorld;
            if (recorded == null) {
                return;
            }
            if (_recordedWorld == null || !_recordedWorld.TryGetTarget(out var last) || last != recorded) {
                _recordedWorld = new WeakReference<World>(recorded);
                _namesWorld = _recordedWorld;
            }
        }

        // Null when there is none, or when it was destroyed or collected.
        private World NamesWorld() {
            return _namesWorld != null && _namesWorld.TryGetTarget(out var world) && EcsWorldPicker.IsLive(world) ? world : null;
        }

        private void OnGUI() {
            // Past the first frame the snapshot is retaken only in ThrottledRepaint, outside
            // OnGUI, so Layout and Repaint of one frame see the same events.
            if (_events == null) {
                RefreshSnapshot();
            }
            if (Event.current.type == EventType.Layout) {
                FollowRecordedWorld();
            }

            if (!EcsProfiler.IsEnabled) {
                if (_events.Count == 0) {
                    EditorGUILayout.HelpBox(
                        "Profiler is not enabled.\nCall EcsProfiler.Enable(world) from your code.",
                        MessageType.Info);
                    return;
                }

                // World.Destroy disables the profiler but keeps its events: show what was recorded.
                EditorGUILayout.HelpBox(
                    "Recording stopped (the world was destroyed or EcsProfiler.Disable was called).\nShowing the events recorded before that.",
                    MessageType.Info);
            }

            DrawToolbar();
            DrawNavBar();

            EditorGUILayout.BeginVertical();

            // Event list — 60% height
            _scrollPos = EditorGUILayout.BeginScrollView(
                _scrollPos, GUILayout.Height(position.height * 0.55f));
            DrawEventList();
            EditorGUILayout.EndScrollView();

            // Separator
            EditorGUILayout.LabelField("", GUI.skin.horizontalSlider);

            // Stack trace — remaining height
            _stackScrollPos = EditorGUILayout.BeginScrollView(_stackScrollPos);
            DrawStackTrace();
            EditorGUILayout.EndScrollView();

            EditorGUILayout.EndVertical();
        }

        // =================================================================
        // Toolbar
        // =================================================================

        // Three groups: the event count with the type filters, the world that names the entities,
        // and the search field with Clear. They share one row while the window has room for it; a
        // narrower window moves the names and the search to a second row, and a still narrower one
        // gives each group a row of its own. Nothing is cut or left outside the window.
        private void DrawToolbar() {
            float width = position.width;
            float available = width - ToolbarPadding;
            EventsContent.text = $"Events: {_events.Count}";
            float eventsWidth = Mathf.Max(EventsLabelWidth, Mathf.Ceil(EditorStyles.label.CalcSize(EventsContent).x) + 6f);
            float filtersWidth = eventsWidth + ToolbarPadding;
            for (int i = 0; i < FilterLabels.Length; i++) {
                FilterWidths[i] = Mathf.Ceil(EditorStyles.toolbarButton.CalcSize(FilterLabels[i]).x) + 6f;
                filtersWidth += FilterWidths[i];
            }
            bool hasWorlds = EcsWorldPicker.HasWorlds();
            float namesLabelWidth = Mathf.Ceil(EditorStyles.miniLabel.CalcSize(NamesLabel).x) + 6f;
            float namesWidth = hasWorlds ? namesLabelWidth + EcsWorldPicker.WorldPopupWidth(available - namesLabelWidth) + ToolbarPadding : 0f;
            float searchWidth = MinSearchWidth + ClearWidth + ToolbarPadding;
            bool oneRow = filtersWidth + namesWidth + searchWidth <= width;
            bool twoRows = !oneRow && namesWidth + searchWidth <= width;

            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label(EventsContent, EditorStyles.label, GUILayout.Width(eventsWidth));
            for (int i = 0; i < FilterLabels.Length; i++) {
                DrawFilterButton(FilterLabels[i], FilterTypes[i], FilterWidths[i]);
            }
            GUILayout.FlexibleSpace();
            if (!oneRow) {
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            }

            if (hasWorlds) {
                GUILayout.Label(NamesLabel, EditorStyles.miniLabel, GUILayout.Width(namesLabelWidth));
                var names = NamesWorld();
                var picked = EcsWorldPicker.WorldPopup(names, available - namesLabelWidth);
                if (picked != names) {
                    _namesWorld = new WeakReference<World>(picked);
                }
                GUILayout.FlexibleSpace();
                if (!oneRow && !twoRows) {
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
                }
            }

            // On a row it shares, the search field keeps to its usual width; alone, it takes the row.
            bool searchAlone = !oneRow && !twoRows;
            string newSearch = EditorGUILayout.TextField(
                _searchFilter, EditorStyles.toolbarSearchField,
                GUILayout.MinWidth(MinSearchWidth), searchAlone ? GUILayout.ExpandWidth(true) : GUILayout.MaxWidth(MaxSearchWidth));
            if (newSearch != _searchFilter) {
                _searchFilter = newSearch;
                _currentPage = 0;
            }

            if (GUILayout.Button("Clear", EditorStyles.toolbarButton, GUILayout.Width(ClearWidth))) {
                _searchFilter = "";
                EcsProfiler.Clear();
                _snapshotStale = true;
                _selectedEvent = -1;
                _currentPage = 0;
                ClearNavigation();
            }

            EditorGUILayout.EndHorizontal();
        }

        private void DrawFilterButton(GUIContent content, ProfileEventType? type, float width) {
            var oldColor = GUI.backgroundColor;
            if (_typeFilter == type) {
                GUI.backgroundColor = Color.cyan;
            }

            if (GUILayout.Button(content, EditorStyles.toolbarButton, GUILayout.Width(width))) {
                _typeFilter = type;
                _currentPage = 0;
            }

            GUI.backgroundColor = oldColor;
        }

        // =================================================================
        // Navigation bar — back/forward + focused entity
        // =================================================================

        private void DrawNavBar() {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);

            // Back button
            EditorGUI.BeginDisabledGroup(!CanGoBack());
            if (GUILayout.Button("<", EditorStyles.toolbarButton, GUILayout.Width(30))) {
                GoBack();
            }
            EditorGUI.EndDisabledGroup();

            // Forward button
            EditorGUI.BeginDisabledGroup(!CanGoForward());
            if (GUILayout.Button(">", EditorStyles.toolbarButton, GUILayout.Width(30))) {
                GoForward();
            }
            EditorGUI.EndDisabledGroup();

            // Current focus: an entity index, so its history spans every entity that used the slot.
            if (_focusedEntity.HasValue) {
                string entityName = DebugName(_focusedEntity.Value, SlotOccupant);
                EditorGUILayout.LabelField(
                    entityName == null
                        ? $"Entity {_focusedEntity.Value} history"
                        : $"Entity {_focusedEntity.Value} \"{entityName}\" history",
                    EditorStyles.boldLabel, GUILayout.Width(220));

                if (GUILayout.Button("Show All", EditorStyles.toolbarButton, GUILayout.Width(70))) {
                    _focusedEntity = null;
                    _selectedEvent = -1;
                    _currentPage = 0;
                }
            } else {
                EditorGUILayout.LabelField("All events", GUILayout.Width(150));
            }

            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();
        }

        // =================================================================
        // Event list with pagination
        // =================================================================

        private const float TickWidth = 50f;
        private const float TimeWidth = 70f;
        private const float TypeWidth = 122f;
        private const float EntityWidth = 160f;
        private const float MinEntityWidth = 84f;
        private const float MinComponentWidth = 50f;
        // The window width at which the Entity column is at its narrowest: the fixed columns, the
        // narrowest Component column, the margins between them and the scrollbar.
        private const float NarrowListWidth = TickWidth + TimeWidth + TypeWidth + MinComponentWidth + 54f;
        private float _entityWidth = EntityWidth;
        private static readonly GUIContent CellContent = new GUIContent();

        private void DrawEventList() {
            // Headers
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            // The Entity and Component columns give way in a narrow window; the others keep their width.
            _entityWidth = Mathf.Clamp(position.width - NarrowListWidth, MinEntityWidth, EntityWidth);
            EditorGUILayout.LabelField("Tick", GUILayout.Width(TickWidth));
            EditorGUILayout.LabelField("Time (ms)", GUILayout.Width(TimeWidth));
            EditorGUILayout.LabelField("Type", GUILayout.Width(TypeWidth));
            EditorGUILayout.LabelField("Entity", GUILayout.Width(_entityWidth));
            EditorGUILayout.LabelField("Component", GUILayout.MinWidth(MinComponentWidth));
            EditorGUILayout.EndHorizontal();

            string filterLower = string.IsNullOrEmpty(_searchFilter)
                ? null
                : _searchFilter.ToLowerInvariant();

            int displayed = 0;
            int skipped = 0;
            int skipTarget = _currentPage * EventsPerPage;
            _hasNextPage = false;

            for (int i = _events.Count - 1; i >= 0; i--) {
                var evt = _events[i];

                // Type filter
                if (_typeFilter.HasValue && evt.Type != _typeFilter.Value) {
                    continue;
                }

                // Entity focus filter
                if (_focusedEntity.HasValue && evt.EntityIndex != _focusedEntity.Value) {
                    continue;
                }

                // Search filter
                if (filterLower != null) {
                    if (!evt.MatchesSearch(filterLower)) {
                        continue;
                    }
                }

                if (skipped < skipTarget) {
                    skipped++;
                    continue;
                }

                // One more match past a full page means a next page exists.
                if (displayed >= EventsPerPage) {
                    _hasNextPage = true;
                    break;
                }

                DrawEventRow(evt, i);
                displayed++;
            }

            // Pagination
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            EditorGUI.BeginDisabledGroup(_currentPage <= 0);
            if (GUILayout.Button("< Prev", EditorStyles.toolbarButton, GUILayout.Width(60))) {
                _currentPage--;
            }
            EditorGUI.EndDisabledGroup();

            EditorGUILayout.LabelField($"Page {_currentPage + 1}", EditorStyles.miniLabel, GUILayout.Width(60));

            EditorGUI.BeginDisabledGroup(!_hasNextPage);
            if (GUILayout.Button("Next >", EditorStyles.toolbarButton, GUILayout.Width(60))) {
                _currentPage++;
            }
            EditorGUI.EndDisabledGroup();

            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();
        }

        private void DrawEventRow(ProfileEvent evt, int index) {
            bool selected = _selectedEvent == index;

            var bgColor = GUI.backgroundColor;
            GUI.backgroundColor = selected
                ? new Color(0.3f, 0.5f, 0.8f)
                : GetEventColor(evt.Type);

            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);

            EditorGUILayout.LabelField(evt.Tick.ToString(), GUILayout.Width(TickWidth));
            EditorGUILayout.LabelField($"{evt.TimestampMs:F1}", GUILayout.Width(TimeWidth));
            EditorGUILayout.LabelField(evt.Type.ToString(), GUILayout.Width(TypeWidth));

            // Clickable entity link; storage events belong to no entity. A label longer than its
            // column is cut: the tooltip has all of it.
            if (evt.EntityIndex < 0) {
                EditorGUILayout.LabelField("-", GUILayout.Width(_entityWidth));
            } else {
                CellContent.text = EntityLabel(evt.EntityIndex, _eventGenerations[index]);
                CellContent.tooltip = CellContent.text;
                if (GUILayout.Button(CellContent, EntityLinkStyle, GUILayout.Width(_entityWidth))) {
                    NavigateTo(evt.EntityIndex);
                }
            }

            CellContent.text = evt.ComponentType ?? "-";
            CellContent.tooltip = evt.ComponentType;
            EditorGUILayout.LabelField(CellContent, GUILayout.MinWidth(MinComponentWidth));

            EditorGUILayout.EndHorizontal();
            GUI.backgroundColor = bgColor;

            // Click row to select (show stack trace)
            var rect = GUILayoutUtility.GetLastRect();
            if (Event.current.type == EventType.MouseDown
                && rect.Contains(Event.current.mousePosition)
                && Event.current.button == 0) {
                _selectedEvent = index;
                Event.current.Use();
            }
        }

        private void RefreshSnapshot() {
            var previous = _events;
            _events = EcsProfiler.GetEvents();
            FollowRecordedWorld();
            _snapshotWhileEnabled = EcsProfiler.IsEnabled;
            _lastSnapshotTime = EditorApplication.timeSinceStartup;
            _snapshotStale = false;

            ResolveGenerations();
            KeepSelection(previous);

            // Recording restarted or was cleared from code, or MaxEvents shrank: stay on a page
            // that exists. The filters only narrow the list, so this bound holds with them too.
            int lastPage = Math.Max(0, (_events.Count - 1) / EventsPerPage);
            if (_currentPage > lastPage) {
                _currentPage = lastPage;
            }
        }

        // The buffer is a ring: once it is full, every new event drops the oldest one and moves the
        // rest down, so the index of the selected row names another event in the next snapshot.
        // Find the selected event again (it never moves up), or drop the selection when it has left
        // the buffer.
        private void KeepSelection(IReadOnlyList<ProfileEvent> previous) {
            if (_selectedEvent < 0) {
                return;
            }
            if (previous == null || _selectedEvent >= previous.Count) {
                _selectedEvent = -1;
                return;
            }

            var selected = previous[_selectedEvent];
            for (int i = Math.Min(_selectedEvent, _events.Count - 1); i >= 0; i--) {
                if (SameEvent(_events[i], selected)) {
                    _selectedEvent = i;
                    return;
                }
            }
            _selectedEvent = -1;
        }

        private static bool SameEvent(ProfileEvent a, ProfileEvent b) {
            return a.TimestampMs == b.TimestampMs
                && a.Type == b.Type
                && a.EntityIndex == b.EntityIndex
                && a.Generation == b.Generation
                && a.Tick == b.Tick
                && ReferenceEquals(a.ComponentType, b.ComponentType)
                && ReferenceEquals(a.CallStack, b.CallStack);
        }

        // Component events carry no generation (ProfileEvent.Generation is set for Created and
        // Destroyed only). An event belongs to the entity of the slot's last Created or Destroyed
        // event before it; before the slot's first one in the buffer, to the entity a later
        // Destroyed ends. When the next one is a Created, the event belongs to an earlier entity of
        // the slot (EarlierEntity); without any, to the entity in the slot now (SlotOccupant).
        private void ResolveGenerations() {
            int count = _events.Count;
            if (_eventGenerations.Length < count) {
                // Sized for a full buffer, so a filling buffer does not reallocate on every snapshot.
                _eventGenerations = new int[Math.Max(count, EcsProfiler.MaxEvents)];
            }

            _slotGenerations.Clear();
            for (int i = 0; i < count; i++) {
                var evt = _events[i];
                int generation = evt.Generation;
                if (evt.EntityIndex >= 0) {
                    if (generation > 0) {
                        _slotGenerations[evt.EntityIndex] = generation;
                    } else if (_slotGenerations.TryGetValue(evt.EntityIndex, out int last)) {
                        generation = last;
                    }
                }
                _eventGenerations[i] = generation;
            }

            _slotGenerations.Clear();
            for (int i = count - 1; i >= 0; i--) {
                var evt = _events[i];
                if (evt.EntityIndex < 0) {
                    continue;
                }
                if (evt.Generation > 0) {
                    _slotGenerations[evt.EntityIndex] = evt.Type == ProfileEventType.Destroyed
                        ? evt.Generation
                        : EarlierEntity;
                } else if (_eventGenerations[i] == SlotOccupant
                           && _slotGenerations.TryGetValue(evt.EntityIndex, out int next)) {
                    _eventGenerations[i] = next;
                }
            }
        }

        private static Color GetEventColor(ProfileEventType type) {
            return type switch {
                ProfileEventType.Created          => new Color(0.6f, 0.9f, 0.6f),
                ProfileEventType.Destroyed        => new Color(0.9f, 0.6f, 0.6f),
                ProfileEventType.ComponentAdded   => new Color(0.6f, 0.8f, 0.9f),
                ProfileEventType.ComponentRemoved => new Color(0.9f, 0.8f, 0.6f),
                ProfileEventType.StorageGrown     => new Color(1.0f, 0.55f, 0.35f),
                _                                 => Color.white
            };
        }

        // =================================================================
        // Stack trace panel
        // =================================================================

        private void DrawStackTrace() {
            if (_selectedEvent < 0 || _selectedEvent >= _events.Count) {
                EditorGUILayout.LabelField("Select an event to view its call stack.",
                    EditorStyles.centeredGreyMiniLabel);
                return;
            }

            var evt = _events[_selectedEvent];

            EditorGUILayout.LabelField(
                evt.EntityIndex < 0
                    ? $"Tick {evt.Tick} - {evt.Type} - {evt.ComponentType} at {evt.TimestampMs:F1}ms"
                    : $"Tick {evt.Tick} - {evt.Type} - {EntityLabel(evt.EntityIndex, _eventGenerations[_selectedEvent])} at {evt.TimestampMs:F1}ms",
                EditorStyles.boldLabel);

            if (!string.IsNullOrEmpty(evt.CallStack)) {
                EditorGUILayout.LabelField(evt.CallStack, StackTraceStyle);
            } else {
                EditorGUILayout.LabelField(
                    "No call stack captured. Set EcsProfiler.CaptureStacks = true to enable.");
            }
        }

        // =================================================================
        // Entity labels — debug names come from the recorded world (see FollowRecordedWorld)
        // =================================================================

        // Generation arguments other than a real generation (which starts at 1): the event does not
        // say which entity of the slot it was.
        // SlotOccupant: no later entity used the slot (an entity from before the recording).
        private const int SlotOccupant = 0;
        // EarlierEntity: a later entity used the slot, so the one there now is not it.
        private const int EarlierEntity = -1;

        // The generation is shown only when known. The debug name is that of the entity in the slot
        // now, so it is shown only when that is the event's entity: a reused slot holds another one.
        private string EntityLabel(int entityIndex, int generation) {
            string label = generation > 0 ? $"E({entityIndex}v{generation})" : $"E({entityIndex})";
            string entityName = DebugName(entityIndex, generation);
            return entityName == null ? label : $"{label} \"{entityName}\"";
        }

        private string DebugName(int entityIndex, int generation) {
            var world = NamesWorld();
            if (generation == EarlierEntity || world == null
                || !world.TryGetEntity(entityIndex, out var entity)) {
                return null;
            }
            return generation == SlotOccupant || entity.Generation == generation ? world.GetName(entity) : null;
        }

        // =================================================================
        // Navigation — back/forward history
        // =================================================================

        private void NavigateTo(int entityIndex) {
            if (_focusedEntity.HasValue && _focusedEntity.Value == entityIndex) {
                return;
            }

            // Trim forward history when navigating to new entity
            if (_navIndex < _navHistory.Count - 1) {
                _navHistory.RemoveRange(_navIndex + 1, _navHistory.Count - _navIndex - 1);
            }

            _navHistory.Add(entityIndex);
            _navIndex = _navHistory.Count - 1;
            _focusedEntity = entityIndex;
            _selectedEvent = -1;
            _currentPage = 0;

            // Cap history size
            if (_navHistory.Count > MaxNavHistory) {
                int excess = _navHistory.Count - MaxNavHistory;
                _navHistory.RemoveRange(0, excess);
                _navIndex -= excess;
            }
        }

        private bool CanGoBack() {
            return _navIndex > 0;
        }

        private bool CanGoForward() {
            return _navIndex < _navHistory.Count - 1;
        }

        private void GoBack() {
            if (!CanGoBack()) {
                return;
            }
            _navIndex--;
            _focusedEntity = _navHistory[_navIndex];
            _selectedEvent = -1;
            _currentPage = 0;
        }

        private void GoForward() {
            if (!CanGoForward()) {
                return;
            }
            _navIndex++;
            _focusedEntity = _navHistory[_navIndex];
            _selectedEvent = -1;
            _currentPage = 0;
        }

        private void ClearNavigation() {
            _focusedEntity = null;
            _navHistory.Clear();
            _navIndex = -1;
        }
    }
}
#endif
