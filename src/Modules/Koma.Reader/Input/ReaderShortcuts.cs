namespace Koma.Reader.Input;

/// <summary>Una acción del lector que se puede hacer con el teclado (o el mando).</summary>
/// <param name="Defaults">
/// Teclas de fábrica: «Right», «Ctrl+M», «Ctrl+Shift+Left» (nombres de tecla de WPF) o un signo solo («+», «]», «*»),
/// que se reconoce por el carácter que escribe la tecla: así vale con cualquier distribución
/// de teclado (en la española, «*» es Mayús + «+» y «]» es AltGr + «+»).
/// </param>
/// <param name="Repeats">Se repite si se mantiene la tecla (pasar página, zoom…); las demás, una vez por pulsación.</param>
/// <param name="ExternalId">El nombre de la acción al importar atajos de otro lector de cómics, o null si no tiene.</param>
public sealed record ReaderActionInfo(string Id, string Label, string Group, string[] Defaults, bool Repeats = false, string? ExternalId = null);

/// <summary>
/// Catálogo de acciones del lector con sus teclas de fábrica (D-12). Algunas no tienen tecla (ajustar al ancho, al
/// alto, a la página…: se pueden asignar en la ayuda).
/// </summary>
public static class ReaderActions
{
    public const string TurnRight = "turnRight";
    public const string TurnLeft = "turnLeft";
    public const string Forward = "forward";
    public const string Back = "back";
    public const string MoveDown = "moveDown";
    public const string MoveUp = "moveUp";
    public const string MoveLeft = "moveLeft";
    public const string MoveRight = "moveRight";
    public const string ForwardHorizontal = "forwardHorizontal";
    public const string BackHorizontal = "backHorizontal";
    public const string ForwardVertical = "forwardVertical";
    public const string BackVertical = "backVertical";
    public const string Next = "next";
    public const string Prev = "prev";
    public const string First = "first";
    public const string Last = "last";
    public const string GoTo = "goto";
    public const string FitWidth = "fitWidth";
    public const string FitHeight = "fitHeight";
    public const string FitPage = "fitPage";
    public const string FitOriginal = "fitOriginal";
    public const string ToggleFit = "toggleFit";
    public const string ZoomIn = "zoomIn";
    public const string ZoomOut = "zoomOut";
    public const string ZoomReset = "zoomReset";
    public const string Double = "double";
    public const string OffsetLeft = "offsetLeft";
    public const string OffsetRight = "offsetRight";
    public const string Manga = "manga";
    public const string Rotate = "rotate";
    public const string RotateLeft = "rotateLeft";
    public const string Continuous = "continuous";
    public const string Loupe = "loupe";
    public const string LoupeBigger = "loupeBigger";
    public const string LoupeSmaller = "loupeSmaller";
    public const string LoupeZoomIn = "loupeZoomIn";
    public const string LoupeZoomOut = "loupeZoomOut";
    public const string LoupeReset = "loupeReset";
    public const string ImageSettings = "imageSettings";
    public const string Flow = "flow";
    public const string Bookmark = "bookmark";
    public const string Bookmarks = "bookmarks";
    public const string Info = "info";
    public const string Fullscreen = "fullscreen";
    public const string Help = "help";
    public const string Close = "close";
    public const string NextFile = "nextFile";
    public const string PrevFile = "prevFile";
    public const string Open = "open";
    public const string OpenFolder = "openFolder";
    public const string Extract = "extract";
    public const string CycleMode = "cycleMode";
    public const string Crop = "crop";
    public const string AutoScroll = "autoscroll";
    public const string Faster = "faster";
    public const string Slower = "slower";
    public const string Bars = "bars";

    public static IReadOnlyList<ReaderActionInfo> All { get; } =
    [
        new(TurnRight, "Página siguiente (→; en modo manga, la anterior)", "Páginas", ["Right"], Repeats: true, ExternalId: "NEXT_ACTION_Y"),
        new(TurnLeft, "Página anterior (←; en modo manga, la siguiente)", "Páginas", ["Left"], Repeats: true, ExternalId: "PREV_ACTION_Y"),
        new(Forward, "Avanzar: desplaza y, abajo del todo, pasa página", "Páginas", ["Space"], Repeats: true, ExternalId: "AUTO_SCROLL_FORWARD_ACTION_Y"),
        new(Back, "Retroceder: desplaza y, arriba del todo, vuelve", "Páginas", ["B"], Repeats: true, ExternalId: "AUTO_SCROLL_BACKWARD_ACTION_Y"),
        new(MoveDown, "Mover la vista hacia abajo", "Páginas", ["Down"], Repeats: true, ExternalId: "MOVE_DOWN_ACTION_Y"),
        new(MoveUp, "Mover la vista hacia arriba", "Páginas", ["Up"], Repeats: true, ExternalId: "MOVE_UP_ACTION_Y"),
        new(MoveLeft, "Mover la vista hacia la izquierda", "Páginas", [], Repeats: true, ExternalId: "MOVE_LEFT_ACTION_Y"),
        new(MoveRight, "Mover la vista hacia la derecha", "Páginas", [], Repeats: true, ExternalId: "MOVE_RIGHT_ACTION_Y"),
        new(ForwardHorizontal, "Avanzar en zigzag, primero en horizontal", "Páginas", [], Repeats: true, ExternalId: "AUTO_SCROLL_FORWARD_HORIZONTAL_FIRST_ACTION_Y"),
        new(BackHorizontal, "Retroceder en zigzag, primero en horizontal", "Páginas", [], Repeats: true, ExternalId: "AUTO_SCROLL_BACKWARD_HORIZONTAL_FIRST_ACTION_Y"),
        new(ForwardVertical, "Avanzar en zigzag, primero en vertical", "Páginas", [], Repeats: true, ExternalId: "AUTO_SCROLL_FORWARD_VERTICAL_FIRST_ACTION_Y"),
        new(BackVertical, "Retroceder en zigzag, primero en vertical", "Páginas", [], Repeats: true, ExternalId: "AUTO_SCROLL_BACKWARD_VERTICAL_FIRST_ACTION_Y"),
        new(Next, "Página siguiente (sin invertir en manga)", "Páginas", ["PageDown"], Repeats: true),
        new(Prev, "Página anterior (sin invertir en manga)", "Páginas", ["PageUp"], Repeats: true),
        new(First, "Primera página", "Páginas", ["Home"], ExternalId: "GO_TO_FIRST_PAGE_ACTION_Y"),
        new(Last, "Última página", "Páginas", ["End"], ExternalId: "GO_TO_LAST_PAGE_ACTION_Y"),
        new(GoTo, "Ir a página", "Páginas", ["G"], ExternalId: "GO_TO_PAGE_ACTION_Y"),
        new(Bookmark, "Poner o quitar un marcador", "Páginas", ["Ctrl+M"], ExternalId: "SET_BOOKMARK_ACTION_Y"),
        new(Bookmarks, "Ver los marcadores (y la información del cómic)", "Páginas", ["M"], ExternalId: "SHOW_BOOKMARKS_ACTION_Y"),
        new(OffsetLeft, "Desplazar la doble página a la izquierda", "Páginas", ["Ctrl+Shift+Left"], ExternalId: "OFFSET_DOUBLE_PAGE_TO_THE_LEFT_Y"),
        new(OffsetRight, "Desplazar la doble página a la derecha", "Páginas", ["Ctrl+Shift+Right"], ExternalId: "OFFSET_DOUBLE_PAGE_TO_THE_RIGHT_Y"),
        new(NextFile, "Cómic siguiente (archivo o capítulo)", "Archivos", ["Ctrl+Right"], ExternalId: "OPEN_NEXT_COMIC_ACTION_Y"),
        new(PrevFile, "Cómic anterior (archivo o capítulo)", "Archivos", ["Ctrl+Left"], ExternalId: "OPEN_PREVIOUS_COMIC_ACTION_Y"),
        new(Open, "Abrir un cómic", "Archivos", ["O"], ExternalId: "OPEN_ACTION_Y"),
        new(OpenFolder, "Abrir una carpeta de imágenes", "Archivos", ["Ctrl+O"], ExternalId: "OPEN_FOLDER_ACTION_Y"),
        new(Extract, "Extraer la página o las páginas a una carpeta", "Archivos", [], ExternalId: "EXTRACT_PAGES_ACTION_Y"),
        new(FitWidth, "Ajustar al ancho", "Vista", [], ExternalId: "ADJUST_WIDTH_Y"),
        new(FitHeight, "Ajustar al alto", "Vista", [], ExternalId: "ADJUST_HEIGHT_Y"),
        new(FitPage, "Ajustar a la página", "Vista", [], ExternalId: "FIT_TO_PAGE_ACTION_Y"),
        new(FitOriginal, "Tamaño original (1:1)", "Vista", ["W"], ExternalId: "ADJUST_TO_FULL_SIZE_ACTION_Y"),
        new(ToggleFit, "Alternar entre ajustar al ancho y al alto", "Vista", ["A"], ExternalId: "CHANGE_FIT_ACTION_Y"),
        new(ZoomIn, "Acercar", "Vista", ["+"], Repeats: true, ExternalId: "ZOOM_PLUS_ACTION_Y"),
        new(ZoomOut, "Alejar", "Vista", ["-"], Repeats: true, ExternalId: "ZOOM_MINUS_ACTION_Y"),
        new(ZoomReset, "Restablecer el zoom", "Vista", ["Ctrl+D0", "Ctrl+NumPad0"], ExternalId: "RESET_ZOOM_ACTION_Y"),
        new(Double, "Doble página", "Vista", ["D"], ExternalId: "DOUBLE_PAGE_ACTION_Y"),
        new(Manga, "Modo manga (derecha a izquierda)", "Vista", ["J"], ExternalId: "DOUBLE_MANGA_PAGE_ACTION_Y"),
        new(Rotate, "Girar a la derecha", "Vista", ["R"], ExternalId: "RIGHT_ROTATION_ACTION_Y"),
        new(RotateLeft, "Girar a la izquierda", "Vista", ["L"], ExternalId: "LEFT_ROTATION_ACTION_Y"),
        new(Continuous, "Desplazamiento continuo (activar o desactivar)", "Vista", [], ExternalId: "CONTINUOUS_SCROLL_ACTION_Y"),
        new(CycleMode, "Cambiar de modo (página, continuo, webtoon)", "Vista", ["V"]),
        new(Fullscreen, "Pantalla completa", "Vista", ["F"], ExternalId: "TOGGLE_FULL_SCREEN_ACTION_Y"),
        new(Bars, "Mostrar u ocultar las barras", "Vista", ["H"], ExternalId: "TOGGLE_TOOL_BARS_ACTION_Y"),
        new(Info, "Número de página y hora sobre la página", "Vista", ["I"], ExternalId: "SHOW_INFO_ACTION_Y"),
        new(Loupe, "Lupa", "Lupa", ["Z"], ExternalId: "SHOW_MAGNIFYING_GLASS_ACTION_Y"),
        new(LoupeBigger, "Agrandar la lupa", "Lupa", ["]"], Repeats: true, ExternalId: "SIZE_UP_MGLASS_ACTION_Y"),
        new(LoupeSmaller, "Achicar la lupa", "Lupa", ["["], Repeats: true, ExternalId: "SIZE_DOWN_MGLASS_ACTION_Y"),
        new(LoupeZoomIn, "Más aumento en la lupa", "Lupa", ["*"], Repeats: true, ExternalId: "ZOOM_IN_MGLASS_ACTION_Y"),
        new(LoupeZoomOut, "Menos aumento en la lupa", "Lupa", ["_"], Repeats: true, ExternalId: "ZOOM_OUT_MGLASS_ACTION_Y"),
        new(LoupeReset, "Restablecer la lupa", "Lupa", ["/"], ExternalId: "RESET_MGLASS_ACTION_Y"),
        new(ImageSettings, "Opciones: imagen, fondo, lupa y lector", "Herramientas", ["C"], ExternalId: "OPTIONS_ACTION_Y"),
        new(Flow, "Carrusel de páginas (miniaturas)", "Herramientas", ["S"], ExternalId: "SHOW_FLOW_ACTION_Y"),
        new(Crop, "Recortar los bordes blancos o negros", "Herramientas", ["X"]),
        new(AutoScroll, "Autodesplazamiento (continuo): iniciar o pausar", "Herramientas", ["P"]),
        new(Faster, "Autodesplazamiento más rápido", "Herramientas", ["Ctrl+Up"], Repeats: true),
        new(Slower, "Autodesplazamiento más lento", "Herramientas", ["Ctrl+Down"], Repeats: true),
        new(Help, "Ayuda y atajos de teclado", "Lector", ["F1", "?"], ExternalId: "HELP_ABOUT_ACTION_Y"),
        new(Close, "Cerrar paneles, salir de la pantalla completa o cerrar", "Lector", ["Escape"], ExternalId: "CLOSE_ACTION_Y"),
    ];

    /// <summary>
    /// Acciones importadas que en Koma son otra ya existente: «Mostrar los atajos» y «Editar los atajos» son la ayuda
    /// de Koma, que hace las dos cosas.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ExternalAliases { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SHOW_SHORCUTS_ACTION_Y"] = Help,
        ["SHOW_EDIT_SHORTCUTS_ACTION_Y"] = Help,
    };

    /// <summary>La acción de Koma de una acción importada (null si Koma no la tiene).</summary>
    public static string? FromExternalId(string name) =>
        All.FirstOrDefault(a => a.ExternalId == name)?.Id ?? ExternalAliases.GetValueOrDefault(name);

    private static readonly Dictionary<string, ReaderActionInfo> ById = All.ToDictionary(a => a.Id);

    public static ReaderActionInfo? Find(string id) => ById.GetValueOrDefault(id);
}

/// <summary>
/// Texto de una combinación de teclas: «Ctrl+Shift+B». El nombre de la tecla es el de WPF (enum Key), los modificadores
/// van siempre en el mismo orden (Ctrl, Alt, Shift) para poder compararlas como texto.
/// </summary>
public static class KeyGestureText
{
    private static readonly string[] ModifierOrder = ["Ctrl", "Alt", "Shift"];

    /// <summary>Teclas que solas son modificadores (no se pueden asignar).</summary>
    public static bool IsModifierKey(string key) =>
        key is "LeftCtrl" or "RightCtrl" or "LeftAlt" or "RightAlt" or "LeftShift" or "RightShift" or "LWin" or "RWin" or "System"
            or "None" or "ImeProcessed" or "DeadCharProcessed";

    public static string Combine(bool ctrl, bool alt, bool shift, string key)
    {
        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(key);
        return string.Join("+", parts);
    }

    /// <summary>
    /// Un signo solo («+», «]», «*»): se reconoce por el carácter escrito, no por la tecla.
    /// Las letras y las cifras van siempre por su tecla.
    /// </summary>
    public static bool IsCharacter(string gesture) =>
        gesture.Length == 1 && !char.IsLetterOrDigit(gesture[0]) && !char.IsWhiteSpace(gesture[0]) && !char.IsControl(gesture[0]);

    /// <summary>Forma canónica (o null si no es válida): modificadores en orden y sin repetir, y la tecla al final.</summary>
    public static string? Normalize(string? gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return null;
        if (IsCharacter(gesture)) return gesture;
        var parts = gesture.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var key = parts[^1];
        if (key.Length == 1 && char.IsAsciiLetter(key[0])) key = key.ToUpperInvariant(); // «b» es la tecla B
        // WPF tiene dos nombres para Av Pág y Re Pág (Next/PageDown, Prior/PageUp): se guarda siempre el mismo.
        key = key switch { "Next" => "PageDown", "Prior" => "PageUp", "Return" => "Enter", _ => key };
        if (IsModifierKey(key) || ModifierOrder.Contains(key, StringComparer.OrdinalIgnoreCase)) return null;
        var mods = parts[..^1].Select(m => m.ToLowerInvariant() switch
        {
            "ctrl" or "control" => "Ctrl",
            "alt" => "Alt",
            "shift" or "mayús" or "mayus" => "Shift",
            _ => null,
        }).ToList();
        if (mods.Any(m => m is null)) return null;
        return Combine(mods.Contains("Ctrl"), mods.Contains("Alt"), mods.Contains("Shift"), key);
    }

    /// <summary>La misma combinación sin Mayús (si la llevaba): «+» en un teclado inglés es Mayús + «=».</summary>
    public static string? WithoutShift(string gesture) =>
        gesture.Contains("Shift+", StringComparison.Ordinal) ? gesture.Replace("Shift+", "", StringComparison.Ordinal) : null;

    /// <summary>
    /// Texto para mostrar: «Ctrl + B», «Mayús + Espacio», «→». <paramref name="keyName"/> puede dar el carácter real de
    /// la tecla en el teclado del usuario (las Oem cambian de un idioma a otro).
    /// </summary>
    public static string Display(string gesture, Func<string, string?>? keyName = null)
    {
        if (IsCharacter(gesture)) return gesture == "-" ? "−" : gesture;
        var parts = gesture.Split('+');
        var key = parts[^1];
        var text = keyName?.Invoke(key) ?? KeyName(key);
        var mods = parts[..^1].Select(m => m switch { "Ctrl" => "Ctrl", "Alt" => "Alt", "Shift" => "Mayús", _ => m });
        // «?» ya es Mayús + la tecla: se muestra solo el signo.
        if (key is "OemQuestion" or "Oem4" && parts.Length == 2 && parts[0] == "Shift") return "?";
        return string.Join(" + ", mods.Append(text));
    }

    /// <summary>Nombre en español de las teclas con nombre (las letras y las F quedan como están).</summary>
    public static string KeyName(string key) => key switch
    {
        "Right" => "→",
        "Left" => "←",
        "Up" => "↑",
        "Down" => "↓",
        "Space" => "Espacio",
        "PageDown" or "Next" => "Av Pág",
        "PageUp" or "Prior" => "Re Pág",
        "Home" => "Inicio",
        "End" => "Fin",
        "Escape" => "Esc",
        "Return" or "Enter" => "Intro",
        "Back" => "Retroceso",
        "Delete" => "Supr",
        "Insert" => "Insert",
        "Tab" => "Tab",
        "OemPlus" => "+",
        "Add" => "+ (num.)",
        "OemMinus" => "−",
        "Subtract" => "− (num.)",
        "Multiply" => "* (num.)",
        "Divide" => "/ (num.)",
        "OemQuestion" => "?",
        "OemComma" => ",",
        "OemPeriod" => ".",
        _ when key.Length == 2 && key[0] == 'D' && char.IsDigit(key[1]) => key[1..],
        _ when key.StartsWith("NumPad", StringComparison.Ordinal) => key[6..] + " (num.)",
        _ => key,
    };
}

/// <summary>
/// Atajos del lector: las teclas de cada acción (las de fábrica más los cambios del usuario). Una tecla solo puede hacer
/// una acción: al dársela a otra, la pierde la que la tenía (<see cref="Assign"/> dice cuál). Se guardan solo los
/// cambios (<see cref="Overrides"/>), así las acciones nuevas de versiones futuras traen su tecla.
/// </summary>
public sealed class ShortcutMap
{
    private readonly Dictionary<string, List<string>> _keys = new(StringComparer.Ordinal);

    private ShortcutMap()
    {
        foreach (var a in ReaderActions.All) _keys[a.Id] = [.. a.Defaults];
    }

    public static ShortcutMap Default => new();

    /// <summary>
    /// Los de fábrica con los cambios guardados. Si un cambio usa una tecla que otra acción tiene de fábrica, gana el
    /// cambio (la otra la pierde); las acciones desconocidas y las teclas no válidas se ignoran.
    /// </summary>
    public static ShortcutMap FromOverrides(IReadOnlyDictionary<string, string[]>? overrides)
    {
        var map = new ShortcutMap();
        if (overrides is null) return map;
        foreach (var (action, gestures) in overrides.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            if (!map._keys.ContainsKey(action)) continue;
            map._keys[action] = [];
            foreach (var g in gestures ?? []) map.Assign(action, g);
        }
        return map;
    }

    public IReadOnlyList<string> KeysOf(string action) => _keys.TryGetValue(action, out var k) ? k : [];

    /// <summary>Acción de una combinación de teclas (null si ninguna la usa).</summary>
    public string? ActionOf(string gesture)
    {
        var g = KeyGestureText.Normalize(gesture);
        if (g is null) return null;
        foreach (var (action, keys) in _keys)
            if (keys.Contains(g, StringComparer.Ordinal)) return action;
        return null;
    }

    /// <summary>
    /// Acción para una pulsación: la combinación exacta o, si no la tiene nadie y llevaba Mayús, la misma sin Mayús
    /// (los signos que en otros teclados necesitan Mayús).
    /// </summary>
    public string? Resolve(string gesture) =>
        ActionOf(gesture) ?? (KeyGestureText.WithoutShift(gesture) is { } plain ? ActionOf(plain) : null);

    /// <summary>
    /// Da una tecla a una acción (como una más; con <paramref name="replacing"/>, en lugar de esa). Devuelve la acción que
    /// la tenía y la pierde (conflicto resuelto), o null.
    /// </summary>
    public string? Assign(string action, string gesture, string? replacing = null)
    {
        var g = KeyGestureText.Normalize(gesture);
        if (g is null || !_keys.TryGetValue(action, out var mine)) return null;
        string? loser = null;
        foreach (var (other, keys) in _keys)
        {
            if (other == action) continue;
            if (keys.Remove(g)) loser = other;
        }
        var at = replacing is null ? -1 : mine.IndexOf(replacing);
        if (mine.Contains(g, StringComparer.Ordinal))
        {
            if (at >= 0 && mine[at] != g) mine.RemoveAt(at);
        }
        else if (at >= 0) mine[at] = g;
        else mine.Add(g);
        return loser;
    }

    /// <summary>¿Quién usa ya esta tecla (sin contar <paramref name="except"/>)? Para avisar antes de cambiarla.</summary>
    public string? ConflictWith(string gesture, string except)
    {
        var owner = ActionOf(gesture);
        return owner == except ? null : owner;
    }

    public bool Remove(string action, string gesture) => _keys.TryGetValue(action, out var keys) && keys.Remove(gesture);

    /// <summary>Vuelve a las teclas de fábrica de una acción (y se las quita a quien se las hubiera quedado).</summary>
    public void Reset(string action)
    {
        if (ReaderActions.Find(action) is not { } info) return;
        _keys[action] = [];
        foreach (var g in info.Defaults) Assign(action, g);
    }

    /// <summary>Teclas que usan dos acciones a la vez (no debería haber: se resuelven al cargar y al asignar).</summary>
    public IReadOnlyList<(string Gesture, string[] Actions)> Conflicts() =>
        _keys.SelectMany(kv => kv.Value.Select(g => (Gesture: g, Action: kv.Key)))
            .GroupBy(x => x.Gesture)
            .Where(g => g.Count() > 1)
            .Select(g => (g.Key, g.Select(x => x.Action).ToArray()))
            .ToList();

    /// <summary>Lo que difiere de fábrica (lo que se guarda en la configuración).</summary>
    public Dictionary<string, string[]> Overrides()
    {
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var a in ReaderActions.All)
        {
            var keys = _keys[a.Id];
            if (!keys.SequenceEqual(a.Defaults, StringComparer.Ordinal)) result[a.Id] = [.. keys];
        }
        return result;
    }
}
