using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vectorier.Services;
using Vectorier.Services.Assets;
using Vectorier.Services.IO;
using Vectorier.Services.Localization;
using Vectorier.Services.Projects;
using Vectorier.ViewModels.ProjectManager;

namespace Vectorier.ViewModels;

public sealed partial class ProjectItemViewModel : ObservableObject
{
    public ProjectItemViewModel(ProjectInfo project)
    {
        Project = project;
    }

    [ObservableProperty] private ProjectInfo _project;

    public string Name => Project.Name;
    public string DisplayPath => Project.DisplayPath;

    partial void OnProjectChanged(ProjectInfo value)
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(DisplayPath));
    }
}

/// <summary>First window: lists the projects in the Projects folder and edits their metadata.</summary>
public sealed partial class ProjectSelectionViewModel : ViewModelBase, IScreen
{
    private ProjectService Projects => AppServices.Projects;
    [ObservableProperty] private bool _loadingDetails;
    private int _detailsRevision;
    private int _thumbnailRevision;
    private Task _pendingSave = Task.CompletedTask;
    private (ProjectDetails Details, string Author, string Description)? _unsaved;
    [ObservableProperty] private bool _canEditMetadata;

    private sealed class ProjectDetails(ProjectItemViewModel item, string author, string description)
    {
        public ProjectItemViewModel Item { get; } = item;
        public string Author = author;
        public string Description = description;
    }

    public ProjectSelectionViewModel()
    {
        _ = RefreshAsync();
    }

    public string Title => Loc.T("Project Selection");
    public Size PreferredSize => new(1060, 680);
    public bool StartMaximized => false;

    public ObservableCollection<ProjectItemViewModel> ProjectList { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(DeleteProjectCommand), nameof(DuplicateProjectCommand), nameof(ShowInExplorerCommand), nameof(OpenProjectCommand), nameof(ChangeThumbnailCommand), nameof(PublishProjectCommand))]
    private ProjectItemViewModel? _selectedProject;

    public bool HasSelection => SelectedProject != null;

    [ObservableProperty] private Bitmap? _thumbnail;
    [ObservableProperty] private string _editName = string.Empty;
    [ObservableProperty] private string _author = string.Empty;
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private string? _nameError;
    [ObservableProperty] private string? _busyText;
    [ObservableProperty] private bool _isEmpty;

    private ProjectDetails? _details;

    public bool CanShowInExplorer => AppServices.Platform.CanShowInExplorer;
    public string RootDisplay => AppServices.FileSystem.RootDisplayName;

    public async Task<bool> CanCloseAsync()
    {
        await CommitAllAsync();
        while (_unsaved is { } draft)
        {
            var choice = await AppServices.Dialogs.AskSaveChangesAsync(draft.Details.Item.Name);
            if (choice != SaveChoice.Save)
                return choice == SaveChoice.DontSave;
            await (_pendingSave = SaveDetailsAsync(_pendingSave, draft.Details, draft.Author, draft.Description));
        }
        return true;
    }

    public void OnClosed() { }

    // ================= LIST ================= //

    [RelayCommand]
    private async Task RefreshAsync()
    {
        string? keep = SelectedProject?.Name;
        var projects = await Projects.GetProjectsAsync();
        ProjectList.Clear();
        foreach (var project in projects)
            ProjectList.Add(new ProjectItemViewModel(project));
        IsEmpty = ProjectList.Count == 0;
        SelectedProject = keep == null ? null : ProjectList.FirstOrDefault(p => p.Name == keep);
    }

    async partial void OnSelectedProjectChanged(ProjectItemViewModel? oldValue, ProjectItemViewModel? newValue)
    {
        int revision = ++_detailsRevision;
        var save = oldValue == null ? _pendingSave : CommitMetadataAsync(oldValue.Project);
        _details = null;
        CanEditMetadata = false;
        LoadingDetails = true;
        NameError = null;
        EditName = newValue?.Name ?? string.Empty;
        Author = Description = string.Empty;
        Thumbnail = null;
        try
        {
            await save;
            if (revision != _detailsRevision)
                return;

            if (_unsaved is { } draft)
            {
                var item = ProjectList.FirstOrDefault(p => p.Name == draft.Details.Item.Name);
                if (item != null && item != newValue)
                {
                    await Task.Yield();
                    if (revision == _detailsRevision)
                        SelectedProject = item;
                    return;
                }
                if (item != null)
                {
                    _details = new ProjectDetails(item, draft.Details.Author, draft.Details.Description);
                    Author = draft.Author;
                    Description = draft.Description;
                    CanEditMetadata = true;
                    return;
                }
            }
            if (newValue == null)
                return;
            var project = newValue.Project;
            string author = (await Projects.ReadTextAsync(project, ProjectService.AuthorFile)).Trim();
            string description = await Projects.ReadTextAsync(project, ProjectService.DescriptionFile);
            if (revision != _detailsRevision)
                return;

            Author = author;
            Description = description;
            _details = new ProjectDetails(newValue, author, description);
            CanEditMetadata = true;
            LoadingDetails = false;
            await LoadThumbnailAsync(newValue);
        }
        catch (Exception ex)
        {
            if (revision == _detailsRevision)
                await AppServices.Dialogs.ShowMessageAsync(Loc.T("Project"), ex.Message, MessageKind.Error);
        }
        finally
        {
            if (revision == _detailsRevision)
                LoadingDetails = false;
        }
    }

    private async Task LoadThumbnailAsync(ProjectItemViewModel item)
    {
        int revision = ++_thumbnailRevision;
        string? thumb = await Projects.FindThumbnailAsync(item.Project);
        var image = thumb == null ? null : await ImageLoader.LoadAsync(AppServices.FileSystem, thumb, 960);
        if (item == SelectedProject && revision == _thumbnailRevision)
            Thumbnail = image;
        else
            image?.Dispose();
    }

    partial void OnEditNameChanged(string value)
    {
        if (LoadingDetails || SelectedProject == null)
            return;
        NameError = value == SelectedProject.Name ? null : ProjectService.ValidateName(value);
    }

    // ================= METADATA ================= //

    /// <summary>Applies a changed project name (rename the folder). Called when the field loses focus or Enter is pressed.</summary>
    [RelayCommand]
    public async Task CommitNameAsync()
    {
        var item = SelectedProject;
        if (item == null || LoadingDetails)
            return;

        string newName = EditName.Trim();
        if (newName == item.Name)
        {
            EditName = item.Name;
            NameError = null;
            return;
        }

        string? error = ProjectService.ValidateName(newName);
        var existing = ProjectList.FirstOrDefault(p => !ReferenceEquals(p, item) && string.Equals(p.Name, newName, StringComparison.OrdinalIgnoreCase));
        if (error == null && existing != null)
            error = Loc.F("A project named '{0}' already exists.", newName);

        if (error != null)
        {
            await AppServices.Dialogs.ShowMessageAsync(Loc.T("Rename Project"), error, MessageKind.Warning);
            if (item != SelectedProject)
                return;
            EditName = item.Name;
            NameError = null;
            return;
        }

        try
        {
            await CommitMetadataAsync(item.Project);
            if (_unsaved != null)
                return;
            item.Project = await Projects.RenameAsync(item.Project, newName);
            if (item == SelectedProject)
            {
                EditName = item.Name;
                NameError = null;
            }
        }
        catch (Exception ex)
        {
            await AppServices.Dialogs.ShowMessageAsync(Loc.T("Rename Project"), Loc.T("The project could not be renamed:\n") + ex.Message, MessageKind.Error);
            if (item == SelectedProject)
                EditName = item.Name;
        }
    }

    [RelayCommand]
    public async Task CommitAuthorAsync()
    {
        if (SelectedProject != null && !LoadingDetails)
            await CommitMetadataAsync(SelectedProject.Project);
    }

    private Task CommitMetadataAsync(ProjectInfo project)
    {
        if (_details == null || _details.Item.Project != project)
            return _pendingSave;

        // Focus loss and switching projects can both save the same fields.
        return _pendingSave = SaveDetailsAsync(_pendingSave, _details, Author.Trim(), Description);
    }

    private async Task SaveDetailsAsync(Task previous, ProjectDetails details, string author, string description)
    {
        await previous;
        try
        {
            if (author != details.Author)
            {
                await Projects.WriteTextAsync(details.Item.Project, ProjectService.AuthorFile, author);
                details.Author = author;
            }
            if (description != details.Description)
            {
                await Projects.WriteTextAsync(details.Item.Project, ProjectService.DescriptionFile, description);
                details.Description = description;
            }
            _unsaved = null;
        }
        catch (Exception ex)
        {
            _unsaved = (details, author, description);
            await AppServices.Dialogs.ShowMessageAsync(Loc.T("Project"), Loc.T("The project details could not be saved:\n") + ex.Message, MessageKind.Error);
        }
    }

    private Task CommitAllAsync() => SelectedProject == null ? _pendingSave : CommitMetadataAsync(SelectedProject.Project);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task ChangeThumbnailAsync()
    {
        var item = SelectedProject;
        var topLevel = AppServices.Shell.CurrentTopLevel;
        if (item == null || topLevel == null)
            return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.T("Select Project Thumbnail (960 × 540 recommended)"),
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType(Loc.T("Images")) { Patterns = new[] { "*.png", "*.jpg", "*.jpeg" } } },
        });
        if (files.Count == 0)
            return;

        // The crop window always opens: the thumbnail is saved at exactly 960 × 540.
        byte[]? png = await ImageCrop.CropAsync(files[0], ImageTarget.ProjectThumbnail);
        if (png == null)
            return;

        try
        {
            await Projects.SetThumbnailAsync(item.Project, png);
            if (item == SelectedProject)
                await LoadThumbnailAsync(item);
        }
        catch (Exception ex)
        {
            await AppServices.Dialogs.ShowMessageAsync(Loc.T("Thumbnail"), Loc.T("The thumbnail could not be replaced:\n") + ex.Message, MessageKind.Error);
        }
    }

    // ================= PROJECT OPERATIONS ================= //

    [RelayCommand]
    private async Task AddProjectAsync()
    {
        if (!await Projects.TemplateExistsAsync())
        {
            await AppServices.Dialogs.ShowMessageAsync(Loc.T("Create Project"),
                Loc.F("The project template was not found in Projects/{0}.", ProjectService.TemplateName), MessageKind.Error);
            return;
        }

        string? name = await AppServices.Dialogs.PromptAsync(Loc.T("Create New Project"), Loc.T("Enter a name for the new project:"), "New Project",
            ProjectService.ValidateName, Loc.T("Create"));
        if (name == null)
            return;

        await RunBusyAsync(Loc.T("Creating project…"), async progress =>
        {
            var project = await Projects.CreateAsync(name, progress);
            await RefreshAsync();
            SelectedProject = ProjectList.FirstOrDefault(p => p.Name == project.Name);
        }, Loc.T("The project could not be created"));
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteProjectAsync()
    {
        var item = SelectedProject;
        if (item == null)
            return;

        if (!await AppServices.Dialogs.ConfirmAsync(Loc.T("Delete Project"),
                Loc.F("Are you sure you want to delete '{0}'?\nThis cannot be undone.", item.Name), Loc.T("Delete"), Loc.T("Cancel"), MessageKind.Warning))
            return;

        await RunBusyAsync(Loc.T("Deleting project…"), async _ =>
        {
            await _pendingSave;
            if (item == SelectedProject)
            {
                _details = null;
                SelectedProject = null;
            }
            await Projects.DeleteAsync(item.Project);
            if (_unsaved?.Details.Item == item)
                _unsaved = null;
            await RefreshAsync();
        }, Loc.T("The project could not be deleted"));
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DuplicateProjectAsync()
    {
        var item = SelectedProject;
        if (item == null)
            return;

        await RunBusyAsync(Loc.T("Duplicating project…"), async progress =>
        {
            await CommitMetadataAsync(item.Project);
            if (_unsaved != null)
                return;
            var copy = await Projects.DuplicateAsync(item.Project, progress);
            await RefreshAsync();
            SelectedProject = ProjectList.FirstOrDefault(p => p.Name == copy.Name);
        }, Loc.T("The project could not be duplicated"));
    }

    [RelayCommand]
    private async Task ImportProjectAsync()
    {
        var topLevel = AppServices.Shell.CurrentTopLevel;
        if (topLevel == null || !topLevel.StorageProvider.CanPickFolder)
            return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.T("Select a project folder to import"),
            AllowMultiple = false,
        });
        if (folders.Count == 0)
            return;

        await RunBusyAsync(Loc.T("Importing project…"), async progress =>
        {
            var project = await Projects.ImportAsync(folders[0], progress);
            await RefreshAsync();
            SelectedProject = ProjectList.FirstOrDefault(p => p.Name == project.Name);
        }, Loc.T("The project could not be imported"));
    }

    /// <summary>Copies the selected project into a picked folder, leaving out the editor's .vectorier cache.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task PublishProjectAsync()
    {
        var item = SelectedProject;
        var topLevel = AppServices.Shell.CurrentTopLevel;
        if (item == null || topLevel == null || !topLevel.StorageProvider.CanPickFolder)
            return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.F("Publish '{0}' to…", item.Name),
            AllowMultiple = false,
        });
        if (folders.Count == 0)
            return;
        var destination = folders[0];

        string? local = destination.TryGetLocalPath();
        if (local != null && System.IO.Directory.Exists(System.IO.Path.Combine(local, item.Name)) &&
            !await AppServices.Dialogs.ConfirmAsync(Loc.T("Publish Project"),
                Loc.F("'{0}' already exists in the selected folder.\nIts files will be overwritten.", item.Name), Loc.T("Publish"), Loc.T("Cancel"), MessageKind.Warning))
            return;

        await RunBusyAsync(Loc.T("Publishing project…"), async progress =>
        {
            await CommitMetadataAsync(item.Project);
            if (_unsaved != null)
                return;
            await Projects.PublishAsync(item.Project, destination, progress);
            BusyText = null;
            await AppServices.Dialogs.ShowMessageAsync(Loc.T("Publish Project"), Loc.F("'{0}' was published to:\n{1}", item.Name, local ?? destination.Name));
        }, Loc.T("The project could not be published"));
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ShowInExplorer()
    {
        if (SelectedProject != null)
            AppServices.Platform.ShowInExplorer(AppServices.FileSystem, SelectedProject.Project.Path);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    public async Task OpenProjectAsync()
    {
        var item = SelectedProject;
        if (item == null)
            return;
        await CommitMetadataAsync(item.Project);
        if (_unsaved == null && item == SelectedProject)
            AppServices.Shell.Show(new ProjectManagerViewModel(item.Project));
    }

    [RelayCommand]
    private void ClearSelection() => SelectedProject = null;

    private async Task RunBusyAsync(string text, Func<IProgress<string>, Task> action, string errorTitle)
    {
        BusyText = text;
        var progress = new ThrottledProgress<string>(new Progress<string>(file => BusyText = $"{text}  {file}"), TimeSpan.FromMilliseconds(100));
        try
        {
            await action(progress);
        }
        catch (Exception ex)
        {
            await AppServices.Dialogs.ShowMessageAsync(Loc.T("Vectorier"), Loc.F("{0}:\n{1}", errorTitle, ex.Message), MessageKind.Error);
        }
        finally
        {
            BusyText = null;
        }
    }
}
