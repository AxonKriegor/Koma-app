using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Hosting;
using Koma.Hosting.Paths;
using Koma.Hosting.Supervision;
using Koma.UI.Services;

namespace Koma.App.Shell;

/// <summary>Un elemento del menú lateral.</summary>
internal sealed partial class NavItemViewModel(ScreenInfo screen, Action<NavItemViewModel> select) : ObservableObject
{
    public ScreenInfo Screen { get; } = screen;
    public string Key => Screen.Key;
    public string Title => Screen.Title;
    public Geometry? Icon => Application.Current?.TryFindResource(Screen.Icon) as Geometry;

    /// <summary>Contador opcional (lo muestra el estilo «NavItem»).</summary>
    [ObservableProperty]
    public partial string? Badge { get; set; }

    private bool _isSelected;

    /// <summary>Elegido en el menú. Lo marca el usuario (RadioButton) o la navegación.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value) || !value || _syncing) return;
            select(this);
        }
    }

    private bool _syncing;

    /// <summary>Marca o desmarca sin navegar (la navegación ya ocurrió).</summary>
    public void Sync(bool selected)
    {
        _syncing = true;
        try { IsSelected = selected; }
        finally { _syncing = false; }
    }
}

/// <summary>
/// Un submenú dentro de un grupo (Herramientas › Compresor o Descargas), o la parte sin título de un grupo
/// (<see cref="Title"/> null: sus elementos van directo bajo el grupo).
/// </summary>
internal sealed partial class NavSectionViewModel(string? title, string? icon, IReadOnlyList<NavItemViewModel> items) : ObservableObject
{
    public string? Title { get; } = title;
    public IReadOnlyList<NavItemViewModel> Items { get; } = items;
    public bool HasHeader => Title is not null;
    public Geometry? Icon => icon is null ? null : Application.Current?.TryFindResource(icon) as Geometry;

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = title is null;

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded || !HasHeader;
}

internal sealed partial class NavGroupViewModel : ObservableObject
{
    public NavGroupViewModel(string title, IReadOnlyList<NavItemViewModel> items, string? areaBrushKey = null)
        : this(title, [new NavSectionViewModel(null, null, items)], areaBrushKey)
    {
    }

    public NavGroupViewModel(string title, IReadOnlyList<NavSectionViewModel> sections, string? areaBrushKey = null)
    {
        Title = title;
        Sections = sections;
        Items = [.. sections.SelectMany(s => s.Items)];
        AreaBrushKey = areaBrushKey;
        IsExpanded = areaBrushKey is null;
    }

    public string Title { get; }

    /// <summary>Lo de dentro: una parte sin título y, si los hay, los submenús.</summary>
    public IReadOnlyList<NavSectionViewModel> Sections { get; }

    /// <summary>Todos los elementos del grupo, de todas sus partes.</summary>
    public IReadOnlyList<NavItemViewModel> Items { get; }

    /// <summary>El nombre para el menú desplegable («Herramientas»; el título va en mayúsculas).</summary>
    public string Label => Title.Length == 0 ? "" : Title[..1] + Title[1..].ToLower(System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>Los grupos de un área (Manga, Lector, Series, Herramientas) se despliegan; General y Sistema, siempre abiertos.</summary>
    public bool IsCollapsible => AreaBrushKey is not null;

    /// <summary>Desplegado. Se abre solo al navegar a una de sus pantallas.</summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded || !IsCollapsible;

    /// <summary>«Leer», «Ver» o «Taller» (la viñeta del símbolo que se enciende), o null.</summary>
    public string? Area => AreaBrushKey switch
    {
        "AreaLeerBrush" => "Leer",
        "AreaVerBrush" => "Ver",
        "AreaTallerBrush" => "Taller",
        _ => null,
    };

    /// <summary>
    /// Clave del pincel de su área (la marca de color antes del título), o null sin marca. La vista la convierte en
    /// DynamicResource para que siga al tema.
    /// </summary>
    public string? AreaBrushKey { get; }

    /// <summary>
    /// D-14 · Ajustes de interfaz: Manga y Lector en el color Leer, Series en Ver y Herramientas en Taller (las tres viñetas
    /// del icono). General y Sistema no llevan marca.
    /// </summary>
    public static string? AreaOf(string group) => group switch
    {
        "Manga" => "AreaLeerBrush",
        "Series" => "AreaVerBrush",
        "Herramientas" => "AreaTallerBrush",
        _ => null,
    };
}

/// <summary>Pantalla de un módulo que todavía no existe: qué será, de dónde sale y cuándo llega.</summary>
internal sealed class ComingSoonViewModel(ScreenInfo screen, INavigationService navigation)
{
    public ScreenInfo Screen { get; } = screen;
    public string Eyebrow => Screen.Group.ToUpperInvariant();
    public string Title => Screen.Title;
    public string Description => Screen.Description;
    public IReadOnlyList<string> Highlights => Screen.Highlights ?? [];
    public string Origin => Screen.Origin;
    public string Arrives => Screen.Arrives;
    public Geometry? Icon => Application.Current?.TryFindResource(Screen.Icon) as Geometry;
    public bool IsHome => Screen.Key == ScreenKeys.Home;

    public IRelayCommand OpenPathsCommand { get; } = new RelayCommand(() => navigation.NavigateTo(ScreenKeys.Settings, SettingsSections.Paths));
    public IRelayCommand OpenProcessesCommand { get; } = new RelayCommand(() => navigation.NavigateTo(ScreenKeys.Settings, SettingsSections.Processes));
    public IRelayCommand OpenAppearanceCommand { get; } = new RelayCommand(() => navigation.NavigateTo(ScreenKeys.Settings, SettingsSections.Appearance));
}

/// <summary>
/// La ventana principal: menú lateral agrupado, pantalla actual (<see cref="NavigationService"/>), barra de estado, diálogos
/// y avisos. Las pantallas de los módulos las registra <see cref="ModuleScreens"/>; Ajustes, aquí.
/// </summary>
internal sealed partial class ShellViewModel : ObservableObject
{
    private readonly Supervisor _supervisor;
    private readonly PathSettingsService _paths;
    private readonly ThemeService _theme;
    private readonly DispatcherTimer _statusTimer;
    private readonly Dictionary<string, NavItemViewModel> _items = new(StringComparer.OrdinalIgnoreCase);

    private readonly ModuleScreens _modules;
    private readonly string _mangaDatabase;
    private readonly NoticeLog _notices = new();
    private readonly DispatcherTimer _badgeTimer;
    private bool _countingQueues;

    public ShellViewModel(NavigationService navigation, DialogService dialogs, ToastService toasts, Supervisor supervisor,
        PathSettingsService paths, ThemeService theme, Func<Settings.SettingsViewModel> settings, ModuleScreens modules, AppPaths appPaths)
    {
        Navigation = navigation;
        Dialogs = dialogs;
        Toasts = toasts;
        _supervisor = supervisor;
        _paths = paths;
        _theme = theme;
        _mangaDatabase = System.IO.Path.Combine(appPaths.DataDirectory, "manga.db");
        // Insignias de la barra de título: avisos de advertencia o error (campana) y colas de Descargas.
        toasts.Shown += t => _notices.Add(t, DateTime.Now);
        _notices.Changed += (_, _) => NoticesBadge.SetNotices(_notices.Unread, _notices.UnreadError);
        _badgeTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => _ = RefreshDownloadsBadgeAsync(), Dispatcher.CurrentDispatcher);
        _badgeTimer.Start();
        _ = RefreshDownloadsBadgeAsync();
        // Las pantallas de los módulos (Manga, Series, el Compresor, el Lector, Compartir y Diagnóstico) ya las registró ModuleScreens.
        _modules = modules;

        foreach (var screen in Screens.All)
        {
            var item = new NavItemViewModel(screen, Select);
            _items[screen.Key] = item;
            if (screen.IsComingSoon)
            {
                var vm = new ComingSoonViewModel(screen, navigation);
                navigation.Register(screen.Key, () => vm);
            }
        }
        // Ajustes: siempre el mismo ViewModel (conserva la sección elegida y el estado de cada una).
        Settings.SettingsViewModel? settingsVm = null;
        navigation.Register(ScreenKeys.Settings, () =>
        {
            if (settingsVm is null)
            {
                settingsVm = settings();
                settingsVm.SectionChanged += (_, _) => OnSettingsSectionChanged();
            }
            return settingsVm;
        });

        Groups = [.. Screens.Groups.Select(g => new NavGroupViewModel(g.ToUpperInvariant(), Sections(g), NavGroupViewModel.AreaOf(g)))];
        navigation.Navigated += (_, e) => SyncSelection(e.Key);

        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => RefreshStatus(), Dispatcher.CurrentDispatcher);
        _supervisor.StateChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(RefreshStatus);
        _theme.Changed += _ => OnPropertyChanged(nameof(ThemeToggleTooltip));
        RefreshStatus();
        _statusTimer.Start();
    }

    public NavigationService Navigation { get; }
    public DialogService Dialogs { get; }
    public ToastService Toasts { get; }
    public IReadOnlyList<NavGroupViewModel> Groups { get; }

    public string Version => $"v{KomaVersion.Current}";

    [ObservableProperty]
    public partial string ProcessesText { get; private set; } = "";

    [ObservableProperty]
    public partial bool ModulesRunning { get; private set; }

    [ObservableProperty]
    public partial string LibraryText { get; private set; } = "";

    [ObservableProperty]
    public partial string MemoryText { get; private set; } = "";

    public string ThemeToggleTooltip => _theme.IsLight ? "Cambiar a tema oscuro" : "Cambiar a tema claro";

    /// <summary>Insignia de Descargas: colas sin terminar, en gris; en rojo si alguna falló.</summary>
    public TitleBadge DownloadsBadge { get; } = new("Descargas: nada en cola");

    /// <summary>Insignia de la campana: avisos sin leer, en el acento; en rojo si alguno es un error.</summary>
    public TitleBadge NoticesBadge { get; } = new("Avisos: ninguno sin leer");

    private async Task RefreshDownloadsBadgeAsync()
    {
        if (_countingQueues) return;
        _countingQueues = true;
        try
        {
            var (pending, failed) = await Task.Run(() => QueueCounts.Read(_mangaDatabase));
            DownloadsBadge.SetDownloads(pending, failed);
        }
        finally
        {
            _countingQueues = false;
        }
    }

    [RelayCommand]
    private void OpenDownloads() => Navigation.NavigateTo(Koma.Manga.Views.MangaViews.DownloadsKey);

    [RelayCommand]
    private void OpenNotices()
    {
        if (Dialogs.Open.OfType<NoticesDialogViewModel>().Any()) return;
        _ = Dialogs.ShowAsync<bool>(new NoticesDialogViewModel(_notices));
    }

    /// <summary><c>--page &lt;Pantalla&gt;[:parámetro]</c>, o Inicio.</summary>
    public void Open(string? page, string? parameter = null)
    {
        var found = Screens.Find(page, parameter);
        if (found is { } f) Go(f.Screen, f.Parameter);
        else Navigation.NavigateTo(ScreenKeys.Home);
    }

    /// <summary>Las partes de un grupo del menú: lo que va directo y, después, sus submenús (en el orden de <see cref="Screens.Subgroups"/>).</summary>
    private List<NavSectionViewModel> Sections(string group)
    {
        var inGroup = Screens.All.Where(s => s.Group == group && s.InMenu).ToList();
        var sections = new List<NavSectionViewModel>();
        var direct = inGroup.Where(s => s.Subgroup is null).Select(s => _items[s.Key]).ToList();
        if (direct.Count > 0) sections.Add(new NavSectionViewModel(null, null, direct));
        foreach (var (title, icon) in Screens.Subgroups)
        {
            var items = inGroup.Where(s => s.Subgroup == title).Select(s => _items[s.Key]).ToList();
            if (items.Count > 0) sections.Add(new NavSectionViewModel(title, icon, items));
        }
        return sections;
    }

    private void Select(NavItemViewModel item) => Go(item.Screen, null);

    private void Go(ScreenInfo screen, string? parameter)
    {
        if (screen.Target is { } target) Navigation.NavigateTo(target.Key, target.Parameter);
        // «--page manga.ficha:12»: las fichas reciben el id de la serie como número.
        else if (screen.Key == Koma.Manga.Views.MangaViews.DetailKey && int.TryParse(parameter, System.Globalization.NumberStyles.None,
                     System.Globalization.CultureInfo.InvariantCulture, out var mangaId))
            _modules.Manga.OpenSeries(mangaId);
        else if (screen.Key == Koma.Series.Views.SeriesViews.DetailKey && int.TryParse(parameter, System.Globalization.NumberStyles.None,
                     System.Globalization.CultureInfo.InvariantCulture, out var seriesId))
            Navigation.NavigateTo(screen.Key, seriesId);
        else Navigation.NavigateTo(screen.Key, parameter);
    }

    /// <summary>Compartir (para la barra de estado).</summary>
    public ShareScreen Share => _modules.Share;

    private void SyncSelection(string key)
    {
        // «Copias» se marca cuando Ajustes muestra sus copias; si no, el propio elemento de la pantalla.
        var showingBackups = key == ScreenKeys.Settings && Navigation.Current is Settings.SettingsViewModel s && s.Section == SettingsSections.Backups;
        foreach (var item in _items.Values)
        {
            var on = item.Screen.Target is { } t ? showingBackups && t.Key == key : item.Key == key && !(showingBackups && item.Key == ScreenKeys.Settings);
            item.Sync(on);
        }
        // Como un acordeón: al llegar a otra área, se despliega la suya y se pliegan las demás.
        if (Groups.FirstOrDefault(g => g.IsCollapsible && g.Items.Any(i => i.IsSelected)) is { } current && !current.IsExpanded)
        {
            foreach (var group in Groups.Where(g => g.IsCollapsible)) group.IsExpanded = group == current;
        }
        // Y dentro del grupo, el submenú de la pantalla (los demás submenús, como estaban).
        foreach (var section in Groups.SelectMany(g => g.Sections).Where(s => s.HasHeader && s.Items.Any(i => i.IsSelected))) section.IsExpanded = true;
    }

    /// <summary>Al cambiar de sección dentro de Ajustes (para el marcado de «Copias»).</summary>
    public void OnSettingsSectionChanged() => SyncSelection(Navigation.CurrentKey ?? "");

    [RelayCommand]
    private void OpenProcesses() => Navigation.NavigateTo(ScreenKeys.Settings, SettingsSections.Processes);

    [RelayCommand]
    private void OpenPaths() => Navigation.NavigateTo(ScreenKeys.Settings, SettingsSections.Paths);

    [RelayCommand]
    private void OpenShare() => Navigation.NavigateTo(ScreenKeys.Share);

    [RelayCommand]
    private async Task ToggleThemeAsync()
    {
        var next = _theme.IsLight ? KomaThemeMode.Dark : KomaThemeMode.Light;
        await _theme.SetAsync(_theme.Current with { Theme = next });
    }

    /// <summary>Tema activo tras cambiarlo («oscuro» o «claro»), para el aviso de la barra Ctrl+K.</summary>
    internal async Task<string> ToggleThemeAndDescribeAsync()
    {
        await ToggleThemeAsync();
        return _theme.IsLight ? "claro" : "oscuro";
    }

    /// <summary>Barra Ctrl+K: buscar pantallas, series y acciones (como la de la demo). Una sola a la vez.</summary>
    [RelayCommand]
    private void Search()
    {
        if (Dialogs.Open.OfType<CommandPaletteViewModel>().Any()) return;
        _ = Dialogs.ShowAsync<bool>(new CommandPaletteViewModel(this, _modules));
    }

    [RelayCommand]
    private void GoBack() => Navigation.GoBack();

    public void RefreshStatus()
    {
        var snapshots = _supervisor.GetSnapshots();
        var running = snapshots.Count(s => s.State is ModuleState.Running or ModuleState.Starting or ModuleState.Restarting);
        ModulesRunning = running > 0;
        ProcessesText = running == 0 ? "1 (solo el shell)" : $"{running + 1}";
        long memory;
        using (var self = Process.GetCurrentProcess()) memory = self.PrivateMemorySize64;
        memory += snapshots.Sum(s => s.MemoryBytes ?? 0);
        MemoryText = $"{memory / (1024 * 1024)} MB";
        LibraryText = _paths.Current.Get(PathCategory.Manga);
    }
}
