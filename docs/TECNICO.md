# Detalles técnicos de AireCast

## Consola

```bash
AireCast.Cli discover [segundos]
AireCast.Cli verify <nombre, id o dirección>
AireCast.Cli pair <nombre, id o dirección>
AireCast.Cli capture [--seconds 5] [--resolution 1080p] [--fps 30] [--source screen|test]
AireCast.Cli mirror <nombre, id o dirección> [--resolution 1080p] [--fps 30] [--source screen|test] [--no-audio] [--network normal|unstable]
```

## Requisitos

- **FFmpeg** con libx264: junto al ejecutable o en el PATH (en Windows también vale `winget install Gyan.FFmpeg`).
- **Linux**: `pactl` y `parec`, y en Wayland `xdg-desktop-portal` y GStreamer con `pipewiresrc`. En X11, `xrandr`.
- **Windows**: `audiocap.exe` junto al ejecutable para el audio. El build lo compila si falta (`audiocap.cs`, con el `csc.exe` que trae Windows) y lo copia al ejecutar y al publicar; también puedes compilarlo a mano con `npm run build:audiocap` (lo deja en `build/audiocap/`). Si no está, el duplicado avisa en el registro y la TV no recibe audio. Solo se compila en un Windows: un `publish.sh` desde Linux no lo incluye.

Las credenciales de emparejamiento y el permiso de captura de Wayland se guardan en `~/.config/AireCast/` en Linux y en `%APPDATA%\AireCast\` en Windows. Son claves de acceso a tus dispositivos: no las subas al repositorio.

## Cortafuegos

La TV abre conexiones hacia el PC: responde a la búsqueda (mDNS), consulta la hora durante el duplicado (NTP) y usa un canal de control del audio. AireCast siempre usa los mismos puertos (`Ports` en `AireCast.Core`), así que basta con abrir estos, y solo para la red local:

| Puerto | Para qué |
|---|---|
| 5353/udp | Respuestas a la búsqueda (mDNS) |
| 27450-27459/udp | Hora (NTP) y control del audio |

Cada uso toma el primer puerto libre del rango; si los diez estuvieran ocupados, usa uno aleatorio. En los comandos, cambia `192.168.1.0/24` por la red de tu casa.

**ufw** (Ubuntu, Mint):

```bash
sudo ufw allow from 192.168.1.0/24 to any port 5353 proto udp comment 'AireCast mDNS'
sudo ufw allow from 192.168.1.0/24 to any port 27450:27459 proto udp comment 'AireCast'
```

**firewalld** (Fedora). La zona `FedoraWorkstation` ya deja pasar los puertos 1025-65535, así que con ella solo falta el de mDNS; en zonas más cerradas hacen falta los dos:

```bash
sudo firewall-cmd --permanent --add-rich-rule='rule family=ipv4 source address=192.168.1.0/24 port port=5353 protocol=udp accept'
sudo firewall-cmd --permanent --add-rich-rule='rule family=ipv4 source address=192.168.1.0/24 port port=27450-27459 protocol=udp accept'
sudo firewall-cmd --reload
```

**Firewall de Windows** (PowerShell como administrador, con la red marcada como privada):

```powershell
New-NetFirewallRule -DisplayName "AireCast mDNS" -Direction Inbound -Protocol UDP -LocalPort 5353 -RemoteAddress LocalSubnet -Profile Private -Action Allow
New-NetFirewallRule -DisplayName "AireCast UDP" -Direction Inbound -Protocol UDP -LocalPort 27450-27459 -RemoteAddress LocalSubnet -Profile Private -Action Allow
```

## Resolución

Los Apple TV antiguos admiten hasta 1080p: la app solo les ofrece 720p y 1080p. Además no informan del tamaño de su pantalla y presentan la imagen sin escalar, así que se les pide ajustarla a 1280x720 (ver `LegacyDisplayWidth`); con la TV a 1080p la imagen podría verse más pequeña, sin haberlo comprobado.

## Red inestable

Con un Wi-Fi saturado o en 2,4 GHz, los paquetes de audio llegan tarde (se han medido picos de ~140 ms hasta el router) y la TV deja un hueco: el sonido se entrecorta. El audio sale con un margen de solo 25 ms, que la TV usa como búfer.

La opción **Red** de la app (o `--network unstable` en la consola) sube ese margen a 150 ms (`NetworkProfile.UnstableAudioMarginMs`) y retrasa el vídeo lo mismo, para que sigan sincronizados: la hora de cada fotograma se pospone la diferencia (125 ms con el margen normal de 25 ms).

- **«Buena» (por defecto) no cambia nada**: mismo margen, mismos mensajes y vídeo sin retraso. Solo «Inestable» tiene efecto, y se queda guardada la elección.
- **Solo en receptores con HomeKit** (Roku, Samsung, LG, Apple TV 4K…). Los Apple TV antiguos ya llevan su propio ajuste y no admiten más de ~100 ms de retraso en el vídeo, así que la opción se desactiva.
- **El coste es retraso**: ~150 ms más entre lo que haces y lo que ves y oyes en la TV. Para ver vídeo no se nota; para jugar, sí.
- **Se ha comprobado con el receptor simulado** (que se anuncia el margen mayor y que el fotograma lleva la hora retrasada), pero la sincronía con una TV real depende de que respete esa hora. Si con «Inestable» ves la imagen adelantada o atrasada respecto al sonido, el ajuste está en `UnstableAudioMarginMs`.

Aparte, el envío del audio pide a Windows un temporizador de 1 ms mientras dura la sesión (`TimerResolution`). Sin él, el hilo despierta cada ~15,6 ms y los paquetes de 8 ms salen de dos en dos; con él despierta cada ~2,6 ms y salen uno a uno. No añade retraso.

## Codificación

Al compartir, AireCast prueba los codificadores por hardware de FFmpeg y usa el primero que funcione: VAAPI y NVENC en Linux; NVENC, AMF y Quick Sync en Windows. Si ninguno funciona, usa x264. El método elegido aparece en **Ajustes → Registro técnico**, y **Codificar con la GPU** obliga a usar x264.

En Linux, el FFmpeg incluido en los paquetes es estático y no accede a la GPU: hace falta un `ffmpeg` del sistema y el driver VAAPI. En Fedora con gráfica AMD, ese driver es `mesa-va-drivers-freeworld`, de RPM Fusion.

El hardware gasta menos CPU pero más red que x264: su bitrate medio es el 60 % del tope.

## Cambios en plena transmisión

Los ajustes se pueden cambiar mientras se transmite. La resolución, los fps, la GPU y el modo (duplicar o ampliar) se aplican reiniciando solo la captura y el codificador: la conexión con la TV sigue abierta y recibe la configuración nueva del códec. La red se negocia al conectar, así que cambiarla reconecta automáticamente. En Android, la captura del sistema se conserva: un cambio de imagen redimensiona su pantalla virtual y una reconexión no vuelve a pedir permiso.

## Pantalla ampliada

Con **Ampliar**, la TV funciona como un monitor más del escritorio en lugar de una copia. Está disponible en Windows y en Linux con Wayland; en los demás sistemas la opción no aparece. El monitor virtual se crea con la resolución elegida (1080p si es «Nativa»). Al cambiar la resolución, los fps o la GPU en plena transmisión se conserva, con sus ventanas; al cambiar de modo o de red se vuelve a crear.

**Linux con Wayland**: hace falta que el portal de captura pueda crear monitores virtuales (GNOME y KDE recientes). Su permiso no se recuerda, porque restaurarlo en GNOME deja a PipeWire sin flujo, así que el escritorio puede volver a preguntar.

**Windows**: hace falta Parsec Virtual Display Driver. Si falta, al elegir **Ampliar** la app ofrece instalarlo con WinGet (`winget install Parsec.ParsecVDD --version 0.45.0.0`; pide administrador); también se puede instalar a mano desde [parsec-vdd](https://github.com/nomi-san/parsec-vdd). La versión está fijada en `ParsecDriverSetup.cs` porque es la probada: antes de subirla hay que probar «Ampliar» con la nueva. Es software propietario de Parsec, no se incluye con AireCast y no hace falta la app de Parsec. AireCast crea el monitor al compartir, pide a Windows que extienda el escritorio y lo quita al detener; si la app se cierra de golpe, el controlador lo retira solo. La interfaz con el controlador no es oficial, así que una versión nueva podría romperla.

Para probar la captura del monitor ampliado sin TV ni red:

```bash
dotnet run --project AireCast.Cli -c Release -- capture --extend --seconds 20
```

## Reconexión automática

Si la Wi-Fi o la TV se caen después de haber empezado a transmitir, AireCast reintenta conectar cada 3 segundos durante unos 2 minutos. Detecta la caída cuando un paquete de vídeo no sale en 6 segundos o la TV no acepta la conexión en 8. La captura se conserva entre reconexiones (también al cambiar la red): no se vuelve a pedir permiso ni se recrea el monitor virtual. Si es la TV la que cierra la conexión (por ejemplo, alguien detiene el duplicado con el mando), no se reconecta.

Si el sistema retira la captura (bloquear la pantalla en GNOME, o el aviso de administrador y el bloqueo en Windows), AireCast la reanuda durante unos 5 minutos; mientras, la TV conserva la última imagen.

## Compartir al abrir

AireCast recuerda la última TV en la que compartiste y la selecciona al abrir. Con **Ajustes → Compartir al abrir**, o desde el acceso directo **Compartir en la última TV** (menú de aplicaciones en Linux, menú Inicio en Windows; equivale a `AireCast.App --compartir`), empieza a compartir en cuanto la encuentra, sin esperar al final de la búsqueda; luego la búsqueda continúa para mostrar las demás TVs. Si esa TV necesita PIN y aún no está emparejada, se pide el PIN en lugar de compartir.

## Credenciales cifradas

Las claves de emparejamiento de `credentials.json` van cifradas (AES-256-GCM) con una clave maestra que guarda el llavero del sistema: el llavero de la sesión en Linux (GNOME Keyring, KWallet u oo7, por Secret Service), DPAPI en Windows (`credentials.key`, atado a tu usuario) y Android Keystore en Android. Copiar el archivo a otro equipo o usuario no sirve para emparejarse con tus TVs. Las entradas de versiones anteriores, sin cifrar, se cifran solas la primera vez que se leen. Si no hay llavero (por ejemplo, una sesión sin Secret Service), se guardan sin cifrar como antes.

Las versiones anteriores a la 0.9 no entienden el formato cifrado: si vuelves a una de ellas, borra `credentials.json` y empareja de nuevo.

## Idiomas

La app está en español, inglés y chino. Usa el idioma del sistema (en uno sin traducción, inglés) o el elegido en **Ajustes → Idioma**, que se aplica al volver a abrirla. Los textos están en `core/AireCast.Core/Localization/` (`es.json` es el original; `en.json` y `zh.json`, las traducciones): para añadir un idioma basta con otro archivo con las mismas claves y su entrada en `Texts.Languages`. Los mensajes internos de análisis de protocolos (DNS, plist, FairPlay) y la consola siguen en español.
