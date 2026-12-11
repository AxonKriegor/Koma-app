using System.Collections.ObjectModel;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Deja una colección enlazada igual que una lista deseada tocando lo mínimo (quita, mueve e inserta). Las filas que
/// siguen son los mismos objetos: la vista no las recrea, así no se pierden el foco, el ratón ni un clic a medias.
/// </summary>
public static class CollectionSync
{
    public static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> desired) where T : class
    {
        var keep = new HashSet<T>(desired, ReferenceEqualityComparer.Instance);
        for (var i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i])) target.RemoveAt(i);
        for (var i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            var at = IndexOf(target, item, i);
            if (at == i) continue;
            if (at < 0) target.Insert(i, item);
            else target.Move(at, i);
        }
        while (target.Count > desired.Count) target.RemoveAt(target.Count - 1);
    }

    private static int IndexOf<T>(ObservableCollection<T> list, T item, int from) where T : class
    {
        for (var i = from; i < list.Count; i++)
            if (ReferenceEquals(list[i], item)) return i;
        return -1;
    }
}
