#nullable disable warnings
using System;
using System.Numerics;
using Vectorier.Gameplay.Rl;
using Vectorier.Gameplay.Runners.Animation;

namespace Vectorier.Gameplay.Runners;

public class VisualRunner : Runner
{
    public int Type;

    public int Depth;

    public static int SortingOrder;

    public int Order;

    public bool IsVanishing => Type == 2;

    public bool IsAnimation;

    public float Width;

    public float Height;

    public float DefaultWidth;

    public float DefaultHeight;

    public Color Color;

    public Color DefaultColor;

    public Matrix? Matrix;
    private float _dynamicAngle;

    public ImageRendering Image;

    public AnimationSprite Animation;

    public VisualRunner(string className, float x, float y, float width, float height, int type, int depth, Matrix? matrix = null, Color color = default) : base(x, y)
    {
        Name = className;

        TypeClass = RunnerType.Visual;

        Type = type;
        Depth = depth;

        Order = SortingOrder;
        SortingOrder++;

        Z = Order * -0.0001f - 1;

        // The XML bounds of a rotated image aren't its width and height.
        if (matrix is { } basis)
        {
            width = new Vector2(basis.A, basis.B).Length();
            height = new Vector2(basis.C, basis.D).Length();
        }
        Width = width;
        Height = height;
        DefaultWidth = width;
        DefaultHeight = height;

        Color = color;
        DefaultColor = color;

        Matrix = matrix;




        IsAnimation = ResourceManager.FileExists(VectorPaths.AnimatedTextures + "/" + Name, out string path, ".plist", ".json");
    }

    public override void InitRunner(Vector2 point)
    {
        base.InitRunner(point);

        if (Depth == 1)
        {
            Z += 3;
        }
        if (Depth == 0)
        {
            Z -= 3;
        }
    }

    public void Init()
    {
        if (IsAnimation)
        {
            Animation = new AnimationSprite(Name, Width, Height)
            {
                Parent = this,
                Iterations = -1,
                FPS = 20,
                Matrix = Matrix,
                Z = Z
            };
            if (Animation.Atlas is { Count: > 0 } atlas)
                SetNaturalSize(atlas[0].RealSize);
            Animation.Play();
            return;
        }

        Image = new ImageRendering(Name, 0, 0, Width, Height, Matrix, Color)
        {
            Parent = this,
            Z = Z
        };
        Image.GenerateContent();
        SetNaturalSize(new Vector2(Image.Texture.Width, Image.Texture.Height));
    }

    private void SetNaturalSize(Vector2 size)
    {
        if (!float.IsFinite(Width) || Width < 0)
            DefaultWidth = size.X;
        if (!float.IsFinite(Height) || Height < 0)
            DefaultHeight = size.Y;
        TransformResize(new Vector2(DefaultWidth, DefaultHeight));
    }

    public override void Reset()
    {
        base.Reset();
        TransformColor(DefaultColor);
        _dynamicAngle = 0;
        TransformResize(new Vector2(DefaultWidth, DefaultHeight));
    }

    public override void TransformResize(Vector2 size)
    {
        Width = size.X;
        Height = size.Y;
        if (Image != null)
        {
            Image.Width = Width;
            Image.Height = Height;
        }
        if (Animation != null)
        {
            Animation.Width = Width;
            Animation.Height = Height;
        }
        UpdateMatrix();
    }

    public override void TransformRotate(float angle)
    {
        _dynamicAngle += angle;
        UpdateMatrix();
    }

    private void UpdateMatrix()
    {
        var matrix = Matrix;
        if (matrix is { } original && (Width != DefaultWidth || Height != DefaultHeight))
        {
            // Scale the original axes so flips, skew and the pivot survive repeated resizes.
            matrix = original * Gameplay.Matrix.Scale(
                DefaultWidth > 0 ? Width / DefaultWidth : 0,
                DefaultHeight > 0 ? Height / DefaultHeight : 0);
        }
        if (_dynamicAngle != 0)
        {
            var basis = matrix ?? Gameplay.Matrix.Scale(Width, Height);
            var rotated = Gameplay.Matrix.Rotation(_dynamicAngle * MathF.PI / 180) * basis;
            rotated.Tx = basis.Tx;
            rotated.Ty = basis.Ty;
            matrix = rotated;
        }
        if (Image != null)
            Image.Matrix = matrix;
        if (Animation != null)
            Animation.Matrix = matrix;
    }

    public override void TransformColor(Color color)
    {
        Color = color;
        if (Image != null)
            Image.Color = color;
    }

    public override void TransformColorEnd(Color color) => TransformColor(color);
}
