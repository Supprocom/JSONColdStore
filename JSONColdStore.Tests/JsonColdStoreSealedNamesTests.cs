using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreSealedNamesTests
{
    private static readonly byte[] Key = [.. Enumerable.Range(0, 32).Select(value => (byte)value)];
    private static readonly Guid Store = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

    /// <summary>NIST SP 800-38A, F.5.5: AES-256 in counter mode.</summary>
    [Fact]
    public void CounterModeGivesThePublishedResult()
    {
        var key = Convert.FromHexString("603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4");
        var counter = Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff");
        var plain = Convert.FromHexString(
            "6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e51"
            + "30c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710");
        var encrypted = Convert.FromHexString(
            "601ec313775789a5b7a7f504bbf3d228f443e3ca4d62b59aca84e990cacaf5c5"
            + "2b0930daa23de94ce87017ba2d84988ddfc9c58db67aada613c2dd08457941a6");

        Assert.Equal(encrypted, JsonColdStoreSealedNames.Ctr(key, counter, plain));
        Assert.Equal(plain, JsonColdStoreSealedNames.Ctr(key, counter, encrypted));
        Assert.Equal(encrypted[..21], JsonColdStoreSealedNames.Ctr(key, counter, plain.AsSpan(0, 21)));
    }

    /// <summary>Names worked out outside the library: every version that writes them must write these.</summary>
    [Fact]
    public void NamesAreTheSameInEveryVersion()
    {
        var names = new JsonColdStoreSealedNames(Key, Store);

        Assert.Equal("s_04AkabFlsPLexH6VH6xgBPB-eF52WY6p9cjXaE7BTiMb", names.Name("n_T3JkZXI", "alice@example.com"));
        Assert.Equal("t_QuF62Lzs9OpdlVwWbUIny_FkLpceIpvkVQaFSYew_Gg", names.Name("n_T3JkZXI", new string('a', 171)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(170)]
    public void ASealedNameGivesItsIdBackAndFitsAFileName(int length)
    {
        var names = new JsonColdStoreSealedNames(Key, Store);
        var id = new string('k', length);

        var name = names.Name("n_T3JkZXI", id);

        Assert.True(JsonColdStoreSealedNames.IsSealed(name));
        Assert.Equal(id, names.ReadId("n_T3JkZXI", name));
        Assert.True(name.Length + ".jcs".Length <= 255);
    }

    [Fact]
    public void AnIdTooLongToHoldGetsAShortName()
    {
        var names = new JsonColdStoreSealedNames(Key, Store);

        // 86 characters of two bytes each.
        var name = names.Name("n_T3JkZXI", new string('é', 86));

        Assert.True(JsonColdStoreSealedNames.IsLong(name));
        Assert.Equal(45, name.Length);
    }

    [Fact]
    public void NamesDifferBetweenKeysStoresFoldersAndCase()
    {
        var names = new JsonColdStoreSealedNames(Key, Store);
        var otherKey = new JsonColdStoreSealedNames([.. Key.Reverse()], Store);
        var otherStore = new JsonColdStoreSealedNames(Key, Guid.Parse("10112233-4455-6677-8899-aabbccddeeff"));

        foreach (var id in new[] { "alice", new string('a', 200) })
        {
            string[] all =
            [
                names.Name("n_T3JkZXI", id),
                names.Name("n_Q3VzdG9tZXI", id),
                otherKey.Name("n_T3JkZXI", id),
                otherStore.Name("n_T3JkZXI", id),
                names.Name("n_T3JkZXI", id.ToUpperInvariant()),
            ];
            Assert.Equal(all.Length, all.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }

    [Fact]
    public void ANameOfAnotherKeyStoreOrFolderIsRefused()
    {
        var names = new JsonColdStoreSealedNames(Key, Store);
        var name = names.Name("n_T3JkZXI", "alice");
        var changed = name[..^1] + (name[^1] == 'A' ? 'B' : 'A');

        var error = Assert.Throws<InvalidDataException>(
            () => new JsonColdStoreSealedNames([.. Key.Reverse()], Store).ReadId("n_T3JkZXI", name));
        Assert.Contains(name, error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => names.ReadId("n_Q3VzdG9tZXI", name));
        Assert.Throws<InvalidDataException>(() => names.ReadId("n_T3JkZXI", changed));
        Assert.Throws<InvalidDataException>(() => names.ReadId("n_T3JkZXI", "s_"));
        Assert.Throws<InvalidDataException>(() => names.ReadId("n_T3JkZXI", "s_***"));
    }
}
