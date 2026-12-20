using System.Text.Json;
using SheepAssistant.Core;

namespace SheepAssistant.Client;

public sealed partial class ShellViewModel
{
    bool choosingFile;
    // Android pauses the Activity while the system document picker is open.
    // This transition must not cancel the transfer or truncate a chosen file.
    async Task<Stream?> ChooseAsync(Func<Task<Stream?>> open)
    {
        choosingFile = true;
        try { return await open(); }
        finally { choosingFile = false; }
    }
    internal bool IsLocalData(string path)
    {
        var relative = Path.GetRelativePath(workspace.Root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
    public Task ImportAsync(Func<Task<Stream?>> open)
    {
        if (!CanEdit || !Flush()) return Task.CompletedTask;
        return ExclusiveAsync(async ct =>
        {
            await using var stream = await ChooseAsync(open);
            if (stream == null) return;
            using var data = new MemoryStream();
            byte[] chunk = new byte[8192]; int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (data.Length + read > 4 * 1024 * 1024) throw new InvalidDataException("配置超过 4 MB");
                data.Write(chunk, 0, read);
            }
            var incoming = ProfileStore.DecodeProfiles(data.ToArray());
            if (incoming.Count is 0 or > 200 || incoming.Sum(p => p.Tasks.Count) > 3000)
                throw new InvalidDataException("账号或任务数量异常");
            Validate(incoming);
            var taken = Accounts.Select(a => a.Profile.ExpectedUid).Where(uid => uid.Length > 0).ToHashSet();
            if (incoming.Any(p => p.ExpectedUid.Length > 0 && !taken.Add(p.ExpectedUid)))
                throw new InvalidDataException("存在重复 UID，未导入；原配置保持不变");
            if (!await ConfirmAsync($"追加 {incoming.Count} 个账号？默认不启用，不导入密码、会话或定时授权。请先核对参数。")) return;
            ct.ThrowIfCancellationRequested();
            var added = incoming.Select(p => new AccountItem(this, p with
            {
                Id = Guid.NewGuid(), Enabled = false, RememberLogin = false, MineFriendNames = null,
                Tasks = p.Tasks.Select(t => t with { Id = Guid.NewGuid() }).ToList()
            })).ToArray();
            Store.Save(Accounts.Concat(added).Select(a => a.Profile));
            foreach (var row in added) Accounts.Add(row);
            Status = $"已追加 {added.Length} 个未启用账号";
        });
    }
    public Task ExportAsync(Func<Task<Stream?>> open)
    {
        if (!CanEdit || !Flush()) return Task.CompletedTask;
        return ExclusiveAsync(async ct =>
        {
            if (!await ConfirmAsync("导出含登录名和 UID 的配置文件？不包含密码、会话、历史或定时授权。")) return;
            await using var destination = await ChooseAsync(open);
            if (destination == null) return;
            ct.ThrowIfCancellationRequested();
            if (destination.CanSeek) destination.SetLength(0);
            await JsonSerializer.SerializeAsync(destination, Accounts.Select(a => a.Profile with { MineFriendNames = null }), cancellationToken: ct);
            Status = "已导出配置，请妥善保管";
        });
    }
}
