// SPDX-License-Identifier: GPL-3.0-or-later
using AireCast.Core.Pairing;
using Android.Security.Keystore;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace AireCast.Android;

/// <summary>
/// Android: la clave maestra de las credenciales se guarda en un archivo, cifrada con una clave del Android
/// Keystore que nunca sale del sistema (en muchos teléfonos, ni del chip de seguridad).
/// </summary>
public sealed class AndroidKeyStore(string path) : IKeyStore
{
    private const string Provider = "AndroidKeyStore";
    private const string Alias = "airecast-credentials";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int IvSize = 12;
    private const int TagBits = 128;

    public string Name => "Android Keystore";

    public byte[]? Load()
    {
        if (!File.Exists(path))
            return null;
        try
        {
            byte[] stored = File.ReadAllBytes(path);
            Cipher cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.DecryptMode, WrappingKey(), new GCMParameterSpec(TagBits, stored[..IvSize]));
            return cipher.DoFinal(stored[IvSize..]);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new IOException($"Android Keystore: {ex.Message}", ex);
        }
    }

    public void Save(byte[] key)
    {
        try
        {
            Cipher cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.EncryptMode, WrappingKey());
            byte[] iv = cipher.GetIV()!;
            byte[] sealedKey = cipher.DoFinal(key)!;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [.. iv, .. sealedKey]);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new IOException($"Android Keystore: {ex.Message}", ex);
        }
    }

    /// <summary>La clave del Keystore que cifra la clave maestra; se crea la primera vez.</summary>
    private static Java.Security.IKey WrappingKey()
    {
        Java.Security.KeyStore store = Java.Security.KeyStore.GetInstance(Provider)!;
        store.Load(null);
        if (store.GetKey(Alias, null) is Java.Security.IKey existing)
            return existing;
        KeyGenerator generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider)!;
        generator.Init(new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)!
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!
            .SetKeySize(256)!
            .Build());
        return generator.GenerateKey()!;
    }
}
