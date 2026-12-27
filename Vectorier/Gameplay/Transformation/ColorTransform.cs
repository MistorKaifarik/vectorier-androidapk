#nullable disable warnings
using System.Xml;
using Vectorier.Gameplay.Rl;
using Vectorier.Gameplay.Runners;
using Vectorier.Gameplay.Utilities;

namespace Vectorier.Gameplay.Transformation;

public class ColorTransform : TransformPrototype
{
    private int _frames;
    private int _currentFrame;
    private Color? _startColor;
    private Color _endColor;
    private Color _from;

    public int StartFrame { get; set; }

    public override int Frames => _frames;

    public ColorTransform()
    {
        _Type = Type.Color;
    }

    public static ColorTransform Create(XmlNode node)
    {
        if (node == null) return null;
        var color = new ColorTransform();
        color.Parse(node);
        return color;
    }

    public override void Parse(XmlNode node)
    {
        _frames = System.Math.Max(1, (int)node.Attributes["Frames"].ParseFloat(1f));
        string start = node.Attributes["ColorStart"]?.Value;
        string finish = node.Attributes["ColorFinish"]?.Value;
        _startColor = string.IsNullOrEmpty(start) ? null : ColorUtils.FromHex(start);
        _endColor = string.IsNullOrEmpty(finish) ? Color.White : ColorUtils.FromHex(finish);
    }

    public override bool Iteration()
    {
        if (_Runner == null || _Pause)
            return false;

        int frame = ++_currentFrame - StartFrame;
        if (frame <= 0)
            return true;
        if (frame == 1)
            _from = _startColor ?? (_Runner as VisualRunner)?.Color ?? Color.White;
        if (frame >= _frames)
        {
            _Runner.TransformColorEnd(_endColor);
            _Pause = true;
            return false;
        }

        // Interpolate from the endpoints so small fades don't round away between frames.
        double t = (double)frame / _frames;
        byte Blend(byte a, byte b) => (byte)System.Math.Round(a + (b - a) * t);
        _Runner.TransformColor(new Color(Blend(_from.R, _endColor.R), Blend(_from.G, _endColor.G),
            Blend(_from.B, _endColor.B), Blend(_from.A, _endColor.A)));
        return true;
    }

    public override void CalcDelta()
    {
    }

    public override void Reset()
    {
        base.Reset();
        _currentFrame = 0;
    }

    public override TransformPrototype Clone() => new ColorTransform
    {
        _startColor = _startColor,
        _endColor = _endColor,
        _frames = _frames,
        StartFrame = StartFrame,
    };
}
