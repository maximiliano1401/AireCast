// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AireCast.Ui;

namespace AireCast.App;

/// <summary>
/// Instala en Windows el controlador de monitor virtual con WinGet, que lo descarga de Parsec y comprueba que
/// es el archivo publicado. Sin WinGet, abre la página desde la que instalarlo a mano.
/// </summary>
internal sealed class ParsecDriverSetup : IExtendSetup
{
    private const string Package = "Parsec.ParsecVDD";

    // La versión probada con AireCast. La interfaz del controlador no es oficial: antes de subirla, probar
    // «Ampliar» con la nueva.
    private const string Version = "0.45.0.0";
    private const string ManualPage = "https://github.com/nomi-san/parsec-vdd";

    public string Explanation =>
        "Para ampliar, Windows necesita un controlador de monitor virtual. Es de Parsec (software propietario), se instala una sola vez y Windows pedirá permiso de administrador. Al instalarlo aceptas sus condiciones.";

    public Uri Terms { get; } = new("https://parsec.app/terms");

    public async Task InstallAsync(Action<string> log, CancellationToken ct)
    {
        // El alias de WinGet, por su ruta: así no se ejecuta otro «winget» que haya por el camino.
        string winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "winget.exe");
        var info = new ProcessStartInfo(winget)
        {
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string argument in new[] { "install", "--id", Package, "--exact", "--version", Version, "--source", "winget",
            "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" })
        {
            info.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new IOException("No se pudo iniciar WinGet");
        }
        catch (Win32Exception)
        {
            Process.Start(new ProcessStartInfo(ManualPage) { UseShellExecute = true })?.Dispose();
            throw new IOException("No se encontró WinGet: instálalo desde la página que se ha abierto");
        }

        // Si se cierra AireCast no se mata el instalador: un controlador a medias es peor.
        using (process)
        {
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                // Las barras de progreso no aportan nada al registro.
                if (line.Any(char.IsLetter))
                    log($"WinGet: {line.Trim()}");
            }
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
                throw new IOException($"WinGet no instaló el controlador (código 0x{process.ExitCode:X8}). El detalle está en el registro");
        }
    }
}
