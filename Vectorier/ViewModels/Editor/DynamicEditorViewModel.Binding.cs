using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Vectorier.Models.Scene;
using Vectorier.Services.Localization;

namespace Vectorier.ViewModels.Editor;

public partial class DynamicEditorViewModel
{
    [RelayCommand]
    private async Task EditSelectionAsync() => await TryBindSelectionAsync();

    public async Task<bool> TryBindSelectionAsync()
    {
        if (!CanBind) return false;
        StopPreview();
        var selection = _editor.Selection.ToList();
        var dropped = Tracks.Where(t => !selection.Contains(t.Element));
        if (!await ResolveUnsavedAsync(Loc.T("Edit Selection"), dropped) || !selection.SequenceEqual(_editor.Selection))
            return false;
        BindSelection();
        return true;
    }

    public async Task<bool> SwitchAsync(DynamicTrack track, string name)
    {
        StopPreview();
        if (name == track.TransformationName)
            return true;
        if (!await ResolveUnsavedAsync(Loc.T("Transformation"), new[] { track }) ||
            !Tracks.Contains(track) || !track.TransformationNames.Contains(name))
            return false;
        SelectTransformation(track, name);
        return true;
    }

    public void BindSelection()
    {
        var elements = _editor.Selection.Where(e => e.SupportsDynamics).ToList();
        if (elements.Count == 0)
        {
            Unbind();
            return;
        }
        StopPreview();

        var keep = new List<DynamicTrack>();
        foreach (var e in elements)
        {
            var existing = Tracks.FirstOrDefault(t => ReferenceEquals(t.Element, e));
            keep.Add(existing ?? MakeTrack(e));
        }
        foreach (var dropped in Tracks.Where(t => !keep.Contains(t)).ToList())
            Restore(dropped);

        Tracks.Clear();
        foreach (var t in keep)
            Tracks.Add(t);
        ActiveTrack = Tracks.FirstOrDefault(t => ReferenceEquals(t.Element, _editor.ActiveElement)) ?? Tracks.FirstOrDefault();
        OnPropertyChanged(nameof(IsBound));
        OnPropertyChanged(nameof(SelectionMatches));
        ScrollFrame = 0;
        Frame = 0;
        ApplyFrameToAll();
        RaiseTimeline();
        // Undo steps from now on know the timelines (binding itself is not a step).
        _editor.RefreshHistoryBaseline();
    }

    private DynamicTrack MakeTrack(SceneElement element)
    {
        var track = new DynamicTrack(element) { Original = Capture(element, 0) };
        RefreshNames(track);
        string first = track.TransformationNames.FirstOrDefault() ?? "Transform";
        track.TransformationName = first;
        LoadTransformation(track, first);
        return track;
    }

    /// <summary>
    /// Syncs the transformation list in place (clearing it would make the combo box lose its pick and show "(new)"),
    /// then re-sends the picked name.
    /// </summary>
    private static void RefreshNames(DynamicTrack track)
    {
        // Its own transformations, then its definition's (an Object instance runs both in the game).
        var names = track.Element.Dynamics.Select(d => N(d.Name))
            .Concat(track.Element.InheritedDynamics.Select(d => N(d.Name))).Distinct().ToList();
        if (track.HasDraft && !names.Contains(track.TransformationName))
            names.Add(track.TransformationName);
        var list = track.TransformationNames;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!names.Contains(list[i]))
                list.RemoveAt(i);
        }
        for (int i = 0; i < names.Count; i++)
        {
            int at = list.IndexOf(names[i]);
            if (at < 0)
                list.Insert(i, names[i]);
            else if (at != i)
                list.Move(at, i);
        }
        track.NotifyTransformationName();
    }

    /// <summary>Exit button: offers to save timelines that are not baked yet, then exits.</summary>
    [RelayCommand]
    private async Task ExitAsync() => await TryExitAsync();

    internal async Task<bool> TryExitAsync()
    {
        if (!IsBound) return true;
        StopPreview();
        _editor.CommitPending();
        if (!await ResolveUnsavedAsync(Loc.T("Exit Dynamic Editor")))
            return false;
        Unbind();
        return true;
    }

    /// <summary>Exits the Dynamic Editor: every element gets its rest pose back.</summary>
    [RelayCommand]
    public void Unbind()
    {
        StopPreview();
        foreach (var t in Tracks)
            Restore(t);
        Tracks.Clear();
        ActiveTrack = null;
        OnPropertyChanged(nameof(IsBound));
        OnPropertyChanged(nameof(SelectionMatches));
        RaiseTimeline();
        _editor.InvalidateScene();
    }

    /// <summary>
    /// Puts the element back at its rest pose. A first key moved by the user becomes the new rest pose
    /// (the saved transformation is relative to it).
    /// </summary>
    private void Restore(DynamicTrack track)
    {
        // An unsaved track reaching here was discarded, including any edits to frame zero.
        var rest = track.HasDraft ? track.Original : track.KeyAt(0) ?? track.Original;
        bool restChanged = !SamePose(rest, track.Original);
        if (restChanged)
        {
            var e = track.Element;
            e.X = rest.X;
            e.Y = rest.Y;
            if (e.HasSize && (Math.Abs(e.Width - rest.Width) > Eps || Math.Abs(e.Height - rest.Height) > Eps))
            {
                e.Width = rest.Width;
                e.Height = rest.Height;
            }
            if (e is ImageElement image)
                image.Rotation = rest.Rotation;
            if (e.SupportsColor)
                e.Color = rest.Color;
        }
        else
        {
            Apply(track.Element, track.Original);
        }
    }

    private static bool SamePose(DynamicKey a, DynamicKey b) =>
        Math.Abs(a.X - b.X) < Eps && Math.Abs(a.Y - b.Y) < Eps && Math.Abs(a.Width - b.Width) < Eps && Math.Abs(a.Height - b.Height) < Eps &&
        Math.Abs(a.Rotation - b.Rotation) < Eps && a.Color == b.Color;

    internal async Task<bool> ConfirmEditAsync(IReadOnlyList<DynamicTrack> tracks)
    {
        if (!IsShared)
            return true;
        var targets = tracks.Select(t => (t.Element, t.Element.Root.SyncId, t.TransformationName, t.Staged)).ToList();
        bool? confirmed = await _editor.Collab.ConfirmDynamicEditAsync(targets.Select(t => t.SyncId));
        if (confirmed != true)
        {
            _editor.StatusText = confirmed == null
                ? Loc.T("The host couldn't confirm this edit. Your draft is still local. Check the connection and make sure everyone is using the same version.")
                : Loc.T("Another editor is working on this hierarchy. Your changes are still local. Try again after they exit the Dynamic Editor.");
            return false;
        }
        return IsShared && !_editor.CollabPaused && tracks.All(Tracks.Contains)
            && targets.SequenceEqual(tracks.Select(t => (t.Element, t.Element.Root.SyncId, t.TransformationName, t.Staged)));
    }

    // Keep the local playhead pose while replacing what a save or discard should restore.
    internal void ApplySharedProperties(SceneElement element, SceneElement source)
    {
        var track = Tracks.FirstOrDefault(t => ReferenceEquals(t.Element, element));
        if (track == null)
        {
            element.CopyPropertiesFrom(source);
            return;
        }
        var pose = Capture(element, 0);
        CheckDraftName(track, source);
        element.CopyPropertiesFrom(source);
        track.Original = Capture(element, 0);
        RefreshNames(track);
        Apply(element, pose);
    }

    private static void CheckDraftName(DynamicTrack track, SceneElement incoming)
    {
        if (!track.HasDraft)
            return;
        string name = track.TransformationName;
        var next = incoming.Dynamics.FirstOrDefault(d => N(d.Name) == name);
        if (next == null)
            return;
        var old = track.Element.Dynamics.FirstOrDefault(d => N(d.Name) == name);
        if (old != null && System.Xml.Linq.XNode.DeepEquals(Services.Xml.SceneXmlWriter.WriteTransformation(old),
            Services.Xml.SceneXmlWriter.WriteTransformation(next)))
            return;
        // Someone published this name first. Ask for a fresh save instead of replacing their work.
        track.Staged = false;
        track.IsModified = true;
        track.TransformationName = UniqueName(track, name + "_copy", null);
    }

    /// <summary>After undo/redo the scene holds new element instances: re-attach tracks by id.</summary>
    private void RemapTracks()
    {
        if (Tracks.Count == 0)
            return;
        // A full sync gives the same elements new local ids.
        ILookup<long, SceneElement>? synced = null;
        foreach (var t in Tracks.ToList())
        {
            var e = _editor.Document.FindById(t.ElementId);
            if (IsShared && t.Element.SyncId != 0 && e?.SyncId != t.Element.SyncId)
            {
                synced ??= _editor.Document.AllElements().ToLookup(element => element.SyncId);
                e = synced[t.Element.SyncId].FirstOrDefault();
            }
            if (ReferenceEquals(e, t.Element))
                continue;
            if (e == null || e.GetType() != t.Element.GetType())
            {
                Tracks.Remove(t);
                continue;
            }
            var pose = Capture(t.Element, 0);
            if (IsShared && e.Id != t.ElementId)
                CheckDraftName(t, e);
            t.Element = e;
            if (IsShared)
                t.Original = Capture(e, 0);
            RefreshNames(t);
            Apply(e, pose);
        }
        if (ActiveTrack == null || !Tracks.Contains(ActiveTrack))
            ActiveTrack = Tracks.FirstOrDefault();
        if (Tracks.Count == 0)
            StopPreview();
        if (Frame > MaxEnd)
            Frame = MaxEnd;
        OnPropertyChanged(nameof(SelectionMatches));
        OnPropertyChanged(nameof(IsBound));
        RaiseTimeline();
    }

    /// <summary>
    /// Runs an action with every bound element at its rest pose (saving and undo snapshots never see a
    /// previewed pose), then puts the current pose back.
    /// </summary>
    public IDisposable SuspendPreview()
    {
        if (Tracks.Count == 0)
            return new Scope(null);
        var current = Tracks.Select(t => (t, Capture(t.Element, 0))).ToList();
        foreach (var t in Tracks)
            Apply(t.Element, IsShared || t.Staged ? t.Original : t.KeyAt(0) ?? t.Original);
        return new Scope(() =>
        {
            foreach (var (t, pose) in current)
                Apply(t.Element, pose);
        });
    }

    private sealed class Scope : IDisposable
    {
        private Action? _end;
        public Scope(Action? end) => _end = end;
        public void Dispose()
        {
            _end?.Invoke();
            _end = null;
        }
    }
}
