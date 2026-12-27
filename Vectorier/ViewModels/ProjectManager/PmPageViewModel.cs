using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vectorier.Services;
using Vectorier.Services.IO;
using Vectorier.Services.Localization;
using Vectorier.Services.Projects;

namespace Vectorier.ViewModels.ProjectManager;

/// <summary>Base class for the pages listed in the Project Manager's navigation bar.</summary>
public abstract partial class PmPageViewModel : ViewModelBase
{
    protected PmPageViewModel(ProjectManagerViewModel owner, string title, string iconKey)
    {
        Owner = owner;
        Title = title;
        IconKey = iconKey;
    }

    public ProjectManagerViewModel Owner { get; }
    public ProjectInfo Project => Owner.Project;
    public string Title { get; }
    public string IconKey { get; }
    public Avalonia.Media.StreamGeometry? Icon =>
        Application.Current != null && Application.Current.TryGetResource("Icon." + IconKey, null, out var resource)
            ? resource as Avalonia.Media.StreamGeometry
            : null;

    public virtual bool HasSearch => false;

    /// <summary>What the Delete key does on this page (the page's own delete / remove action), or null.</summary>
    public virtual System.Windows.Input.ICommand? DeleteShortcut => null;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _isLoading;

    [ObservableProperty] private bool _isLoaded;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    protected virtual void ApplyFilter() { }

    protected static async Task<bool> ImportFileAsync(IStorageFile file, string target, ReplaceAsker? replace = null)
    {
        var fs = AppServices.FileSystem;
        if (file.TryGetLocalPath() is { } local && fs.TryGetRelativePath(local) == target)
            return true;
        if (await fs.FileExistsAsync(target) &&
            !await (replace ?? new ReplaceAsker(Loc.T("Import"))).AskAsync(Loc.F("'{0}' already exists. Replace it?", VPath.GetFileName(target))))
            return false;
        await StorageImport.CopyFileAsync(fs, file, target);
        return true;
    }

    protected static async Task<bool> ConfirmImageAsync(string folder, string name)
    {
        // Saving a cropped PNG also removes older JPEGs.
        foreach (var extension in new[] { ".png", ".jpg", ".jpeg" })
        {
            string file = name + extension;
            if (await AppServices.FileSystem.FileExistsAsync(VPath.Combine(folder, file)))
                return await new ReplaceAsker(Loc.T("Import")).AskAsync(Loc.F("'{0}' already exists. Replace it?", file));
        }
        return true;
    }

    /// <summary>Called when another category is selected (stops sound previews, for example).</summary>
    public virtual void OnDeactivated() { }

    private readonly System.Threading.SemaphoreSlim _loadGate = new(1, 1);

    public Task<bool> EnsureLoadedAsync() => LoadPageAsync(false);

    [RelayCommand]
    public Task ReloadAsync() => LoadPageAsync(true);

    private async Task<bool> LoadPageAsync(bool reload)
    {
        await _loadGate.WaitAsync();
        try
        {
            if (IsLoaded && !reload)
                return true;
            IsLoading = true;
            IsLoaded = false;
            await LoadAsync();
            IsLoaded = true;
            return true;
        }
        catch (Exception ex)
        {
            await AppServices.Dialogs.ShowMessageAsync(Title, Loc.T("Failed to load:\n") + ex.Message, MessageKind.Error);
            return false;
        }
        finally
        {
            IsLoading = false;
            _loadGate.Release();
        }
    }

    private int _thumbnailBatch;

    protected void LoadThumbnails<T>(System.Collections.Generic.IList<T> items, Func<T, Task> load)
    {
        int batch = ++_thumbnailBatch;
        int next = 0;
        for (int i = 0; i < 4 && next < items.Count; i++)
            _ = LoadNextAsync();

        async Task LoadNextAsync()
        {
            while (batch == _thumbnailBatch && next < items.Count)
            {
                var item = items[next++];
                try
                {
                    await load(item);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
        }
    }

    protected abstract Task LoadAsync();

    protected bool Matches(string text) =>
        string.IsNullOrWhiteSpace(SearchText) || text.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase);

    protected static Task ShowErrorAsync(string title, Exception ex) =>
        AppServices.Dialogs.ShowMessageAsync(title, ex.Message, MessageKind.Error);
}
