// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;

namespace AireCast.Core.Pairing;

public enum PairingKind
{
    /// <summary>Apple TV antiguos: sin cifrado del canal.</summary>
    Legacy,

    /// <summary>HomeKit (Apple TV modernos, Roku, Samsung, LG…): canal cifrado.</summary>
    HomeKit,
}

/// <summary>Credenciales de emparejamiento, en el formato que guarda la app (ltpk:ltsk:atv_id:client_id).</summary>
public sealed record Credentials(byte[] Ltpk, byte[] Ltsk, byte[] AccessoryId, byte[] ClientId)
{
    public PairingKind Kind => Ltpk.Length == 0 ? PairingKind.Legacy : PairingKind.HomeKit;

    /// <summary>El texto que se guarda en credentials.json.</summary>
    public override string ToString() =>
        string.Join(':', new[] { Ltpk, Ltsk, AccessoryId, ClientId }.Select(Convert.ToHexStringLower));

    /// <exception cref="FormatException">El texto no tiene ese formato.</exception>
    public static Credentials Parse(string text)
    {
        string[] parts = text.Split(':');
        return parts.Length switch
        {
            2 => new Credentials([], Convert.FromHexString(parts[1]), [], Convert.FromHexString(parts[0])),
            4 => new Credentials(Convert.FromHexString(parts[0]), Convert.FromHexString(parts[1]),
                Convert.FromHexString(parts[2]), Convert.FromHexString(parts[3])),
            _ => throw new FormatException("Credenciales no válidas"),
        };
    }
}

/// <summary>
/// El credentials.json de la app: identificador del receptor -> credenciales. Si hay llavero
/// (<see cref="KeyStore"/>), cada entrada va cifrada con AES-GCM y una clave maestra que guarda el llavero:
/// copiar el archivo a otro equipo o usuario no sirve para emparejarse con tus TVs. Las entradas antiguas,
/// sin cifrar, se cifran solas la primera vez que se leen.
/// </summary>
public static class CredentialStore
{
    private const string EncryptedPrefix = "enc1:";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly Lock KeyLock = new();
    private static byte[]? _key;
    private static IKeyStore? _keyStore;
    private static bool _keyStoreFailed;

    /// <summary>La carpeta de la app: ~/.config/AireCast en Linux y %APPDATA%\AireCast en Windows.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AireCast", "credentials.json");

    /// <summary>El llavero del sistema. Null: sin cifrar, como en las versiones anteriores.</summary>
    public static IKeyStore? KeyStore
    {
        get => _keyStore;
        set
        {
            lock (KeyLock)
            {
                _keyStore = value;
                _key = null;
                _keyStoreFailed = false;
            }
        }
    }

    /// <summary>Si las credenciales que se guarden irán cifradas: hay llavero y responde.</summary>
    public static bool Encrypts => MasterKey(create: true) is not null;

    /// <summary>Guarda las credenciales de un receptor, conservando las demás.</summary>
    public static void Save(string identifier, Credentials credentials, string? path = null)
    {
        path ??= DefaultPath;
        Dictionary<string, string> entries = Read(path);
        entries[identifier] = credentials.ToString();
        Write(path, entries);
    }

    /// <summary>Las credenciales del primero de esos identificadores que las tenga, o null.</summary>
    public static Credentials? Find(IEnumerable<string> identifiers, string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            return null;
        Dictionary<string, string> stored = ReadRaw(path);
        // Migración: si quedan entradas sin cifrar y ya hay llavero, se reescribe el archivo cifrado.
        if (stored.Values.Any(value => !value.StartsWith(EncryptedPrefix, StringComparison.Ordinal)) && MasterKey(create: true) is not null)
        {
            try
            {
                Write(path, Read(path));
            }
            catch (IOException)
            {
                // Se reintentará la próxima vez; leerlas sigue funcionando.
            }
        }
        foreach (string identifier in identifiers)
        {
            if (stored.TryGetValue(identifier, out string? value) && Decode(identifier, value) is { } text)
                return Credentials.Parse(text);
        }
        return null;
    }

    /// <summary>Las entradas descifradas. Las que no se pueden descifrar (otro llavero) se conservan tal cual.</summary>
    private static Dictionary<string, string> Read(string path)
    {
        var entries = new Dictionary<string, string>();
        if (!File.Exists(path))
            return entries;
        foreach (var (name, value) in ReadRaw(path))
            entries[name] = Decode(name, value) ?? value;
        return entries;
    }

    private static Dictionary<string, string> ReadRaw(string path)
    {
        var entries = new Dictionary<string, string>();
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path));
        foreach (JsonProperty entry in json.RootElement.EnumerateObject())
            entries[entry.Name] = entry.Value.GetString() ?? "";
        return entries;
    }

    private static void Write(string path, Dictionary<string, string> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        using (FileStream file = File.Create(temporary))
        using (var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in entries)
                writer.WriteString(name, value.StartsWith(EncryptedPrefix, StringComparison.Ordinal) ? value : Encode(name, value));
            writer.WriteEndObject();
        }
        // Se sustituye de golpe: un corte a mitad no deja el archivo vacío y sin emparejamientos.
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Cifra la entrada si hay clave maestra. El identificador va como dato asociado: no se pueden intercambiar entradas.</summary>
    private static string Encode(string identifier, string text)
    {
        if (MasterKey(create: true) is not { } key)
            return text;
        byte[] plain = System.Text.Encoding.UTF8.GetBytes(text);
        byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(NonceSize);
        byte[] sealedText = new byte[NonceSize + TagSize + plain.Length];
        using var aes = new System.Security.Cryptography.AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, sealedText.AsSpan(NonceSize + TagSize), sealedText.AsSpan(NonceSize, TagSize),
            System.Text.Encoding.UTF8.GetBytes(identifier));
        nonce.CopyTo(sealedText, 0);
        return EncryptedPrefix + Convert.ToBase64String(sealedText);
    }

    /// <summary>El texto de la entrada, o null si está cifrada y no se puede descifrar.</summary>
    private static string? Decode(string identifier, string value)
    {
        if (!value.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
            return value;
        if (MasterKey(create: false) is not { } key)
            return null;
        try
        {
            byte[] sealedText = Convert.FromBase64String(value[EncryptedPrefix.Length..]);
            byte[] plain = new byte[sealedText.Length - NonceSize - TagSize];
            using var aes = new System.Security.Cryptography.AesGcm(key, TagSize);
            aes.Decrypt(sealedText.AsSpan(0, NonceSize), sealedText.AsSpan(NonceSize + TagSize), sealedText.AsSpan(NonceSize, TagSize),
                plain, System.Text.Encoding.UTF8.GetBytes(identifier));
            return System.Text.Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// La clave maestra del llavero; con <paramref name="create"/>, la crea si aún no existe. Null si no hay
    /// llavero o falla: entonces se trabaja sin cifrar, que es lo que había antes.
    /// </summary>
    private static byte[]? MasterKey(bool create)
    {
        lock (KeyLock)
        {
            if (_key is not null || _keyStore is null || _keyStoreFailed)
                return _key;
            try
            {
                _key = _keyStore.Load();
                if (_key is null && create)
                {
                    byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(KeySize);
                    _keyStore.Save(key);
                    _key = key;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
                or FormatException or TimeoutException or InvalidOperationException
                or Tmds.DBus.Protocol.DBusConnectionException or Tmds.DBus.Protocol.DBusErrorReplyException
                or Tmds.DBus.Protocol.DBusUnexpectedValueException)
            {
                // No se vuelve a intentar en esta sesión: un llavero que pide contraseña no debe preguntar a cada rato.
                _key = null;
                _keyStoreFailed = true;
            }
            return _key is { Length: KeySize } ? _key : _key = null;
        }
    }
}
