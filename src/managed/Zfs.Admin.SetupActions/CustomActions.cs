using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Zfs.Admin.SetupActions;

/// <summary>
/// Upgrading or repairing with pools imported (issue #58).  The driver must
/// not be replaced under an imported pool, so setup exports them first
/// (ZFSWIN_EXPORT_POOLS=1) and refuses otherwise.  These actions make that
/// usable from a double-click:
///   PromptExportPools       UI sequence: lists the pools and asks; Yes sets
///                           ZFSWIN_EXPORT_POOLS=1, No cancels (nothing changed).
///   RecordPoolsToImport     execute sequence, immediate: when pools are to be
///                           exported, records them for ZfsWinImportPools, the
///                           deferred step that imports them again at the end.
///   ReportPoolsAfterSetup / ReportPoolsAfterFailure
///                           UI sequence, at the end: names any exported pool
///                           that is not imported again.
/// None of them ever fails setup by itself: on an error they log it and let
/// the deferred pool check decide, as before.
/// </summary>
static class CustomActions
{
    const string ExportedPoolsProperty = "ZfsWinExportedPools";	// client side: guid=name;...

    [UnmanagedCallersOnly(EntryPoint = "PromptExportPools", CallConvs = [typeof(CallConvStdcall)])]
    static uint PromptExportPools(uint install) => Guard(install, nameof(PromptExportPools), () =>
    {
        var pools = ImportedPools.Query(Msi.GetProperty(install, "OLDINSTALLFOLDER"), out string? error);
        if (pools is null)
        {
            Msi.Log(install, $"Cannot list the imported pools ({error}); the pool check decides.");
            return Msi.Success;
        }
        if (pools.Count == 0)
        {
            Msi.Log(install, "No pools are imported.");
            return Msi.Success;
        }
        string names = string.Join(", ", pools.Select(p => p.Name));
        Msi.Log(install, $"Imported pools: {names}.");
        bool yes = Msi.AskYesNo(install, PromptText(pools));
        if (!yes)
        {
            Msi.Log(install, "The user chose not to export the pools; setup is cancelled.");
            return Msi.UserExit;
        }
        Msi.SetProperty(install, "ZFSWIN_EXPORT_POOLS", "1");
        Msi.SetProperty(install, ExportedPoolsProperty, ImportedPools.Encode(pools));
        return Msi.Success;
    });

    internal static string PromptText(IReadOnlyList<ImportedPool> pools)
    {
        string list = string.Join("\n", pools.Select(p => "    " + p.Name));
        string these = pools.Count == 1 ? "this pool" : "these pools";
        return $"""
            OpenZFS for Windows cannot update its driver while pools are imported:

            {list}

            Export {these} now, and import {(pools.Count == 1 ? "it" : "them")} again when setup finishes?

            Exporting is never forced and does not change the data on the pool. Close the files, programs and Explorer windows that use {these} first.

            Yes: export, update, import again.
            No: cancel setup. Nothing is changed.
            """;
    }

    [UnmanagedCallersOnly(EntryPoint = "RecordPoolsToImport", CallConvs = [typeof(CallConvStdcall)])]
    static uint RecordPoolsToImport(uint install) => Guard(install, nameof(RecordPoolsToImport), () =>
    {
        var pools = ImportedPools.Query(Msi.GetProperty(install, "OLDINSTALLFOLDER"), out string? error);
        if (pools is null)
        {
            Msi.Log(install, $"Cannot list the imported pools ({error}); exported pools will not be imported again by setup.");
            return Msi.Success;
        }
        if (pools.Count == 0)
        {
            Msi.Log(install, "No pools are imported; nothing to import again.");
            return Msi.Success;
        }
        string args = ImportedPools.ImportArguments(pools);
        Msi.Log(install, $"Pools to import again after setup: {string.Join(", ", pools.Select(p => $"{p.Name} ({p.Guid})"))}.");
        Msi.SetProperty(install, "ZfsWinImportArgs", args);
        return Msi.Success;
    });

    [UnmanagedCallersOnly(EntryPoint = "ReportPoolsAfterSetup", CallConvs = [typeof(CallConvStdcall)])]
    static uint ReportPoolsAfterSetup(uint install) => Guard(install, nameof(ReportPoolsAfterSetup), () => Report(install, failed: false));

    [UnmanagedCallersOnly(EntryPoint = "ReportPoolsAfterFailure", CallConvs = [typeof(CallConvStdcall)])]
    static uint ReportPoolsAfterFailure(uint install) => Guard(install, nameof(ReportPoolsAfterFailure), () => Report(install, failed: true));

    static uint Report(uint install, bool failed)
    {
        var exported = ImportedPools.Decode(Msi.GetProperty(install, ExportedPoolsProperty));
        if (exported.Count == 0)
            return Msi.Success;
        string folder = Msi.GetProperty(install, failed ? "OLDINSTALLFOLDER" : "INSTALLFOLDER");
        var now = ImportedPools.Query(folder, out string? error);
        var missing = now is null ? exported : exported.Where(e => !now.Any(p => p.Guid == e.Guid)).ToArray();
        if (missing.Count == 0)
        {
            Msi.Log(install, "Every exported pool is imported again.");
            return Msi.Success;
        }
        Msi.Log(install, $"Not imported again: {string.Join(", ", missing.Select(m => m.Name))}{(now is null ? $" (cannot list pools: {error})" : "")}.");
        Msi.Warn(install, MissingText(missing, failed, listed: now is not null));
        return Msi.Success;
    }

    internal static string MissingText(IReadOnlyList<(string Guid, string Name)> missing, bool failed, bool listed)
    {
        string commands = string.Join("\n", missing.Select(m => $"    zfswin pool import {m.Name}"));
        string head = failed
            ? "Setup did not finish, and the previous version was restored. These pools were exported and are still exported:"
            : listed
                ? "Setup finished, but these pools could not be imported again:"
                : "Setup finished, but it cannot tell whether these pools were imported again:";
        return $"""
            {head}

            {string.Join("\n", missing.Select(m => "    " + m.Name))}

            Their data is unchanged. Import them from an elevated prompt:

            {commands}

            Add --dir <folder> for a pool on image files. If the driver was replaced, restart Windows first.
            """;
    }

    /// <summary>A custom action must not let an exception escape into msiexec.</summary>
    static uint Guard(uint install, string name, Func<uint> action)
    {
        try
        {
            return action();
        }
        catch (Exception e)
        {
            try { Msi.Log(install, $"{name}: {e.GetType().Name}: {e.Message}"); } catch { }
            return Msi.Success;
        }
    }
}
