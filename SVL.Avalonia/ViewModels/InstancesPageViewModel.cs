using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SVL.Avalonia.Models;
using SVL.Avalonia.Services;
using SVL.Core.Platform.Abstractions;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;

namespace SVL.Avalonia.ViewModels;

public sealed class PathEntryItem
{
    public string DisplayName { get; set; } = string.Empty;

    public string GamePath { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public bool IsAndroidGame { get; set; }

    public string DisplayLocation => IsAndroidGame ? "系统已安装：" + GamePath : GamePath;

    public bool ShowLocation => !IsAndroidGame;

    public ObservableCollection<InstanceItem> Instances { get; } = [];
}

public sealed partial class InstanceItem : ObservableObject
{
    public bool IsAndroidGame { get; set; }

    public string AndroidPackageName { get; set; } = string.Empty;

    public bool ShowPlatformBadge => PlatformInstalledGames.Current is not null;

    public string PlatformLabel => IsAndroidGame ? "安卓版" : "电脑版";

    public string DisplayLocation => IsAndroidGame ? "系统已安装：" + AndroidPackageName : Path;

    public bool CanConfigureInstance => true;

    public bool CanFavoriteInstance => true;
    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _path = string.Empty;

    [ObservableProperty]
    private string _source = string.Empty;

    [ObservableProperty]
    private string _iconSource = string.Empty;

    [ObservableProperty]
    private string _version = string.Empty;

    [ObservableProperty]
    private bool _isSmapiInstance;

    public bool IsVanillaInstance => !IsSmapiInstance;

    [ObservableProperty]
    private bool _hasSmapiInstalled;

    [ObservableProperty]
    private string _smapiVersion = string.Empty;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    private bool _isBaseInstance;

    public ObservableCollection<string> Tags { get; } = [];

    public string DisplayVersion => string.IsNullOrWhiteSpace(Version)
        ? "未知版本"
        : FormatVersion(Version);

    public double FavoriteIconOpacity => IsFavorite ? 1d : 0.42d;

    private static string FormatVersion(string version)
    {
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? string.Join('.', parts.Take(3)) : version;
    }

    partial void OnIsSmapiInstanceChanged(bool value)
    {
        OnPropertyChanged(nameof(IsVanillaInstance));
    }

    partial void OnIsFavoriteChanged(bool value)
    {
        OnPropertyChanged(nameof(FavoriteIconOpacity));
    }
}

public partial class InstancesPageViewModel : ObservableObject
{
    private readonly IGameInstallPathLocator _gameInstallPathLocator;
    private readonly DialogService _dialogService;
    private readonly InstanceRegistryStore _instanceRegistryStore;
    private readonly AppUserSettingsStore _settingsStore;
    private readonly ImageResourceService _imageResourceService;
    private readonly LocalizationService _localizationService;

    public event Action<InstanceItem>? InstanceActivated;

    public event Action<InstanceItem>? InstanceSettingsRequested;

    public event Action? ModpackImportRequested;

    public event Action? ImportPcGameRequested;

    public event Action? InstanceMetadataChanged;

    [ObservableProperty]
    private string _status = "就绪";

    [ObservableProperty]
    private PathEntryItem? _selectedPathEntry;

    [ObservableProperty]
    private InstanceItem? _selectedInstance;

    [ObservableProperty]
    private bool _hasPathEntries;

    [ObservableProperty]
    private string _pageTitle = "版本选择 / 实例管理";

    [ObservableProperty]
    private string _pathListTitle = "路径列表";

    [ObservableProperty]
    private string _pathActionsTitle = "路径操作";

    [ObservableProperty]
    private string _chooseVersionTitle = "选择启动版本";

    [ObservableProperty]
    private string _refreshButtonText = "刷新";

    [ObservableProperty]
    private string _addManualButtonText = "添加";

    [ObservableProperty]
    private string _importModpackButtonText = "导入整合包";

    [ObservableProperty]
    private string _openFolderButtonText = "打开文件夹";

    [ObservableProperty]
    private string _emptyHintPrimaryText = "请从左侧选择一个游戏路径";

    [ObservableProperty]
    private string _emptyHintSecondaryText = "点击路径后，右侧将显示该路径下的所有可用版本";

    public bool HasSelectedPath => SelectedPathEntry != null;

    public bool HasNoSelectedPath => !HasSelectedPath;

    public bool HasSelectedInstance => SelectedInstance != null;

    public bool HasNoPathEntries => !HasPathEntries;

    public bool IsAndroidPlatform => OperatingSystem.IsAndroid();

    public bool CanRenameSelectedPath => SelectedPathEntry is { IsAndroidGame: false };

    public bool CanOpenSelectedPathFolder =>
        SelectedPathEntry is { IsAndroidGame: false } &&
        !string.IsNullOrWhiteSpace(SelectedPathEntry.GamePath) &&
        Directory.Exists(SelectedPathEntry.GamePath);

    public ObservableCollection<PathEntryItem> PathEntries { get; } = [];

    public ObservableCollection<InstanceItem> SelectedPathInstances { get; } = [];

    public ObservableCollection<InstanceItem> BaseInstances { get; } = [];

    public ObservableCollection<InstanceItem> VersionInstances { get; } = [];

    public bool HasBaseInstances => BaseInstances.Count > 0;

    public bool HasVersionInstances => VersionInstances.Count > 0;

    public InstancesPageViewModel(
        IGameInstallPathLocator gameInstallPathLocator,
        DialogService dialogService,
        InstanceRegistryStore instanceRegistryStore,
        AppUserSettingsStore settingsStore,
        ImageResourceService imageResourceService,
        LocalizationService localizationService)
    {
        _gameInstallPathLocator = gameInstallPathLocator;
        _dialogService = dialogService;
        _instanceRegistryStore = instanceRegistryStore;
        _settingsStore = settingsStore;
        _imageResourceService = imageResourceService;
        _localizationService = localizationService;

        _imageResourceService.ResourcesChanged += Reload;
        _localizationService.LanguageChanged += HandleLanguageChanged;

        ApplyLocalizedTexts();
        Reload();
    }

    partial void OnSelectedPathEntryChanged(PathEntryItem? value)
    {
        SelectedPathInstances.Clear();
        BaseInstances.Clear();
        VersionInstances.Clear();
        SelectedInstance = null;

        if (value != null)
        {
            foreach (var instance in value.Instances)
            {
                instance.IsSelected = false;
                SelectedPathInstances.Add(instance);
            }

            RebuildInstanceGroups();
            if (PlatformInstalledGames.Current is not null)
                SelectedInstance = SelectedPathInstances.FirstOrDefault();

            Status = string.Format(
                L("Instances.Status.PathSelected", "已选择路径：{0}，共 {1} 个版本实例"),
                value.DisplayName,
                value.Instances.Count);
        }

        OnPropertyChanged(nameof(HasSelectedPath));
        OnPropertyChanged(nameof(HasNoSelectedPath));
        OnPropertyChanged(nameof(CanOpenSelectedPathFolder));
        OnPropertyChanged(nameof(CanRenameSelectedPath));
        OnPropertyChanged(nameof(HasSelectedInstance));
        OnPropertyChanged(nameof(HasBaseInstances));
        OnPropertyChanged(nameof(HasVersionInstances));
    }

    partial void OnSelectedInstanceChanged(InstanceItem? value)
    {
        foreach (var item in SelectedPathInstances)
        {
            item.IsSelected = ReferenceEquals(item, value);
        }

        OnPropertyChanged(nameof(HasSelectedInstance));
    }

    [RelayCommand]
    private void SelectPathEntry(PathEntryItem? entry)
    {
        if (entry == null)
        {
            return;
        }

        SelectedPathEntry = entry;
    }

    [RelayCommand]
    private void Reload()
    {
        var previousPath = SelectedPathEntry?.GamePath;
        var previousInstanceName = SelectedInstance?.Name;
        var previousIsSmapi = SelectedInstance?.IsSmapiInstance ?? false;
        var settings = _settingsStore.Load();
        var favoriteKeys = BuildFavoriteKeySet(settings);

        PathEntries.Clear();
        SelectedPathInstances.Clear();
        SelectedPathEntry = null;
        SelectedInstance = null;

        var addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var manualInstances = _instanceRegistryStore.LoadManualInstances();
        foreach (var manual in manualInstances)
        {
            if (string.IsNullOrWhiteSpace(manual.Path))
            {
                continue;
            }

            AddPathEntryIfValid(
                manual.Path,
                L("Instances.Source.Local", "本地路径"),
                manual.Name,
                addedPaths,
                favoriteKeys);
        }

        // 已保存的本地路径优先于自动探测路径：这样旧 WPF 实例迁移后的自定义名称
        // 不会被 Steam/GOG 自动探测结果先占位，随后因去重而丢失。
        foreach (var candidate in DiscoverAutoPathCandidates())
        {
            AddPathEntryIfValid(candidate.Path, candidate.Source, null, addedPaths, favoriteKeys);
        }

        if (PlatformInstalledGames.Current is { } platform)
        {
            foreach (var game in platform.GetInstalledGames().Reverse())
            {
                AndroidInstancePreferences? preferences = null;
                settings.AndroidInstancePreferences?.TryGetValue(game.PackageName, out preferences);
                var displayName = string.IsNullOrWhiteSpace(preferences?.Name) ? game.DisplayName : preferences.Name;
                var iconSource = preferences?.IconSource;
                if (string.IsNullOrWhiteSpace(iconSource) ||
                    (!iconSource.StartsWith("avares://", StringComparison.OrdinalIgnoreCase) && !File.Exists(iconSource)))
                    iconSource = ResolveInstanceIcon(string.Empty, false);
                var item = new InstanceItem
                {
                    Name = displayName,
                    Path = "android-app://" + game.PackageName,
                    AndroidPackageName = game.PackageName,
                    IsAndroidGame = true,
                    Source = "Android 已安装应用",
                    Version = game.Version,
                    IconSource = iconSource,
                    IsBaseInstance = true,
                    IsFavorite = preferences?.IsFavorite ?? false
                };
                var entry = new PathEntryItem
                {
                    DisplayName = displayName,
                    GamePath = game.PackageName,
                    Source = item.Source,
                    Version = game.Version,
                    IsAndroidGame = true
                };
                entry.Instances.Add(item);
                PathEntries.Insert(0, entry);
            }
        }

        HasPathEntries = PathEntries.Count > 0;

        var preferredPath = settings.PreferredInstancePath;

        var restorePath = PathEntries.FirstOrDefault(item =>
            !string.IsNullOrWhiteSpace(previousPath) &&
            string.Equals(item.GamePath, previousPath, StringComparison.OrdinalIgnoreCase))
            ?? PathEntries.FirstOrDefault(item => item.IsAndroidGame &&
                !string.IsNullOrWhiteSpace(settings.AndroidSelectedPackageName) &&
                string.Equals(item.GamePath, settings.AndroidSelectedPackageName, StringComparison.Ordinal))
            ?? PathEntries.FirstOrDefault(item =>
                !string.IsNullOrWhiteSpace(preferredPath) &&
                (string.Equals(item.GamePath, preferredPath, StringComparison.OrdinalIgnoreCase) ||
                 item.Instances.Any(instance => string.Equals(instance.Path, preferredPath, StringComparison.OrdinalIgnoreCase))))
            ?? PathEntries.FirstOrDefault();

        if (restorePath != null)
        {
            SelectedPathEntry = restorePath;

            var restoreInstance = SelectedPathInstances.FirstOrDefault(item =>
                !string.IsNullOrWhiteSpace(previousInstanceName) &&
                string.Equals(item.Name, previousInstanceName, StringComparison.OrdinalIgnoreCase) &&
                item.IsSmapiInstance == previousIsSmapi)
                ?? SelectedPathInstances.FirstOrDefault(item => !item.IsAndroidGame &&
                    !string.IsNullOrWhiteSpace(preferredPath) &&
                    string.Equals(item.Path, preferredPath, StringComparison.OrdinalIgnoreCase) &&
                    item.IsSmapiInstance == string.Equals(settings.PreferredLaunchMode, "SMAPI", StringComparison.OrdinalIgnoreCase))
                ?? SelectedPathInstances.FirstOrDefault(item =>
                    !string.IsNullOrWhiteSpace(settings.InstanceName) &&
                    string.Equals(item.Name, settings.InstanceName, StringComparison.OrdinalIgnoreCase))
                ?? SelectedPathInstances.FirstOrDefault();

            if (restoreInstance != null)
            {
                SelectedInstance = restoreInstance;
            }
        }

        Status = PathEntries.Count == 0
            ? L("Instances.Status.Empty", "未发现本机实例，可手动添加")
            : string.Format(L("Instances.Status.Detected", "已发现 {0} 个路径，{1} 个版本实例"),
                PathEntries.Count,
                PathEntries.Sum(path => path.Instances.Count));

        OnPropertyChanged(nameof(HasPathEntries));
        OnPropertyChanged(nameof(HasNoPathEntries));
        if (PlatformInstalledGames.Current is not null) InstanceMetadataChanged?.Invoke();
    }

    public void RefreshFromSettingsChange()
    {
        Reload();
    }

    [RelayCommand]
    private void SelectInstance(InstanceItem? item)
    {
        if (item == null)
        {
            return;
        }

        SelectedInstance = item;
        PersistPreferredInstance(item);
        Status = string.Format(
            L("Instances.Status.Selected", "已选择实例: {0} ({1})"),
            item.Name,
            item.Source);

        InstanceActivated?.Invoke(item);
    }

    [RelayCommand]
    private void OpenVersionSettings(InstanceItem? item)
    {
        if (item == null)
        {
            return;
        }

        SelectedInstance = item;
        PersistPreferredInstance(item);
        Status = string.Format(L("Instances.Status.OpenVersionSettings", "正在打开版本设置: {0}"), item.Name);
        InstanceSettingsRequested?.Invoke(item);
    }

    [RelayCommand]
    private void ToggleFavorite(InstanceItem? item)
    {
        if (item == null)
        {
            return;
        }

        item.IsFavorite = !item.IsFavorite;
        if (item.IsAndroidGame)
        {
            var settings = _settingsStore.Load();
            settings.AndroidInstancePreferences ??= new(StringComparer.Ordinal);
            if (!settings.AndroidInstancePreferences.TryGetValue(item.AndroidPackageName, out var preferences))
                settings.AndroidInstancePreferences[item.AndroidPackageName] = preferences = new AndroidInstancePreferences();
            preferences.IsFavorite = item.IsFavorite;
            _settingsStore.Save(settings);
            InstanceMetadataChanged?.Invoke();
        }
        else SaveFavoriteState(item, item.IsFavorite);
        Status = item.IsFavorite
            ? string.Format(L("Instances.Status.Favorited", "已收藏实例: {0}"), item.Name)
            : string.Format(L("Instances.Status.Unfavorited", "已取消收藏: {0}"), item.Name);
    }

    [RelayCommand]
    private void OpenSelectedPathFolder()
    {
        if (!CanOpenSelectedPathFolder)
        {
            Status = L("Instances.Status.PathUnavailable", "当前路径不可用，无法打开文件夹");
            return;
        }

        OpenPathFolder(SelectedPathEntry);
    }

    [RelayCommand]
    private async Task AddInstanceAsync()
    {
        if (PlatformInstalledGames.Current is not null)
        {
            ImportPcGameRequested?.Invoke();
            return;
        }
        await AddManualInstanceAsync();
    }

    [RelayCommand]
    private async Task AddManualInstanceAsync()
    {
        var inputPath = await _dialogService.ShowGamePathSelectionDialogAsync(
            string.Empty,
            L("Instances.Dialog.Add.Title", "添加实例"),
            L("Instances.Dialog.Add.PathPrompt", "请输入实例目录路径"));

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            return;
        }

        var resolvedPath = ResolveGameRootPath(inputPath.Trim());
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            Status = L("Instances.Status.InvalidPath", "目录无效：未检测到游戏核心文件");
            return;
        }

        var baseName = ResolveBaseInstanceName();

        if (!_instanceRegistryStore.TryAddManualInstance(baseName, resolvedPath))
        {
            Status = L("Instances.Status.ManualDuplicate", "该目录已存在于实例列表");
            return;
        }
        Reload();

        var targetPath = PathEntries.FirstOrDefault(path =>
            string.Equals(path.GamePath, resolvedPath, StringComparison.OrdinalIgnoreCase));
        if (targetPath != null)
        {
            SelectedPathEntry = targetPath;
            SelectedInstance = targetPath.Instances.FirstOrDefault(item =>
                string.Equals(item.Name, baseName, StringComparison.OrdinalIgnoreCase) &&
                !item.IsSmapiInstance)
                ?? targetPath.Instances.FirstOrDefault();
        }

        Status = string.Format(L("Instances.Status.ManualAdded", "已添加实例: {0}"), baseName);
    }

    [RelayCommand]
    private void ImportModpack()
    {
        ModpackImportRequested?.Invoke();
        Status = L("Instances.Status.ImportModpack", "正在进入整合包导入流程");
    }

    [RelayCommand]
    private async Task RenamePathAsync(PathEntryItem? entry)
    {
        if (entry == null || entry.IsAndroidGame)
        {
            return;
        }

        var newName = await _dialogService.ShowInstanceNameDialogAsync(
            L("Instances.Dialog.RenamePath.Title", "重命名路径"),
            entry.DisplayName);

        if (string.IsNullOrWhiteSpace(newName))
        {
            return;
        }

        var normalized = newName.Trim();
        if (string.Equals(entry.DisplayName, normalized, StringComparison.Ordinal))
        {
            return;
        }

        entry.DisplayName = normalized;

        _instanceRegistryStore.RenameManualInstancesByPath(entry.GamePath, normalized);

        foreach (var instance in entry.Instances)
        {
            if (!instance.IsBaseInstance)
            {
                continue;
            }

            var suffix = instance.IsSmapiInstance ? " (SMAPI)" : string.Empty;
            instance.Name = $"{normalized}{suffix}";
        }

        var settings = _settingsStore.Load();
        if (string.Equals(NormalizePathKey(settings.PreferredInstancePath), NormalizePathKey(entry.GamePath), StringComparison.Ordinal))
        {
            var selected = entry.Instances.FirstOrDefault(instance =>
                instance.IsBaseInstance && instance.IsSmapiInstance == (SelectedInstance?.IsSmapiInstance ?? false));
            settings.InstanceName = selected?.Name ?? normalized;
            _settingsStore.Save(settings);
        }

        Reload();
        InstanceMetadataChanged?.Invoke();

        Status = string.Format(L("Instances.Status.PathRenamed", "路径已重命名为: {0}"), normalized);
    }

    [RelayCommand]
    private void OpenFolder(PathEntryItem? entry)
    {
        OpenPathFolder(entry);
    }

    [RelayCommand]
    private void RefreshPath(PathEntryItem? entry)
    {
        if (entry == null)
        {
            return;
        }

        if (entry.IsAndroidGame)
        {
            Reload();
            return;
        }

        var previousName = SelectedInstance?.Name;
        var previousIsSmapi = SelectedInstance?.IsSmapiInstance ?? false;

        if (!RefreshSinglePathEntry(entry))
        {
            Status = string.Format(L("Instances.Status.RefreshPathFailed", "刷新失败，路径不可用: {0}"), entry.DisplayName);
            return;
        }

        if (ReferenceEquals(SelectedPathEntry, entry))
        {
            OnSelectedPathEntryChanged(entry);
            SelectedInstance = SelectedPathInstances.FirstOrDefault(item =>
                !string.IsNullOrWhiteSpace(previousName) &&
                string.Equals(item.Name, previousName, StringComparison.OrdinalIgnoreCase) &&
                item.IsSmapiInstance == previousIsSmapi)
                ?? SelectedPathInstances.FirstOrDefault();
        }

        Status = string.Format(L("Instances.Status.PathRefreshed", "已刷新路径信息: {0}"), entry.DisplayName);
    }

    [RelayCommand]
    private async Task DeletePathAsync(PathEntryItem? entry)
    {
        if (entry == null || entry.IsAndroidGame)
        {
            return;
        }

        var confirm = await _dialogService.ShowConfirmAsync(
            L("Instances.Dialog.DeletePath.Title", "删除路径"),
            string.Format(L("Instances.Dialog.DeletePath.Message", "确认从列表中移除路径 {0} 吗？该操作不会删除游戏文件。"), entry.DisplayName));

        if (!confirm)
        {
            return;
        }

        _instanceRegistryStore.RemoveManualInstancesByPath(entry.GamePath);

        var settings = _settingsStore.Load();
        if (string.Equals(NormalizePathKey(settings.PreferredInstancePath), NormalizePathKey(entry.GamePath), StringComparison.Ordinal))
        {
            settings.PreferredInstancePath = string.Empty;
            settings.InstanceName = "Default Instance";
            _settingsStore.Save(settings);
        }

        PathEntries.Remove(entry);
        HasPathEntries = PathEntries.Count > 0;
        OnPropertyChanged(nameof(HasPathEntries));
        OnPropertyChanged(nameof(HasNoPathEntries));

        if (ReferenceEquals(SelectedPathEntry, entry))
        {
            SelectedPathEntry = PathEntries.FirstOrDefault();
        }

        Status = string.Format(L("Instances.Status.PathDeleted", "已移除路径: {0}"), entry.DisplayName);
    }

    private void OpenPathFolder(PathEntryItem? entry)
    {
        if (entry == null || string.IsNullOrWhiteSpace(entry.GamePath) || !Directory.Exists(entry.GamePath))
        {
            Status = L("Instances.Status.PathUnavailable", "当前路径不可用，无法打开文件夹");
            return;
        }

        if (OperatingSystem.IsAndroid())
        {
            _ = OpenPathFolderAndroidAsync(entry.GamePath);
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = entry.GamePath,
                UseShellExecute = true
            };

            Process.Start(psi);
            Status = string.Format(
                L("Instances.Status.PathOpened", "已打开路径: {0}"),
                entry.GamePath);
        }
        catch
        {
            Status = L("Instances.Status.OpenPathFailed", "打开路径失败，请检查系统权限");
        }
    }

    private async Task OpenPathFolderAndroidAsync(string path)
    {
        var opened = await DialogService.OpenFolderAsync(path);
        Status = opened
            ? string.Format(L("Instances.Status.PathOpened", "已打开路径: {0}"), path)
            : L("Instances.Status.OpenPathFailed", "打开路径失败，请检查系统权限");
    }

    private void HandleLanguageChanged()
    {
        ApplyLocalizedTexts();
        Reload();
    }

    private void ApplyLocalizedTexts()
    {
        PageTitle = L("Instances.Page.Title", "版本选择 / 实例管理");
        PathListTitle = L("Instances.PathList.Title", "路径列表");
        PathActionsTitle = L("Instances.PathActions.Title", "路径操作");
        ChooseVersionTitle = L("Instances.ChooseVersion.Title", "选择启动版本");
        RefreshButtonText = L("Instances.Button.Refresh", "刷新");
        AddManualButtonText = PlatformInstalledGames.Current is not null ? "导入电脑" : L("Instances.Button.Add", "添加");
        ImportModpackButtonText = L("Instances.Button.ImportModpack", "导入整合包");
        OpenFolderButtonText = L("Instances.Button.OpenFolder", "打开文件夹");
        EmptyHintPrimaryText = L("Instances.EmptyHint.Primary", "请从左侧选择一个游戏路径");
        EmptyHintSecondaryText = L("Instances.EmptyHint.Secondary", "点击路径后，右侧将显示该路径下的所有可用版本");
    }

    private string L(string key, string fallback)
    {
        var value = _localizationService.Get(key);
        return string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    private void AddPathEntryIfValid(
        string candidatePath,
        string source,
        string? manualName,
        ISet<string> addedPaths,
        ISet<string> favoriteKeys)
    {
        var resolvedPath = ResolveGameRootPath(candidatePath);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return;
        }

        // 删除版本遇到进程锁时会先移入 .svl-delete-* 临时目录；刷新/启动时
        // 再尝试清理，避免应用退出后临时目录永久残留。
        DeferredVersionDirectoryCleanup.TryCleanup(resolvedPath);

        if (!addedPaths.Add(resolvedPath))
        {
            return;
        }

        // 整合包/Collection 注册的是 versions 下的运行目录，manualName 是实例名，
        // 不能把它误用为 Base 路径名称；Base 名称应继续从实际游戏目录推导。
        var baseCustomName = IsVersionScopedPath(candidatePath) ? null : manualName;
        var instances = CreateInstancesForPath(resolvedPath, source, baseCustomName, favoriteKeys);
        if (instances.Count == 0)
        {
            return;
        }

        var version = instances.Select(item => item.Version).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

        var entry = new PathEntryItem
        {
            DisplayName = ResolveDisplayName(resolvedPath, manualName),
            GamePath = resolvedPath,
            Source = source,
            Version = version
        };

        foreach (var instance in instances)
        {
            entry.Instances.Add(instance);
        }

        PathEntries.Add(entry);
    }

    private List<InstanceItem> CreateInstancesForPath(
        string gamePath,
        string source,
        string? manualName,
        ISet<string> favoriteKeys)
    {
        var results = new List<InstanceItem>();

        var version = DetectGameVersion(gamePath);
        var hasSmapi = DetectSmapi(gamePath, out var smapiVersion);
        var baseName = ResolveDisplayName(gamePath, manualName);
        var vanillaFavorite = favoriteKeys.Contains(BuildFavoriteKey(gamePath, false));
        var smapiFavorite = favoriteKeys.Contains(BuildFavoriteKey(gamePath, true));

        var vanilla = new InstanceItem
        {
            Name = baseName,
            Path = gamePath,
            Source = source,
            IconSource = ResolveInstanceIcon(gamePath, false),
            Version = version,
            IsSmapiInstance = false,
            HasSmapiInstalled = hasSmapi,
            SmapiVersion = string.Empty,
            IsFavorite = vanillaFavorite,
            IsBaseInstance = true
        };

        vanilla.Tags.Add(L("Instances.Tag.Base", "Base"));
        results.Add(vanilla);

        if (hasSmapi)
        {
            var smapi = new InstanceItem
            {
                Name = string.Format(L("Instances.Name.SmapiPattern", "{0} (SMAPI)"), baseName),
                Path = gamePath,
                Source = source,
                IconSource = ResolveInstanceIcon(gamePath, true),
                Version = version,
                IsSmapiInstance = true,
                HasSmapiInstalled = true,
                SmapiVersion = smapiVersion,
                IsFavorite = smapiFavorite,
                IsBaseInstance = true
            };

            smapi.Tags.Add(L("Instances.Tag.Base", "Base"));
            results.Add(smapi);
        }

        var isolatedInstances = CreateVersionIsolatedInstances(gamePath, source, favoriteKeys);
        foreach (var isolated in isolatedInstances)
        {
            results.Add(isolated);
        }

        return results;
    }

    private List<InstanceItem> CreateVersionIsolatedInstances(
        string gamePath,
        string source,
        ISet<string> favoriteKeys)
    {
        var results = new List<InstanceItem>();
        var versionsPath = Path.Combine(gamePath, "versions");
        if (!Directory.Exists(versionsPath))
        {
            return results;
        }

        foreach (var versionDir in Directory.GetDirectories(versionsPath)
                     .OrderBy(static path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
        {
            var versionName = Path.GetFileName(versionDir);
            if (string.IsNullOrWhiteSpace(versionName))
            {
                continue;
            }

            // 删除遇到短暂文件锁时，版本目录会先移入后台清理队列；它不是用户实例。
            if (versionName.StartsWith(".svl-delete-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var runtimePath = ResolveVersionRuntimePath(versionDir);
            if (string.IsNullOrWhiteSpace(runtimePath))
            {
                continue;
            }

            var hasSmapi = DetectSmapi(runtimePath, out var smapiVersion);
            var version = DetectGameVersion(runtimePath);
            var favorite = favoriteKeys.Contains(BuildFavoriteKey(runtimePath, hasSmapi));

            if (results.Any(existing =>
                    string.Equals(existing.Path, runtimePath, StringComparison.OrdinalIgnoreCase) &&
                    existing.IsSmapiInstance == hasSmapi))
            {
                continue;
            }

            var item = new InstanceItem
            {
                Name = versionName,
                Path = runtimePath,
                Source = source,
                IconSource = ResolveInstanceIcon(runtimePath, hasSmapi),
                Version = version,
                IsSmapiInstance = hasSmapi,
                HasSmapiInstalled = hasSmapi,
                SmapiVersion = hasSmapi ? smapiVersion : string.Empty,
                IsFavorite = favorite,
                IsBaseInstance = false
            };

            results.Add(item);
        }

        return results;
    }

    private IEnumerable<(string Path, string Source)> DiscoverAutoPathCandidates()
    {
        var steamSource = L("Instances.Source.Steam", "Steam");
        var gogSource = L("Instances.Source.Gog", "GOG");
        var xboxSource = L("Instances.Source.Xbox", "Xbox / Microsoft Store");

        var steam = _gameInstallPathLocator.TryLocateSteamStardewPath();
        if (!string.IsNullOrWhiteSpace(steam))
        {
            yield return (steam, steamSource);
        }

        var gog = _gameInstallPathLocator.TryLocateGogStardewPath();
        if (!string.IsNullOrWhiteSpace(gog))
        {
            yield return (gog, gogSource);
        }

        var xbox = _gameInstallPathLocator.TryLocateXboxStardewPath();
        if (!string.IsNullOrWhiteSpace(xbox))
        {
            yield return (xbox, xboxSource);
        }

        foreach (var path in GetSteamFallbackCandidates())
        {
            yield return (path, steamSource);
        }

        foreach (var path in GetGogFallbackCandidates())
        {
            yield return (path, gogSource);
        }

        foreach (var path in GetXboxFallbackCandidates())
        {
            yield return (path, xboxSource);
        }
    }

    private static IEnumerable<string> GetXboxFallbackCandidates()
    {
        if (!OperatingSystem.IsWindows())
        {
            yield break;
        }

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new[]
        {
            Path.Combine(programFilesX86, "ModifiableWindowsApps", "StardewValley"),
            Path.Combine(programFiles, "ModifiableWindowsApps", "StardewValley"),
            Path.Combine(localAppData, "Microsoft", "WindowsApps", "StardewValley"),
            Path.Combine(programFilesX86, "XboxGames", "Stardew Valley"),
            Path.Combine(programFiles, "XboxGames", "Stardew Valley")
        };

        foreach (var root in roots)
        {
            yield return Path.Combine(root, "Content");
            yield return root;
        }
    }

    private static IEnumerable<string> GetSteamFallbackCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(home, "Library", "Application Support", "Steam", "steamapps", "common", "Stardew Valley");
            yield return Path.Combine(home, ".steam", "steam", "steamapps", "common", "Stardew Valley");
            yield return Path.Combine(home, "Library", "Application Support", "Steam", "steamapps", "common", "Stardew Valley", "Stardew Valley.app", "Contents", "MacOS");
            yield break;
        }

        if (OperatingSystem.IsLinux())
        {
            yield return Path.Combine(home, ".steam", "steam", "steamapps", "common", "Stardew Valley");
            yield return Path.Combine(home, ".local", "share", "Steam", "steamapps", "common", "Stardew Valley");
            yield return Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam", "steamapps", "common", "Stardew Valley");
            yield break;
        }

        if (OperatingSystem.IsWindows())
        {
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            yield return Path.Combine(programFilesX86, "Steam", "steamapps", "common", "Stardew Valley");
            yield return Path.Combine(programFiles, "Steam", "steamapps", "common", "Stardew Valley");

            foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.IsReady))
            {
                yield return Path.Combine(drive.RootDirectory.FullName, "SteamLibrary", "steamapps", "common", "Stardew Valley");
                yield return Path.Combine(drive.RootDirectory.FullName, "Steam", "steamapps", "common", "Stardew Valley");
            }
        }
    }

    private static IEnumerable<string> GetGogFallbackCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsWindows())
        {
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            yield return Path.Combine(programFilesX86, "GOG Galaxy", "Games", "Stardew Valley");
            yield return Path.Combine(programFiles, "GOG Galaxy", "Games", "Stardew Valley");
            yield return Path.Combine(home, "GOG Games", "Stardew Valley");
            yield break;
        }

        if (OperatingSystem.IsMacOS())
        {
            yield return "/Applications/Stardew Valley.app/Contents/MacOS";
            yield return Path.Combine(home, "Applications", "Stardew Valley.app", "Contents", "MacOS");
            yield return Path.Combine(home, "GOG Games", "Stardew Valley");
            yield break;
        }

        yield return Path.Combine(home, "GOG Games", "Stardew Valley");
        yield return Path.Combine(home, "Games", "Stardew Valley");
    }

    internal static string? ResolveGameRootPath(string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return null;
        }

        var normalized = candidatePath.Trim().Trim('"');
        try
        {
            normalized = Path.GetFullPath(normalized)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            normalized = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        var possiblePaths = new List<string>
        {
            normalized,
            Path.Combine(normalized, "Content"),
            // SteamCMD 的 macOS depot 可以直接包含 Contents，而不是 .app 目录。
            Path.Combine(normalized, "Contents", "MacOS"),
            Path.Combine(normalized, "Stardew Valley.app", "Contents", "MacOS")
        };

        if (normalized.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            possiblePaths.Add(Path.Combine(normalized, "Contents", "MacOS"));
        }

        foreach (var path in possiblePaths)
        {
            if (Directory.Exists(path) && IsValidGamePath(path))
            {
                // Modpack/Collection 安装完成后，注册表保存的是
                // versions/<instance>（或 versions/<instance>/game）运行目录。
                // 这里必须把它归并回所属 Base，否则刷新时会把运行目录再次
                // 当成一个新的游戏 Base 路径显示出来。
                return ResolveOwningBasePath(path);
            }
        }

        return null;
    }

    internal static (bool Success, bool AlreadyRegistered, string Path, string Message) RegisterDownloadedBase(
        InstanceRegistryStore registry, string downloadedPath)
    {
        var resolved = ResolveGameRootPath(downloadedPath);
        if (string.IsNullOrWhiteSpace(resolved))
            return (false, false, string.Empty, $"未在下载目录中找到游戏核心文件：{downloadedPath}");

        // 旧版本可能已保存下载目录本身；如果它与实际运行目录指向同一游戏，
        // 不再重复登记，但仍通知调用方刷新，修复之前的无效显示。
        var alreadyRegistered = registry.LoadManualInstances().Any(record =>
            !string.IsNullOrWhiteSpace(record.Path) &&
            string.Equals(ResolveGameRootPath(record.Path), resolved, StringComparison.OrdinalIgnoreCase));
        if (!alreadyRegistered)
        {
            var trimmed = downloadedPath.Trim().Trim('"')
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(trimmed);
            if (string.IsNullOrWhiteSpace(name)) name = "Stardew Valley";
            alreadyRegistered = !registry.TryAddManualInstance(name, resolved);
        }

        var message = alreadyRegistered
            ? $"该游戏路径已在列表中：{resolved}"
            : $"已添加游戏 Base 路径：{resolved}";
        return (true, alreadyRegistered, resolved, message);
    }

    private static bool IsVersionScopedPath(string candidatePath)
    {
        try
        {
            var current = new DirectoryInfo(candidatePath.Trim().Trim('"'));
            while (current.Parent != null)
            {
                if (string.Equals(current.Parent.Name, "versions", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                current = current.Parent;
            }
        }
        catch
        {
            // 非标准路径交给常规解析流程处理。
        }

        return false;
    }

    private static string ResolveOwningBasePath(string validGamePath)
    {
        try
        {
            var current = new DirectoryInfo(validGamePath);
            while (current.Parent != null)
            {
                if (string.Equals(current.Parent.Name, "versions", StringComparison.OrdinalIgnoreCase) &&
                    current.Parent.Parent != null)
                {
                    var basePath = current.Parent.Parent.FullName
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                    // 仅在父目录确实是一个可识别的游戏 Base 时归并，避免把
                    // 普通目录中恰好名为 versions 的内容误判为游戏路径。
                    if (IsValidGamePath(basePath) ||
                        IsValidGamePath(Path.Combine(basePath, "Content")) ||
                        Directory.Exists(Path.Combine(basePath, "versions")))
                    {
                        return basePath;
                    }
                }

                current = current.Parent;
            }
        }
        catch
        {
            // 路径格式异常时保留已验证的运行目录，避免刷新流程整体失败。
        }

        return validGamePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsValidGamePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        var markers = new[]
        {
            "Stardew Valley.dll",
            "Stardew Valley.deps.json",
            "Stardew Valley.exe",
            "StardewValley.exe",
            "StardewValley",
            "Stardew Valley",
            "Stardew Valley.app"
        };

        return markers.Any(marker =>
            File.Exists(Path.Combine(path, marker)) ||
            Directory.Exists(Path.Combine(path, marker)));
    }

    private static string ResolveVersionRuntimePath(string versionDir)
    {
        if (PlatformInstalledGames.Current != null && SVL.Core.Platform.Services.PcSmapiInstance.IsInstance(versionDir))
            return versionDir;
        var linkedGamePath = Path.Combine(versionDir, "game");
        if (Directory.Exists(linkedGamePath) && IsValidGamePath(linkedGamePath))
        {
            return linkedGamePath;
        }

        return IsValidGamePath(versionDir) ? versionDir : string.Empty;
    }

    private static string DetectGameVersion(string gamePath)
    {
        if (PlatformInstalledGames.Current != null) gamePath = SVL.Core.Platform.Services.PcSmapiInstance.BaseOf(gamePath);
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            return string.Empty;
        }

        var depsPath = Path.Combine(gamePath, "Stardew Valley.deps.json");
        if (File.Exists(depsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(depsPath));
                if (doc.RootElement.TryGetProperty("targets", out var targetsElement))
                {
                    foreach (var target in targetsElement.EnumerateObject())
                    {
                        foreach (var package in target.Value.EnumerateObject())
                        {
                            if (package.Name.StartsWith("Stardew Valley/", StringComparison.OrdinalIgnoreCase))
                            {
                                var parts = package.Name.Split('/');
                                if (parts.Length == 2)
                                {
                                    return parts[1];
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Keep fallback path when deps parsing fails.
            }
        }

        var dllPath = Path.Combine(gamePath, "Stardew Valley.dll");
        if (File.Exists(dllPath))
        {
            try
            {
                var fileVersion = FileVersionInfo.GetVersionInfo(dllPath).FileVersion;
                return fileVersion ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        return string.Empty;
    }

    private static bool DetectSmapi(string gamePath, out string smapiVersion)
    {
        smapiVersion = string.Empty;

        var markers = new[]
        {
            Path.Combine(gamePath, "StardewModdingAPI.exe"),
            Path.Combine(gamePath, "StardewModdingAPI"),
            Path.Combine(gamePath, "StardewModdingAPI.dll")
        };

        var markerPath = markers.FirstOrDefault(path => File.Exists(path));
        if (string.IsNullOrWhiteSpace(markerPath))
        {
            return false;
        }

        try
        {
            smapiVersion = FileVersionInfo.GetVersionInfo(markerPath).FileVersion ?? string.Empty;
        }
        catch
        {
            smapiVersion = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(smapiVersion))
        {
            smapiVersion = "Unknown";
        }

        return true;
    }

    private void PersistPreferredInstance(InstanceItem? item)
    {
        if (item == null)
        {
            return;
        }

        var settings = _settingsStore.Load();
        if (item.IsAndroidGame)
        {
            settings.AndroidSelectedPackageName = item.AndroidPackageName;
            settings.AndroidRuntimeMode = "OfficialVanilla";
            _settingsStore.Save(settings);
            return;
        }

        if (PlatformInstalledGames.Current is not null)
        {
            settings.AndroidSelectedPackageName = string.Empty;
            settings.AndroidRuntimeMode = item.IsSmapiInstance ? "PcSmapi" : "PcVanilla";
        }
        settings.InstanceName = item.Name;
        settings.PreferredInstancePath = item.Path;
        settings.PreferredLaunchMode = item.IsSmapiInstance ? "SMAPI" : "Vanilla";
        _settingsStore.Save(settings);
    }

    private string ResolveInstanceIcon(string instancePath, bool isSmapiInstance)
    {
        var customIcon = InstanceIconResolver.ResolveDisplayIconPath(instancePath, isSmapiInstance);
        if (!string.IsNullOrWhiteSpace(customIcon))
        {
            return customIcon;
        }

        var key = isSmapiInstance ? "launch.instance.modded" : "launch.instance.vanilla";
        var fallback = isSmapiInstance
            ? "avares://SVL.Avalonia/Assets/Icons/Modded.png"
            : "avares://SVL.Avalonia/Assets/Icons/Vanilla.png";

        var resolved = _imageResourceService.Get(key);
        return string.IsNullOrWhiteSpace(resolved) ? fallback : resolved;
    }

    private static string ResolveDisplayName(string gamePath, string? customName)
    {
        if (!string.IsNullOrWhiteSpace(customName))
        {
            return customName.Trim();
        }

        var trimmedPath = gamePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var folderName = Path.GetFileName(trimmedPath);

        if (string.Equals(folderName, "MacOS", StringComparison.OrdinalIgnoreCase))
        {
            var appPath = Directory.GetParent(trimmedPath)?.Parent?.Parent;
            if (appPath != null)
            {
                var appName = Path.GetFileNameWithoutExtension(appPath.Name);
                if (!string.IsNullOrWhiteSpace(appName))
                {
                    return appName;
                }
            }
        }

        return string.IsNullOrWhiteSpace(folderName) ? "Stardew Valley" : folderName;
    }

    private string ResolveBaseInstanceName()
    {
        return L("Instances.Name.BaseDefault", "Stardew Valley");
    }

    private bool RefreshSinglePathEntry(PathEntryItem entry)
    {
        var resolvedPath = ResolveGameRootPath(entry.GamePath);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return false;
        }

        var settings = _settingsStore.Load();
        var favoriteKeys = BuildFavoriteKeySet(settings);
        var refreshed = CreateInstancesForPath(resolvedPath, entry.Source, entry.DisplayName, favoriteKeys);
        if (refreshed.Count == 0)
        {
            return false;
        }

        entry.GamePath = resolvedPath;
        entry.Version = refreshed.Select(item => item.Version).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
        entry.Instances.Clear();
        foreach (var item in refreshed)
        {
            entry.Instances.Add(item);
        }

        return true;
    }

    private void RebuildInstanceGroups()
    {
        BaseInstances.Clear();
        VersionInstances.Clear();

        foreach (var instance in SelectedPathInstances)
        {
            if (instance.IsBaseInstance)
            {
                BaseInstances.Add(instance);
            }
            else
            {
                VersionInstances.Add(instance);
            }
        }

        OnPropertyChanged(nameof(HasBaseInstances));
        OnPropertyChanged(nameof(HasVersionInstances));
    }

    private static string NormalizePathKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        }
    }

    private static string BuildFavoriteKey(string path, bool isSmapi)
    {
        return $"{NormalizePathKey(path)}|{(isSmapi ? "SMAPI" : "VANILLA")}";
    }

    private static HashSet<string> BuildFavoriteKeySet(Models.AppUserSettings settings)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in settings.FavoriteInstanceKeys)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                result.Add(key.Trim());
            }
        }

        return result;
    }

    private void SaveFavoriteState(InstanceItem item, bool isFavorite)
    {
        var settings = _settingsStore.Load();
        var favorites = BuildFavoriteKeySet(settings);
        var key = BuildFavoriteKey(item.Path, item.IsSmapiInstance);

        if (isFavorite)
        {
            favorites.Add(key);
        }
        else
        {
            favorites.Remove(key);
        }

        settings.FavoriteInstanceKeys = favorites
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _settingsStore.Save(settings);
    }
}
