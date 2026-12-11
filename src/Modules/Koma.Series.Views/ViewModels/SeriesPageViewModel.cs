using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Koma.Contracts.Series;
using Koma.UI.Services;

namespace Koma.Series.Views.ViewModels;

/// <summary>
/// Base de las pantallas de Series: carga al mostrarse y convierte los errores del módulo (que llegan por IPC con un
/// mensaje para el usuario) en un aviso. No llama nunca a diálogos de Windows directamente: todo pasa por los servicios
/// del shell.
/// </summary>
public abstract partial class SeriesPageViewModel(SeriesViewsContext context) : ObservableObject, INavigationAware
{
    protected SeriesViewsContext Context { get; } = context;
    protected ISeriesService Service => Context.Service;

    [ObservableProperty]
    public partial bool IsBusy { get; protected set; }

    /// <summary>Error de la última carga (la pantalla lo muestra en lugar del contenido).</summary>
    [ObservableProperty]
    public partial string? LoadError { get; protected set; }

    public virtual void OnNavigatedTo(object? parameter) => _ = LoadAsync(parameter);

    public virtual void OnNavigatedFrom() { }

    /// <summary>Carga los datos de la pantalla.</summary>
    public async Task LoadAsync(object? parameter = null)
    {
        IsBusy = true;
        LoadError = null;
        try { await OnLoadAsync(parameter); }
        catch (Exception e) { LoadError = e.Message; }
        finally { IsBusy = false; }
    }

    protected abstract Task OnLoadAsync(object? parameter);

    /// <summary>Ejecuta una acción del usuario; si falla, muestra el mensaje del módulo. Devuelve si salió bien.</summary>
    protected async Task<bool> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (Exception e)
        {
            Context.Toasts.ShowError(e.Message);
            return false;
        }
    }
}

/// <summary>Textos comunes de las pantallas de Series.</summary>
public static class SeriesFormat
{
    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-ES");

    public static string Status(PersonalStatus status) => status switch
    {
        PersonalStatus.Watching => "Siguiendo",
        PersonalStatus.Paused => "En pausa",
        PersonalStatus.Completed => "Terminada",
        PersonalStatus.Dropped => "Abandonada",
        _ => "Pendiente",
    };

    /// <summary>Color de la etiqueta del estado (los de <c>KindToBrush</c> de Koma.UI).</summary>
    public static string StatusKind(PersonalStatus status) => status switch
    {
        PersonalStatus.Watching => "accent",
        PersonalStatus.Completed => "good",
        PersonalStatus.Paused => "warn",
        PersonalStatus.Dropped => "bad",
        _ => "mute",
    };

    public static string Air(AirStatus status) => status switch
    {
        AirStatus.Airing => "En emisión",
        AirStatus.Ended => "Finalizada",
        AirStatus.Canceled => "Cancelada",
        _ => "",
    };

    /// <summary>«T1E3», o «E3» si la serie solo tiene una temporada, o «SP2» en especiales.</summary>
    public static string Code(int season, int number) => season == 0 ? $"SP{number}" : $"T{season}E{number}";

    public static string Date(DateOnly? date) => date is { } d ? d.ToString("d MMM yyyy", Es) : "Sin fecha";

    public static string ShortDate(DateOnly date) => date.ToString("d MMM", Es);

    public static string DayName(DateOnly date) => Es.TextInfo.ToTitleCase(date.ToString("ddd", Es).TrimEnd('.'));

    public static string MonthName(int year, int month) => new DateOnly(year, month, 1).ToString("MMM", Es).TrimEnd('.');

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", Es) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0", Es) + " MB",
        _ => (bytes / 1024.0).ToString("0", Es) + " KB",
    };

    /// <summary>Posición de un vídeo: «12:34» o, con una hora o más, «1:02:03».</summary>
    public static string Clock(int seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    public static string Hours(int minutes) => minutes < 60 ? $"{minutes} min" : (minutes / 60.0).ToString("0.#", Es) + " h";

    public static string Number(double value, string format = "0.#") => value.ToString(format, Es);

    /// <summary>Clave de búsqueda: sin tildes, en minúsculas y con espacios simples («Código Ámbar» → «codigo ambar»).</summary>
    public static string SearchKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new System.Text.StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’') continue;
            if (char.IsLetterOrDigit(c))
            {
                if (space && sb.Length > 0) sb.Append(' ');
                sb.Append(char.ToLowerInvariant(c));
                space = false;
            }
            else space = true;
        }
        return sb.ToString();
    }

    public static string Ago(DateTime? utc, DateTime nowUtc)
    {
        if (utc is not { } t) return "nunca";
        var span = nowUtc - t;
        return span.TotalMinutes < 1 ? "ahora" : span.TotalHours < 1 ? $"hace {(int)span.TotalMinutes} min"
            : span.TotalDays < 1 ? $"hace {(int)span.TotalHours} h" : t.ToLocalTime().ToString("d MMM yyyy, HH:mm", Es);
    }
}
