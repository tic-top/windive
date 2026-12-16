using System.Security.Cryptography;
using System.Text;
using Velopack;
using Velopack.Exceptions;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

sealed class SignedWindowsFeed : SimpleWebSource
{
    public const string Releases = "https://github.com/tic-top/windive/releases";
    const string Downloads = Releases + "/latest/download/";
    const string Index = Downloads + "releases.win.json";
    readonly string publicKey;

    public SignedWindowsFeed() : this(ReadPublicKey(), null) { }

    internal SignedWindowsFeed(string publicKey, IFileDownloader? downloader) : base(Downloads, downloader)
    {
        this.publicKey = publicKey;
    }

    static string ReadPublicKey()
    {
        using var reader = new StreamReader(typeof(SignedWindowsFeed).Assembly.GetManifestResourceStream("Windive.UpdateKey")!);
        return reader.ReadToEnd();
    }

    public override async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
        Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        if (appId != "Windive" || channel != "win") throw new InvalidDataException("Unexpected application or update channel.");
        var data = await Downloader.DownloadBytes(Index, timeout: 0.5).ConfigureAwait(false);
        var signature = await Downloader.DownloadString(Index + ".sig", timeout: 0.5).ConfigureAwait(false);
        using var key = ECDsa.Create();
        key.ImportFromPem(publicKey);
        if (!key.VerifyData(data, Convert.FromBase64String(signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException("Invalid update signature.");

        var feed = VelopackAssetFeed.FromJson(Encoding.UTF8.GetString(data));
        if (feed.Assets is not [{ PackageId: "Windive", Type: VelopackAssetType.Full, Size: > 0,
            SHA256.Length: 64, Version: { IsPrerelease: false, HasMetadata: false } } package] ||
            !package.SHA256.All(char.IsAsciiHexDigit) || package.FileName != $"Windive-{package.Version.ToNormalizedString()}-full.nupkg")
            throw new InvalidDataException("Expected one full Windive update with a SHA-256 digest.");
        return feed;
    }
}

sealed class WindowsUpdates(SignedWindowsFeed source, IVelopackLocator? locator = null)
    : UpdateManager(source, new UpdateOptions { AllowVersionDowngrade = false, MaximumDeltasBeforeFallback = -1 }, locator)
{
    public async Task<VelopackAsset?> PrepareAsync()
    {
        if (!IsInstalled || IsPortable) return null;
        var update = await CheckForUpdatesAsync().ConfigureAwait(false);
        if (update == null) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        await DownloadUpdatesAsync(update, cancelToken: timeout.Token).ConfigureAwait(false);
        var package = update.TargetFullRelease;
        await VerifyReadyAsync(package).ConfigureAwait(false);
        return package;
    }

    public async Task VerifyReadyAsync(VelopackAsset package)
    {
        try
        {
            await VerifyPackageChecksumAsync(package).ConfigureAwait(false);
        }
        catch (ChecksumFailedException)
        {
            File.Delete(Path.Combine(Locator.PackagesDir!, package.FileName));
            throw;
        }
    }
}
