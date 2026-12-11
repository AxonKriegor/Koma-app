# Koma コマ

Manga, series, lector y herramientas en una sola aplicación para Windows.

コマ es la viñeta del manga y el fotograma del anime. Koma descarga, organiza, lee, comprime y sigue tu manga, anime y
series, con un solo instalador, una sola carpeta de datos y una sola interfaz.

**Descargar:** las versiones firmadas están en [Koma-releases](https://github.com/AxonKriegor/Koma-releases/releases).
Una vez instalado, Koma se actualiza solo desde Ajustes › Acerca de.

## Qué hace

- **Manga:** fuentes web configurables, colas de descarga, biblioteca en disco (CBZ con `chapter.json`), novedades,
  capítulos que faltan o están incompletos, y salud de la biblioteca.
- **Lector:** CBZ, CBR, CB7, CBT, PDF y carpetas de imágenes, también de fuera de la biblioteca. Modo manga, doble
  página, lupa, filtros de imagen y teclas configurables.
- **Series:** catálogo y seguimiento de anime y series con AniList y TMDB, historial, calendario, estadísticas y un
  reproductor integrado que recuerda en qué minuto quedaste.
- **Compresor:** convierte carpetas, imágenes, ZIP, RAR, 7z, TAR y PDF a CBZ verificado, optimiza páginas y edita CBZ
  y ComicInfo.
- **Compartir:** catálogo OPDS y lector web en tu red local, con PIN.

Los datos de Koma quedan en tu equipo (`%LOCALAPPDATA%\Koma` y una carpeta oculta `.koma` en tu biblioteca). Koma no
envía nada a internet salvo las consultas a las fuentes y servicios de metadatos que uses y la búsqueda de
actualizaciones.

## Compilar

Requisitos: Windows 10 1809 o posterior (x64) y el SDK de .NET 10.

```
dotnet build Koma.slnx -c Release
dotnet run --project src/Koma.App
```

Para armar el instalador firmado (Inno Setup 6 y un certificado de firma de código): `scripts\publish.ps1`.

## Estructura

- `src/Koma.App`: la aplicación (ventana principal, ajustes, menú del Explorador, actualizaciones).
- `src/Koma.*`: bibliotecas comunes (datos, red, formatos, CBZ, interfaz, servidor de Compartir…).
- `src/Modules/*`: los módulos; cada uno corre en su propio proceso y habla con la ventana por JSON-RPC.
- `installer/`: el instalador (Inno Setup) y el paquete del menú de Windows 11.

## Licencia

Koma © 2026 Axon Kriegor, con [licencia MIT](LICENSE). Los componentes de terceros y sus licencias están en
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

Desarrollada por Axon Kriegor.
