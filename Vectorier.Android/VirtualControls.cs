using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using TextView = Android.Widget.TextView;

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
        // Full screen: the status bar no longer takes touches near the top edge.
        if (top.InsetsManager is { } insets)
            insets.IsSystemBarVisible = false;
        UseEnglishAndDarkTheme();
        if (_surface?.Context is Activity activity)
            ShowSplash(activity);
        _surface?.PostDelayed(Build, 300);
    }

    // Applied once; both can be changed later in the editor's preferences.
    private static void UseEnglishAndDarkTheme()
    {
        var settings = global::Vectorier.Services.AppServices.Platform?.Settings;
        if (settings == null || settings.Get("AndroidDefaults") != null)
            return;
        settings.Set("AndroidDefaults", "1");
        global::Vectorier.Services.Localization.Loc.SetLanguage("en");
        settings.Set(global::Vectorier.App.ThemeSettingKey, "Dark");
        global::Vectorier.App.ApplyTheme("Dark");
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

    private sealed class Item
    {
        public string Bind = "";
        public double X, Y, Scale = 1;
    }

    // Saved layout, in the same format as a Winlator profile (.icp).
    private static string LayoutFile =>
        global::Android.OS.Environment.ExternalStorageDirectory!.AbsolutePath + "/Vectorier/controls.icp";

    private const string Digits = "FROM_0_TO_9", Letters = "FROM_A_TO_Z";

    private static readonly string[] Bindings = new[]
        {
            Digits, Letters, "KEY_ESC", "KEY_DEL", "KEY_TAB", "KEY_SPACE", "KEY_ENTER", "KEY_BKSP",
            "KEY_SHIFT_L", "KEY_CTRL_L", "KEY_ALT_L", "KEY_UP", "KEY_DOWN", "KEY_LEFT", "KEY_RIGHT",
            "MOUSE_LEFT_BUTTON", "MOUSE_RIGHT_BUTTON", "MOUSE_MIDDLE_BUTTON",
            "MOUSE_SCROLL_UP", "MOUSE_SCROLL_DOWN",
        }
        .Concat("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789".Select(c => "KEY_" + c))
        .Concat(Enumerable.Range(1, 12).Select(i => "KEY_F" + i))
        .ToArray();

    private static Activity? _activity;
    private static int _ox, _oy, _w, _h;
    private static bool _editing;
    private static List<Item> _items = new();
    private static readonly List<View> _views = new();

    // Set with the sliders in SETTINGS, in percent.
    private static int _opacity = 100, _size = 100;

    private static int ReadPercent(string key) =>
        int.TryParse(global::Vectorier.Services.AppServices.Platform?.Settings.Get(key), out var value) ? value : 100;

    private static void ShowSettings()
    {
        var panel = new global::Android.Widget.LinearLayout(_activity)
        {
            Orientation = global::Android.Widget.Orientation.Vertical,
        };
        panel.SetPadding(48, 24, 48, 0);

        void Slider(string title, string key, int min, int max, int current, Action<int> apply)
        {
            var text = new TextView(_activity) { Text = $"{title}: {current}%" };
            var bar = new global::Android.Widget.SeekBar(_activity) { Max = max - min, Progress = current - min };
            bar.ProgressChanged += (_, e) => text.Text = $"{title}: {e.Progress + min}%";
            bar.StopTrackingTouch += (_, _) =>
            {
                int value = bar.Progress + min;
                apply(value);
                global::Vectorier.Services.AppServices.Platform?.Settings.Set(key, value.ToString());
                Rebuild();
            };
            panel.AddView(text);
            panel.AddView(bar);
        }

        Slider("Opacity", "ControlsOpacity", 20, 100, _opacity, value => _opacity = value);
        Slider("Button size", "ControlsSize", 60, 160, _size, value => _size = value);
        Dialog().SetTitle("Settings")!.SetView(panel)!.SetPositiveButton("OK", (_, _) => { })!.Show();
    }

    // Start picture (any .png placed in Vectorier.Android).
    private static bool _splashShown;
    private static View? _splash;

    private static void ShowSplash(Activity activity)
    {
        int id = activity.Resources!.GetIdentifier("splash", "drawable", activity.PackageName);
        if (_splashShown || id == 0)
            return;
        _splashShown = true;

        var image = new global::Android.Widget.ImageView(activity) { Clickable = true };
        image.SetImageResource(id);
        image.SetScaleType(global::Android.Widget.ImageView.ScaleType.FitCenter);
        image.Background = new GradientDrawable(GradientDrawable.Orientation.TopBottom, new[]
        {
            unchecked((int)0xFFD6EAF9), unchecked((int)0xFFF5D9AA), unchecked((int)0xFF000000),
        });
        activity.AddContentView(image, new global::Android.Widget.FrameLayout.LayoutParams(-1, -1));
        _splash = image;
        image.PostDelayed(() =>
        {
            (image.Parent as ViewGroup)?.RemoveView(image);
            _splash = null;
        }, 2500);
    }

    private static List<Item> Default() => new (string, double, double, double)[]
    {
        (Digits, .156, .089, 1), (Letters, .843, .089, 1),
        ("KEY_ESC", .069, .356, 1), ("KEY_DEL", .126, .356, 1), ("KEY_TAB", .069, .489, 1),
        ("KEY_UP", .21, .578, 1.35), ("KEY_LEFT", .15, .711, 1.35),
        ("KEY_RIGHT", .27, .711, 1.35), ("KEY_DOWN", .21, .844, 1.35),
        ("KEY_SHIFT_L", .069, .756, 1), ("KEY_CTRL_L", .069, .889, 1), ("KEY_ALT_L", .126, .889, 1),
        ("MOUSE_RIGHT_BUTTON", .872, .756, 1), ("KEY_BKSP", .930, .756, 1),
        ("KEY_SPACE", .872, .889, 1), ("KEY_ENTER", .930, .889, 1),
        ("KEY_F11", .770, .311, 1), ("MOUSE_SCROLL_UP", .850, .289, 1),
        ("KEY_C", .829, .444, 1), ("MOUSE_SCROLL_DOWN", .910, .422, 1),
    }.Select(t => new Item { Bind = t.Item1, X = t.Item2, Y = t.Item3, Scale = t.Item4 }).ToList();

    private static List<Item> Load()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(LayoutFile));
            return json.RootElement.GetProperty("elements").EnumerateArray().Select(e => new Item
            {
                Bind = e.GetProperty("type").GetString() == "RANGE_BUTTON"
                    ? (e.TryGetProperty("range", out var range) ? range.GetString()! : Letters)
                    : e.GetProperty("bindings")[0].GetString()!,
                X = e.GetProperty("x").GetDouble(),
                Y = e.GetProperty("y").GetDouble(),
                Scale = e.TryGetProperty("scale", out var scale) ? scale.GetDouble() : 1,
            }).ToList();
        }
        catch
        {
            return Default(); // no file yet, or it cannot be read
        }
    }

    private static void Save()
    {
        var elements = new JsonArray();
        foreach (var item in _items)
        {
            bool range = item.Bind.StartsWith("FROM_");
            var element = new JsonObject
            {
                ["type"] = range ? "RANGE_BUTTON" : "BUTTON",
                ["x"] = item.X,
                ["y"] = item.Y,
                ["scale"] = item.Scale,
                ["bindings"] = new JsonArray(JsonValue.Create(range ? "NONE" : item.Bind)),
            };
            if (range)
                element["range"] = item.Bind;
            elements.Add((JsonNode)element);
        }
        try
        {
            File.WriteAllText(LayoutFile,
                new JsonObject { ["name"] = "Vectorier", ["elements"] = elements }.ToJsonString());
            Toast("Saved");
        }
        catch (Exception ex)
        {
            Toast("Not saved: " + ex.Message);
        }
    }

    private static void Toast(string text) =>
        global::Android.Widget.Toast.MakeText(_activity, text, global::Android.Widget.ToastLength.Short)?.Show();

    private static string Label(string bind) => bind switch
    {
        Digits => "0 … 9",
        Letters => "A … Z",
        "KEY_UP" => "▲",
        "KEY_DOWN" => "▼",
        "KEY_LEFT" => "◀",
        "KEY_RIGHT" => "▶",
        "KEY_SHIFT_L" => "L SHIFT",
        "KEY_CTRL_L" => "L CTRL",
        "KEY_ALT_L" => "L ALT",
        "MOUSE_SCROLL_UP" => "︽",
        "MOUSE_SCROLL_DOWN" => "︾",
        "MOUSE_LEFT_BUTTON" => "MLB",
        "MOUSE_RIGHT_BUTTON" => "MRB",
        "MOUSE_MIDDLE_BUTTON" => "MMB",
        _ => bind.Replace("KEY_", ""),
    };

    private static Keycode Code(string bind) => bind switch
    {
        "KEY_ESC" => Keycode.Escape,
        "KEY_DEL" => Keycode.ForwardDel,
        "KEY_BKSP" => Keycode.Del,
        "KEY_UP" => Keycode.DpadUp,
        "KEY_DOWN" => Keycode.DpadDown,
        "KEY_LEFT" => Keycode.DpadLeft,
        "KEY_RIGHT" => Keycode.DpadRight,
        "KEY_SHIFT_L" => Keycode.ShiftLeft,
        "KEY_CTRL_L" => Keycode.CtrlLeft,
        "KEY_ALT_L" => Keycode.AltLeft,
        _ => Enum.TryParse<Keycode>(
            bind.Length == 5 && char.IsDigit(bind[4]) ? "Num" + bind[4] : bind.Replace("KEY_", ""),
            true, out var code) ? code : Keycode.Unknown,
    };

    private static void Press(string bind, bool down)
    {
        if (bind.StartsWith("MOUSE_SCROLL"))
        {
            if (down)
                SendMouse("Wheel", bind.EndsWith("UP") ? 1 : -1);
        }
        else if (bind.StartsWith("MOUSE_"))
        {
            SetMouse(bind.Contains("LEFT") ? "Left" : bind.Contains("RIGHT") ? "Right" : "Middle", down);
        }
        else
        {
            if (bind == "KEY_SHIFT_L") _shift = down;
            if (bind == "KEY_CTRL_L") _ctrl = down;
            if (bind == "KEY_ALT_L") _alt = down;
            SendKey(Code(bind), down);
        }
    }

    private static void Build()
    {
        if (_surface?.Context is not Activity activity || _surface.Width == 0)
        {
            _top = null; // try again later
            return;
        }
        _activity = activity;
        _w = _surface.Width;
        _h = _surface.Height;
        var origin = new int[2];
        var content = new int[2];
        _surface.GetLocationInWindow(origin);
        activity.FindViewById(global::Android.Resource.Id.Content)!.GetLocationInWindow(content);
        _ox = origin[0] - content[0];
        _oy = origin[1] - content[1];
        _x = _w / 2f;
        _y = _h / 2f;

        _views.Clear();
        _items = Load();
        _opacity = ReadPercent("ControlsOpacity");
        _size = ReadPercent("ControlsSize");
        _pad = new TouchPad(activity);
        Place(_pad, 0, 0, _w, _h);
        _cursor = new CursorView(activity);
        Place(_cursor, 0, 0, _w, _h);
        Rebuild();
    }

    private static void Place(View view, int left, int top, int width, int height) =>
        _activity!.AddContentView(view, new global::Android.Widget.FrameLayout.LayoutParams(width, height)
        {
            Gravity = GravityFlags.Top | GravityFlags.Left,
            LeftMargin = _ox + left,
            TopMargin = _oy + top,
        });

    private static TextView Box(string label, int height, float textScale)
    {
        var background = new GradientDrawable();
        background.SetColor(Color.Argb(120, 0, 0, 0));
        background.SetCornerRadius(height * 0.2f);
        background.SetStroke(2, Color.Argb(160, 255, 255, 255));
        var view = new TextView(_activity)
        {
            Text = label,
            Gravity = GravityFlags.Center,
            Background = background,
            Clickable = true,
        };
        view.SetTextColor(Color.White);
        view.SetTextSize(ComplexUnitType.Px, height * textScale);
        return view;
    }

    private static void Add(View view, double x, double y, int width, int height)
    {
        // Kept inside the screen, away from the camera cutout and rounded corners.
        int left = Math.Clamp((int)(_w * x) - width / 2, (int)(_w * 0.045), Math.Max((int)(_w * 0.045), (int)(_w * 0.97) - width));
        int top = Math.Clamp((int)(_h * y) - height / 2, (int)(_h * 0.04), Math.Max((int)(_h * 0.04), _h - height));
        Place(view, left, top, width, height);
        _views.Add(view);
    }

    private static void Tool(string label, double x, Action action)
    {
        int height = (int)(_h * 0.1), width = (int)(_w * 0.075);
        var view = Box(label, height, label.Length > 5 ? 0.25f : 0.32f);
        view.Click += (_, _) => action();
        Add(view, x, 0.91, width, height);
    }

    // Removes all buttons and creates them again for the current mode.
    private static void Rebuild()
    {
        foreach (var view in _views)
            (view.Parent as ViewGroup)?.RemoveView(view);
        _views.Clear();

        if (!_hidden)
        {
            foreach (var item in _items)
                AddItem(item);
        }

        if (_editing)
        {
            Tool("+", 0.38, () => Choose("New button", bind =>
            {
                _items.Add(new Item { Bind = bind, X = 0.5, Y = 0.5 });
                Rebuild();
            }));
            Tool("RESET", 0.46, () => { _items = Default(); Rebuild(); });
            Tool("SETTINGS", 0.54, ShowSettings);
            Tool("DONE", 0.62, () => { _editing = false; Save(); Rebuild(); });
        }
        else
        {
            Tool(_hidden ? "SHOW" : "HIDE", 0.41, () => { _hidden = !_hidden; Rebuild(); });
            if (!_hidden)
            {
                Tool(_mouseMode ? "MOUSE" : "TOUCH", 0.50, () => { _mouseMode = !_mouseMode; Rebuild(); });
                Tool("⚙", 0.59, () => { _editing = true; Rebuild(); });
            }
        }

        _pad!.Visibility = _cursor!.Visibility =
            _mouseMode && !_editing ? ViewStates.Visible : ViewStates.Gone;
        _cursor.BringToFront();
        _splash?.BringToFront();
    }

    private static void AddItem(Item item)
    {
        bool range = item.Bind.StartsWith("FROM_");
        bool round = item.Bind is "KEY_F11" or "KEY_C" || item.Bind.StartsWith("MOUSE_SCROLL");
        double scale = item.Scale * _size / 100.0;
        float opacity = _opacity / 100f;
        int height = (int)(_h * (range ? 0.12 : round ? 0.14 : 0.112) * scale);
        int cell = (int)(_w * 0.055 * scale);
        int side = (int)(_w * 0.045 * scale);
        int width = range ? cell * 5 + side * 2 : height;

        if (range && !_editing)
        {
            // Arrows flip five keys at a time; the strip can also be swiped.
            var panel = new global::Android.Widget.LinearLayout(_activity);
            var row = new global::Android.Widget.LinearLayout(_activity);
            var keys = item.Bind == Digits ? "1234567890" : "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            foreach (char c in keys)
            {
                var key = Box(c.ToString(), height, 0.4f);
                key.Click += (_, _) => { Press("KEY_" + c, true); Press("KEY_" + c, false); };
                row.AddView(key, new global::Android.Widget.LinearLayout.LayoutParams(cell, height));
            }
            var scroll = new global::Android.Widget.HorizontalScrollView(_activity)
            {
                HorizontalScrollBarEnabled = false,
            };
            scroll.AddView(row);

            void Arrow(string text, int direction)
            {
                var arrow = Box(text, height, 0.6f);
                arrow.Click += (_, _) => scroll.SmoothScrollBy(direction * cell * 5, 0);
                panel.AddView(arrow, new global::Android.Widget.LinearLayout.LayoutParams(side, height));
            }

            Arrow("‹", -1);
            panel.AddView(scroll, new global::Android.Widget.LinearLayout.LayoutParams(cell * 5, height));
            Arrow("›", 1);
            panel.Alpha = opacity;
            Add(panel, item.X, item.Y, width, height);
            return;
        }

        var label = Label(item.Bind);
        var view = Box(label, height, label.Length > 3 ? 0.22f : 0.36f);
        if (round)
        {
            var circle = (GradientDrawable)view.Background!;
            circle.SetShape(ShapeType.Oval);
        }

        view.Alpha = opacity;
        float startX = 0, startY = 0;
        int left = 0, top = 0;
        bool moved = false;
        view.Touch += (_, e) =>
        {
            var touch = e.Event!;
            var action = touch.ActionMasked;
            e.Handled = true;
            if (!_editing)
            {
                if (action == MotionEventActions.Down)
                {
                    view.Alpha = opacity * 0.5f;
                    Press(item.Bind, true);
                }
                else if (action is MotionEventActions.Up or MotionEventActions.Cancel)
                {
                    view.Alpha = opacity;
                    Press(item.Bind, false);
                }
                return;
            }

            // Editing: drag to move, tap for the menu.
            var place = (global::Android.Widget.FrameLayout.LayoutParams)view.LayoutParameters!;
            if (action == MotionEventActions.Down)
            {
                startX = touch.RawX;
                startY = touch.RawY;
                left = place.LeftMargin;
                top = place.TopMargin;
                moved = false;
            }
            else if (action == MotionEventActions.Move)
            {
                float dx = touch.RawX - startX, dy = touch.RawY - startY;
                moved |= Math.Abs(dx) + Math.Abs(dy) > 20;
                if (!moved)
                    return;
                place.LeftMargin = left + (int)dx;
                place.TopMargin = top + (int)dy;
                view.LayoutParameters = place;
                item.X = Math.Clamp((place.LeftMargin - _ox + width / 2.0) / _w, 0, 1);
                item.Y = Math.Clamp((place.TopMargin - _oy + height / 2.0) / _h, 0, 1);
            }
            else if (action == MotionEventActions.Up && !moved)
            {
                Menu(item);
            }
        };
        Add(view, item.X, item.Y, width, height);
    }

    // A dark system dialog.
    private static AlertDialog.Builder Dialog() => new(_activity,
        _activity!.Resources!.GetIdentifier("android:style/Theme.Material.Dialog.Alert", null, null));

    private static void Menu(Item item)
    {
        var options = new[] { "Bigger", "Smaller", "Change key", "Copy", "Delete" };
        Dialog().SetTitle(Label(item.Bind))!.SetItems(options, (_, e) =>
        {
            switch (e.Which)
            {
                case 0: item.Scale = Math.Min(item.Scale + 0.15, 2.5); break;
                case 1: item.Scale = Math.Max(item.Scale - 0.15, 0.5); break;
                case 2: Choose("Key", bind => { item.Bind = bind; Rebuild(); }); return;
                case 3:
                    _items.Add(new Item { Bind = item.Bind, X = 0.5, Y = 0.5, Scale = item.Scale });
                    break;
                default: _items.Remove(item); break;
            }
            Rebuild();
        })!.Show();
    }

    private static void Choose(string title, Action<string> chosen) =>
        Dialog().SetTitle(title)!
            .SetItems(Bindings, (_, e) => chosen(Bindings[e.Which]))!
            .Show();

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

    // One finger moves the cursor. Two-finger tap: left click.
    // Hold two fingers, then move: drag. Two fingers moving at once: wheel.
    private sealed class TouchPad : View
    {
        private float _lastX, _lastY, _startX, _startY, _wheel;
        private long _twoTime;
        private bool _moved, _two, _drag, _done;
        private readonly Java.Lang.Runnable _hold;

        public TouchPad(Context context) : base(context)
        {
            _hold = new Java.Lang.Runnable(() =>
            {
                if (!_two || _moved || _done)
                    return;
                _drag = true;
                PerformHapticFeedback(FeedbackConstants.LongPress);
                SetMouse("Left", true);
            });
        }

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
                    _moved = _two = _drag = _done = false;
                    _wheel = 0;
                    break;
                case MotionEventActions.PointerDown:
                    if (_two)
                        break;
                    _two = true;
                    _moved = false;
                    _startX = x;
                    _startY = y;
                    _twoTime = e.EventTime;
                    PostDelayed(_hold, 350);
                    break;
                case MotionEventActions.PointerUp:
                    RemoveCallbacks(_hold);
                    if (_drag)
                    {
                        SetMouse("Left", false);
                        _drag = false;
                        _done = true;
                    }
                    break;
                case MotionEventActions.Move:
                    int slop = ViewConfiguration.Get(Context!)!.ScaledTouchSlop;
                    if (Math.Abs(x - _startX) + Math.Abs(y - _startY) > slop)
                        _moved = true;
                    if (_done)
                        break;
                    if (_drag || (!_two && _moved))
                    {
                        MoveCursor((x - _lastX) * CursorSpeed, (y - _lastY) * CursorSpeed);
                    }
                    else if (_two && _moved && e.PointerCount >= 2)
                    {
                        RemoveCallbacks(_hold);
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
                    RemoveCallbacks(_hold);
                    if (_drag)
                        SetMouse("Left", false);
                    else if (action == MotionEventActions.Up && _two && !_moved && !_done &&
                             e.EventTime - _twoTime < 350)
                        VirtualControls.Click("Left");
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
