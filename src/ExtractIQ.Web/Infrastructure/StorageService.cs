using System.Security.Cryptography;

namespace ExtractIQ.Web.Infrastructure;

/// <summary>Keeps the PDFs in a local folder: {Root}\{BatchKey}\{Sha256}.pdf</summary>
public sealed class StorageService
{
    public string Root { get; }

    /// <summary>Keep a copy of every uploaded PDF in the storage folder? Off by default. Start value from Storage:SavePdfs, then the switch in Settings > Controls (saved in xiq.Settings) takes over. Off: the register keeps the file name and path only.</summary>
    public bool SavePdfs { get; set; }

    public StorageService(IConfiguration cfg, IWebHostEnvironment env)
    {
        var r = cfg["Storage:Root"];
        if (string.IsNullOrWhiteSpace(r)) r = Path.Combine(env.ContentRootPath, "Storage");
        Root = Path.GetFullPath(r);
        SavePdfs = bool.TryParse(cfg["Storage:SavePdfs"], out var keep) && keep;
        Directory.CreateDirectory(Root);
    }

    public static string SafeName(string? s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var t = new string((s ?? "").Select(c => bad.Contains(c) || c == '.' ? '_' : c).ToArray()).Trim();
        return t.Length == 0 ? "_" : t;
    }

    /// <summary>Reads the upload only to get its SHA-256 and size; nothing is written to disk.</summary>
    public async Task<(string Sha256, long Size)> HashAsync(IFormFile file, CancellationToken ct)
    {
        long size = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var src = file.OpenReadStream();
        var buf = new byte[1 << 16];
        int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0) { hash.AppendData(buf, 0, n); size += n; }
        return (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), size);
    }

    /// <summary>Writes the upload to a temporary file and returns its SHA-256.</summary>
    public async Task<(string TempPath, string Sha256, long Size)> SaveTempAsync(IFormFile file, CancellationToken ct)
    {
        var dir = Path.Combine(Root, "_incoming");
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
        long size = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var src = file.OpenReadStream())
        await using (var dst = File.Create(tmp))
        {
            var buf = new byte[1 << 16];
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                hash.AppendData(buf, 0, n);
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                size += n;
            }
        }
        var sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        return (tmp, sha, size);
    }

    /// <summary>Moves a temporary upload to its final place and returns the path relative to Root.</summary>
    public string Keep(string tempPath, string batchKey, string sha256)
    {
        var dir = Path.Combine(Root, SafeName(batchKey));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, sha256 + ".pdf");
        if (File.Exists(final)) File.Delete(tempPath);
        else File.Move(tempPath, final);
        return Path.GetRelativePath(Root, final);
    }

    public static void Discard(string tempPath)
    {
        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
    }

    public string FullPath(string relative) => Path.GetFullPath(Path.Combine(Root, relative));
}
