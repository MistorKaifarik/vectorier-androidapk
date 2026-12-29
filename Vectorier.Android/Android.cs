using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Platform.Storage;
using Vectorier.Gameplay.Audio;
using Vectorier.Services;
using Vectorier.Services.IO;
using Vectorier.Services.Platform;
using AEnvironment = Android.OS.Environment;

[assembly: UsesPermission(Android.Manifest.Permission.ManageExternalStorage)]
[assembly: UsesPermission(Android.Manifest.Permission.Internet)]

namespace VectorierDroid;

[global::Android.App.Application(Label = "Vectorier", Icon = "@drawable/icon")]
public class MainApplication : AvaloniaAndroidApplication<global::Vectorier.App>
{
    protected MainApplication(nint handle, JniHandleOwnership transfer) : base(handle, transfer) { }

    public override void OnCreate()
    {
        // Must be set before Avalonia starts.
        AppServices.Platform = new AndroidPlatformServices(FilesDir!.AbsolutePath);
        base.OnCreate();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
        base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 256L * 1024 * 1024 });
}

[Activity(Label = "Vectorier", Theme = "@style/Theme.AppCompat.DayNight.NoActionBar",
    MainLauncher = true, Exported = true, ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout |
        ConfigChanges.SmallestScreenSize | ConfigChanges.UiMode | ConfigChanges.Keyboard |
        ConfigChanges.KeyboardHidden | ConfigChanges.Navigation | ConfigChanges.Density)]
public class MainActivity : AvaloniaMainActivity
{
    // Interface scale: less than 1 makes everything smaller so more fits on the screen.
    private const float UiScale = 0.7f;

    protected override void AttachBaseContext(Context? context)
    {
        var config = new global::Android.Content.Res.Configuration(context!.Resources!.Configuration);
        config.DensityDpi = (int)(config.DensityDpi * UiScale);
        base.AttachBaseContext(context.CreateConfigurationContext(config));
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // "All files access" lets the editor work with /storage/emulated/0/Vectorier.
        if (!AEnvironment.IsExternalStorageManager)
        {
            StartActivity(new Intent(
                global::Android.Provider.Settings.ActionManageAppAllFilesAccessPermission,
                global::Android.Net.Uri.Parse("package:" + PackageName)));
        }
    }
}

internal sealed class AndroidPlatformServices : IPlatformServices
{
    private MediaPlayer? _player;
    private TaskCompletionSource? _done;

    public AndroidPlatformServices(string filesDir) =>
        Settings = new JsonSettingsStore(Path.Combine(filesDir, "settings.json"));

    private static string Storage => AEnvironment.ExternalStorageDirectory!.AbsolutePath;
    private static string DefaultRoot => Path.Combine(Storage, "Vectorier");

    public bool IsBrowser => false;
    public bool CanShowInExplorer => false;
    public ISettingsStore Settings { get; }

    public Task<IFileSystem?> TryResolveRootAsync()
    {
        string root = Settings.Get(DesktopPlatformServices.RootSettingKey) ?? DefaultRoot;
        return Task.FromResult<IFileSystem?>(
            DesktopPlatformServices.LooksLikeRoot(root) ? new NativeFileSystem(root) : null);
    }

    public IFileSystem? CreateFileSystemFromPickedFolder(IStorageFolder folder)
    {
        string? path = folder.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            // Android returns content://.../tree/primary%3AFolder instead of a path.
            string uri = Uri.UnescapeDataString(folder.Path.OriginalString);
            const string marker = "/tree/primary:";
            int start = uri.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
                return null;
            path = Path.Combine(Storage, uri.Substring(start + marker.Length).TrimEnd('/'));
        }
        Settings.Set(DesktopPlatformServices.RootSettingKey, path);
        return new NativeFileSystem(path);
    }

    public void ShowInExplorer(IFileSystem fileSystem, string path) { }

    public IAudioOutput? CreateAudioOutput() => new AndroidAudioOutput();

    public Task PlaySoundAsync(IFileSystem fileSystem, string path, double volume = 1)
    {
        StopSound();
        string? native = fileSystem.GetNativePath(path);
        if (native == null || !File.Exists(native))
            return Task.CompletedTask;

        var done = new TaskCompletionSource();
        try
        {
            var player = new MediaPlayer();
            _player = player;
            _done = done;
            player.SetDataSource(native);
            player.Prepare();
            SetSoundVolume(volume);
            player.Completion += (_, _) =>
            {
                if (ReferenceEquals(_player, player))
                    StopSound();
            };
            player.Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine("PlaySound failed: " + ex.Message);
            StopSound();
            done.TrySetResult();
        }
        return done.Task;
    }

    public void SetSoundVolume(double volume)
    {
        float v = (float)Math.Clamp(volume, 0, 1);
        _player?.SetVolume(v, v);
    }

    public void StopSound()
    {
        _player?.Release();
        _player = null;
        _done?.TrySetResult();
        _done = null;
    }
}

// Sound of the test game: pulls samples from the editor's mixer and feeds them to Android.
internal sealed class AndroidAudioOutput : IAudioOutput
{
    private const int BlockFrames = 1024;
    private AudioTrack? _track;
    private Thread? _thread;
    private volatile bool _running;

    public void Start(Mixer mixer)
    {
        int minBytes = AudioTrack.GetMinBufferSize(Mixer.SampleRate, ChannelOut.Stereo, Encoding.Pcm16bit);
        var track = new AudioTrack(global::Android.Media.Stream.Music, Mixer.SampleRate, ChannelOut.Stereo,
            Encoding.Pcm16bit, Math.Max(minBytes, BlockFrames * 4 * 2), AudioTrackMode.Stream);
        track.Play();
        _track = track;
        _running = true;
        _thread = new Thread(() =>
        {
            var samples = new short[BlockFrames * 2];
            float[]? scratch = null;
            while (_running)
            {
                mixer.Render(samples, BlockFrames, ref scratch);
                // Blocks until there is room, which keeps the timing.
                if (track.Write(samples, 0, samples.Length) < 0)
                    break;
            }
        }) { IsBackground = true, Name = "Game audio" };
        _thread.Start();
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(500);
        _track?.Release();
        _track = null;
    }
}
