#nullable disable warnings
using System.Numerics;
using System.Xml;
using Vectorier.Gameplay.Runners;
using Vectorier.Gameplay.Utilities;

namespace Vectorier.Gameplay.Transformation;

public class SizeTransform : TransformPrototype
{
    private int _frames;
    private int _currentFrame;
    private Vector2 _target;
    private Vector2 _from;
    private Vector2 _to;

    public int StartFrame { get; set; }

    public override int Frames => _frames;

    public SizeTransform()
    {
        _Type = Type.Scale;
    }

    public static SizeTransform Create(XmlNode node)
    {
        if (node == null) return null;
        var size = new SizeTransform();
        size.Parse(node);
        return size;
    }

    public override void Parse(XmlNode node)
    {
        _frames = System.Math.Max(1, node.Attributes["Frames"].ParseInt());
        _target = new Vector2(node.Attributes["FinalWidth"].ParseFloat(-1),
            node.Attributes["FinalHeight"].ParseFloat(-1));
    }

    public override bool Iteration()
    {
        if (_Runner == null || _Pause)
            return false;

        int frame = ++_currentFrame - StartFrame;
        if (frame <= 0)
            return true;

        // Start where the previous size key left off.
        if (frame == 1)
        {
            _from = _Runner switch
            {
                VisualRunner visual => new Vector2(visual.Width, visual.Height),
                QuadRunner quad => new Vector2(quad.Width, quad.Height),
                _ => Vector2.Zero,
            };
            _to = new Vector2(FinalSize(_target.X, _from.X), FinalSize(_target.Y, _from.Y));
        }
        _Pause = frame >= _frames;
        _Runner.TransformResize(_Pause ? _to : Vector2.Lerp(_from, _to, (float)frame / _frames));
        return !_Pause;
    }

    // Unity keeps an omitted axis and avoids a zero scale at the last frame.
    private static float FinalSize(float target, float current)
    {
        float value = target < 0 ? current : target;
        return value == 0 ? 1E-05f : value;
    }

    public override void CalcDelta()
    {
    }

    public override void Reset()
    {
        base.Reset();
        _currentFrame = 0;
    }

    public override TransformPrototype Clone() => new SizeTransform
    {
        _frames = _frames,
        _target = _target,
        StartFrame = StartFrame,
    };
}
