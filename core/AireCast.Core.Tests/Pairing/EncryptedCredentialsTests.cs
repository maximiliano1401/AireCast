// SPDX-License-Identifier: GPL-3.0-or-later
using AireCast.Core.Pairing;

namespace AireCast.Core.Tests.Pairing;

/// <summary>El llavero es global: estas pruebas no se ejecutan a la vez que otras que lo usen.</summary>
[Collection(nameof(EncryptedCredentialsTests))]
public class EncryptedCredentialsTests : IDisposable
{
    private sealed class MemoryKeyStore : IKeyStore
    {
        public byte[]? Key { get; set; }
        public string Name => "memoria";
        public byte[]? Load() => Key;
        public void Save(byte[] key) => Key = key;
    }

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"airecast-{Guid.NewGuid():N}", "credentials.json");
    private static readonly Credentials Sample = Credentials.Parse("aa:bb:cc:dd");

    public void Dispose()
    {
        CredentialStore.KeyStore = null;
        Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true);
    }

    [Fact]
    public void SavedCredentialsAreEncryptedAndReadBack()
    {
        var store = new MemoryKeyStore();
        CredentialStore.KeyStore = store;

        CredentialStore.Save("TV", Sample, _path);

        string file = File.ReadAllText(_path);
        Assert.Contains("enc1:", file);
        Assert.DoesNotContain("aa:bb:cc:dd", file);
        Assert.Equal(32, store.Key!.Length);
        Assert.Equal("aa:bb:cc:dd", CredentialStore.Find(["TV"], _path)!.ToString());
    }

    [Fact]
    public void PlainCredentialsFromOlderVersionsAreEncryptedOnFirstRead()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, """{ "TV": "aa:bb:cc:dd" }""");
        CredentialStore.KeyStore = new MemoryKeyStore();

        Assert.Equal("aa:bb:cc:dd", CredentialStore.Find(["TV"], _path)!.ToString());

        Assert.Contains("enc1:", File.ReadAllText(_path));
        Assert.Equal("aa:bb:cc:dd", CredentialStore.Find(["TV"], _path)!.ToString());
    }

    [Fact]
    public void AnotherKeyCannotReadThem()
    {
        CredentialStore.KeyStore = new MemoryKeyStore();
        CredentialStore.Save("TV", Sample, _path);

        CredentialStore.KeyStore = new MemoryKeyStore { Key = new byte[32] };

        Assert.Null(CredentialStore.Find(["TV"], _path));
    }

    [Fact]
    public void AnEntryCannotBeMovedToAnotherReceiver()
    {
        CredentialStore.KeyStore = new MemoryKeyStore();
        CredentialStore.Save("TV", Sample, _path);
        string file = File.ReadAllText(_path).Replace("\"TV\"", "\"OTRA\"");
        File.WriteAllText(_path, file);

        Assert.Null(CredentialStore.Find(["OTRA"], _path));
    }

    [Fact]
    public void WithoutAKeyStoreTheyStayReadableAsBefore()
    {
        CredentialStore.KeyStore = null;
        CredentialStore.Save("TV", Sample, _path);

        Assert.Contains("aa:bb:cc:dd", File.ReadAllText(_path));
    }
}
