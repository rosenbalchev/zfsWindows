using Zfs.Admin.Broker;
using Zfs.Admin.SetupActions;

namespace Zfs.Admin.Tests;

/// <summary>
/// Upgrading with pools imported (issue #58): the MSI custom actions of
/// ZfsWinSetupActions.dll and the import-pools step they hand pools to.
/// </summary>
public class SetupActionsTests
{
    const string StatusJson = """
        {
          "schema": "zfswin/1", "operation": "pool.status", "ok": true,
          "result": { "pools": [
            { "name": "rbdevpool", "guid": "1234567890123456789", "state": "ONLINE",
              "vdevs": [ { "name": "mirror-0", "type": "mirror", "path": null, "children": [
                { "name": "a.img", "type": "file", "path": "C:\\pools\\a.img", "children": [] },
                { "name": "b.img", "type": "file", "path": "C:\\pools\\b.img", "children": [] } ] } ],
              "logs": [ { "name": "log.img", "type": "file", "path": "D:\\log.img", "children": [] } ],
              "caches": [], "spares": [], "special": [], "dedup": [] },
            { "name": "tank", "guid": "42", "state": "ONLINE",
              "vdevs": [ { "name": "PHYSICALDRIVE1", "type": "disk", "path": "\\\\?\\PhysicalDrive1", "children": [] } ] }
          ] }
        }
        """;

    [Fact]
    public void ParsesPoolsGuidsAndImageFileFolders()
    {
        var pools = ImportedPools.Parse(StatusJson, out string? error)!;
        Assert.Null(error);
        Assert.Equal(["rbdevpool", "tank"], pools.Select(p => p.Name));
        Assert.Equal([@"C:\pools", @"D:\"], pools[0].FileDirectories);
        Assert.Empty(pools[1].FileDirectories);
    }

    [Fact]
    public void NoPoolsIsAnEmptyList()
    {
        var pools = ImportedPools.Parse("""{"schema":"zfswin/1","operation":"pool.status","ok":true,"result":{}}""", out _);
        Assert.NotNull(pools);
        Assert.Empty(pools);
    }

    [Fact]
    public void AFailedCallIsNullWithTheBrokerMessage()
    {
        var pools = ImportedPools.Parse("""{"schema":"zfswin/1","ok":false,"error":{"code":"unavailable","message":"The broker service is not running."}}""", out string? error);
        Assert.Null(pools);
        Assert.Equal("The broker service is not running.", error);
    }

    [Fact]
    public void ImportArgumentsRoundTripThroughTheBrokerOptionParser()
    {
        var pools = ImportedPools.Parse(StatusJson, out _)!;
        string args = ImportedPools.ImportArguments(pools);
        // A root folder must not end in \ before the closing quote.
        Assert.Equal("""--pools 1234567890123456789,42 --dirs "C:\pools|D:\." """.TrimEnd(), args);

        string[] argv = ["--setup", "import-pools", .. CommandLineToArgs(args)];
        var options = Setup.ParseOptions(argv)!;
        Assert.Equal(["1234567890123456789", "42"], Setup.ParseImportGuids(options["--pools"]!)!);
        Assert.Equal([@"C:\pools", @"D:\."], Setup.ParseImportDirs(options["--dirs"]));
    }

    [Theory]
    [InlineData("12,abc")]
    [InlineData("1;2")]
    [InlineData("")]
    [InlineData("123456789012345678901")]
    public void ImportGuidsMustBeDecimal(string value) => Assert.Null(Setup.ParseImportGuids(value));

    [Fact]
    public void ImportDirsDropRelativePaths() =>
        Assert.Equal([@"C:\a"], Setup.ParseImportDirs(@"C:\a|pools|..\x"));

    [Fact]
    public void ExportedPoolsRoundTrip()
    {
        var pools = ImportedPools.Parse(StatusJson, out _)!;
        Assert.Equal([("1234567890123456789", "rbdevpool"), ("42", "tank")], ImportedPools.Decode(ImportedPools.Encode(pools)));
    }

    [Fact]
    public void MessageTemplatesEscapeBracketsAndBraces() =>
        Assert.Equal(@"a [\[]b[\]] [\{]c[\}]", Msi.EscapeTemplate("a [b] {c}"));

    [Fact]
    public void PromptNamesThePools()
    {
        string text = CustomActions.PromptText(ImportedPools.Parse(StatusJson, out _)!);
        Assert.Contains("    rbdevpool\n    tank", text);
        Assert.Contains("import them again", text);
    }

    [Fact]
    public void FailureReportSaysThePoolsAreStillExported()
    {
        string text = CustomActions.MissingText([("42", "tank")], failed: true, listed: true);
        Assert.Contains("still exported", text);
        Assert.Contains("zfswin pool import tank", text);
    }

    /// <summary>How the CRT splits WixQuietExec's command line.</summary>
    static string[] CommandLineToArgs(string commandLine)
    {
        IntPtr argv = CommandLineToArgvW("x " + commandLine, out int count);
        try
        {
            var result = new string[count - 1];
            for (int i = 1; i < count; i++)
                result[i - 1] = System.Runtime.InteropServices.Marshal.PtrToStringUni(System.Runtime.InteropServices.Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr memory);
}
