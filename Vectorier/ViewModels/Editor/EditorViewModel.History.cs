using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Vectorier.Models.Scene;
using Vectorier.Services.Localization;

namespace Vectorier.ViewModels.Editor;

/// <summary>
/// Undo/redo by whole-scene snapshots. Changes are detected from element property notifications and coalesced
/// into one step per input (a drag, a slider, a typed value), committed when the input ends. Each step remembers
/// the selection and the Dynamic Editor's timelines.
/// </summary>
public sealed partial class EditorViewModel
{
    private const int MaxUndo = 100;

    private sealed record HistoryEntry(SceneDocument.Snapshot State, int Version, (int Id, long SyncId)[] Selection, object? Dynamics, int RemoteMark = 0);

    /// <summary>
    /// Live Collaboration: how many edits from other people have been applied so far, and how to apply again those
    /// made after a given count. Undo / redo restores a snapshot of the level, then re-applies the others' edits made
    /// since that snapshot: undo only takes back your own changes.
    /// </summary>
    public Func<int>? RemoteEditCount { get; set; }

    public Action<int>? ReapplyRemoteEditsSince { get; set; }

    private readonly List<HistoryEntry> _undo = new();
    private readonly List<HistoryEntry> _redo = new();
    private HistoryEntry? _baseline;
    private int _version;
    private int _versionCounter;
    private int _savedVersion;
    private bool _pending;
    private int _gestureDepth;
    private int _suppressTracking;
    private bool _restoring;
    private DispatcherTimer? _commitTimer;

    /// <summary>Pause after the last change before it becomes an undo step (typing in a field, wheel...).</summary>
    private static readonly TimeSpan CommitDelay = TimeSpan.FromMilliseconds(450);
    private readonly HashSet<SceneElement> _tracked = new();

    // These switches live in the Hierarchy, even when Undo temporarily removes the element.
    private Dictionary<int, (bool Expanded, bool Hidden, bool Locked)> _hierarchyFlags = new();

    public bool CanUndo => Paint?.Canvas?.CanUndo ?? (_undo.Count > 0 || _pending);
    public bool CanRedo => Paint?.Canvas?.CanRedo ?? (!_pending && _redo.Count > 0);

    private void ResetHistory()
    {
        _undo.Clear();
        _redo.Clear();
        _hierarchyFlags = new();
        _pending = false;
        _commitTimer?.Stop();
        _gestureDepth = 0;
        _version = ++_versionCounter;
        _savedVersion = Document.HasLocation || Document.Roots.Count == 0 ? _version : -1;
        _baseline = CaptureEntry();
        IsDirty = !Document.HasLocation && Document.Roots.Count > 0;
        RaiseHistoryChanged();
    }

    private HistoryEntry CaptureEntry()
    {
        // The Dynamic Editor's timelines (with the previewed poses), then the scene at rest: undo states never
        // contain a pose previewed by the Dynamic Editor.
        var dynamics = Dynamics.CaptureState();
        using (Dynamics.SuspendPreview())
            return new(Document.CreateSnapshot(), _version, Selection.Select(e => (e.Id, e.SyncId)).ToArray(), dynamics, RemoteEditCount?.Invoke() ?? 0);
    }

    /// <summary>
    /// Re-captures the current state as the undo baseline without adding a step (the Dynamic Editor just bound
    /// elements: the next step must know their timelines).
    /// </summary>
    public void RefreshHistoryBaseline()
    {
        CommitPending();
        if (_baseline != null)
            _baseline = _baseline with { Dynamics = Dynamics.CaptureState() };
    }

    // Snapshots from before hosting must refer to the same elements as the live level.
    internal void PrepareHostHistory(Func<long> newId)
    {
        if (_baseline == null)
            return;
        var ids = Document.AllElements().ToDictionary(e => e.Id, e => e.SyncId);
        foreach (var entry in _undo.Concat(_redo).Append(_baseline))
        {
            foreach (var element in entry.State.Roots.SelectMany(SceneDocument.Walk))
            {
                if (element is ImageElement { SurfaceOwner: not 0 })
                    continue;
                if (!ids.TryGetValue(element.Id, out long id))
                    ids[element.Id] = id = newId();
                element.SyncId = id;
            }
        }
    }

    // Don't restore a snapshot if we no longer have the other users' edits needed to bring it up to date.
    internal void TrimCollabHistory(int oldestMark, bool leaving = false)
    {
        if (_baseline == null)
            return;

        _undo.RemoveAll(e => e.RemoteMark < oldestMark);
        _redo.RemoveAll(e => e.RemoteMark < oldestMark);
        if (_baseline.RemoteMark < oldestMark)
        {
            _version = ++_versionCounter;
            _baseline = CaptureEntry();
        }
        if (leaving)
        {
            _baseline = _baseline with { RemoteMark = 0 };
            for (int i = 0; i < _undo.Count; i++)
                _undo[i] = _undo[i] with { RemoteMark = 0 };
            for (int i = 0; i < _redo.Count; i++)
                _redo[i] = _redo[i] with { RemoteMark = 0 };
        }
        RaiseHistoryChanged();
    }

    // A save can finish after the next edit, including one from another user.
    private readonly record struct SavePoint(SceneDocument Document, int Version, int RemoteMark);

    private SavePoint BeginSave()
    {
        CommitPending();
        int mark = RemoteEditCount?.Invoke() ?? 0;
        if (_baseline != null && _baseline.RemoteMark != mark)
        {
            _version = ++_versionCounter;
            _baseline = CaptureEntry();
        }
        return new SavePoint(Document, _version, mark);
    }

    private void MarkSaved(SavePoint saved)
    {
        if (Document != saved.Document)
            return;
        _savedVersion = saved.Version;
        IsDirty = _pending || _version != saved.Version || (RemoteEditCount?.Invoke() ?? 0) != saved.RemoteMark;
    }

    /// <summary>Runs an action without recording it (render-time fills, selection state...).</summary>
    public IDisposable SuppressTracking()
    {
        _suppressTracking++;
        return new Releaser(() => _suppressTracking--);
    }

    private sealed class Releaser : IDisposable
    {
        private Action? _release;
        public Releaser(Action release) => _release = release;
        public void Dispose()
        {
            _release?.Invoke();
            _release = null;
        }
    }

    /// <summary>Records that the scene changed. The change becomes an undo step when the current gesture ends.</summary>
    public void MarkChanged()
    {
        if (_suppressTracking > 0)
            return;
        bool firstChange = !_pending;
        _pending = true;
        IsDirty = true;
        if (firstChange)
            RaiseHistoryChanged();
        ScheduleCommit();
    }

    private void RememberSelection()
    {
        if (!_pending && !_restoring && _suppressTracking == 0 && _gestureDepth == 0 && _baseline != null)
            _baseline = _baseline with { Selection = Selection.Select(e => (e.Id, e.SyncId)).ToArray() };
    }

    /// <summary>Outside a gesture, commits after a short pause so a burst of changes is one step.</summary>
    private void ScheduleCommit()
    {
        if (_gestureDepth > 0)
            return;
        if (_commitTimer == null)
        {
            _commitTimer = new DispatcherTimer { Interval = CommitDelay };
            _commitTimer.Tick += (_, _) =>
            {
                _commitTimer!.Stop();
                if (_gestureDepth == 0)
                    CommitPending();
            };
        }
        _commitTimer.Stop();
        _commitTimer.Start();
    }

    /// <summary>Starts a continuous edit (drag, modal transform). All changes until <see cref="EndGesture"/> form one step.</summary>
    public void BeginGesture()
    {
        if (_gestureDepth == 0)
            CommitPending();
        _gestureDepth++;
    }

    public void EndGesture()
    {
        if (_gestureDepth == 0)
            return;
        _gestureDepth--;
        if (_gestureDepth == 0)
            CommitPending();
    }

    /// <summary>Ends the current gesture and reverts everything it changed.</summary>
    public void CancelGesture()
    {
        if (_gestureDepth == 0)
            return;
        _gestureDepth = 0;
        Dynamics.NoteTransform(DynamicTransformKind.None);
        if (_pending && _baseline != null)
        {
            _pending = false;
            RestoreEntry(_baseline);
            IsDirty = _version != _savedVersion;
        }
        else
        {
            RememberSelection();
        }
    }

    public bool IsInGesture => _gestureDepth > 0;

    public void CommitPending()
    {
        _commitTimer?.Stop();
        // Live platform surfaces belong to the step of the change that caused them.
        if (_surfacePending.Count > 0 && !_surfaceFlushing)
            FlushSurfaces();
        if (_pending)
        {
            // Dynamic Editor Auto Key: the finished change keys the edited elements, in the same undo step.
            if (!_restoring)
                Dynamics.OnChangeCommitted();
            _pending = false;
            if (_baseline != null)
            {
                _undo.Add(_baseline);
                if (_undo.Count > MaxUndo)
                    _undo.RemoveAt(0);
            }
            _redo.Clear();
            _version = ++_versionCounter;
            _baseline = CaptureEntry();
            IsDirty = _version != _savedVersion;
            RaiseHistoryChanged();
            return;
        }

        RememberSelection();
    }

    [RelayCommand]
    public void Undo()
    {
        if (IsInGesture || _restoring)
            return;
        // While painting, Ctrl+Z takes back strokes.
        if (Paint.IsActive)
        {
            Paint.Undo();
            return;
        }
        CommitPending();
        if (_undo.Count == 0 || _baseline == null)
            return;
        var entry = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(_baseline);
        RestoreEntry(entry);
        StatusText = Loc.T("Undo");
    }

    [RelayCommand]
    public void Redo()
    {
        if (IsInGesture || _restoring)
            return;
        if (Paint.IsActive)
        {
            Paint.Redo();
            return;
        }
        CommitPending();
        if (_redo.Count == 0 || _baseline == null)
            return;
        var entry = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(_baseline);
        RestoreEntry(entry);
        StatusText = Loc.T("Redo");
    }

    private async void RestoreEntry(HistoryEntry entry)
    {
        _restoring = true;
        try
        {
            var previousSets = (Document.Settings.CitySets.ToList(), Document.Settings.GroundSets.ToList());
            using (SuppressTracking())
            {
                ClearSelectionSilently();
                _surfacePending.Clear();
                Document.RestoreSnapshot(entry.State);
                foreach (var element in Document.AllElements())
                {
                    if (element is PlatformElement { Surface: { } surface } platform &&
                        platform.SurfaceBuiltKey != Services.Assets.PlatformSurface.BuildKey(platform, surface))
                        RequestSurfaceRebuild(platform);
                    if (_hierarchyFlags.TryGetValue(element.Id, out var state))
                        (element.IsExpanded, element.IsHidden, element.IsLocked) = state;
                }
            }
            // Others' edits made after this snapshot stay (only your own changes are undone).
            if (ReapplyRemoteEditsSince != null && RemoteEditCount != null && RemoteEditCount() > entry.RemoteMark)
            {
                using (SuppressTracking())
                    ReapplyRemoteEditsSince(entry.RemoteMark);
                // Redo can put this entry back on the undo stack. Keep the edits we just replayed.
                entry = entry with { State = Document.CreateSnapshot(), RemoteMark = RemoteEditCount(), Version = ++_versionCounter };
            }
            _baseline = entry;
            _version = entry.Version;
            IsDirty = _version != _savedVersion;
            RaiseStructureChanged();
            using (SuppressTracking())
                Dynamics.RestoreState(entry.Dynamics);
            SelectByIds(entry.Selection);
            RaiseSelectionChanged();
            RaiseHistoryChanged();

            if (!previousSets.Item1.SequenceEqual(Document.Settings.CitySets) || !previousSets.Item2.SequenceEqual(Document.Settings.GroundSets))
            {
                await ResolveDefinitionsAsync(Document.Settings);
                using (SuppressTracking())
                    ResolveReferences();
                RaiseStructureChanged();
            }
        }
        finally
        {
            _restoring = false;
        }
    }

    internal void RaiseHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    // ================= CHANGE TRACKING ================= //

    private static readonly HashSet<string> UiOnlyProperties = new(StringComparer.Ordinal)
    {
        nameof(SceneElement.IsSelected),
        nameof(SceneElement.IsExpanded),
        nameof(SceneElement.IsHidden),
        nameof(SceneElement.IsLocked),
        nameof(SceneElement.DisplayName),
        nameof(ObjectElement.Reference),
        nameof(ObjectElement.IsReference),
    };

    /// <summary>Re-subscribes to every element and notifies the Hierarchy and Scene.</summary>
    public void RaiseStructureChanged()
    {
        var current = new HashSet<SceneElement>(Document.AllElements());
        foreach (var element in _tracked)
        {
            if (!current.Contains(element))
                element.PropertyChanged -= OnElementPropertyChanged;
        }
        foreach (var element in current)
        {
            if (!_tracked.Contains(element))
                element.PropertyChanged += OnElementPropertyChanged;
        }
        _tracked.Clear();
        _tracked.UnionWith(current);

        // Drop selected elements that are no longer in the scene.
        if (Selection.Any(e => !current.Contains(e)))
        {
            foreach (var removed in Selection.Where(e => !current.Contains(e)).ToList())
            {
                removed.IsSelected = false;
                _selection.Remove(removed);
            }
            if (ActiveElement != null && !current.Contains(ActiveElement))
                ActiveElement = _selection.LastOrDefault();
            RaiseSelectionChanged();
        }

        StructureChanged?.Invoke();
        SceneInvalidated?.Invoke();
    }

    private void OnElementPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SceneElement element)
            return;

        if (e.PropertyName != null && UiOnlyProperties.Contains(e.PropertyName))
        {
            if (e.PropertyName is nameof(SceneElement.IsExpanded) or nameof(SceneElement.IsHidden) or nameof(SceneElement.IsLocked))
                _hierarchyFlags[element.Id] = (element.IsExpanded, element.IsHidden, element.IsLocked);
            if (e.PropertyName == nameof(SceneElement.IsExpanded))
                Hierarchy.Rebuild();
            else if (e.PropertyName == nameof(SceneElement.IsHidden))
                SceneInvalidated?.Invoke();
            return;
        }

        if (element is ObjectElement obj && e.PropertyName == nameof(SceneElement.Name))
        {
            obj.Reference = SafeReference(obj.Name);
            ElementChanged?.Invoke(element, e.PropertyName);
            StructureChanged?.Invoke();
            MarkChanged();
            SceneInvalidated?.Invoke();
            return;
        }

        ElementChanged?.Invoke(element, e.PropertyName);
        OnSurfacePropertyChanged(element, e.PropertyName);
        OnAreaPropertyChanged(element, e.PropertyName);
        MarkChanged();
        SceneInvalidated?.Invoke();
    }

    /// <summary>
    /// Reports a change to element data that has no property notification of its own (the Dynamic Editor's
    /// transformations and keys), so Live Collaboration sends it.
    /// </summary>
    public void NotifyElementChanged(SceneElement element, string? property) => ElementChanged?.Invoke(element, property);
}
