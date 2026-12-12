# Cambios de Koma

Cada versión sigue [SemVer](https://semver.org/lang/es/): `MAYOR.MENOR.PARCHE`. Mientras Koma esté en 0.x, cada versión menor junta
un grupo de mejoras y cada parche solo arregla errores. El plan hasta la 1.0 está en [.docs/versiones.md](.docs/versiones.md).

## [0.16.1] — 12-12-2026

### Arreglos
- **Lector dentro de Koma**: la barra vuelve a ser de una fila, con lo de siempre a la vista (cerrar, título, páginas,
  ajuste, doble página y sentido de lectura) y lo demás en «Más» (zoom, girar, lupa, lectura continua, miniaturas,
  marcadores, opciones y ayuda). Si la ventana es angosta, la barra se acorta sola en vez de partirse en filas.
- Mientras se lee dentro de Koma, el menú lateral se reduce a iconos para dejarle el ancho a la página, y vuelve como
  estaba al cerrar el lector.
- «Flow» ahora se llama «Miniaturas».
- **Series › Catálogo**: el desplegable de estado ya no aparece vacío (parte en «Todos los estados») y el buscador
  tiene su ancho y su texto de ayuda.
- **Series › Estadísticas**: las cifras de tiempo ya no se cortan.
- **Mi Biblioteca y Listas**: la fila de filtros queda ordenada: el sentido del orden es un botón con flecha, «Solo con
  pendientes» va al final y «Quitar filtros», junto al número de series.
- **Ficha de un manga sin fuente**: sin etiquetas vacías, sin los botones de descarga que no aplican, sin la cifra
  repetida de «en tu biblioteca» y sin la columna «Sin nombre» cuando ningún capítulo tiene nombre.
- **Barra de estado**: «Procesos» y «Memoria» pasaron a Sistema › Diagnóstico, que ahora muestra cada proceso de Koma
  con su memoria. El contrato entre procesos y el número de proceso también salieron de Acerca de › Detalles hacia ahí.
- **Inicio**: «Sin capítulos nuevos» lleva un visto en vez de la estrella de las novedades.

## [0.16.0] — 11-12-2026

### Cambios
- **Koma se actualiza solo**: en Ajustes › Acerca de, «Buscar actualizaciones» muestra la versión nueva y lo que trae, y
  «Descargar e instalar» la instala y vuelve a abrir Koma. Al iniciar, Koma busca una vez al día y avisa si hay una
  versión nueva (se puede desactivar con «Buscar al iniciar»).
- El instalador descargado se comprueba antes de ejecutarlo: tiene que ser el publicado y estar firmado por el mismo
  autor que la copia de Koma instalada.
- El desinstalador también va firmado, y con un certificado reconocido el menú de Windows 11 ya no pide permiso de
  administrador.
- Corregido: abierto «como administrador», Koma no podía conectarse con sus módulos.
- Las bibliotecas de terceros se reparten tal cual las publica su autor, con su firma (antes la perdían al compilar).
- Koma es software libre (licencia MIT): el código está en Koma-app, y Acerca de enlaza al código, la licencia y los
  avisos de terceros.

## [0.15.0] — 07-11-2026

### Cambios
- **Tus datos junto a tus mangas**: cada carpeta de la biblioteca tiene una carpeta oculta `.koma` con,
  por serie, lo leído, el estado, la nota, las etiquetas, los datos de AniList, la fuente y la carátula. Koma la pone
  al día cuando algo cambia y al arrancar.
- Al leer por primera vez una carpeta de serie (después de reinstalar, de empezar de cero, o en otro equipo), Koma
  recupera de ahí todo lo que no tenga. Lo que ya tiene manda.
- «Comparar con una fuente» también propone la ficha que recuerda `.koma`, aunque los archivos no lo digan.

## [0.14.0] — 06-11-2026

### Cambios
- **Capítulos incompletos a la vista**: los que tienen páginas de menos dicen «Incompleto» y cuántas tienen («20 de 25
  págs.»), con su color en la lista, los chips y la línea de la historia. Arriba de la lista, el resumen («6 capítulos
  incompletos: 152, 153…») y «Volver a bajarlos» si la serie tiene fuente.
- **Comparar con una fuente** (antes «Asociar…»), en la ficha de un manga copiado a mano: si sus archivos dicen de dónde
  son (si traen `chapter.json`, lo dicen), lo propone directo; si no, se elige la fuente (ZonaTMO, MangaDex…) y se
  busca la serie, o se pega la URL. Desde ahí la ficha compara capítulo por capítulo lo que hay en disco con lo que
  publica la fuente. Cada archivo se enlaza con el capítulo exacto del que salió.

### Arreglos
- Primera configuración: Koma ya no lee la carpeta de por defecto mientras se elige otra (quedaban en Mi Biblioteca
  series vacías de esa carpeta).
- Las series de la biblioteca que se quedan sin archivos y sin carpeta (se borró la carpeta o la biblioteca está en
  otro lado) se quitan solas. También las que ya habían quedado así.
- Un archivo recién copiado (un PDF, una página) ya no falla al abrirse si otro programa, como el antivirus, lo está
  revisando en ese instante: Koma espera un momento y lo vuelve a intentar.

## [0.13.0] — 06-11-2026

### Cambios
- **Primera configuración**: al abrir Koma por primera vez (o después de empezar de cero) se eligen la carpeta de Koma,
  las carpetas donde ya hay mangas o series (se leen donde están, sin moverlas), el tema y el estilo. «Saltar» deja lo
  de siempre; todo se cambia después en Ajustes. Quien ya usaba Koma no la ve al actualizar.
- **Empezar de cero** (Ajustes › Copias de seguridad): Koma se cierra, borra todo lo que guarda y vuelve a abrirse como
  recién instalado. Antes guarda, si se quiere, una copia de todo en un .zip en la carpeta de Koma. Los mangas, series y
  CBZ no se tocan.

## [0.12.0] — 06-11-2026

### Cambios
- **Estilos** en Ajustes › Apariencia: ocho combinaciones de fondo y color listas para elegir con un clic, del Koma de
  siempre a otras más vivas: Neón, Sangre, Tóxico, Volcán, Synthwave, Tormenta y Oro negro.
- **Fondo del tema oscuro**: Medianoche (el de siempre), Negro, Carbón o «Del acento», teñido del color elegido.
- **Ocho colores de acento nuevos**, saturados: Carmesí, Fuego, Oro, Tóxico, Neón, Eléctrico, Violeta y Magenta.
- **Color personalizado**: la muestra del arcoíris abre un selector (tono, saturación y brillo, también con el teclado) y
  acepta un código como #FF2D55. Se ve al momento mientras eliges.
- Con cualquier color, Koma ajusta el texto encima de los botones y los tonos de pulsar y de resaltar para que se lean
  bien en los dos temas.

### Arreglos
- Acentos Sakura y Turquesa en el tema claro: el botón pulsado tenía poco contraste con su texto.

## [0.11.0] — 03-11-2026

### Cambios
- **Capítulos más compactos**: cada capítulo ocupa una sola línea (número, nombre, páginas, estado y su botón), así caben
  muchos más a la vista. Las cabeceras de los tomos también son más bajas.
- **Cuánto llevas leído**: cada capítulo en disco tiene su barra con el porcentaje (llena si lo terminaste), y arriba
  de la lista una barra con lo leído de toda la serie («12 de 40 capítulos leídos · 31 %»).
- **La ficha se pone al día sola**: al cerrar el lector (o mientras lees en «Ventana aparte») se actualizan las barras,
  la página donde vas y «Continuar», sin recargar la ficha ni cerrar los tomos que tenías abiertos.
- **Modo cine desde la ficha de una serie**: el botón «Modo cine» entra con esa serie en la portada, lista para
  reproducir; al salir vuelves a la ficha.

### Arreglos
- Mangas de tu biblioteca (de carpeta) y capítulos agregados desde el equipo: su ficha ahora enlaza cada capítulo con su
  archivo. Antes no se podía marcarlos como leídos desde la ficha, no aparecía «Continuar» ni se veía hasta dónde los
  leíste.
- El nombre que le pones a un capítulo en «Editar páginas y nombre…» se ve en la lista (antes solo se guardaba en el
  archivo).
- Modo cine: al volver a entrar con otra serie en la portada ya no queda abierta la lista de episodios de la anterior.

## [0.10.0] — 03-11-2026

### Cambios
- **Capítulos de la ficha en lista**: cada capítulo en su fila, con su nombre, cuántas páginas tiene, hasta dónde lo leíste,
  su estado y el botón que toca (Leer, Seguir, Releer, Descargar o Agregar…). La cuadrícula de chips sigue a un clic.
- **Tomos desplegables**: cada tomo (o bloque de 10 capítulos) se abre y se cierra con un clic; con muchos tomos, al
  entrar se abre solo el del capítulo que toca. Lo que abras o cierres se recuerda. «Expandir todos» y «Contraer todos».
- **Agregar un capítulo desde el equipo**: si falta uno (o la fuente no lo tiene) y lo tienes guardado, «Agregar…» copia
  ese cómic (CBZ, CBR, 7z, PDF…) o esa carpeta de imágenes a la carpeta de la serie, con el nombre de capítulo de siempre.
- **Editar un capítulo** (menú ⋯ o clic derecho › «Editar páginas y nombre…»): las páginas con miniatura; quitar las de
  publicidad o créditos (se pueden restaurar) o eliminarlas del archivo, poner una imagen propia en una página que falta
  o cambiarla, agregar páginas, moverlas, darlo por completo y cambiar su número y su nombre.
- «Mandar a la papelera» un capítulo desde su menú.

## [0.9.2] — 03-11-2026

### Cambios
- **Buscar en el modo cine**: basta con empezar a escribir el nombre de una serie (o pulsar la lupa de arriba). Los
  resultados reemplazan a las filas y el primero sube a la portada; Enter lo elige, Retroceso borra y Esc vuelve a las
  filas. Busca en el título y en el original, sin importar mayúsculas ni tildes, y con varias palabras («black lag»).

### Arreglos
- Series › Catálogo: al buscar y quedar pocas series, sus carátulas ya no se estiran a todo el ancho; mantienen su tamaño.

## [0.9.1] — 03-11-2026

### Cambios
- Compresor › Revisar: los CBZ que están en carpetas se ven dentro de su carpeta, con su icono y cuántos tiene, y las
  carpetas se abren y se cierran con un clic (también las subcarpetas, como «Serie › Tomo 1»). Las que cierras siguen
  cerradas al volver a leer la lista; Anterior y Siguiente abren la carpeta a la que entran. «Expandir todas» y
  «Contraer todas» arriba de la lista.

### Arreglos
- Series: la primera reproducción de cada sesión tardaba 13–16 s en empezar (después, alrededor de 1 s), con cualquier
  serie. LibVLC cargaba sus más de 300 complementos cada vez que arrancaba; ahora usa su índice y carga solo los que
  necesita. El instalador lo trae hecho y, si falta, Koma lo crea solo.
- Compresor › Revisar: sin nada por revisar ya no se ve un editor vacío y desarmado detrás del aviso.

## [0.9.0] — 02-11-2026

### Cambios
- **Mi Biblioteca**: una sola vista para todos tus mangas, los que descargas de una página y los que tienes en carpetas.
  Ya no hay vistas «Series» y «Carpetas»: cada manga es una tarjeta con su ficha. Las dos cosas viven en la misma
  carpeta de la biblioteca.
- **Agregar desde el disco**: «Agregar carpeta…», «Agregar cómics…» o soltar carpetas y cómics sobre Mi Biblioteca los
  copia a la carpeta de la biblioteca (los originales no se tocan). Los cómics sueltos van a una carpeta con el nombre de
  su serie («Berserk - Cap 3.cbr» → «Berserk»). Aparecen solos con su ficha.
- **Carátulas de AniList** para los mangas que agregas tú: Koma busca la obra por el nombre de la carpeta y usa su
  carátula (y sus datos) en lugar de la primera página. «Buscar carátulas en AniList», en el menú ⋯, busca las que
  falten en toda la biblioteca.
- **CBR, RAR, 7z, CB7, TAR, ZIP y PDF** cuentan como capítulos de su serie, igual que los CBZ: tienen ficha, progreso y se
  abren en el lector. Quitar páginas, reordenarlas, optimizar o exportar sigue siendo solo para CBZ y carpetas.
- Listas se abre con el enlace de arriba de Mi Biblioteca; «Abrir en el Explorador» y «Abrir otro archivo…» están en el
  menú ⋯.

## [0.8.2] — 01-11-2026

### Cambios
- Modo cine › Episodios: cada tarjeta muestra un fotograma de su episodio en vez del fondo de la serie. Se saca del
  vídeo (hacia la cuarta parte, lejos del opening; si sale negro, más adelante) la primera vez que se abre la temporada,
  empezando por el episodio marcado, y queda en caché: después aparecen al instante. Si cambia el archivo, se saca otra.

## [0.8.1] — 01-11-2026

### Cambios
- Modo cine › Episodios en cuadrícula: tarjetas más chicas (miniatura con el número, nombre, duración y dos líneas de
  sinopsis), varias por fila; una temporada de 12–13 episodios entra en una pantalla. Las flechas se mueven por la
  cuadrícula y ↑ desde la primera fila sube a las temporadas, donde ←/→ cambian de temporada y ↓ vuelve.

## [0.8.0] — 01-11-2026

### Cambios
- **Modo cine: temporadas y episodios** como en las plataformas de video. «Episodios» en la portada abre la lista en la
  temporada del episodio que toca: cada episodio con su número, nombre, duración, fecha, sinopsis, lo visto y cuánto
  queda. ←/→ cambian de temporada, ↑/↓ de episodio y Enter (o un clic) lo reproduce ahí mismo. Al volver del vídeo la
  lista sigue donde estaba, al día; Esc vuelve a la portada.
- **Nombres de episodio de AniList**: el anime enlazado recibe los nombres de sus episodios (en inglés, los de las
  plataformas donde se emite) al enlazarlo y al actualizar la emisión. Solo donde seguía «Episodio 3»; los de TMDB o
  puestos a mano no se tocan.
- **Fondo de la serie** (la imagen ancha del modo cine): al enlazar un anime con AniList o buscar sus carátulas se usa su
  banner, si la serie no tenía fondo. En la ficha, «Cambiar fondo…» pone una imagen propia, que TMDB y AniList ya no
  cambian; «Quitar fondo propio» vuelve al de antes.

### Arreglos
- Al salir del modo cine podían quedar dibujados arriba a la derecha los botones de minimizar, maximizar y cerrar de
  Windows, encima de los de Koma. Ahora la barra se rehace en orden y la ventana se redibuja entera al salir.

## [0.7.1] — 01-11-2026

### Arreglos
- Modo cine: al volver al menú desde un vídeo se superponían cosas y Koma parecía congelado. Los mandos del vídeo (una
  ventana aparte que crea LibVLC) quedaban encima del menú, tapándolo y tragándose los clics; ahora el reproductor sale de la
  pantalla mientras estás en el menú y vuelve al seguir viendo. La foto del vídeo pausado se toma antes de pausar y sin
  trabar la pantalla.

## [0.7.0] — 01-11-2026

### Cambios
- **Modo cine con reproductor integrado**: el episodio se ve dentro del modo cine, a pantalla completa, como en una
  plataforma de video (sigue donde quedaste, siguiente episodio, audio y subtítulos). Con Esc (o «‹» arriba) vuelves al
  menú: el vídeo queda en pausa, difuminado detrás de las filas, y «Seguir viendo» (o Esc otra vez) lo retoma. Elegir
  otra serie cierra el vídeo anterior guardando dónde quedó; la ✕ sale del modo cine. La ficha de la serie sigue
  abriendo la ventana del reproductor.

## [0.6.3] — 01-11-2026

### Cambios
- Descargas › «Limpiar terminadas» también saca del detalle de cada cola los capítulos listos (y los que vayan
  terminando después), para ver solo lo que falta. Siguen contando en «X de N capítulos»; «Mostrar los listos» en el
  detalle los vuelve a mostrar.

## [0.6.2] — 01-11-2026

### Arreglos
- Descargas: el detalle desplegado de una cola sigue la descarga en vivo. La fila del capítulo en curso muestra la página
  por la que va; al terminar un capítulo o empezar otro se ponen al día los estados («Listo», «Descargando»), y el
  contador «X de N capítulos» sube con cada capítulo terminado. Antes el detalle quedaba como estaba al abrirlo.
- El registro del detalle muestra lo último (antes, con colas largas, salían las 30 líneas más viejas).

## [0.6.1] — 01-11-2026

### Arreglos
- AnimeBBG: los capítulos de acceso anticipado de pago («Capítulo bloqueado», se desbloquean con Créditos) ya no fallan
  con «no tiene páginas (¿cambió la web?)». La descarga avisa que está bloqueado y desde qué fecha queda libre («Libre el
  7 Nov»); desde ese día se puede reintentar.

## [0.6.0] — 01-11-2026

### Cambios
- **Una sola Biblioteca** en el menú de Manga, con dos vistas: **Series** (las fichas, antes «Mis series») y **Carpetas**
  (como en el Explorador, antes «Mi Biblioteca»). Se pasa de una a otra con el selector de arriba.
- **Cada manga tiene su ficha**: los que copias a mano (o de otro programa) reciben una «de tu biblioteca», con su portada
  (la primera página), sus capítulos y tu progreso. Se reconoce la carpeta de la serie aunque esté dentro de otra
  («Mangas › One Piece › Tomo 1»). Se puede apagar con «Crear fichas para los mangas que copies a mano»; las que ya
  existen se quedan.
- **Asociar…** en la ficha de un manga de tu biblioteca: la une a una serie que ya tienes o a la ficha de una fuente
  (pegando su URL). Desde entonces sus capítulos, y lo que copies a su carpeta, cuentan para esa serie, con sus capítulos
  por descargar y sus novedades. Si la serie de la fuente no descargó nada todavía, lo que descargue va a la misma
  carpeta. Se deshace con «Separar» en «Fusionar fuentes».
- Biblioteca › Carpetas: «Abrir la ficha» en el menú de cada carpeta o cómic.

## [0.5.0] — 01-11-2026

### Cambios
- **El lector se abre dentro de Koma**, en el panel central, con el menú a la vista. «Ventana aparte» sigue en su propia
  ventana en la misma página, y la pantalla completa (F) oculta el resto de Koma. Al cerrarlo vuelve a la pantalla de
  antes.
- **Catálogo de Series con clic derecho** sobre una serie: abrir la ficha, enlazarla con AniList, bajar su carátula de
  AniList, cambiarla, y bajar en lote las que faltan (todas o solo las que se ven con el filtro puesto).

### Arreglos
- Manga › Mi Biblioteca: un capítulo de la biblioteca abierto desde las carpetas ya no empieza en la portada: sigue en la
  página donde quedaste (también si lo leíste desde la ficha de la serie).
- Lector: al achicar la ventana, la página ajustada «a la página» ya no queda cortada abajo.

## [0.4.3] — 01-11-2026

### Cambios
- Compresor: al terminar, el pie muestra cuánto pesaban los originales y cuánto pesan ahora los CBZ («Pesaban 1,2 GB ·
  ahora pesan 640 MB · 47 % menos»).
- «Comprimir a CBZ» desde el clic derecho del Explorador ya no empieza solo: pregunta cómo comprimir (carpetas, nombre
  «Serie - Capítulo 001», WebP, compresión, dónde guardar y originales). Lo elegido queda para la próxima; con «Ahora no»
  queda en la lista sin empezar. Se puede dejar de preguntar desde el diálogo o en Comprimir › Desde el Explorador.

## [0.4.2] — 01-11-2026

### Cambios
- Ajustes › Procesos queda solo con la tabla de procesos y su actividad. Las explicaciones técnicas (supervisor,
  comunicación) y la prueba de resistencia con el módulo de prueba pasan a Sistema › Diagnóstico.

## [0.4.1] — 01-11-2026

### Cambios
- **Imagen en imagen** en el reproductor (botón o tecla P): el vídeo en una ventana pequeña siempre encima, que se arrastra
  y se agranda desde el borde. Doble clic, Esc o P la devuelven a su tamaño.
- **Traducir la sinopsis**: en las fichas de Series y Manga, una sinopsis en inglés (la de AniList) tiene «Traducir al
  español». Queda guardada y al actualizar los datos no vuelve la versión en inglés.

### Arreglos
- Reproductor: los mandos a veces no volvían al mover el ratón sobre el vídeo después de esconderse.
- Modo cine: al pasar el ratón por arriba o por los costados ya no aparece el botón de cerrar de Windows.

## [0.4.0] — 01-11-2026

### Cambios
- **Reproductor de Koma** para Series: sigue desde el minuto en que quedaste, marca el episodio como visto al pasar el
  90 %, ofrece el siguiente episodio y deja elegir audio y subtítulos. Pantalla completa y atajos de teclado. El
  reproductor externo sigue disponible en Series › Biblioteca de video.
- **Modo cine**: tus series a pantalla completa, con una portada grande y filas (Continuar viendo, Agregadas
  recientemente, Anime, Series, Por terminar, Pendientes). Se maneja con el teclado.
- **Carátulas**: «Cambiar carátula…» o soltar una imagen sobre el póster; las propias no se pisan al actualizar.
  El anime busca su carátula en AniList al crearse, y el Catálogo tiene «Buscar carátulas».
- **Tomos propios** en Manga: «Organizar tomos» en la ficha (rangos a mano, cada N capítulos o los tomos de la obra) y
  «Crear CBZ del tomo». El estante cuenta los tomos de cada serie.

### Arreglos
- Ajustes ya no se mueve al cambiar de sección: el título y las secciones quedan fijos y todas tienen el mismo ancho.

## [0.3.2] — 01-11-2026

### Arreglos
- MangaDex: una obra cuyos capítulos en español retiró la editorial ya no se agrega vacía («0 capítulos»); Koma avisa
  que fueron retirados y sugiere buscarla en otra fuente.

## [0.3.1] — 01-11-2026

### Arreglos
- Series › Biblioteca de video: después de escanear una biblioteca nueva, las series encontradas en tus carpetas salen arriba,
  con **Crear todas**. Antes quedaban al fondo, debajo de miles de vídeos para revisar, y había que aceptarlas una por una.
- «Para revisar» ya no lista los vídeos que van en una serie propuesta y muestra como máximo 100 a la vez.
- Catálogo vacío: avisa cuántas series encontró Koma en tus carpetas de video y lleva a crearlas (antes no mostraba
  ni el mensaje de «Todavía no hay series»).
- Koma reconoce más nombres de episodios de anime: «01 - Título», «01ª clase», «[Grupo] Serie 7», «Serie 105»,
  rangos «022-023» y «Especial - 01». En una biblioteca de prueba, los vídeos sin episodio bajaron de 994 a 52.
- Los títulos conservan el punto entre cifras («2.5 Jigen», no «2 5 Jigen»).

## [0.3.0] — 01-11-2026

### Cambios
- Menú ordenado en Manga, Series y Herramientas. Herramientas tiene dos submenús: **Compresor** (Comprimir, Revisar, Editor de CBZ)
  y **Descargas** (Añadir, Descargas, Explorar, Historial, Salud).
- **Mi Biblioteca** reemplaza al Lector: tus carpetas reales como en el Explorador (Mangas › serie › tomo › capítulo), con portadas,
  nueva carpeta, agregar cómics o carpetas, arrastrar y soltar, renombrar y mandar a la papelera. Listas aparece dentro.
- **Inicio** rediseñado con los colores de Koma: portada con resumen, Continuar leyendo con portadas, Novedades y Recientes
  (que salen del menú), Continuar viendo, Esta semana y una bienvenida para empezar de cero.
- **Descargas** más compacto; Explorar con un buscador y filtros claros (géneros como chips en vez de casillas).

### Arreglos
- Explorar y Añadir ahora muestran las portadas (se descargan por la red de cada fuente y quedan guardadas).

## [0.2.0] — 01-11-2026

### Cambios
- Koma es una aplicación independiente y usa solo sus propios datos: se quitaron el asistente de migración, la importación
  de datos y el modo «biblioteca en solo lectura» que existía solo para la migración.
  Al actualizar desde la 0.1.0, el instalador ofrece empezar de cero (borra los ajustes de Koma; nunca las carpetas de manga ni de series).
- Menú lateral con grupos desplegables (Manga, Lector, Series y Herramientas), cada uno con el símbolo de Koma en el color de su área.
- Compresor: la pantalla Comprimir tiene el diseño de siempre (pestañas, lista, opciones por secciones, panel «En vivo» y pie con «Crear CBZ»).
  Vuelven «Achicar PNG sin pérdida» y «Numerar páginas».
- Nueva pantalla Sistema › Preguntas frecuentes. Se quitaron de las pantallas las explicaciones técnicas que sobraban.
- El instalador muestra «Koma コマ» y ya no abre ventanas de consola; pide permiso de administrador solo para las tareas que lo necesitan.

### Arreglos
- Herramientas › Revisar: la lista de series no se podía desplazar. Tampoco las páginas del editor de CBZ.
- Los textos largos junto a una casilla se cortaban en vez de pasar a la línea siguiente.

## [0.1.0] — 01-11-2026

Primera versión instalable: Manga (11 fuentes, descargas, biblioteca y catálogo de capítulos), Series, Compresor, Lector,
Compartir (OPDS y lector web), menú del Explorador e instalador firmado.
