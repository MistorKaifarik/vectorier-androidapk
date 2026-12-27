using System;
using System.Collections.Generic;
using System.Numerics;
using Vectorier.Gameplay.Node;
using Vectorier.Gameplay.Runners;

namespace Vectorier.Gameplay;

internal sealed class GameplayClock
{
    private double _pending;
    private readonly List<(ModelNode Node, Vector3 Position, Vector3 Saved)> _nodes = new();
    private readonly List<(VisualContainer Layer, Vector2 Position, Vector2 Scale, Vector2 SavedPosition, Vector2 SavedScale)> _layers = new();

    public void Reset()
    {
        _pending = 0;
        ClearPose();
    }

    public int Advance(float seconds)
    {
        _pending += seconds * 60.0;
        int ticks = (int)Math.Floor(_pending + 1e-7);
        _pending = Math.Max(0, _pending - ticks);
        return Math.Min(ticks, 4);
    }

    private void ClearPose()
    {
        _nodes.Clear();
        _layers.Clear();
    }

    // Keep the last pose and camera layers for drawing between slow-motion ticks.
    public void BeforeTick(LevelMainController level)
    {
        ClearPose();
        if (level.Speed >= 1f)
            return;
        foreach (var model in level.Location.Models)
        {
            if (!model.IsEnabled)
                continue;
            foreach (var node in model.ModelObject.NodesAll)
                _nodes.Add((node, node.Start, default));
        }
        foreach (var layer in level.Location.Sets.Containers.Values)
            _layers.Add((layer, layer.LocalPosition, layer.LocalScale, default, default));
    }

    public void Draw(Action draw)
    {
        if (_layers.Count == 0 && _nodes.Count == 0)
        {
            draw();
            return;
        }

        // Swap back before the next physics step, even if drawing fails.
        Blend((float)_pending);
        try
        {
            draw();
        }
        finally
        {
            foreach (var pose in _nodes)
                pose.Node.Start = pose.Saved;
            foreach (var pose in _layers)
            {
                pose.Layer.LocalPosition = pose.SavedPosition;
                pose.Layer.LocalScale = pose.SavedScale;
            }
        }
    }

    private void Blend(float alpha)
    {
        for (int i = 0; i < _nodes.Count; i++)
        {
            var (node, position, _) = _nodes[i];
            _nodes[i] = (node, position, node.Start);
            node.Start = Vector3.Lerp(position, node.Start, alpha);
        }
        for (int i = 0; i < _layers.Count; i++)
        {
            var (layer, position, scale, _, _) = _layers[i];
            _layers[i] = (layer, position, scale, layer.LocalPosition, layer.LocalScale);
            layer.LocalPosition = Vector2.Lerp(position, layer.LocalPosition, alpha);
            layer.LocalScale = Vector2.Lerp(scale, layer.LocalScale, alpha);
        }
    }
}
