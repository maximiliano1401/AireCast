// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace AireCast.Core.Mirror;

/// <summary>
/// Un monitor de Windows: <paramref name="Source"/> es su salida («\\.\DISPLAY2») y <paramref name="Id"/> lo
/// distingue de los demás. La posición y el tamaño van en píxeles reales, sin la escala de Windows.
/// </summary>
internal sealed record DesktopMonitor(string Source, string Id, int X, int Y, int Width, int Height);

/// <summary>Los monitores de Windows: cuáles hay, cómo ampliar a uno nuevo y qué salida de DXGI es cada uno.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsDisplays
{
    // DISPLAY_DEVICEW y DEVMODEW se manejan como bloques de bytes: solo interesan unos pocos campos.
    private const int DisplayDeviceSize = 840, DisplayNameOffset = 4, DisplayFlagsOffset = 324, DisplayIdOffset = 328;
    private const int DevModeSize = 220, SizeOffset = 68, FieldsOffset = 72, XOffset = 76, YOffset = 80;
    private const int WidthOffset = 172, HeightOffset = 176, FrequencyOffset = 184;

    private const int Active = 0x1; // salida unida al escritorio, o monitor activo
    private const uint DeviceInterfaceName = 0x1;
    private const int CurrentSettings = -1;
    private const int WidthHeightFrequency = 0x80000 | 0x100000 | 0x400000;
    private const uint ExtendTopology = 0x4, ApplyTopology = 0x80;

    /// <summary>Los monitores que ahora muestran parte del escritorio. Dos con la misma salida están duplicados.</summary>
    public static List<DesktopMonitor> Monitors()
    {
        var monitors = new List<DesktopMonitor>();
        byte[] source = new byte[DisplayDeviceSize], monitor = new byte[DisplayDeviceSize], mode = NewDevMode();
        for (uint i = 0; Read(null, i, source, 0); i++)
        {
            string name = Text(source, DisplayNameOffset, 32);
            if ((Int(source, DisplayFlagsOffset) & Active) == 0 || !EnumDisplaySettingsExW(name, CurrentSettings, mode, 0))
                continue;
            for (uint j = 0; Read(name, j, monitor, DeviceInterfaceName); j++)
            {
                if ((Int(monitor, DisplayFlagsOffset) & Active) != 0)
                    monitors.Add(new DesktopMonitor(name, Text(monitor, DisplayIdOffset, 128),
                        Int(mode, XOffset), Int(mode, YOffset), Int(mode, WidthOffset), Int(mode, HeightOffset)));
            }
        }
        return monitors;
    }

    /// <summary>
    /// El monitor de <paramref name="hardwareId"/> que ha aparecido desde <paramref name="before"/> y amplía el
    /// escritorio. Null si aún no está, si Windows lo ha puesto duplicando a otro o si ha apagado alguno de los
    /// que había («Solo segunda pantalla»).
    /// </summary>
    public static DesktopMonitor? FindAdded(IReadOnlyList<DesktopMonitor> before, IReadOnlyList<DesktopMonitor> now, string hardwareId) =>
        before.Any(old => now.All(monitor => monitor.Id != old.Id))
            ? null
            : now.FirstOrDefault(monitor => monitor.Id.Contains(hardwareId, StringComparison.OrdinalIgnoreCase)
                && before.All(old => old.Id != monitor.Id)
                && now.Count(other => other.Source == monitor.Source) == 1);

    /// <summary>Lo mismo que «Extender» en Win+P.</summary>
    public static void Extend() => SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, ExtendTopology | ApplyTopology);

    /// <summary>Cambia la resolución de una salida, sin guardarla. False si no la admite.</summary>
    public static bool SetMode(string source, int width, int height, int frequency)
    {
        byte[] mode = NewDevMode();
        BinaryPrimitives.WriteInt32LittleEndian(mode.AsSpan(FieldsOffset), WidthHeightFrequency);
        BinaryPrimitives.WriteInt32LittleEndian(mode.AsSpan(WidthOffset), width);
        BinaryPrimitives.WriteInt32LittleEndian(mode.AsSpan(HeightOffset), height);
        BinaryPrimitives.WriteInt32LittleEndian(mode.AsSpan(FrequencyOffset), frequency);
        return ChangeDisplaySettingsExW(source, mode, IntPtr.Zero, 0, IntPtr.Zero) == 0;
    }

    /// <summary>
    /// El número de esa salida para ddagrab, que captura las de la primera gráfica. Null si no es de ella.
    /// </summary>
    public static int? DxgiOutputIndex(string source)
    {
        var factoryId = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        if (CreateDXGIFactory1(ref factoryId, out IntPtr factory) < 0)
            return null;
        IntPtr adapter = IntPtr.Zero;
        IntPtr description = Marshal.AllocHGlobal(96); // DXGI_OUTPUT_DESC: empieza por el nombre de la salida
        try
        {
            if (Method<EnumChild>(factory, 12)(factory, 0, out adapter) < 0) // EnumAdapters1
                return null;
            for (int i = 0; Method<EnumChild>(adapter, 7)(adapter, (uint)i, out IntPtr output) >= 0; i++) // EnumOutputs
            {
                try
                {
                    if (Method<GetDescription>(output, 7)(output, description) >= 0 && Marshal.PtrToStringUni(description) == source)
                        return i;
                }
                finally
                {
                    Marshal.Release(output);
                }
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(description);
            if (adapter != IntPtr.Zero)
                Marshal.Release(adapter);
            Marshal.Release(factory);
        }
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private static bool Read(string? device, uint index, byte[] info, uint flags)
    {
        Array.Clear(info);
        BinaryPrimitives.WriteInt32LittleEndian(info, DisplayDeviceSize);
        return EnumDisplayDevicesW(device, index, info, flags);
    }

    private static byte[] NewDevMode()
    {
        byte[] mode = new byte[DevModeSize];
        BinaryPrimitives.WriteInt16LittleEndian(mode.AsSpan(SizeOffset), DevModeSize);
        return mode;
    }

    private static int Int(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));

    private static string Text(byte[] data, int offset, int characters) =>
        Encoding.Unicode.GetString(data, offset, characters * 2).Split('\0')[0];

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumChild(IntPtr instance, uint index, out IntPtr child);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDescription(IntPtr instance, IntPtr description);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? device, uint index, [In, Out] byte[] info, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsExW(string device, int modeNumber, [In, Out] byte[] mode, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string device, byte[] mode, IntPtr window, uint flags, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint pathCount, IntPtr paths, uint modeCount, IntPtr modes, uint flags);
}
