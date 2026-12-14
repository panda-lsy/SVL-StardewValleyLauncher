#nullable enable
using System.Globalization;
using SteamKit2;
using SVL.Avalonia.Services;

namespace SVL.Android;

internal static class SteamMobileDepotCatalog
{
    internal const string DefaultBranch = "public";

    internal sealed record Entry(string Branch, SteamMobileGameVersion Version);

    internal static IReadOnlyList<Entry> Parse(KeyValue appInfo, uint depotId)
    {
        ArgumentNullException.ThrowIfNull(appInfo);
        var depots = appInfo["depots"];
        var depot = depots[depotId.ToString(CultureInfo.InvariantCulture)];
        var branches = depots["branches"].Children.ToLookup(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var encrypted = depot["encryptedmanifests"].Children.ToLookup(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var clear = depot["manifests"].Children.ToLookup(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var entries = new List<Entry>();

        foreach (var group in clear)
        {
            var branch = group.Key;
            if (!IsBranchName(branch) || encrypted.Contains(branch) || group.Count() != 1)
                continue;

            var isDefault = IsDefaultBranch(branch!);
            var definitions = branches[branch];
            var metadata = definitions.FirstOrDefault();
            // Steam's normal release is implicitly public. Other branches must be declared in AppInfo.
            if (definitions.Skip(1).Any() || (!isDefault && metadata is null) ||
                (metadata is not null && HasPasswordRequirement(metadata)))
                continue;

            var manifest = group.First();
            var gid = manifest.Children.Count == 0 ? manifest.Value : manifest["gid"].Value;
            if (!ulong.TryParse(gid, NumberStyles.None, CultureInfo.InvariantCulture, out var manifestId) || manifestId == 0)
                continue;

            var displayName = isDefault ? "最新版（当前分支）" : branch!;
            if (!isDefault && metadata is not null)
            {
                var description = string.Join(' ', (metadata["description"].Value ?? string.Empty)
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (description.Length > 80) description = description[..80] + "…";
                if (description.Length > 0 && !description.Any(char.IsControl))
                    displayName = $"{branch} · {description}";
            }
            entries.Add(new Entry(isDefault ? DefaultBranch : branch!, new(manifestId, displayName)));
        }

        // Multiple public branches can refer to the same build. Prefer public, then order branch names predictably.
        return entries.OrderBy(x => !IsDefaultBranch(x.Branch))
            .ThenBy(x => x.Branch, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(x => x.Version.ManifestId)
            .ToArray();
    }

    private static bool IsDefaultBranch(string branch) =>
        string.Equals(branch, DefaultBranch, StringComparison.OrdinalIgnoreCase);

    private static bool IsBranchName(string? branch) => branch is { Length: > 0 and <= 128 } &&
        branch.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static bool HasPasswordRequirement(KeyValue branch) => branch.Children.Any(field =>
        string.Equals(field.Name, "pwdrequired", StringComparison.OrdinalIgnoreCase) &&
        field.Value != "0" && !string.Equals(field.Value, "false", StringComparison.OrdinalIgnoreCase));
}
