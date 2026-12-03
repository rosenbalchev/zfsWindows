using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Zfs.Admin.SetupActions;

/// <summary>An imported pool: its name, GUID and the folders of its file vdevs.</summary>
sealed record ImportedPool(string Name, string Guid, IReadOnlyList<string> FileDirectories);

/// <summary>
/// The pools the installed version has imported, asked through its own
/// zfswin.exe (the broker answers read-only requests for any local user, so
/// this works unelevated in the client-side UI sequence too).
/// </summary>
static class ImportedPools
{
    /// <summary>The imported pools, or null with a reason when they cannot be listed.</summary>
    public static IReadOnlyList<ImportedPool>? Query(string installFolder, out string? error)
    {
        error = null;
        string zfswin = Path.Combine(installFolder, "bin", "zfswin.exe");
        if (!File.Exists(zfswin))
        {
            error = $"{zfswin} is missing";
            return null;
        }
        var start = new ProcessStartInfo(zfswin)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string a in new[] { "--json", "--timeout", "60", "pool", "status" })
            start.ArgumentList.Add(a);
        try
        {
            using Process p = Process.Start(start) ?? throw new InvalidOperationException("zfswin.exe did not start");
            Task<string> stdout = p.StandardOutput.ReadToEndAsync();
            Task<string> stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(TimeSpan.FromSeconds(90)))
            {
                p.Kill(entireProcessTree: true);
                error = "zfswin pool status did not answer within 90 s";
                return null;
            }
            var pools = Parse(stdout.GetAwaiter().GetResult(), out error);
            if (pools is null && string.IsNullOrWhiteSpace(error))
                error = stderr.GetAwaiter().GetResult().Trim();
            return pools;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            error = e.Message;
            return null;
        }
    }

    /// <summary>Reads "zfswin --json pool status" output (schemas/zfswin-output.schema.json).</summary>
    internal static IReadOnlyList<ImportedPool>? Parse(string json, out string? error)
    {
        error = null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException e)
        {
            error = "zfswin printed output that is not JSON: " + e.Message;
            return null;
        }
        if (root?["ok"]?.GetValueKind() != JsonValueKind.True)
        {
            error = root?["error"]?["message"]?.ToString() ?? "zfswin pool status failed";
            return null;
        }
        var pools = new List<ImportedPool>();
        if (root["result"]?["pools"] is not JsonArray list)
            return pools;
        foreach (JsonNode? pool in list)
        {
            string? name = pool?["name"]?.ToString(), guid = pool?["guid"]?.ToString();
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(guid) || !guid.All(char.IsAsciiDigit))
                continue;
            var dirs = new List<string>();
            foreach (string group in new[] { "vdevs", "logs", "caches", "spares", "special", "dedup" })
                CollectFileDirectories(pool?[group], dirs);
            pools.Add(new ImportedPool(name, guid, dirs));
        }
        return pools;
    }

    static void CollectFileDirectories(JsonNode? vdevs, List<string> dirs)
    {
        if (vdevs is not JsonArray list)
            return;
        foreach (JsonNode? v in list)
        {
            if (v?["type"]?.ToString() == "file" && v["path"]?.ToString() is string path && Path.IsPathFullyQualified(path)
                && Path.GetDirectoryName(path) is string dir && !dirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
                dirs.Add(dir);
            CollectFileDirectories(v?["children"], dirs);
        }
    }

    /// <summary>
    /// The arguments of "ZfsWinBroker.exe --setup import-pools": pool GUIDs
    /// (digits only) and the file-vdev folders, separated by | (not valid in
    /// a path).  A folder never ends in \ before its closing quote, which
    /// the command-line parser would read as an escaped quote.
    /// </summary>
    internal static string ImportArguments(IReadOnlyList<ImportedPool> pools)
    {
        string args = "--pools " + string.Join(',', pools.Select(p => p.Guid));
        var dirs = pools.SelectMany(p => p.FileDirectories).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(d => d.EndsWith('\\') ? d + "." : d).ToArray();
        if (dirs.Length > 0)
            args += " --dirs \"" + string.Join('|', dirs) + "\"";
        return args;
    }

    /// <summary>"guid=name;guid=name", the client-side record of what was exported.</summary>
    internal static string Encode(IEnumerable<ImportedPool> pools) => string.Join(';', pools.Select(p => p.Guid + "=" + p.Name));

    internal static IReadOnlyList<(string Guid, string Name)> Decode(string value) =>
        value.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.Split('=', 2))
            .Where(p => p.Length == 2)
            .Select(p => (p[0], p[1]))
            .ToArray();
}
