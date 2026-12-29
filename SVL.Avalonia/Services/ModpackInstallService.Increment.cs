using System.IO.Compression;
using System.Text.Json;

namespace SVL.Avalonia.Services;

public sealed partial class ModpackInstallService
{
    // Prepare everything outside Mods. The caller can still decline after seeing the actual
    // archive identities. Never apply overrides, remove unlisted mods or replace SMAPI itself.
    internal sealed class PreparedPack(ModInstallTransaction transaction, string root,
        Dictionary<string, string?> identities, List<string> descriptions, CancellationToken token, Func<string,long>? available) : IDisposable
    {
        public IReadOnlyList<string> Changes => descriptions;

        internal void Apply()
        {
            token.ThrowIfCancellationRequested();
            CheckInstalledIds(root, identities, token);
            CheckPackSpace(root,1048576,available);
            transaction.Commit();
        }

        public void Dispose() => transaction.Dispose();
    }

    internal static async Task<PreparedPack> PrepareIncrementAsync(string root, PackPreview preview,
        Func<PackTarget, string, CancellationToken, Task<string>> download,
        IProgress<string>? progress, CancellationToken token, Func<string,long>? available = null)
    {
        token.ThrowIfCancellationRequested();
        var targets = preview.Targets;
        if (targets.Length == 0) throw new InvalidOperationException("没有可增量更新的独立 Mod。");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Mods 目录已不存在。");
        CheckPackSpace(root,1048576,available);
        var transaction = new ModInstallTransaction(root, token);
        try
        {
            var identities = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var descriptions = new List<string>();
            var approved = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var item in targets)
            {
                token.ThrowIfCancellationRequested();
                if (item.Platform is not ("Curseforge" or "NexusMods") || item.File <= 0 || item.Project <= 0 ||
                    item is { Platform: "Curseforge", Project: 898372 })
                    throw new InvalidDataException("清单缺少精确来源或包含加载器。");
                if (item.Directory is not { } local) continue;
                if (Path.GetDirectoryName(local) != root || string.IsNullOrWhiteSpace(item.Id))
                    throw new IOException("只允许更新当前实例的顶层 Mod。");
                var snapshot = ModInstallTransaction.CaptureApproval([local], token);
                approved.Add(local,snapshot[local]);
                using var doc = ReadLocalCredential(local);
                var declared = DeclaredChildIds(doc.RootElement);
                if (declared.Count != item.Children.Length ||
                    !declared.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(item.Children.Select(c => c.Id)) ||
                    TryGetSourceRelationProperty(doc.RootElement, "parentMod", out var parent) && parent.ValueKind == JsonValueKind.Object)
                    throw new IOException($"预览后组件关系已变化：{item.Id}。请重新预览。");
                var (project, file) = ReadPackIdentity(doc.RootElement);
                if (project != new PackKey(item.Platform,item.Project) || file != item.InstalledFile ||
                    !TryReadModManifestIdentity(local,out _,out var oldId) ||
                    !string.Equals(oldId,item.Id,StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"预览后本地来源或身份已变更：{item.Id}。请重新预览。");
                foreach (var child in item.Children)
                {
                    token.ThrowIfCancellationRequested();
                    if (Path.GetDirectoryName(child.Directory) != root || ModRescue.HasDisabledParent(root,child.Directory) ||
                        Path.GetFileName(child.Directory).StartsWith('.')) throw new IOException("无法替换停用或嵌套组件。");
                    approved.Add(child.Directory,ModInstallTransaction.CaptureApproval([child.Directory], token)[child.Directory]);
                    using var meta = ReadLocalCredential(child.Directory);
                    if (ReadPackIdentity(meta.RootElement).Key != null || DeclaredChildIds(meta.RootElement).Count != 0 ||
                        !IsLinkedComponent(meta.RootElement,item.Id,item,item.InstalledFile) ||
                        !TryReadModManifestIdentity(child.Directory,out _,out var id) ||
                        !string.Equals(id,child.Id,StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"配套组件的来源或身份已变更：{child.Id}");
                }
            }

            int index = 0;
            foreach (var item in targets)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report($"正在准备增量更新 {++index}/{targets.Length} · {item.Platform} #{item.Project}");
                CheckPackSpace(root,1048576,available);
                string destination = Path.Combine(transaction.Workspace, "download.zip");
                var path = await download(item,destination,token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                StageComponents(path,item,transaction,identities,descriptions,preview,token,available);
                if (File.Exists(destination)) File.Delete(destination);
            }
            transaction.RequireApproval(approved.Keys,approved);
            if (Directory.EnumerateFiles(transaction.Workspace).Any())
                throw new IOException("暂存区包含未完成的下载，已停止更新。");
            CheckInstalledIds(root,identities,token);
            return new(transaction,root,identities,descriptions,token,available);
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
    }

    private static JsonDocument ReadLocalCredential(string directory)
    {
        var path = Path.Combine(directory, "svl-source.json");
        if (!File.Exists(path)) path = Path.Combine(directory, ".source.json");
        if (new FileInfo(path) is not { Length: > 0 and <= 1048576, LinkTarget: null })
            throw new InvalidDataException("本地来源凭证异常。");
        return JsonDocument.Parse(File.ReadAllText(path), ManifestJsonOptions);
    }

    // Re-scan on confirmation, including disabled and nested folders. A second manifest
    // under an existing target must never get swept up in a directory replacement.
    private static void CheckInstalledIds(string root, Dictionary<string,string?> expected, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existing = expected.Values.OfType<string>().ToHashSet(StringComparer.Ordinal);
        var todo = new Stack<(string Path,bool Replacing)>();
        todo.Push((root,false));
        while (todo.TryPop(out var node))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(node.Path).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"无法安全核对链接：{entry.Name}");
                if (entry is DirectoryInfo)
                    todo.Push((entry.FullName,node.Replacing || existing.Contains(entry.FullName)));
                else if (entry.Name.Equals("manifest.json",StringComparison.OrdinalIgnoreCase))
                {
                    if (IsTextureIndex(entry.FullName)) continue;
                    if (node.Replacing && !existing.Contains(node.Path))
                        throw new IOException("待替换目录还包含其他 Mod，请手动核对。");
                    if (!TryReadModManifestIdentity(node.Path,out _,out var id) || string.IsNullOrWhiteSpace(id))
                        throw new IOException($"本地清单无法核对：{Path.GetFileName(node.Path)}");
                    if (expected.TryGetValue(id,out var target) && (target != node.Path || !seen.Add(id)))
                        throw new IOException($"已存在其他同 ID 的 Mod：{id}。请重新预览。");
                }
            }
        }
        if (seen.Count != existing.Count) throw new IOException("原 Mod 身份或目录已变化，请重新预览。");
    }

    // Some mods ship texture atlases under assets/.../manifest.json. These are not SMAPI mods.
    private static bool IsTextureIndex(string path)
    {
        if (new FileInfo(path).Length > 1048576) return false;
        using var doc = JsonDocument.Parse(File.ReadAllText(path), ManifestJsonOptions);
        return IsTextureIndexJson(doc.RootElement);
    }

    private static bool IsTextureIndexJson(JsonElement json)
    {
        return json.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(GetJsonString(json,"Texture")) &&
            !new[] { "UniqueID", "Unique_Id", "EntryDll", "ContentPackFor", "MinimumApiVersion", "Dependencies", "UpdateKeys" }
                .Any(key => TryGetJsonPropertyIgnoreCase(json,key,out _));
    }

}
