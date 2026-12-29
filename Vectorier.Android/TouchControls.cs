using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vectorier.Controls;
using Vectorier.Controls.Scene;

namespace VectorierDroid;

// Touch controls: swipes in the test game, two-finger pan and zoom in the scene.
internal static class TouchControls
{
    private const double SwipeDistance = 30;

    private static GameView? _game;
    private static IPointer? _swipeFinger;
    private static Point _swipeStart;

    private static SceneView? _scene;
    private static readonly Dictionary<IPointer, Point> Fingers = new();
    private static bool _gesture;

    // Runs by itself when the app loads.
    [ModuleInitializer]
    internal static void Install()
    {
        InputElement.PointerPressedEvent.AddClassHandler<TopLevel>(Pressed, RoutingStrategies.Tunnel);
        InputElement.PointerMovedEvent.AddClassHandler<TopLevel>(Moved, RoutingStrategies.Tunnel);
        InputElement.PointerReleasedEvent.AddClassHandler<TopLevel>(Released, RoutingStrategies.Tunnel);
    }

    private static void Pressed(TopLevel top, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch)
            return;
        var source = e.Source as Visual;

        if (source?.FindAncestorOfType<GameView>(true) is { } game)
        {
            if (e.Pointer.IsPrimary)
            {
                _game = game;
                _swipeFinger = e.Pointer;
                _swipeStart = e.GetPosition(game);
            }
            else
            {
                // Second finger: restart the level.
                _swipeFinger = null;
                Tap(game, Key.R);
            }
            return;
        }

        if (source?.FindAncestorOfType<SceneView>(true) is { IsGameView: false } scene)
        {
            if (e.Pointer.IsPrimary)
            {
                Fingers.Clear();
                _gesture = false;
                _scene = scene;
            }
            if (scene != _scene)
                return;
            Fingers[e.Pointer] = e.GetPosition(scene);
            if (Fingers.Count == 2)
            {
                _gesture = true;
                // Taking the capture away cancels what the first finger started.
                foreach (var finger in Fingers.Keys.ToArray())
                    finger.Capture(top);
                e.Handled = true;
            }
        }
    }

    private static void Moved(TopLevel top, PointerEventArgs e)
    {
        if (e.Pointer == _swipeFinger && _game != null)
        {
            var d = e.GetPosition(_game) - _swipeStart;
            if (Math.Max(Math.Abs(d.X), Math.Abs(d.Y)) < SwipeDistance)
                return;
            var key = Math.Abs(d.X) > Math.Abs(d.Y)
                ? (d.X > 0 ? Key.Right : Key.Left)
                : (d.Y > 0 ? Key.Down : Key.Up);
            _swipeFinger = null;
            Tap(_game, key);
        }
        else if (_gesture && _scene != null && Fingers.ContainsKey(e.Pointer))
        {
            e.Handled = true;
            if (Fingers.Count != 2)
                return;
            var before = Fingers.Values.ToArray();
            Fingers[e.Pointer] = e.GetPosition(_scene);
            var after = Fingers.Values.ToArray();
            MoveScene(_scene, Middle(before), Middle(after), Spread(before), Spread(after));
        }
    }

    private static void Released(TopLevel top, PointerReleasedEventArgs e)
    {
        if (e.Pointer == _swipeFinger)
            _swipeFinger = null;
        if (Fingers.Remove(e.Pointer) && _gesture)
            e.Handled = true;
    }

    private static Point Middle(Point[] p) => new((p[0].X + p[1].X) / 2, (p[0].Y + p[1].Y) / 2);

    private static double Spread(Point[] p)
    {
        double x = p[0].X - p[1].X, y = p[0].Y - p[1].Y;
        return Math.Sqrt(x * x + y * y);
    }

    private static void MoveScene(SceneView scene, Point from, Point to, double oldSpread, double newSpread)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var centerField = typeof(SceneView).GetField("_center", flags);
        var zoomAt = typeof(SceneView).GetMethod("ZoomAt", flags);
        if (centerField == null || zoomAt == null)
            return;

        var center = (Point)centerField.GetValue(scene)!;
        centerField.SetValue(scene, new Point(
            center.X - (to.X - from.X) / scene.Zoom,
            center.Y - (to.Y - from.Y) / scene.Zoom));
        // ZoomAt also redraws the scene.
        zoomAt.Invoke(scene, new object[] { to, oldSpread > 10 ? newSpread / oldSpread : 1.0 });
    }

    private static void Tap(GameView game, Key key)
    {
        game.Focus();
        game.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        DispatcherTimer.RunOnce(
            () => game.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = key }),
            TimeSpan.FromMilliseconds(120));
    }
}
