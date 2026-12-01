// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using Tmds.DBus.Protocol;

namespace AireCast.Core.Pairing;

/// <summary>
/// Dónde guarda cada sistema la clave maestra que cifra las credenciales: el llavero de la sesión. Si el
/// llavero no está disponible, devuelve null o lanza, y las credenciales se quedan sin cifrar como antes.
/// </summary>
public interface IKeyStore
{
    /// <summary>Para el registro: «llavero de GNOME/KDE», «DPAPI de Windows»…</summary>
    string Name { get; }

    /// <summary>La clave guardada, o null si aún no hay ninguna.</summary>
    byte[]? Load();

    void Save(byte[] key);
}

public static class KeyStores
{
    /// <summary>El llavero de este sistema, o null si no tiene (en Android lo pone la app).</summary>
    public static IKeyStore? ForThisSystem() =>
        OperatingSystem.IsWindows() ? new DpapiKeyStore(Path.Combine(Path.GetDirectoryName(CredentialStore.DefaultPath)!, "credentials.key"))
        : OperatingSystem.IsLinux() && DBusAddress.Session is not null ? new SecretServiceKeyStore()
        : null;
}

/// <summary>
/// Windows: la clave va en un archivo cifrado con DPAPI, que la ata a tu usuario de Windows. Otro usuario,
/// u otro equipo con una copia del archivo, no puede descifrarla.
/// </summary>
public sealed class DpapiKeyStore(string path) : IKeyStore
{
    private const int UiForbidden = 0x1;

    public string Name => "DPAPI de Windows";

    public byte[]? Load() => File.Exists(path) ? Transform(File.ReadAllBytes(path), protect: false) : null;

    public void Save(byte[] key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Transform(key, protect: true));
    }

    private static byte[] Transform(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI solo existe en Windows");
        GCHandle pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { Size = data.Length, Data = pinned.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out DataBlob output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok)
                throw new IOException($"DPAPI falló (error {Marshal.GetLastPInvokeError()})");
            try
            {
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}

/// <summary>
/// Linux: la clave va en el llavero de la sesión (GNOME Keyring o KWallet) por la API Secret Service de
/// freedesktop. El llavero se desbloquea al iniciar sesión; si estuviera bloqueado, el escritorio pide la
/// contraseña.
/// </summary>
public sealed class SecretServiceKeyStore : IKeyStore
{
    private const string Destination = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string Service = "org.freedesktop.Secret.Service";
    private const string NoPrompt = "/";
    private static readonly TimeSpan PromptTimeout = TimeSpan.FromMinutes(2);
    private static readonly Dictionary<string, string> Attributes = new() { ["application"] = "airecast", ["purpose"] = "credentials-key" };

    public string Name => "llavero de la sesión (Secret Service)";

    // Sin la sincronización de la interfaz: así esperar aquí no bloquea el hilo de la ventana.
    public byte[]? Load() => Task.Run(LoadAsync).GetAwaiter().GetResult();

    public void Save(byte[] key) => Task.Run(() => SaveAsync(key)).GetAwaiter().GetResult();

    private static async Task<byte[]?> LoadAsync()
    {
        using var connection = await ConnectAsync().ConfigureAwait(false);
        string session = await OpenSessionAsync(connection).ConfigureAwait(false);
        var (unlocked, locked) = await connection.CallMethodAsync(SearchMessage(connection),
            static (message, _) =>
            {
                Reader reader = message.GetBodyReader();
                return (reader.ReadArrayOfObjectPath().Select(p => p.ToString()).ToArray(),
                    reader.ReadArrayOfObjectPath().Select(p => p.ToString()).ToArray());
            }, null).ConfigureAwait(false);
        string? item = unlocked.FirstOrDefault();
        if (item is null && locked.Length > 0)
        {
            await UnlockAsync(connection, locked[0]).ConfigureAwait(false);
            item = locked[0];
        }
        if (item is null)
            return null;
        byte[] secret = await connection.CallMethodAsync(GetSecretMessage(connection, item, session),
            static (message, _) =>
            {
                Reader reader = message.GetBodyReader();
                reader.AlignStruct();
                reader.ReadObjectPath();
                reader.ReadArrayOfByte();
                return reader.ReadArrayOfByte();
            }, null).ConfigureAwait(false);
        return Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(secret));
    }

    private static async Task SaveAsync(byte[] key)
    {
        using var connection = await ConnectAsync().ConfigureAwait(false);
        string session = await OpenSessionAsync(connection).ConfigureAwait(false);
        string collection = await connection.CallMethodAsync(AliasMessage(connection),
            static (message, _) => message.GetBodyReader().ReadObjectPathAsString(), null).ConfigureAwait(false);
        if (collection == NoPrompt)
            throw new IOException("El llavero no tiene colección predeterminada");
        byte[] secret = System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(key));
        string prompt = await connection.CallMethodAsync(CreateItemMessage(connection, collection, session, secret),
            static (message, _) =>
            {
                Reader reader = message.GetBodyReader();
                reader.ReadObjectPath();
                return reader.ReadObjectPathAsString();
            }, null).ConfigureAwait(false);
        if (prompt != NoPrompt)
            await RunPromptAsync(connection, prompt).ConfigureAwait(false);
    }

    private static async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(DBusAddress.Session ?? throw new IOException("No hay sesión D-Bus"));
        await connection.ConnectAsync().ConfigureAwait(false);
        return connection;
    }

    /// <summary>Sesión «plain»: el secreto viaja sin cifrar por el bus de la sesión, que solo ve tu usuario.</summary>
    private static Task<string> OpenSessionAsync(DBusConnection connection)
    {
        MessageBuffer message;
        using (MessageWriter writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(Destination, ServicePath, Service, "OpenSession", "sv");
            writer.WriteString("plain");
            writer.WriteVariantString("");
            message = writer.CreateMessage();
        }
        return connection.CallMethodAsync(message, static (reply, _) =>
        {
            Reader reader = reply.GetBodyReader();
            reader.ReadVariantValue();
            return reader.ReadObjectPathAsString();
        }, null);
    }

    private static async Task UnlockAsync(DBusConnection connection, string item)
    {
        MessageBuffer message;
        using (MessageWriter writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(Destination, ServicePath, Service, "Unlock", "ao");
            writer.WriteArray(new[] { new ObjectPath(item) });
            message = writer.CreateMessage();
        }
        string prompt = await connection.CallMethodAsync(message, static (reply, _) =>
        {
            Reader reader = reply.GetBodyReader();
            reader.ReadArrayOfObjectPath();
            return reader.ReadObjectPathAsString();
        }, null).ConfigureAwait(false);
        if (prompt != NoPrompt)
            await RunPromptAsync(connection, prompt).ConfigureAwait(false);
    }

    /// <summary>El escritorio pide la contraseña del llavero; se espera a que el usuario conteste.</summary>
    private static async Task RunPromptAsync(DBusConnection connection, string prompt)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rule = new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.Secret.Prompt", Member = "Completed", Path = prompt };
        using IDisposable match = await connection.AddMatchAsync(rule,
            static (message, _) => message.GetBodyReader().ReadBool(),
            (Notification<bool> notification) =>
            {
                if (notification.HasValue)
                    done.TrySetResult(notification.Value);
                else if (notification.IsCompletion)
                    done.TrySetException(notification.CompletionReason ?? new IOException("Se cerró la conexión con el llavero"));
            }).ConfigureAwait(false);
        MessageBuffer message;
        using (MessageWriter writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(Destination, prompt, "org.freedesktop.Secret.Prompt", "Prompt", "s");
            writer.WriteString("");
            message = writer.CreateMessage();
        }
        await connection.CallMethodAsync(message).ConfigureAwait(false);
        bool dismissed = await done.Task.WaitAsync(PromptTimeout).ConfigureAwait(false);
        if (dismissed)
            throw new IOException("Se canceló el desbloqueo del llavero");
    }

    private static MessageBuffer SearchMessage(DBusConnection connection)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Destination, ServicePath, Service, "SearchItems", "a{ss}");
        // Aquí mismo: MessageWriter es un struct, y pasarlo a otro método escribiría en una copia.
        ArrayStart start = writer.WriteDictionaryStart();
        foreach (var (name, value) in Attributes)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString(name);
            writer.WriteString(value);
        }
        writer.WriteDictionaryEnd(start);
        return writer.CreateMessage();
    }

    private static MessageBuffer GetSecretMessage(DBusConnection connection, string item, string session)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Destination, item, "org.freedesktop.Secret.Item", "GetSecret", "o");
        writer.WriteObjectPath(session);
        return writer.CreateMessage();
    }

    private static MessageBuffer AliasMessage(DBusConnection connection)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Destination, ServicePath, Service, "ReadAlias", "s");
        writer.WriteString("default");
        return writer.CreateMessage();
    }

    private static MessageBuffer CreateItemMessage(DBusConnection connection, string collection, string session, byte[] secret)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Destination, collection, "org.freedesktop.Secret.Collection", "CreateItem", "a{sv}(oayays)b");
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["org.freedesktop.Secret.Item.Label"] = VariantValue.String("AireCast: clave de las credenciales"),
            ["org.freedesktop.Secret.Item.Attributes"] = new Dict<string, string>(Attributes),
        });
        writer.WriteStructureStart();
        writer.WriteObjectPath(session);
        writer.WriteArray(Array.Empty<byte>());
        writer.WriteArray(secret);
        writer.WriteString("text/plain");
        writer.WriteBool(true); // reemplaza la anterior, si la hubiera
        return writer.CreateMessage();
    }
}
