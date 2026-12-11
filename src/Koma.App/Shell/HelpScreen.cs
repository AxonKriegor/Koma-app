using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Koma.App.Shell;

/// <summary>Una pregunta frecuente: se despliega al hacer clic.</summary>
internal sealed partial class FaqItem(string question, string answer) : ObservableObject
{
    public string Question { get; } = question;
    public string Answer { get; } = answer;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [RelayCommand]
    private void Toggle() => IsOpen = !IsOpen;
}

internal sealed record FaqSection(string Title, IReadOnlyList<FaqItem> Items);

/// <summary>
/// Sistema › Preguntas frecuentes: lo que la interfaz no explica en cada pantalla (dónde se guarda todo, cómo traer lo que ya
/// tienes, qué hace cada herramienta, por qué hay varios Koma.exe). Texto fijo, sin nada técnico de más.
/// </summary>
internal sealed class HelpScreen
{
    public IReadOnlyList<FaqSection> Sections { get; } =
    [
        new("Primeros pasos",
        [
            new("¿Dónde guarda Koma mis mangas y series?",
                "En la carpeta de Koma, que por defecto es Documentos\\Koma: dentro quedan Manga, Series y las carpetas del Compresor. " +
                "Puedes cambiarla en Ajustes › Rutas, para todo junto o para cada cosa por separado."),
            new("¿Cómo agrego mangas que ya tengo?",
                "En Manga › Mi Biblioteca: «Agregar carpeta…», «Agregar cómics…» o suelta ahí las carpetas y los cómics (CBZ, CBR, RAR, 7z, ZIP o PDF). " +
                "Se copian a la carpeta de la biblioteca, la misma donde van los que descargas, y cada manga aparece con su ficha (capítulos y progreso) " +
                "y su carátula de AniList. Los cómics sueltos van a una carpeta con el nombre de su serie. Desde la ficha, «Asociar…» la une a una fuente. " +
                "Si prefieres no copiarlos, agrega la carpeta donde ya están en Ajustes › Rutas › Biblioteca de manga (carpetas adicionales)."),
            new("¿Y mis series o películas?",
                "Igual: en Ajustes › Rutas › Series / video eliges su carpeta o agregas las que ya tienes. Después, Series › Biblioteca de video las busca."),
            new("¿Qué es el modo cine?",
                "Tus series a pantalla completa, para elegir qué ver desde el sillón. Se abre con «Modo cine» en Series › Catálogo o en la ficha de una serie (entra con esa serie en la portada); " +
                "se maneja con las flechas, Enter y Esc. El episodio se ve ahí mismo: con Esc vuelves al menú y el vídeo queda en pausa, " +
                "difuminado detrás; «Seguir viendo» (o Esc otra vez) lo retoma, y la ✕ sale del modo cine. «Episodios» muestra las " +
                "temporadas y sus episodios en cuadrícula: las flechas se mueven por los episodios, ↑ desde la primera fila sube a " +
                "las temporadas (←/→ cambian) y Enter reproduce. Para buscar una serie basta con empezar a escribir su nombre (o la lupa " +
                "de arriba): los resultados reemplazan a las filas, Retroceso borra y Esc vuelve."),
            new("¿De dónde salen las imágenes de los episodios en el modo cine?",
                "Son un fotograma de cada vídeo, hacia la cuarta parte del episodio (lejos del opening). Koma las saca la primera " +
                "vez que abres «Episodios» de una temporada y las guarda en su caché (unos 15 KB cada una); tus vídeos solo se leen. " +
                "Si cambias el archivo de un episodio, se saca otra."),
            new("¿De dónde salen los nombres de los episodios?",
                "De TMDB en las series y, en el anime enlazado con AniList, de AniList (en inglés, como los dan las plataformas " +
                "donde se emite). Solo se ponen donde el episodio sigue como «Episodio 3»: uno que cambiaste a mano no se toca."),
            new("¿Koma recuerda en qué minuto dejé un episodio?",
                "Sí, si lo ves en el reproductor de Koma: sigue desde ahí la próxima vez y lo marca como visto al pasar el 90 %. " +
                "Si prefieres otro reproductor, elígelo en Series › Biblioteca de video; con él no se guarda el minuto."),
            new("¿Cómo cambio la carátula de una serie?",
                "En su ficha, con «Cambiar carátula…» o soltando una imagen sobre el póster, o con clic derecho sobre la serie en el Catálogo. " +
                "Ese menú también la enlaza con AniList y baja de ahí las carátulas que faltan, de una serie o de todas a la vez."),
            new("¿De dónde sale la carátula de un manga que agregué yo?",
                "De AniList: Koma busca la obra por el nombre de la carpeta en cuanto la agregas y usa su carátula; mientras tanto, o si no la encuentra, " +
                "la primera página. Si eligió otra obra, en la ficha está «Buscar metadatos» (y «Elegir otra coincidencia…»), o pon la tuya con «Portada propia…». " +
                "«Buscar carátulas en AniList», en el menú ⋯ de Mi Biblioteca, busca todas las que falten."),
            new("¿Y la imagen ancha de arriba en el modo cine?",
                "Es el fondo de la serie. Al enlazar un anime con AniList (o al buscar sus carátulas) se usa su banner; las series " +
                "de TMDB traen el suyo. Para poner otro, «Cambiar fondo…» en la ficha (una imagen ancha, por ejemplo de Fanart.tv o " +
                "TMDB); TMDB y AniList ya no lo cambian, y «Quitar fondo propio» vuelve al de antes."),
            new("¿Puedo ver un episodio en una ventana pequeña mientras hago otra cosa?",
                "Sí: en el reproductor, el botón de imagen en imagen o la tecla P. El vídeo queda en una ventana pequeña encima de todo; " +
                "se arrastra desde el vídeo, se agranda desde el borde y vuelve a su tamaño con doble clic, Esc o P."),
            new("La sinopsis está en inglés, ¿se puede traducir?",
                "Sí: debajo de la sinopsis aparece «Traducir al español». La traducción la hace el traductor de Google (solo se envía " +
                "el texto de la sinopsis) y queda guardada; al actualizar los datos no vuelve la versión en inglés."),
        ]),
        new("Leer",
        [
            new("¿Qué archivos abre el lector?",
                "CBZ, CBR, CB7, ZIP, RAR, 7z, PDF y carpetas con imágenes: desde la ficha de una serie en Mi Biblioteca, con doble clic si asociaste " +
                "los archivos al instalar, o con «Abrir otro archivo…» (menú ⋯ de Mi Biblioteca) uno que no quieras agregar. Quitar páginas, " +
                "reordenarlas o exportar solo se hace en CBZ y carpetas; los demás se pasan a CBZ con el Compresor."),
            new("¿Puedo leer en una ventana aparte?",
                "Sí. El lector se abre dentro de Koma; con «Ventana aparte» sigue en su propia ventana, en la misma página. La pantalla completa (F) " +
                "oculta el resto de Koma."),
            new("¿Cómo arreglo un capítulo (páginas de más, que faltan o su nombre)?",
                "En la ficha de la serie, menú ⋯ del capítulo › «Editar páginas y nombre…». Ahí eliges páginas y las quitas (publicidad, " +
                "créditos; se pueden restaurar) o las eliminas del archivo, pones una imagen tuya en la que falta, agregas páginas o las " +
                "mueves, y cambias su número y su nombre. Cada cambio se guarda al momento. Funciona con CBZ y carpetas; los demás " +
                "formatos se pasan a CBZ con el Compresor."),
            new("¿Y si me falta un capítulo que tengo guardado?",
                "En la ficha, «Agregar…» en ese capítulo (o «Agregar capítulo desde el equipo…» arriba de la lista): eliges el cómic o la " +
                "carpeta con sus páginas y se copia a la carpeta de la serie, con el nombre de capítulo de siempre. El original no se toca."),
            new("¿Cómo sé qué capítulos me faltan o están incompletos?",
                "En la ficha de la serie, «Capítulos». Los que tienen páginas de menos dicen «Incompleto» y cuántas tienen (por ejemplo «20 de 25 págs.»), " +
                "y arriba de la lista está el resumen. Si el manga lo copiaste de otra carpeta, Koma todavía no sabe de qué fuente es: usa «Comparar con " +
                "una fuente…». Si sus archivos lo dicen (los capítulos descargados lo dicen) te lo propone directo; si no, eliges la fuente " +
                "(ZonaTMO, MangaDex…) y buscas la serie. Desde ahí la lista compara capítulo por capítulo: lo que está en disco, lo incompleto y lo " +
                "que falta, y puedes bajarlo. Si la fuente entrega una página rota, volver a bajarla no la arregla: prueba otra versión del capítulo."),
            new("¿Puedo armar mis propios tomos?",
                "Sí: en la ficha de la serie, «Organizar tomos». Puedes escribir los rangos, repartir cada N capítulos o partir de los tomos de la obra. " +
                "Cada tomo tiene «Crear CBZ del tomo», que junta sus capítulos en un solo archivo sin tocar los originales."),
            new("¿Dónde sigo lo que estaba leyendo?",
                "En Inicio, que junta lo último que leíste: capítulos de la biblioteca y archivos sueltos. Cada uno sigue en la página donde lo dejaste."),
        ]),
        new("Herramientas",
        [
            new("¿Qué hace el Compresor?",
                "Convierte carpetas con imágenes, ZIP, RAR, 7z o PDF en CBZ, y puede pasar las páginas a WebP para que ocupen bastante menos."),
            new("¿Qué son «Por revisar» y «Listos»?",
                "Lo que sale del Compresor queda en «Por revisar». En Herramientas › Revisar lo miras, corriges el nombre, las páginas o los datos, " +
                "y «Listo» lo pasa a «Listos»."),
            new("¿Puedo usarlo desde el Explorador de Windows?",
                "Sí, si elegiste el menú al instalar: clic derecho sobre una carpeta o un archivo y busca Koma. Con «Comprimir a CBZ», " +
                "Koma pregunta antes cómo comprimir; si prefieres que use siempre las mismas opciones, desmarca «Preguntar siempre»."),
        ]),
        new("Compartir",
        [
            new("¿Cómo leo en el móvil o la tablet?",
                "En Sistema › Compartir: ponle un PIN, enciéndelo y abre en el móvil la dirección que aparece. Los dos tienen que estar en la misma red Wi-Fi. " +
                "También sirve cualquier lector compatible con OPDS."),
        ]),
        new("Sistema",
        [
            new("¿Por qué veo varios Koma.exe en el Administrador de tareas?",
                "Cada parte de Koma (Manga, Series, el Compresor, Compartir y cada ventana del lector) trabaja por separado: así aprovecha mejor el equipo " +
                "y, si una falla, las demás siguen. Las que no usas se cierran solas al rato. Ajustes › Procesos muestra cuáles están en marcha."),
            new("¿Cómo cambio los colores de Koma?",
                "En Ajustes › Apariencia. Un «Estilo» cambia de una vez el fondo y el color (Neón, Sangre, Tóxico…). También puedes elegirlos por separado: " +
                "el «Fondo» (Medianoche, Negro, Carbón o teñido del color elegido; solo en el tema oscuro) y el «Color de acento». La última muestra, la del " +
                "arcoíris, es «Personalizado»: abre un selector donde eliges cualquier color, o escribes su código (por ejemplo #FF2D55). Koma ajusta lo " +
                "justo el texto y los tonos para que todo se siga leyendo bien."),
            new("¿Dónde están mis ajustes y las copias de seguridad?",
                "Los ajustes y el registro de lo que lees y ves están en %LOCALAPPDATA%\\Koma. Koma hace copias automáticas; las ves y restauras en Sistema › Copias."),
            new("¿Qué es la carpeta .koma de mi biblioteca?",
                "Es una carpeta oculta que Koma crea en cada carpeta de tu biblioteca de manga. Guarda, por cada serie, lo que " +
                "leíste, su estado, tu nota y tus etiquetas, sus datos de AniList, de qué fuente es y su carátula. Si reinstalas Koma, empiezas de " +
                "cero o usas la misma carpeta en otro equipo, al leerla Koma recupera todo eso solo. Lo que ya tenga Koma manda: solo completa lo " +
                "que falta. No la borres si quieres conservar esos datos."),
            new("¿Cómo dejo Koma como recién instalado?",
                "En Ajustes › Copias de seguridad › Empezar de cero. Koma se cierra, borra todo lo que guarda (ajustes, lo que sabe de tu biblioteca, lo que " +
                "leíste y viste, las claves y las copias) y vuelve a abrirse con la primera configuración, donde eliges tus carpetas. Antes puede guardar " +
                "una copia de todo en un .zip dentro de tu carpeta de Koma; para volver atrás, cierra Koma y descomprímela en %LOCALAPPDATA%\\Koma. " +
                "Tus mangas, series y CBZ no se tocan: Koma los vuelve a leer, y lo que leíste de cada manga vuelve desde su carpeta .koma."),
            new("Algo no funciona, ¿qué hago?",
                "Abre Sistema › Diagnóstico: muestra el estado de cada parte y arma un informe con los registros para revisar qué pasó."),
            new("¿Qué versión tengo y cómo actualizo?",
                "La versión está abajo a la derecha y en Ajustes › Acerca de. Ahí mismo, «Buscar actualizaciones» te muestra si hay una versión " +
                "nueva y qué trae; «Descargar e instalar» la instala y vuelve a abrir Koma, sin tocar tus datos. Además, al iniciar Koma busca " +
                "una vez al día y te avisa (puedes desactivarlo con «Buscar al iniciar»). Antes de instalar, Koma comprueba que el instalador " +
                "sea el publicado y esté firmado por el mismo autor; si no, lo borra y no lo ejecuta."),
            new("¿Desinstalar Koma borra mis mangas?",
                "No. Se quita el programa y te pregunta si también quieres borrar sus ajustes; tus carpetas de manga, series y CBZ nunca se tocan."),
        ]),
    ];
}
