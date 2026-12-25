using JSONColdStore.Storage;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreLegacyRecordNamesTests
{
    [Theory]
    [InlineData("1")]
    [InlineData("10000000-0000-0000-0000-000000000001")]
    [InlineData("record-name")]
    public void IsSafeRecordIdAcceptsPlainFileNames(string recordId)
    {
        Assert.True(JsonColdStoreLegacyRecordNames.IsSafeRecordId(recordId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("_metadata")]
    [InlineData("child/name")]
    [InlineData("child\\name")]
    public void IsSafeRecordIdRejectsUnsafeFileNames(string recordId)
    {
        Assert.False(JsonColdStoreLegacyRecordNames.IsSafeRecordId(recordId));
    }

    [Fact]
    public void TryGetRecordIdFromFileNameReturnsSafeStem()
    {
        var ok = JsonColdStoreLegacyRecordNames.TryGetRecordIdFromFileName(
            "10000000-0000-0000-0000-000000000001.json",
            out var recordId);

        Assert.True(ok);
        Assert.Equal("10000000-0000-0000-0000-000000000001", recordId);
    }

    [Theory]
    [InlineData(".json")]
    [InlineData("_index_Value.json")]
    [InlineData("_store.json")]
    [InlineData("../record.json")]
    public void TryGetRecordIdFromFileNameRejectsUnsafeNames(string fileName)
    {
        var ok = JsonColdStoreLegacyRecordNames.TryGetRecordIdFromFileName(fileName, out var recordId);

        Assert.False(ok);
        Assert.Equal(string.Empty, recordId);
    }

    // '?' is a legal file name character everywhere but on Windows.
    [Fact]
    public void AQuestionMarkIsRefusedOnlyWhereTheSystemForbidsIt()
    {
        var allowed = !OperatingSystem.IsWindows();

        Assert.Equal(allowed, JsonColdStoreLegacyRecordNames.IsSafeRecordId("record?"));
        Assert.Equal(allowed, JsonColdStoreLegacyRecordNames.TryGetRecordIdFromFileName("record?.json", out var recordId));
        Assert.Equal(allowed ? "record?" : string.Empty, recordId);
    }
}
