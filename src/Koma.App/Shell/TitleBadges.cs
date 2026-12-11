using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.UI.Services;
using Microsoft.Data.Sqlite;

namespace Koma.App.Shell;

/// <summary>
/// Una insignia de la barra de título (D-14 · Ajustes de interfaz): la cifra va en gris («muted», descargas) o en el acento
/// («accent», avisos sin leer), y en rojo («bad») solo si hay errores. La descripción con la cifra sale al pasar el ratón.
/// </summary>
internal sealed partial class TitleBadge(string emptyTooltip) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text), nameof(IsVisible))]
    public partial int Count { get; private set; }

    /// <summary>«muted», «accent» o «bad».</summary>
    [ObservableProperty]
    public partial string Kind { get; private set; } = "muted";

    [ObservableProperty]
    public partial string Tooltip { get; private set; } = emptyTooltip;

    public string Text => Count > 99 ? "99+" : Count.ToString(CultureInfo.InvariantCulture);
    public bool IsVisible => Count > 0;

    public void Set(int count, string kind, string tooltip)
    {
        Count = Math.Max(0, count);
        Kind = kind;
        Tooltip = tooltip;
    }

    /// <summary>Descargas: <paramref name="pending"/> colas sin terminar (las fallidas incluidas), en gris; rojo si alguna falló.</summary>
    public void SetDownloads(int pending, int failed) =>
        Set(pending, failed > 0 ? "bad" : "muted",
            pending == 0 ? "Descargas: nada en cola" : $"Descargas: {pending} en cola" + (failed > 0 ? $" · {failed} con error" : ""));

    /// <summary>Avisos: los sin leer, en el acento; rojo si alguno es un error.</summary>
    public void SetNotices(int unread, bool anyError) =>
        Set(unread, anyError ? "bad" : "accent", unread == 0 ? "Avisos: ninguno sin leer" : $"Avisos: {unread} sin leer");
}

/// <summary>Un aviso guardado para la campana (advertencias y errores que pudieron pasar desapercibidos).</summary>
internal sealed record Notice(DateTime At, string Message, ToastKind Kind)
{
    public string Time => At.ToString("HH:mm", CultureInfo.InvariantCulture);
    public string KindKey => Kind == ToastKind.Error ? "bad" : "warn";
}

/// <summary>
/// Los avisos de advertencia y de error de esta sesión (los de éxito e información no se guardan: ya se vieron y no piden
/// nada). La campana de la barra de título los cuenta hasta que se abren.
/// </summary>
internal sealed class NoticeLog
{
    public const int Capacity = 50;

    private readonly List<Notice> _items = [];
    private int _unread;

    public event EventHandler? Changed;

    public IReadOnlyList<Notice> Items => _items;
    public int Unread => _unread;
    public bool UnreadError => _items.Take(_unread).Any(n => n.Kind == ToastKind.Error);

    public void Add(ToastViewModel toast, DateTime at)
    {
        if (toast.Kind is not (ToastKind.Warning or ToastKind.Error)) return;
        _items.Insert(0, new Notice(at, toast.Message, toast.Kind));
        if (_items.Count > Capacity) _items.RemoveAt(_items.Count - 1);
        _unread = Math.Min(_unread + 1, _items.Count);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void MarkAllRead()
    {
        if (_unread == 0) return;
        _unread = 0;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        _items.Clear();
        _unread = 0;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>La lista de avisos (clic en la campana).</summary>
internal sealed partial class NoticesDialogViewModel : DialogViewModel
{
    private readonly NoticeLog _log;

    public NoticesDialogViewModel(NoticeLog log)
    {
        _log = log;
        Items = new ObservableCollection<Notice>(log.Items);
        log.MarkAllRead();
    }

    public override string DialogTitle => "Avisos";
    public override string? DialogSubtitle => "Las advertencias y los errores de esta sesión.";
    public override double DialogWidth => 560;

    public ObservableCollection<Notice> Items { get; }
    public bool IsEmpty => Items.Count == 0;

    [RelayCommand]
    private void ClearAll()
    {
        _log.Clear();
        Items.Clear();
        OnPropertyChanged(nameof(IsEmpty));
    }
}

internal static class QueueCounts
{
    /// <summary>
    /// Colas de Descargas sin terminar (en espera, en marcha, en pausa o fallidas) y cuántas fallaron, leídas de manga.db en
    /// solo lectura (como <see cref="StartupChecks.HasPendingQueues"/>): no hace falta que el módulo esté en marcha.
    /// </summary>
    public static (int Pending, int Failed) Read(string mangaDatabase)
    {
        if (!File.Exists(mangaDatabase)) return (0, 0);
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = mangaDatabase,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT State, COUNT(*) FROM Queues WHERE State IN ('Waiting', 'Running', 'Paused', 'Failed') GROUP BY State";
            int pending = 0, failed = 0;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var n = Convert.ToInt32(reader.GetInt64(1), CultureInfo.InvariantCulture);
                pending += n;
                if (reader.GetString(0) == "Failed") failed += n;
            }
            return (pending, failed);
        }
        catch (SqliteException)
        {
            return (0, 0); // base nueva, sin la tabla, o el módulo la tiene bloqueada un instante
        }
    }
}
