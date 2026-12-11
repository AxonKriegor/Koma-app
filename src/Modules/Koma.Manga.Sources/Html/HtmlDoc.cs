using System.Text.RegularExpressions;
using System.Xml.XPath;
using HtmlAgilityPack;

namespace Koma.Manga.Sources.Html;

/// <summary>
/// HTML con consultas XPath 1.0 (como HtmlDocument de PHP sobre DOMXPath), tolerante a HTML mal formado
/// y a expresiones inválidas. Nunca ejecuta JavaScript: los &lt;script&gt; solo se leen como texto.
/// Los resultados son navegadores XPath: sirven igual para elementos que para atributos ("//a/@href").
/// </summary>
public sealed partial class HtmlDoc
{
    static HtmlDoc()
    {
        // HtmlAgilityPack trata <option> y <form> como vacíos o solapables por compatibilidad antigua:
        // así el texto de las opciones de los filtros quedaría fuera de su elemento.
        HtmlNode.ElementsFlags.Remove("option");
        HtmlNode.ElementsFlags.Remove("form");
    }

    private readonly HtmlDocument _doc = new() { OptionFixNestedTags = true, OptionAutoCloseOnEnd = true };

    public HtmlDoc(string html)
    {
        Html = html;
        // «</style/>» (VisorManga): el navegador lo cierra; HtmlAgilityPack no, y se tragaría el resto de la página.
        if (html.Contains("</style/", StringComparison.OrdinalIgnoreCase) || html.Contains("</script/", StringComparison.OrdinalIgnoreCase))
            html = BadClose().Replace(html, "</$1>");
        _doc.LoadHtml(html.Length == 0 ? "<html></html>" : html);
        Root = _doc.CreateNavigator()!;
    }

    public string Html { get; }

    public XPathNavigator Root { get; }

    /// <summary>Nodos que coinciden (relativos a <paramref name="context"/> si se indica); expresión inválida → ninguno.</summary>
    public IReadOnlyList<XPathNavigator> Nodes(string expression, XPathNavigator? context = null)
    {
        try
        {
            var it = (context ?? Root).Select(expression);
            var list = new List<XPathNavigator>();
            while (it.MoveNext())
            {
                list.Add(it.Current!.Clone());
            }
            return list;
        }
        catch (XPathException)
        {
            return [];
        }
        catch (ArgumentException)
        {
            return [];
        }
    }

    /// <summary>Texto del primer nodo no vacío de la primera expresión que dé resultados (en orden).</summary>
    public string? First(IEnumerable<string> expressions, XPathNavigator? context = null)
    {
        foreach (var expr in expressions)
        {
            foreach (var node in Nodes(expr, context))
            {
                var t = Text(node);
                if (t.Length > 0)
                {
                    return t;
                }
            }
        }
        return null;
    }

    public string? First(string expression, XPathNavigator? context = null) => First([expression], context);

    /// <summary>Textos no vacíos y sin repetir.</summary>
    public List<string> Texts(string expression, XPathNavigator? context = null)
    {
        var list = new List<string>();
        foreach (var node in Nodes(expression, context))
        {
            var t = Text(node);
            if (t.Length > 0 && !list.Contains(t))
            {
                list.Add(t);
            }
        }
        return list;
    }

    public int Count(string expression) => Nodes(expression).Count;

    /// <summary>Contenido de los &lt;script&gt; inline (sin src), sin interpretar.</summary>
    public List<string> InlineScripts() =>
        Nodes("//script[not(@src)]").Select(n => NodeOf(n)?.InnerHtml ?? n.Value).ToList();

    /// <summary>HTML del nodo (para expresiones sobre el marcado, p. ej. estilos inline).</summary>
    public static string OuterHtml(XPathNavigator node) => NodeOf(node)?.OuterHtml ?? "";

    private static HtmlNode? NodeOf(XPathNavigator node) => (node as HtmlNodeNavigator)?.CurrentNode;

    [GeneratedRegex(@"</(style|script)\s*/\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BadClose();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>Texto con los espacios normalizados y las entidades HTML decodificadas.</summary>
    public static string Text(XPathNavigator node) => Spaces().Replace(HtmlEntity.DeEntitize(node.Value) ?? "", " ").Trim();

    /// <summary>Valor de un atributo (null si no existe o está vacío).</summary>
    public static string? Attr(XPathNavigator node, string name)
    {
        if (node.NodeType != XPathNodeType.Element)
        {
            return null;
        }
        var v = HtmlEntity.DeEntitize(node.GetAttribute(name, "") ?? "").Trim();
        return v.Length == 0 ? null : v;
    }
}
