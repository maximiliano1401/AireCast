<p align="center"><img src="assets/logo-256.png" alt="AireCast" width="128"></p>

<h1 align="center">AireCast</h1>

<p align="center"><b>Español</b> · <a href="README.en.md">English</a></p>

Duplica la pantalla de tu PC o tu teléfono en televisores y receptores AirPlay, con audio, o usa la TV como un segundo monitor. Funciona en Windows, Linux y Android, y está disponible en español, inglés y chino.

Probado en Windows 11, Fedora y Linux Mint, con Apple TV 3, Apple TV 4K y Roku.

<p align="center">
  <img src="assets/screenshots/main-es.png" alt="Pantalla principal" width="30%">
  <img src="assets/screenshots/settings-es.png" alt="Ajustes" width="30%">
  <img src="assets/screenshots/sharing-es.png" alt="Compartiendo en modo oscuro" width="30%">
</p>

## Funciones

- **Duplicar o ampliar:** copia tu pantalla en la TV, o úsala como un monitor más. El modo se puede cambiar mientras transmites.
- **Ajustes en vivo:** la resolución, los fps, la red y la GPU se aplican sin desconectar.
- **Codificación por GPU** (VAAPI, NVENC, AMF, Quick Sync) cuando está disponible, con x264 como respaldo.
- **Reconexión automática** si se cae la Wi-Fi o la TV.
- **Compartir con un toque:** recuerda la última TV y puede empezar a transmitir nada más abrir la app.
- **Emparejamientos cifrados** con el llavero del sistema.
- **Compatible con receptores AirPlay 1 y 2:** con PIN, sin PIN o con contraseña.

## Instalar

Descarga el instalador para tu sistema desde [Releases](../../releases/latest):

| Sistema | Archivo |
|---|---|
| Windows | `AireCast-<versión>-Setup.exe` |
| Fedora | `airecast-<versión>.x86_64.rpm` |
| Ubuntu, Mint, Debian | `airecast_<versión>_amd64.deb` |
| Otras distribuciones | `AireCast-<versión>-x86_64.AppImage` |
| Android 10 o superior | `AireCast-<versión>.apk` |

Si no aparecen dispositivos, revisa el [cortafuegos](docs/TECNICO.md#cortafuegos).

## Usar

1. Abre AireCast y elige tu TV. Si pide PIN, escribe el que muestra.
2. Pulsa **Compartir pantalla**.

En **Ajustes** (el engranaje) están la resolución, los fotogramas por segundo, la red, la GPU, el idioma y **Compartir al abrir**, que empieza a transmitir en la última TV en cuanto la encuentra. En PC también tienes el acceso directo **Compartir en la última TV**: en Linux, con clic derecho en el icono de AireCast; en Windows, en el menú Inicio.

**Ampliar** usa la TV como un segundo monitor:
- **Linux:** funciona directamente con Wayland (GNOME o KDE).
- **Windows:** necesita un [controlador de monitor virtual](docs/TECNICO.md#pantalla-ampliada) de terceros; la app ofrece instalarlo.

**GPU en Linux:** hace falta el `ffmpeg` del sistema y el driver VAAPI de tu gráfica, porque el FFmpeg incluido no accede a la GPU. En Fedora con gráfica AMD, ese driver es `mesa-va-drivers-freeworld`, de RPM Fusion. Sin ellos, AireCast codifica con el procesador.

## Desarrollar

Necesitas el SDK de .NET 10. Desde `core/`:

```bash
dotnet test                        # pruebas
dotnet run --project AireCast.App  # la app de escritorio
```

La app de Android no está en la solución principal, porque necesita la carga de trabajo de Android y el JDK 17:

```bash
dotnet workload install android
dotnet build AireCast.Android -c Release -t:Install \
    -p:AndroidSdkDirectory=$HOME/Android/Sdk -p:JavaSdkDirectory=<ruta del JDK 17>
```

Más detalles en [docs/TECNICO.md](docs/TECNICO.md). La versión anterior, con Electron y Python, está en la rama `legacy`.

## Licencia

AireCast se distribuye bajo la [GPL-3.0-or-later](LICENSE). Agradecimientos y licencias de terceros en [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

AireCast no está afiliado a Apple Inc. AirPlay y Apple TV son marcas de Apple Inc.
