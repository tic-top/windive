using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Velopack.Exceptions;
using Velopack.Locators;
using Velopack.Sources;

var cache = Directory.CreateTempSubdirectory("windive-updates-");
try
{
    _ = new SignedWindowsFeed();
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var content = "Synthetic Windive package"u8.ToArray();
    var remote = new SyntheticDownloads(content);
    var source = new SignedWindowsFeed(key.ExportSubjectPublicKeyInfoPem(), remote);
    WindowsUpdates Client(string version) => new(source,
        new TestVelopackLocator("Windive", version, cache.FullName, null, null, null, "win"));
    var client = Client("0.9.9");
    const string filename = "Windive-1.0.0-full.nupkg";
    string hash = Convert.ToHexString(SHA256.HashData(content));
    void Sign(string file = filename, string type = "Full", string? digest = null)
    {
        var asset = new { PackageId = "Windive", Version = "1.0.0", Type = type, FileName = file, SHA256 = digest ?? hash, Size = content.Length };
        remote.Data = JsonSerializer.SerializeToUtf8Bytes(new { Assets = new[] { asset } });
        remote.Signature = Convert.ToBase64String(key.SignData(remote.Data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    Sign();
    remote.Data = Encoding.UTF8.GetBytes("not a feed");
    await Reject<CryptographicException>(client.PrepareAsync);
    Sign("../" + filename);
    await Reject<InvalidDataException>(client.PrepareAsync);
    Sign(type: "Delta");
    await Reject<InvalidDataException>(client.PrepareAsync);
    Sign(digest: "");
    await Reject<InvalidDataException>(client.PrepareAsync);
    Sign();
    if (await Client("1.1.0").PrepareAsync() != null || await Client("1.0.0").PrepareAsync() != null || remote.Downloads != 0)
        throw new Exception("Unexpected package download for an invalid, same-version, or older feed.");

    var local = Path.Combine(cache.FullName, filename);
    var corrupted = new byte[content.Length];
    remote.Content = corrupted;
    await Reject<ChecksumFailedException>(client.PrepareAsync);
    if (File.Exists(local)) throw new Exception("Corrupt download was staged.");
    remote.Content = content;
    var installed = await client.PrepareAsync() ?? throw new Exception("Expected a staged update.");
    await client.VerifyReadyAsync(installed);
    if (remote.Downloads != 2 || !File.ReadAllBytes(local).SequenceEqual(content)) throw new Exception("Package not staged.");

    File.WriteAllBytes(local, corrupted);
    await Reject<ChecksumFailedException>(() => client.VerifyReadyAsync(installed));
    File.WriteAllBytes(local, corrupted);
    await Reject<ChecksumFailedException>(client.PrepareAsync);
    if (File.Exists(local)) throw new Exception("Failed to remove corrupt cache entry.");
    Console.WriteLine("PASS Windows feed signature, package selection, version checks and SHA-256 on download, cache and restart");
}
finally
{
    cache.Delete(true);
}

static async Task Reject<Expected>(Func<Task> action) where Expected : Exception
{
    try { await action(); }
    catch (Expected) { return; }
    throw new Exception($"Expected {typeof(Expected).Name}");
}

sealed class SyntheticDownloads(byte[] content) : IFileDownloader
{
    const string Root = "https://github.com/tic-top/windive/releases/latest/download/";
    public byte[] Data = [];
    public byte[] Content = content;
    public string Signature = "";
    public int Downloads;

    public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers, double timeout) =>
        url == Root + "releases.win.json" ? Task.FromResult(Data) : throw new Exception(url);

    public Task<string> DownloadString(string url, IDictionary<string, string>? headers, double timeout) =>
        url == Root + "releases.win.json.sig" ? Task.FromResult(Signature) : throw new Exception(url);

    public Task DownloadFile(string url, string targetFile, Action<int> progress, IDictionary<string, string>? headers,
        double timeout, CancellationToken cancelToken)
    {
        if (url != Root + "Windive-1.0.0-full.nupkg") throw new Exception(url);
        Downloads++;
        return File.WriteAllBytesAsync(targetFile, Content, cancelToken);
    }
}
