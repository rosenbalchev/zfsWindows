using System.Runtime.InteropServices;

namespace Zfs.Admin.SetupActions;

/// <summary>The few msi.dll calls the custom actions need.</summary>
static partial class Msi
{
    public const uint Success = 0;
    public const uint UserExit = 1602;	// ERROR_INSTALL_USEREXIT: cancelled, nothing changed

    // INSTALLMESSAGE_* (high byte) combined with MB_* flags.
    const int InstallMessageWarning = 0x02000000;
    const int InstallMessageUser = 0x03000000;
    const int InstallMessageInfo = 0x04000000;
    const int MbOk = 0x0, MbYesNo = 0x4, MbIconWarning = 0x30, MbIconQuestion = 0x20, MbDefButton2 = 0x100;
    public const int IdYes = 6;

    [LibraryImport("msi.dll", EntryPoint = "MsiGetPropertyW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiGetProperty(uint install, string name, [Out] char[]? value, ref uint length);

    [LibraryImport("msi.dll", EntryPoint = "MsiSetPropertyW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiSetProperty(uint install, string name, string? value);

    [LibraryImport("msi.dll")]
    private static partial uint MsiCreateRecord(uint fields);

    [LibraryImport("msi.dll", EntryPoint = "MsiRecordSetStringW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiRecordSetString(uint record, uint field, string value);

    [LibraryImport("msi.dll")]
    private static partial int MsiProcessMessage(uint install, int messageType, uint record);

    [LibraryImport("msi.dll")]
    private static partial uint MsiCloseHandle(uint handle);

    public static string GetProperty(uint install, string name)
    {
        uint length = 0;
        char[] empty = [];
        uint r = MsiGetProperty(install, name, empty, ref length);
        if (r != 234 /* ERROR_MORE_DATA */ && r != 0)
            return "";
        var buffer = new char[++length];
        return MsiGetProperty(install, name, buffer, ref length) == 0 ? new string(buffer, 0, (int)length) : "";
    }

    public static void SetProperty(uint install, string name, string value) => MsiSetProperty(install, name, value);

    /// <summary>A line in the MSI log.</summary>
    public static void Log(uint install, string text) => Message(install, InstallMessageInfo, "ZfsWinSetupActions: " + text);

    /// <summary>Yes/No question; true only for Yes.  Without a UI it returns false.</summary>
    public static bool AskYesNo(uint install, string text) =>
        Message(install, InstallMessageUser | MbYesNo | MbIconQuestion | MbDefButton2, text) == IdYes;

    public static void Warn(uint install, string text) => Message(install, InstallMessageWarning | MbOk | MbIconWarning, text);

    static int Message(uint install, int type, string text)
    {
        uint record = MsiCreateRecord(0);
        try
        {
            MsiRecordSetString(record, 0, EscapeTemplate(text));
            return MsiProcessMessage(install, type, record);
        }
        finally
        {
            MsiCloseHandle(record);
        }
    }

    /// <summary>
    /// Field 0 of a message record is a format template: [x] would be read as
    /// a property and {..} as a group.  Pool names cannot contain these
    /// characters; error text and paths could.
    /// </summary>
    internal static string EscapeTemplate(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '[' or ']' or '{' or '}')
                sb.Append("[\\").Append(c).Append(']');
            else
                sb.Append(c);
        }
        return sb.ToString();
    }
}
