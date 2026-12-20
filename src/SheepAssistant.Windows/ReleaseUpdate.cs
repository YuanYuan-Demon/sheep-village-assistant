using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace SheepAssistant.Windows;

public sealed record ReleaseInfo(Version Version, Uri Zip, Uri Hash);
public static class ReleaseUpdate
{
    const long MaxZip = 250L * 1024 * 1024, MaxExtract = 600L * 1024 * 1024;
    public static Version Current => typeof(ReleaseUpdate).Assembly.GetName().Version ?? new(1,0,0);
    static HttpClient Client() { var c = new HttpClient { Timeout = TimeSpan.FromMinutes(3) }; c.DefaultRequestHeaders.UserAgent.ParseAdd("SheepAssistant/1.0"); return c; }
    public static string SafeEntryPath(string root,string entry)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root,entry));
        if (!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) || entry.Contains(':') || entry.Split('/','\\').Any(part => part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.')))
            throw new InvalidDataException("更新包路径异常");
        return path;
    }
    public static async Task<string> StageAsync(ReleaseInfo release, CancellationToken ct)
    {
        if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64) throw new InvalidOperationException("仅支持 Windows x64 发布包");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromMinutes(5)); ct = timeout.Token;
        using var c = Client();
        using var hashResponse = await c.GetAsync(release.Hash, ct); hashResponse.EnsureSuccessStatusCode();
        var expected = (await hashResponse.Content.ReadAsStringAsync(ct)).Trim();
        if (!Regex.IsMatch(expected, @"^[0-9a-fA-F]{64}$")) throw new InvalidDataException("校验文件格式错误");
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SheepAssistant", "versions");
        Directory.CreateDirectory(root);
        var staging = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
        var zip = staging + ".zip"; bool success = false;
        try
        {
            using (var response = await c.GetAsync(release.Zip,HttpCompletionOption.ResponseHeadersRead,ct))
            {
                response.EnsureSuccessStatusCode(); if (response.Content.Headers.ContentLength > MaxZip) throw new InvalidDataException("更新包过大");
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var dest = File.Create(zip);
                byte[] buffer = new byte[81920]; long total = 0; int read;
                while ((read = await source.ReadAsync(buffer,ct)) > 0)
                { total += read; if (total > MaxZip) throw new InvalidDataException("更新包过大"); await dest.WriteAsync(buffer.AsMemory(0,read),ct); }
            }
            var exe = await VerifyAndExtractAsync(zip,expected,staging,release.Version,ct);
            success = true; return exe;
        }
        finally { File.Delete(zip); if (!success && Directory.Exists(staging)) Directory.Delete(staging,true); }
    }
    // CI verifies the same ZIP before launching the extracted application offline.
    public static async Task<string> VerifyAndExtractAsync(string zip,string expected,string staging,Version target,CancellationToken ct)
    {
        if (!Regex.IsMatch(expected,@"^[0-9a-fA-F]{64}$") || new FileInfo(zip).Length > MaxZip) throw new InvalidDataException("更新包校验参数无效");
        if (!Directory.Exists(staging) || Directory.EnumerateFileSystemEntries(staging).Any()) throw new InvalidDataException("更新目录必须为空");
        await using (var stream = File.OpenRead(zip))
            if (!Convert.ToHexString(await SHA256.HashDataAsync(stream,ct)).Equals(expected,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新包 SHA256 不匹配");
        using (var archive = ZipFile.OpenRead(zip))
        {
            if (archive.Entries.Count > 5000 || archive.Entries.Sum(e => e.Length) > MaxExtract) throw new InvalidDataException("解压大小超限");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var path = SafeEntryPath(staging,entry.FullName);
                // Reject symlinks and duplicate paths before writing any archive entries.
                if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 || !paths.Add(path.TrimEnd(Path.DirectorySeparatorChar))) throw new InvalidDataException("更新包含符号链接或重复路径");
            }
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var path = SafeEntryPath(staging,entry.FullName);
                if (entry.Name.Length == 0) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!); entry.ExtractToFile(path,false);
            }
        }
        var exe = Path.Combine(staging, "SheepAssistant.exe");
        if (!File.Exists(exe) || !File.Exists(Path.ChangeExtension(exe, ".dll")) || !File.Exists(Path.ChangeExtension(exe, ".runtimeconfig.json")))
            throw new InvalidDataException("更新包缺少程序或运行配置");
        var version = FileVersionInfo.GetVersionInfo(exe);
        if (version.FileMajorPart != target.Major || version.FileMinorPart != target.Minor || version.FileBuildPart != target.Build) throw new InvalidDataException("更新包版本不匹配");
        return exe;
    }
}
