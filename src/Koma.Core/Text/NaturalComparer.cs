using System.Text.RegularExpressions;

namespace Koma.Core.Text;

/// <summary>Orden natural de nombres («2.jpg» antes que «10.jpg»; sin distinguir mayúsculas), como el Explorador.</summary>
public sealed partial class NaturalComparer : IComparer<string?>
{
    public static readonly NaturalComparer Instance = new();

    [GeneratedRegex(@"\d+|\D+")]
    private static partial Regex Chunks();

    public int Compare(string? a, string? b)
    {
        var x = Chunks().Matches(a ?? "");
        var y = Chunks().Matches(b ?? "");
        for (var i = 0; i < Math.Min(x.Count, y.Count); i++)
        {
            var p = x[i].Value;
            var q = y[i].Value;
            int c;
            if (char.IsDigit(p[0]) && char.IsDigit(q[0]))
            {
                var pn = p.TrimStart('0');
                var qn = q.TrimStart('0');
                c = pn.Length != qn.Length ? pn.Length.CompareTo(qn.Length) : string.CompareOrdinal(pn, qn);
                if (c == 0) c = p.Length.CompareTo(q.Length); // «01» y «1»: estable
            }
            else
            {
                c = string.Compare(p, q, StringComparison.CurrentCultureIgnoreCase);
            }
            if (c != 0) return c;
        }
        return x.Count.CompareTo(y.Count);
    }
}
