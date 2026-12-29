using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Util;
using Android.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using APoint = Avalonia.Point;

namespace VectorierDroid;

// Winlator-style controls: on-screen keys and a touchpad mouse over the editor.
internal static class VirtualControls
{
    private const float CursorSpeed = 1.5f;

    private static TopLevel? _top;
    private static object? _impl, _mouse;
    private static View? _surface, _avalonia, _pad, _cursor;
    private static float _x, _y;
    private static bool _left, _right, _middle, _shift, _ctrl, _alt;
    private static bool _mouseMode = true, _hidden;

    // Runs by itself when the app loads.
    [ModuleInitializer]
    internal static void Install() =>
        Control.LoadedEvent.AddClassHandler<Control>((control, _) =>
        {
            if (TopLevel.GetTopLevel(control) is { } top && top != _top)
            {
                _top = top;
                Dispatcher.UIThread.Post(() => Attach(top), DispatcherPriority.Background);
            }
        });

    private static void Attach(TopLevel top)
    {
        _impl = Get(top, "PlatformImpl");
        _surface = Get(_impl, "View") as View;
        _avalonia = _surface?.Parent as View;
        _mouse = Get(Get(_impl, "PointerHelper"), "_mouseDevice");
        _surface?.Post(Build);
    }

    private static object? Get(object? target, string name)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (var type = target?.GetType(); type != null; type = type.BaseType)
        {
            if (type.GetProperty(name, flags) is { } property)
                return property.GetValue(target);
            if (type.GetField(name, flags) is { } field)
                return field.GetValue(target);
        }
        return null;
    }

    // ---------------- layout ----------------

    private static void Build()
    {
        if (_surface?.Context is not Activity activity || _surface.Width == 0)
        {
            _top = null; // try again later
            return;
        }
        int w = _surface.Width, h = _surface.Height;
        var origin = new int[2];
        var content = new int[2];
        _surface.GetLocationInWindow(origin);
        activity.FindViewById(global::Android.Resource.Id.Content)!.GetLocationInWindow(content);
        int ox = origin[0] - content[0], oy = origin[1] - content[1];

        void Place(View view, int left, int top, int width, int height) =>
            activity.AddContentView(view, new global::Android.Widget.FrameLayout.LayoutParams(width, height)
            {
                Gravity = GravityFlags.Top | GravityFlags.Left,
                LeftMargin = left,
                TopMargin = top,
            });

        var keys = new List<View>();
        var mouseKeys = new List<View>();

        global::Android.Widget.TextView Button(string label, double cx, double cy, Action down, Action? up = null,
            double size = 0.11)
        {
            int px = (int)(h * size);
            var background = new GradientDrawable();
            background.SetColor(Color.Argb(120, 0, 0, 0));
            background.SetCornerRadius(px * 0.2f);
            background.SetStroke(2, Color.Argb(160, 255, 255, 255));

            var view = new global::Android.Widget.TextView(activity)
            {
                Text = label,
                Gravity = GravityFlags.Center,
                Background = background,
                Clickable = true,
            };
            view.SetTextColor(Color.White);
            view.SetTextSize(ComplexUnitType.Px, px * (label.Length > 3 ? 0.24f : 0.36f));
            view.Touch += (_, e) =>
            {
                var action = e.Event!.ActionMasked;
                if (action == MotionEventActions.Down)
                {
                    view.Alpha = 0.5f;
                    down();
                }
                else if (action is MotionEventActions.Up or MotionEventActions.Cancel)
                {
                    view.Alpha = 1f;
                    up?.Invoke();
                }
                e.Handled = true;
            };
            Place(view, ox + (int)(w * cx) - px / 2, oy + (int)(h * cy) - px / 2, px, px);
            return view;
        }

        void KeyButton(string label, Keycode code, double cx, double cy, double size = 0.11) =>
            keys.Add(Button(label, cx, cy, () => SendKey(code, true), () => SendKey(code, false), size));

        void MouseKey(string label, string button, double cx, double cy) =>
            mouseKeys.Add(Button(label, cx, cy, () => SetMouse(button, true), () => SetMouse(button, false)));

        // Touchpad under the buttons.
        _pad = new TouchPad(activity);
        Place(_pad, ox, oy, w, h);
        _x = w / 2f;
        _y = h / 2f;

        KeyButton("ESC", Keycode.Escape, 0.068, 0.355);
        KeyButton("DEL", Keycode.ForwardDel, 0.126, 0.355);
        KeyButton("TAB", Keycode.Tab, 0.068, 0.487);
        KeyButton("▲", Keycode.DpadUp, 0.209, 0.575, 0.13);
        KeyButton("◀", Keycode.DpadLeft, 0.149, 0.708, 0.13);
        KeyButton("▶", Keycode.DpadRight, 0.269, 0.708, 0.13);
        KeyButton("▼", Keycode.DpadDown, 0.209, 0.840, 0.13);

        keys.Add(Button("SHIFT", 0.068, 0.752,
            () => { _shift = true; SendKey(Keycode.ShiftLeft, true); },
            () => { SendKey(Keycode.ShiftLeft, false); _shift = false; }));
        keys.Add(Button("CTRL", 0.068, 0.885,
            () => { _ctrl = true; SendKey(Keycode.CtrlLeft, true); },
            () => { SendKey(Keycode.CtrlLeft, false); _ctrl = false; }));
        keys.Add(Button("ALT", 0.126, 0.885,
            () => { _alt = true; SendKey(Keycode.AltLeft, true); },
            () => { SendKey(Keycode.AltLeft, false); _alt = false; }));

        KeyButton("G", Keycode.G, 0.360, 0.91);
        KeyButton("R", Keycode.R, 0.415, 0.91);
        KeyButton("S", Keycode.S, 0.470, 0.91);
        KeyButton("X", Keycode.X, 0.525, 0.91);
        KeyButton("Z", Keycode.Z, 0.580, 0.91);
        KeyButton("D", Keycode.D, 0.635, 0.91);
        KeyButton("A", Keycode.A, 0.690, 0.91);

        KeyButton("F5", Keycode.F5, 0.766, 0.310);
        KeyButton("C", Keycode.C, 0.826, 0.443);
        mouseKeys.Add(Button("＋", 0.846, 0.288, () => SendMouse("Wheel", 1)));
        mouseKeys.Add(Button("－", 0.906, 0.421, () => SendMouse("Wheel", -1)));

        MouseKey("ЛКМ", "Left", 0.810, 0.752);
        MouseKey("СКМ", "Middle", 0.810, 0.885);
        MouseKey("ПКМ", "Right", 0.868, 0.752);
        KeyButton("BKSP", Keycode.Del, 0.926, 0.752);
        KeyButton("SPACE", Keycode.Space, 0.868, 0.885);
        KeyButton("ENTER", Keycode.Enter, 0.926, 0.885);

        void Refresh()
        {
            foreach (var view in keys)
                view.Visibility = _hidden ? ViewStates.Gone : ViewStates.Visible;
            foreach (var view in mouseKeys)
                view.Visibility = _hidden || !_mouseMode ? ViewStates.Gone : ViewStates.Visible;
            var mouse = _mouseMode ? ViewStates.Visible : ViewStates.Gone;
            _pad!.Visibility = mouse;
            _cursor!.Visibility = mouse;
        }

        global::Android.Widget.TextView? mode = null, hide = null;
        mode = Button("МЫШЬ", 0.965, 0.57, () =>
        {
            _mouseMode = !_mouseMode;
            mode!.Text = _mouseMode ? "МЫШЬ" : "ПАЛЕЦ";
            Refresh();
        });
        hide = Button("СКРЫТЬ", 0.965, 0.44, () =>
        {
            _hidden = !_hidden;
            hide!.Text = _hidden ? "КНОПКИ" : "СКРЫТЬ";
            Refresh();
        });

        // The cursor goes on top; it does not take touches.
        _cursor = new CursorView(activity);
        Place(_cursor, ox, oy, w, h);
        Refresh();
    }

    // ---------------- input ----------------

    private static void SendKey(Keycode code, bool down)
    {
        MetaKeyStates meta = default;
        if (_shift) meta |= MetaKeyStates.ShiftOn | MetaKeyStates.ShiftLeftOn;
        if (_ctrl) meta |= MetaKeyStates.CtrlOn | MetaKeyStates.CtrlLeftOn;
        if (_alt) meta |= MetaKeyStates.AltOn | MetaKeyStates.AltLeftOn;
        long now = SystemClock.UptimeMillis();
        var action = down ? KeyEventActions.Down : KeyEventActions.Up;
        _avalonia?.DispatchKeyEvent(new KeyEvent(now, now, action, code, 0, meta));
    }

    // Feeds Avalonia a real mouse event (its types are internal, hence reflection).
    private static void SendMouse(string type, int wheel = 0)
    {
        if (Get(_impl, "Input") is not Delegate input || Get(_impl, "InputRoot") is not { } root ||
            _mouse == null || _top == null)
            return;

        var assembly = typeof(PointerEventArgs).Assembly;
        var argsType = assembly.GetType(wheel != 0
            ? "Avalonia.Input.Raw.RawMouseWheelEventArgs"
            : "Avalonia.Input.Raw.RawPointerEventArgs")!;
        var fifth = wheel != 0 ? typeof(Vector) : typeof(APoint);
        var constructor = argsType.GetConstructors().First(c =>
            c.GetParameters().Length == 6 && c.GetParameters()[4].ParameterType == fifth);
        var parameters = constructor.GetParameters();

        var held = new List<string>();
        if (_shift) held.Add("Shift");
        if (_ctrl) held.Add("Control");
        if (_alt) held.Add("Alt");
        if (_left) held.Add("LeftMouseButton");
        if (_right) held.Add("RightMouseButton");
        if (_middle) held.Add("MiddleMouseButton");
        var modifiers = Enum.Parse(parameters[5].ParameterType,
            held.Count == 0 ? "None" : string.Join(",", held));

        var position = new APoint(_x / _top.RenderScaling, _y / _top.RenderScaling);
        ulong time = (ulong)SystemClock.UptimeMillis();
        var args = wheel != 0
            ? constructor.Invoke(new object[] { _mouse, time, root, position, new Vector(0, wheel), modifiers })
            : constructor.Invoke(new object[]
                { _mouse, time, root, Enum.Parse(parameters[3].ParameterType, type), position, modifiers });
        input.DynamicInvoke(args);
    }

    private static void SetMouse(string button, bool down)
    {
        SendMouse("Move");
        if (button == "Left") _left = down;
        else if (button == "Right") _right = down;
        else _middle = down;
        SendMouse(button + (down ? "ButtonDown" : "ButtonUp"));
    }

    private static void Click(string button)
    {
        SetMouse(button, true);
        SetMouse(button, false);
    }

    private static void MoveCursor(float dx, float dy)
    {
        _x = Math.Clamp(_x + dx, 0, _surface!.Width - 1);
        _y = Math.Clamp(_y + dy, 0, _surface.Height - 1);
        SendMouse("Move");
        _cursor?.Invalidate();
    }

    // Tap: left click. Two-finger tap: right click. Two fingers moving: wheel.
    // Tap, then touch again and move: drag.
    private sealed class TouchPad : View
    {
        private float _lastX, _lastY, _startX, _startY, _wheel;
        private long _downTime, _lastTap;
        private bool _moved, _two, _drag;

        public TouchPad(Context context) : base(context) { }

        public override bool OnTouchEvent(MotionEvent? e)
        {
            if (e == null)
                return false;
            var action = e.ActionMasked;
            int lifted = action == MotionEventActions.PointerUp ? e.ActionIndex : -1;
            float x = 0, y = 0;
            int count = 0;
            for (int i = 0; i < e.PointerCount; i++)
            {
                if (i == lifted)
                    continue;
                x += e.GetX(i);
                y += e.GetY(i);
                count++;
            }
            x /= count;
            y /= count;

            switch (action)
            {
                case MotionEventActions.Down:
                    _startX = x;
                    _startY = y;
                    _moved = _two = false;
                    _wheel = 0;
                    _downTime = e.EventTime;
                    _drag = e.EventTime - _lastTap < 300;
                    if (_drag)
                        SetMouse("Left", true);
                    break;
                case MotionEventActions.PointerDown:
                    _two = true;
                    _startX = x;
                    _startY = y;
                    if (_drag)
                        SetMouse("Left", false);
                    _drag = false;
                    break;
                case MotionEventActions.Move:
                    int slop = ViewConfiguration.Get(Context)!.ScaledTouchSlop;
                    if (Math.Abs(x - _startX) + Math.Abs(y - _startY) > slop)
                        _moved = true;
                    if (!_two)
                    {
                        if (_moved)
                            MoveCursor((x - _lastX) * CursorSpeed, (y - _lastY) * CursorSpeed);
                    }
                    else if (_moved && e.PointerCount >= 2)
                    {
                        _wheel += y - _lastY;
                        float step = Height * 0.06f;
                        for (; _wheel > step; _wheel -= step)
                            SendMouse("Wheel", 1);
                        for (; _wheel < -step; _wheel += step)
                            SendMouse("Wheel", -1);
                    }
                    break;
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    if (_drag)
                    {
                        SetMouse("Left", false);
                        _lastTap = 0;
                    }
                    else if (action == MotionEventActions.Up && !_moved && e.EventTime - _downTime < 300)
                    {
                        VirtualControls.Click(_two ? "Right" : "Left");
                        _lastTap = _two ? 0 : e.EventTime;
                    }
                    _drag = false;
                    break;
            }
            _lastX = x;
            _lastY = y;
            return true;
        }
    }

    private sealed class CursorView : View
    {
        public CursorView(Context context) : base(context) { }

        protected override void OnDraw(global::Android.Graphics.Canvas canvas)
        {
            float s = Height * 0.05f;
            var arrow = new global::Android.Graphics.Path();
            arrow.MoveTo(_x, _y);
            arrow.LineTo(_x, _y + s);
            arrow.LineTo(_x + s * 0.28f, _y + s * 0.75f);
            arrow.LineTo(_x + s * 0.7f, _y + s * 0.7f);
            arrow.Close();

            var paint = new Paint(PaintFlags.AntiAlias) { Color = Color.White };
            canvas.DrawPath(arrow, paint);
            paint.SetStyle(Paint.Style.Stroke);
            paint.StrokeWidth = 3;
            paint.Color = Color.Black;
            canvas.DrawPath(arrow, paint);
        }
    }
}
