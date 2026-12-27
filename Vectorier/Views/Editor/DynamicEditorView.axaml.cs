using System;
using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Interactivity;
using Vectorier.Services;
using Vectorier.Services.Localization;
using Vectorier.ViewModels.Editor;

namespace Vectorier.Views.Editor;

public partial class DynamicEditorView : UserControl
{
    public DynamicEditorView()
    {
        InitializeComponent();
        Transformations.DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree())
                WatchTrack(Transformations.DataContext as DynamicTrack);
        };
        AttachedToVisualTree += (_, _) => WatchTrack(Transformations.DataContext as DynamicTrack);
        DetachedFromVisualTree += (_, _) => WatchTrack(null);
    }

    private DynamicTrack? _watched;
    private bool _refreshing;

    private void WatchTrack(DynamicTrack? track)
    {
        if (ReferenceEquals(track, _watched)) return;
        if (_watched != null)
            _watched.PropertyChanged -= OnTrackChanged;
        _watched = track;
        if (track != null)
            track.PropertyChanged += OnTrackChanged;
        RefreshPicker();
    }

    private void OnTrackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DynamicTrack.TransformationName))
            RefreshPicker();
    }

    private void RefreshPicker()
    {
        // Replacing the list can briefly select the previous track's animation.
        _refreshing = true;
        try
        {
            Transformations.ItemsSource = _watched?.TransformationNames.ToArray();
            Transformations.SelectedItem = _watched?.TransformationName;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private DynamicEditorViewModel? Vm => DataContext as DynamicEditorViewModel;

    /// <summary>
    /// Keyframe shortcuts while the focus is in the Dynamic Editor (the timeline takes it when clicked). Called by the
    /// editor's shortcut handler before the Scene's Copy / Paste / Delete... Undo and Redo stay the editor's (they
    /// include the timelines). Returns true when handled.
    /// </summary>
    public bool HandleKey(Key key, KeyModifiers mods)
    {
        if (Vm is not { IsBound: true } vm)
            return false;
        bool ctrl = (mods & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        bool shift = (mods & KeyModifiers.Shift) != 0;
        if (ctrl && !shift)
        {
            switch (key)
            {
                case Key.C: vm.CopyKeys(); return true;
                case Key.X: vm.CutKeys(); return true;
                case Key.V: vm.PasteKeys(); return true;
                case Key.D: vm.DuplicateKeys(); return true;
                case Key.A: vm.SelectAllKeys(); return true;
            }
            return false;
        }
        if (ctrl)
            return false;
        switch (key)
        {
            case Key.Home: vm.JumpKey(false); return true;
            case Key.End: vm.JumpKey(true); return true;
            case Key.Space: vm.TogglePlay(); return true;
            case Key.Delete or Key.Back: vm.DeleteKeyCommand.Execute(vm.ActiveTrack); return true;
            case Key.Left: vm.StepCommand.Execute(shift ? "-10" : "-1"); return true;
            case Key.Right: vm.StepCommand.Execute(shift ? "10" : "1"); return true;
        }
        return false;
    }

    private void OnPrevious(object? sender, RoutedEventArgs e) => Vm?.JumpKey(false);
    private void OnNext(object? sender, RoutedEventArgs e) => Vm?.JumpKey(true);

    private void OnTrack(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { DataContext: DynamicTrack track })
            vm.ActiveTrack = track;
    }

    private void OnNewTransformation(object? sender, RoutedEventArgs e) => Vm?.NewTransformationCommand.Execute(Vm.ActiveTrack);

    private async void OnRemoveTransformation(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { ActiveTrack: { } track, OwnsTransformation: true } vm) return;
        vm.StopPreview();
        string name = track.TransformationName;
        if (await AppServices.Dialogs.ConfirmAsync(Loc.T("Remove transformation"),
                Loc.F("Remove '{0}' and its keyframes from '{1}'?", name, track.Header), Loc.T("Remove")) &&
            vm.Tracks.Contains(track) && track.TransformationName == name && await vm.ConfirmEditAsync([track]))
            vm.RemoveTransformationCommand.Execute(track);
    }

    private void OnEndChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (Vm is not { ActiveTrack: { } track } vm || e.NewValue is not decimal value || value == track.TotalFrames) return;
        vm.SetTotalFrames(track, (int)Math.Clamp(decimal.Round(value), 1, int.MaxValue));
        EndFrame.SetCurrentValue(NumericUpDown.ValueProperty, (decimal?)track.TotalFrames);
    }

    private async void OnTransformationPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || Vm is not { ActiveTrack: { } track } vm || !ReferenceEquals(track, _watched) ||
            Transformations.SelectedItem is not string name || name == track.TransformationName)
            return;
        if (!await vm.SwitchAsync(track, name))
            track.NotifyTransformationName();
    }

    private async void OnRename(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { ActiveTrack: { } track, OwnsTransformation: true } vm) return;
        string? name = await AppServices.Dialogs.PromptAsync(Loc.T("Rename Transformation"), Loc.T("Name:"), track.TransformationName,
            text => string.IsNullOrWhiteSpace(text) ? Loc.T("Enter a name.") : null);
        if (name != null && vm.Tracks.Contains(track) && await vm.ConfirmEditAsync([track]))
            vm.RenameTransformation(track, name);
    }
}
