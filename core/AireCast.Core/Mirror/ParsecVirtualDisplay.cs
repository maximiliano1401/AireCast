// SPDX-License-Identifier: GPL-3.0-or-later
// La interfaz del controlador (identificadores y códigos de control) es la que documenta parsec-vdd,
// de Nguyen Duy: https://github.com/nomi-san/parsec-vdd (ver THIRD_PARTY_NOTICES.md).
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AireCast.Core.Mirror;

/// <summary>
/// Un monitor virtual de Windows, para la pantalla ampliada. Windows no permite crearlo sin un controlador:
/// se usa Parsec Virtual Display Driver, que no va con AireCast y se instala aparte. El monitor existe
/// mientras se le avisa; si la app se cierra de golpe, el controlador lo quita solo en un segundo.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ParsecVirtualDisplay : IAsyncDisposable
{
    /// <summary>El identificador de sus monitores.</summary>
    private const string HardwareId = "PSCCDD0";

    private const uint AddCode = 0x0022e004, RemoveCode = 0x0022a008, PingCode = 0x0022a00c;
    private const int MaxDisplays = 16;
    private const int Frequency = 60;

    // El controlador quita el monitor si pasa más de ~100 ms sin avisos.
    private static readonly TimeSpan PingInterval = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan ExtendAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AppearTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(3);

    private static readonly Guid AdapterInterface = new("00b41627-04c4-429e-a26e-0265cf50c8fa");

    private readonly SafeFileHandle _driver;
    private readonly ManualResetEventSlim _stop = new();
    private readonly Lock _control = new();
    private Thread? _ping;
    private int? _index;
    private DesktopMonitor? _monitor;

    private ParsecVirtualDisplay(SafeFileHandle driver) => _driver = driver;

    /// <summary>
    /// Dónde está ahora el monitor: su salida («\\.\DISPLAY2»), posición y tamaño. Se consulta cada vez porque
    /// se puede mover en la configuración de pantalla de Windows.
    /// </summary>
    /// <exception cref="IOException">Windows ya no lo tiene en el escritorio.</exception>
    internal DesktopMonitor Monitor => Current() ?? throw new IOException("El monitor virtual ha desaparecido");

    /// <summary>Si el controlador está instalado y activo.</summary>
    public static bool IsDriverAvailable() => DevicePath() is not null;

    /// <summary>Crea un monitor, lo pone ampliando el escritorio y le pide ese tamaño.</summary>
    /// <exception cref="IOException">Falta el controlador o no se pudo crear el monitor.</exception>
    public static async Task<ParsecVirtualDisplay> CreateAsync(int width, int height, CancellationToken ct)
    {
        string path = DevicePath() ?? throw new IOException("Falta el controlador Parsec Virtual Display Driver");
        SafeFileHandle driver = CreateFileW(path, 0xC0000000 /* leer y escribir */, 0x3 /* compartido */, IntPtr.Zero,
            3 /* ya existe */, 0xE0000080 /* superpuesto, sin búfer */, IntPtr.Zero);
        if (driver.IsInvalid)
        {
            driver.Dispose();
            throw new IOException($"No se pudo abrir el controlador del monitor virtual (error {Marshal.GetLastWin32Error()})");
        }

        var display = new ParsecVirtualDisplay(driver);
        try
        {
            await display.PlugAsync(width, height, ct);
            return display;
        }
        catch
        {
            await display.DisposeAsync();
            throw;
        }
    }

    private async Task PlugAsync(int width, int height, CancellationToken ct)
    {
        List<DesktopMonitor> before = WindowsDisplays.Monitors();
        int index = Control(AddCode);
        if (index is < 0 or >= MaxDisplays)
            throw new IOException("El controlador no pudo crear el monitor virtual");
        _index = index;
        _ping = new Thread(Ping) { IsBackground = true, Name = "Monitor virtual" };
        _ping.Start();

        // Windows puede estrenarlo duplicando la pantalla principal, o apagado: entonces se pide «Extender».
        bool extended = false;
        long start = Environment.TickCount64;
        while (_monitor is null)
        {
            TimeSpan waited = TimeSpan.FromMilliseconds(Environment.TickCount64 - start);
            if (waited > AppearTimeout)
                throw new IOException("Windows no ha ampliado el escritorio al monitor virtual");
            if (!extended && waited > ExtendAfter)
            {
                WindowsDisplays.Extend();
                extended = true;
            }
            await Task.Delay(Poll, ct);
            _monitor = WindowsDisplays.FindAdded(before, WindowsDisplays.Monitors(), HardwareId);
        }

        await ResizeAsync(width, height, ct);
    }

    /// <summary>
    /// Cambia la resolución sin quitar el monitor. Si no admite ese tamaño se queda con el que tenga: FFmpeg
    /// lo escala al elegido.
    /// </summary>
    internal async Task ResizeAsync(int width, int height, CancellationToken ct)
    {
        DesktopMonitor monitor = Monitor;
        if ((monitor.Width, monitor.Height) != (width, height)
            && WindowsDisplays.SetMode(monitor.Source, width, height, Frequency))
        {
            await WaitForAsync(() => Current() is { } now && (now.Width, now.Height) == (width, height), ct);
        }
    }

    private DesktopMonitor? Current() =>
        _monitor is null ? null : WindowsDisplays.Monitors().FirstOrDefault(monitor => monitor.Id == _monitor.Id);

    private static async Task WaitForAsync(Func<bool> done, CancellationToken ct)
    {
        long start = Environment.TickCount64;
        while (!done() && Environment.TickCount64 - start < ChangeTimeout.TotalMilliseconds)
            await Task.Delay(Poll, ct);
    }

    private void Ping()
    {
        while (!_stop.Wait(PingInterval))
            Control(PingCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (_driver.IsClosed)
            return;
        if (_index is { } index)
        {
            // El índice va en 16 bits big-endian.
            Control(RemoveCode, [(byte)(index >> 8), (byte)index]);
            // Al cambiar la imagen se crea otro enseguida: hay que esperar a que este se haya ido.
            if (_monitor is not null)
                await WaitForAsync(() => Current() is null, CancellationToken.None);
        }
        _stop.Set();
        _ping?.Join();
        _driver.Dispose();
        _stop.Dispose();
    }

    /// <summary>Una orden al controlador. Devuelve su respuesta, o -1 si falla.</summary>
    private int Control(uint code, byte[]? data = null)
    {
        const int InputSize = 32, ErrorPending = 997;
        lock (_control)
        {
            using var done = new ManualResetEvent(false);
            // La orden es asíncrona: los búferes tienen que quedarse quietos hasta que termine.
            IntPtr input = Marshal.AllocHGlobal(InputSize);
            IntPtr output = Marshal.AllocHGlobal(sizeof(int));
            IntPtr overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
            try
            {
                byte[] buffer = new byte[InputSize];
                data?.CopyTo(buffer, 0);
                Marshal.Copy(buffer, 0, input, InputSize);
                Marshal.WriteInt32(output, 0);
                Marshal.StructureToPtr(new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() }, overlapped, false);

                if (!DeviceIoControl(_driver, code, input, InputSize, output, sizeof(int), IntPtr.Zero, overlapped)
                    && Marshal.GetLastWin32Error() != ErrorPending)
                {
                    return -1;
                }
                if (!GetOverlappedResultEx(_driver, overlapped, out _, 5000, false))
                {
                    CancelIoEx(_driver, overlapped);
                    GetOverlappedResultEx(_driver, overlapped, out _, uint.MaxValue, false);
                    return -1;
                }
                return Marshal.ReadInt32(output);
            }
            finally
            {
                Marshal.FreeHGlobal(overlapped);
                Marshal.FreeHGlobal(output);
                Marshal.FreeHGlobal(input);
            }
        }
    }

    private static string? DevicePath()
    {
        Guid id = AdapterInterface;
        if (CM_Get_Device_Interface_List_SizeW(out int length, ref id, null, 0) != 0 || length <= 1)
            return null;
        char[] list = new char[length];
        if (CM_Get_Device_Interface_ListW(ref id, null, list, length, 0) != 0)
            return null;
        string first = new string(list).Split('\0')[0];
        return first.Length > 0 ? first : null;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out int length, ref Guid id, string? device, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid id, string? device, [Out] char[] list, int length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation,
        uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, IntPtr output,
        int outputSize, IntPtr returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResultEx(SafeFileHandle device, IntPtr overlapped, out int transferred,
        uint milliseconds, bool alertable);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle device, IntPtr overlapped);
}
