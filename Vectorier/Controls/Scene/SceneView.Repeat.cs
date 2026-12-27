using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Vectorier.Models.Scene;
using Vectorier.Services.Localization;

namespace Vectorier.Controls.Scene;

public partial class SceneView
{
    private readonly List<Vector> _repeatOffsets = new();
    private readonly List<SceneElement> _repeatTargets = new();

    private bool CanRepeatSelection() =>
        _editor != null && _targets.TrueForAll(e => e.IsSelected && _editor.IsSelectionBlocked?.Invoke(e) != true);

    private bool TryRepeat(Point pos)
    {
        bool both = _mode is InteractionMode.Scale or InteractionMode.ModalScale;
        if (!both && _mode is not (InteractionMode.Move or InteractionMode.ModalMove) &&
            !(_mode == InteractionMode.RectTransform && _rectHandle == RectHandle.Move))
            return false;

        if (!CanRepeatSelection())
            return true;

        // Generated tiles belong to their platform and are rebuilt on each computer.
        _repeatTargets.Clear();
        foreach (var target in _targets)
            if (target is not (BuildingMarkerElement or ImageElement { SurfaceOwner: not 0 }))
                _repeatTargets.Add(target);
        if (_repeatTargets.Count == 0)
            return true;

        var delta = (Vector)(pos - _pressScreen);
        if (_mode is InteractionMode.ModalMove or InteractionMode.ModalScale)
        {
            if (_axis == 'X') delta = new Vector(delta.X, 0);
            if (_axis == 'Y') delta = new Vector(0, delta.Y);
        }

        // Follow the longer axis so turning a corner replaces the whole row.
        bool horizontal = Math.Abs(delta.X) >= Math.Abs(delta.Y);
        double distance = horizontal ? delta.X : delta.Y;
        var bounds = Renderer!.ScreenBounds(Viewport, _repeatTargets);
        double size = horizontal ? bounds.Width : bounds.Height;
        if (Math.Abs(distance) < DragThreshold || !double.IsFinite(distance) || !double.IsFinite(size) || size <= 0)
            return true;

        // Tiny elements at low zoom can otherwise produce thousands of copies in one drag.
        const int maxElements = 4096;
        int elements = _repeatTargets.SelectMany(SceneDocument.Walk).Take(maxElements + 1).Count();
        int limit = Math.Min(512, maxElements / elements) / (both ? 2 : 1);
        if (limit == 0)
        {
            _editor!.StatusText = Loc.T("Too many elements to repeat. Select a smaller group.");
            return true;
        }
        int count = (int)Math.Clamp(Math.Floor(Math.Abs(distance) / size + 0.5), 1, limit);
        double step = Math.CopySign(size, distance);
        for (int i = 1; i <= count; i++)
        {
            var offset = horizontal ? new Vector(i * step, 0) : new Vector(0, i * step);
            _repeatOffsets.Add(offset);
            if (both)
                _repeatOffsets.Add(-offset);
        }
        return true;
    }

    private void CommitRepeats()
    {
        if (_repeatOffsets.Count == 0 || _editor == null || Renderer == null)
            return;

        // Only the final row goes into the document, undo history and collaboration.
        if (CanRepeatSelection())
            _editor.RepeatSelection(_repeatTargets, _repeatOffsets, PixelsToLevel);
        _repeatOffsets.Clear();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (IsTransforming && e.Key is Key.LeftAlt or Key.RightAlt)
            ApplyTransform(DragPoint(_lastPointer), e.KeyModifiers | KeyModifiers.Alt);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (IsTransforming && e.Key is Key.LeftAlt or Key.RightAlt)
            ApplyTransform(DragPoint(_lastPointer), e.KeyModifiers & ~KeyModifiers.Alt);
    }
}

public partial class SceneRenderer
{
    internal void RenderRepeats(DrawingContext context, SceneViewport viewport, List<SceneElement> targets, List<Vector> offsets)
    {
        var items = new List<RenderItem>();
        foreach (var element in targets.SelectMany(SceneDocument.Walk))
        {
            if (element is BuildingMarkerElement)
                continue;
            if (_byElement.TryGetValue(element, out var visuals))
                items.AddRange(visuals);
            if (_byInstance.TryGetValue(element, out var instances))
                items.AddRange(instances);
        }
        items.RemoveAll(IsHidden);
        items.Sort((a, b) => a.SortKey.CompareTo(b.SortKey));
        var bounds = ScreenBounds(viewport, targets);
        var screen = new Rect(viewport.Size);
        double seconds = AnimationClock.Seconds;
        foreach (var offset in offsets)
        {
            if (!bounds.Translate(offset).Intersects(screen))
                continue;
            var shift = Matrix.CreateTranslation(offset.X, offset.Y);
            foreach (var item in items)
            {
                var m = viewport.LevelToScreen(item.Group) * shift;
                if (item.IsOverlay)
                    DrawOverlay(context, item, m, viewport, seconds);
                else
                    DrawVisual(context, item, m, seconds);
            }
        }
    }
}
