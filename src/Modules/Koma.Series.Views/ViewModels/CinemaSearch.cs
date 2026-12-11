using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Koma.Series.Views.ViewModels;

/// <summary>
/// Modo cine › Buscar: basta con empezar a escribir (o la lupa). Los resultados reemplazan a las filas, en una sola
/// («Resultados para «lag»»), y el foco va al primero para verlo en la portada; Enter lo elige como siempre. Retroceso
/// borra y Esc deja la búsqueda y vuelve a las filas. Busca en el título y en el original, sin mayúsculas ni tildes, y
/// cada palabra escrita tiene que estar («black lag» encuentra «Black Lagoon»).
/// </summary>
public sealed partial class CinemaViewModel
{
    private List<CinemaCard> _allCards = [];
    private List<CinemaRow>? _browseRows;

    /// <summary>Lo escrito; vacío = las filas de siempre.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching), nameof(ShowsSearchBar), nameof(SearchHint))]
    public partial string SearchText { get; private set; } = "";

    /// <summary>La lupa abrió la barra aunque todavía no se haya escrito nada.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSearchBar))]
    public partial bool SearchOpen { get; private set; }

    public bool IsSearching => SearchText.Length > 0;
    public bool ShowsSearchBar => SearchOpen || IsSearching;

    /// <summary>«3 series», «Ninguna serie con «xyz»» o, sin texto, cómo se usa.</summary>
    [ObservableProperty]
    public partial string SearchResult { get; private set; } = "";

    public string SearchHint => IsSearching ? "Retroceso borra · Esc vuelve" : "Escribe el nombre de una serie";

    /// <summary>La lupa: muestra la barra (lo que se escriba va ahí).</summary>
    [RelayCommand]
    private void OpenSearch()
    {
        if (ShowingEpisodes) CloseEpisodes();
        SearchOpen = true;
        if (!IsSearching) SearchResult = "";
    }

    /// <summary>Una letra o número escrito en las filas. Devuelve si se usó.</summary>
    public bool Type(string text)
    {
        if (ShowingEpisodes || IsWatching || _allCards.Count == 0 || string.IsNullOrEmpty(text) || char.IsControl(text[0])) return false;
        if (!IsSearching && char.IsWhiteSpace(text[0])) return false; // el espacio solo cuenta dentro de una búsqueda
        SetSearch(SearchText + text);
        return true;
    }

    /// <summary>Retroceso: borra la última letra (sin nada escrito, no hace nada).</summary>
    public bool Backspace()
    {
        if (!ShowsSearchBar) return false;
        SetSearch(SearchText.Length > 0 ? SearchText[..^1] : "");
        return true;
    }

    /// <summary>Esc o «Volver»: sin búsqueda, las filas de siempre.</summary>
    [RelayCommand]
    public void ClearSearch()
    {
        SearchOpen = false;
        SetSearch("");
    }

    private void SetSearch(string text)
    {
        if (text == SearchText) return;
        SearchText = text;
        if (text.Trim().Length == 0)
        {
            if (_browseRows is { } rows)
            {
                _browseRows = null;
                Rows.Clear();
                foreach (var row in rows) Rows.Add(row);
                OnPropertyChanged(nameof(IsEmpty));
                FocusRow = HeroRow;
                FocusColumn = PlayButton;
                OnPropertyChanged(nameof(FocusedCard));
            }
            SearchResult = "";
            return;
        }
        _browseRows ??= [.. Rows];
        var found = Find(_allCards, text);
        Rows.Clear();
        if (found.Count > 0) Rows.Add(new CinemaRow($"Resultados para «{text.Trim()}»", found));
        SearchResult = found.Count == 0 ? $"Ninguna serie con «{text.Trim()}»" : found.Count == 1 ? "1 serie" : $"{found.Count} series";
        if (found.Count > 0) FocusAt(0, 0);
        else
        {
            FocusRow = HeroRow;
            FocusColumn = PlayButton;
            OnPropertyChanged(nameof(FocusedCard));
        }
    }

    /// <summary>Las que tienen todas las palabras en su título u original; primero las que empiezan por lo escrito.</summary>
    internal static List<CinemaCard> Find(IEnumerable<CinemaCard> cards, string text)
    {
        var query = Fold(text);
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        return cards
            .Select(c => (Card: c, Title: Fold(c.Title), Original: Fold(c.Card.OriginalTitle ?? "")))
            .Where(x => words.All(w => x.Title.Contains(w, StringComparison.Ordinal) || x.Original.Contains(w, StringComparison.Ordinal)))
            .OrderBy(x => x.Title.StartsWith(query, StringComparison.Ordinal) || x.Original.StartsWith(query, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(x => x.Card.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(x => x.Card).ToList();
    }

    /// <summary>Minúsculas, sin tildes y sin signos («Shingeki no Kyojin: Final» → «shingeki no kyojin final»).</summary>
    private static string Fold(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
