using System.Text;
using Elio.UI;
using Elio.UI.Terminal;

namespace Elio.Tests;

public sealed class HighlightImportTests : TempDataDirectoryTest
{
    private static async Task<HighlightScheme?> Import(string fileName, string text,
        Func<string, Task<bool>>? confirmReplace = null)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return await MainView.CopyHighlightSchemeAsync(fileName, source, confirmReplace);
    }

    [Fact]
    public async Task ImportKeepsTheOriginalTextAndNeverReplacesAnExistingFile()
    {
        const string text = """{"name":"Web API", "rules":[{"keyword":"INFO","color":"#123456"}]}""";
        HighlightScheme scheme = Assert.IsType<HighlightScheme>(await Import("api.json", text));
        Assert.Equal("Web API", scheme.Name);
        await Assert.ThrowsAsync<IOException>(() => Import("api.json", """{"rules":[]}"""));
        string copy = Assert.Single(Directory.GetFiles(HighlightSchemes.Folder));
        Assert.Equal("api.json", Path.GetFileName(copy));
        Assert.Equal(text, await File.ReadAllTextAsync(copy));
    }

    [Fact]
    public async Task ReimportValidatesBeforeAskingAndOnlyReplacesOnConfirmation()
    {
        const string original = """{"name":"Before"}""";
        const string replacement = """{"name":"After","rules":[]}""";
        await Import("api.json", original);
        string path = Path.Combine(HighlightSchemes.Folder, "api.json");
        await Assert.ThrowsAsync<InvalidDataException>(() => Import("api.json", "{", _ =>
            throw new InvalidOperationException("Invalid files should not prompt for replacement.")));
        Assert.Null(await Import("api.json", replacement, _ => Task.FromResult(false)));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        var scheme = Assert.IsType<HighlightScheme>(await Import("api.json", replacement,
            name => { Assert.Equal("api.json", name); return Task.FromResult(true); }));
        Assert.Equal("After", scheme.Name);
        Assert.Equal(replacement, await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(HighlightSchemes.Folder));
    }

    [Fact]
    public async Task ImportRejectsInvalidNamesRulesAndOversizedFilesBeforeWriting()
    {
        const string valid = """{"rules":[]}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => Import("../elsewhere.json", valid));
        await Assert.ThrowsAsync<InvalidDataException>(() => Import("bad.json", """{"rules":[{"regex":"[","color":"#123456"}]}"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => Import("large.json", valid.PadRight(HighlightSchemes.MaxBytes + 1)));
        Assert.Empty(Directory.GetFiles(DataDirectory, "*", SearchOption.AllDirectories));
    }
}
