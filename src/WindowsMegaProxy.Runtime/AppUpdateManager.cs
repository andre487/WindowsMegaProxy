using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WindowsMegaProxy;

public sealed record AppUpdateState
{
    public bool Nightly { get; init; }
    public DateTimeOffset LastCheck { get; init; }
    public int FailedChecks { get; init; }
    public byte[]? DownloadedManifest { get; init; }
    public byte[]? DownloadedSignature { get; init; }
    public DateTimeOffset LastNotification { get; init; }
    public string? NotifiedVersion { get; init; }
    public string? AcknowledgedVersion { get; init; }
    public byte[]? Manifest { get; init; }
    public byte[]? Signature { get; init; }
}

public sealed class AppUpdateManager : IDisposable
{
    private readonly string directory;
    private readonly Version currentVersion;
    private readonly byte[] key;
    private readonly HttpClient client;
    private HttpClient? transport;
    private readonly bool ownsClient;
    private readonly Func<DateTimeOffset> now;
    private readonly SemaphoreSlim gate = new(1);
    private bool initialized;
    private AppUpdatePackage? downloaded;
    public AppUpdateState State { get; private set; } = new();
    public AppUpdatePackage? Package { get; private set; }
    public string StatusKey { get; private set; } = "Updates have not been checked yet.";
    public string? ErrorKey { get; private set; }
    public int Progress { get; private set; }
    public bool Ready => Package is not null && Package.Sha256 == downloaded?.Sha256 && File.Exists(InstallerPath);
    public string InstallerPath => Path.Combine(directory, "setup.exe");
    public bool CheckDue => AppUpdatePolicy.CheckDue(State.LastCheck, now(), State.FailedChecks);
    public bool NotificationDue => Package is not null && AppUpdatePolicy.NotificationDue(Package.Version, State.NotifiedVersion, State.LastNotification, State.AcknowledgedVersion, now());
    public event Action? Changed;
    public event Action<string>? Log;

    public AppUpdateManager(string? directory = null, Version? currentVersion = null, byte[]? publicKey = null, HttpClient? client = null, Func<DateTimeOffset>? now = null)
    {
        this.directory = directory ?? AppUpdateTrust.CacheDirectory;
        this.currentVersion = currentVersion ?? AppUpdateTrust.CurrentVersion;
        key = publicKey ?? AppUpdateTrust.PublicKey;
        this.client = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        ownsClient = client is null;
        this.now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task InitializeAsync(CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { await InitializeCoreAsync(token).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task InitializeCoreAsync(CancellationToken token)
    {
        if (initialized) return;
        await Task.Run(async () =>
        {
            AppUpdateTrust.CheckDirectory(directory);
            string path = Path.Combine(directory, "state.json");
            try
            {
                if (File.Exists(path))
                {
                    if (new FileInfo(path).Length > 2 * 1024 * 1024 || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
                    State = JsonSerializer.Deserialize<AppUpdateState>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false)) ?? new();
                }
                if (State.Manifest is not null && State.Signature is not null)
                {
                    var package = AppUpdateTrust.Verify(State.Manifest, State.Signature, key);
                    if (AppUpdateTrust.IsNewer(package.Version, currentVersion))
                    {
                        Package = package;
                        if (File.Exists(InstallerPath))
                        {
                            var cached = AppUpdateTrust.Verify(State.DownloadedManifest ?? State.Manifest, State.DownloadedSignature ?? State.Signature, key);
                            await AppUpdateTrust.VerifyInstallerAsync(InstallerPath, cached, token).ConfigureAwait(false);
                            downloaded = cached;
                            State = State with { DownloadedManifest = State.DownloadedManifest ?? State.Manifest, DownloadedSignature = State.DownloadedSignature ?? State.Signature };
                        }
                        StatusKey = Ready ? "Update ready to install." : "Update available to download.";
                    }
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                State = new();
                downloaded = null;
                Package = null;
                Log?.Invoke("Discarded invalid application update cache: " + error.GetType().Name + ".");
            }
            ClearFiles(keepInstaller: downloaded is not null);
            if (Package is null) State = State with { Manifest = null, Signature = null };
            Save(); initialized = true;
        }, token).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task CheckAsync(CancellationToken token, bool download = false, HttpClient? transport = null, bool nightly = false)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            this.transport = transport;
            await InitializeCoreAsync(token).ConfigureAwait(false);
            if (State.Nightly != nightly)
            {
                Package = null; downloaded = null; ClearFiles(false);
                State = new() { Nightly = nightly };
            }
            State = State with { LastCheck = now() };
            ErrorKey = null; Progress = 0; StatusKey = "Checking for updates…"; Changed?.Invoke();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            try
            {
                var package = await FetchPackageAsync(nightly, deadline.Token).ConfigureAwait(false);
                if (!AppUpdateTrust.IsNewer(package.Version, currentVersion))
                {
                    Package = null; downloaded = null; ClearFiles(false); State = State with { Manifest = null, Signature = null, DownloadedManifest = null, DownloadedSignature = null, FailedChecks = 0 };
                    StatusKey = "The application is up to date.";
                    return;
                }
                byte[] manifest = package.Manifest, signature = package.Signature;
                bool cached = false;
                if (downloaded?.Sha256 == package.Sha256 && File.Exists(InstallerPath))
                {
                    try { await AppUpdateTrust.VerifyInstallerAsync(InstallerPath, package, deadline.Token).ConfigureAwait(false); cached = true; }
                    catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException)
                    { downloaded = null; Log?.Invoke("Discarded a damaged cached application update."); }
                }
                if (!cached)
                {
                    ClearFiles(downloaded is not null);
                    if (download)
                    {
                        StatusKey = "Downloading update…"; Changed?.Invoke();
                        await DownloadAsync(package, deadline.Token).ConfigureAwait(false);
                        downloaded = package;
                        State = State with { DownloadedManifest = manifest, DownloadedSignature = signature };
                    }
                }
                Package = package;
                State = State with { Manifest = manifest, Signature = signature, FailedChecks = 0 };
                StatusKey = Ready ? "Update ready to install." : "Update available to download.";
                Log?.Invoke("Application update " + package.Version + (Ready ? " downloaded and verified." : " is available to download."));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                State = State with { LastCheck = default };
                throw;
            }
            catch (Exception error)
            {
                ReportFailure(error);
            }
            finally { File.Delete(InstallerPath + ".part"); Save(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { ReportFailure(error); }
        finally { this.transport = null; gate.Release(); Changed?.Invoke(); }
    }

    private async Task<AppUpdatePackage> FetchPackageAsync(bool nightly, CancellationToken token)
    {
        if (nightly)
        {
            byte[] reference = await GetBytesAsync(new Uri($"https://api.github.com/repos/{AppUpdateTrust.Repository}/git/ref/heads/published/github-nightly"), 65536, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(reference);
            string sha = document.RootElement.GetProperty("object").GetProperty("sha").GetString()!;
            if (!System.Text.RegularExpressions.Regex.IsMatch(sha, "^[a-f0-9]{40}$")) throw new InvalidDataException("Invalid Nightly index revision.");
            byte[] index = await GetBytesAsync(new Uri($"https://raw.githubusercontent.com/{AppUpdateTrust.Repository}/{sha}/nightly.json"), 2 * 1024 * 1024, token).ConfigureAwait(false);
            using var contents = JsonDocument.Parse(index);
            var nightlyPackage = AppUpdateTrust.Verify(contents.RootElement.GetProperty("manifest").GetBytesFromBase64(), contents.RootElement.GetProperty("signature").GetBytesFromBase64(), key);
            if (!nightlyPackage.Nightly) throw new InvalidDataException("Expected a signed Nightly update.");
            string run = nightlyPackage.Url.Split('/')[7];
            byte[] artifacts = await GetBytesAsync(new Uri($"https://api.github.com/repos/{AppUpdateTrust.Repository}/actions/runs/{run}/artifacts?per_page=100"), 1024 * 1024, token).ConfigureAwait(false);
            using var listing = JsonDocument.Parse(artifacts);
            var installers = listing.RootElement.GetProperty("artifacts").EnumerateArray().Where(item => item.GetProperty("name").GetString() == "nightly").ToArray();
            if (installers.Length != 1 || installers[0].GetProperty("expired").GetBoolean()) throw new UpdateUnavailableException();
            return nightlyPackage;
        }
        byte[] releaseBytes = await GetBytesAsync(new Uri($"https://api.github.com/repos/{AppUpdateTrust.Repository}/releases/latest"), 2 * 1024 * 1024, token).ConfigureAwait(false);
        using var release = JsonDocument.Parse(releaseBytes);
        var root = release.RootElement;
        string tag = root.GetProperty("tag_name").GetString()!;
        if (!tag.StartsWith('v') || root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) throw new UpdateUnavailableException();
        _ = AppUpdateTrust.ParseVersion(tag[1..]);
        var assets = root.GetProperty("assets").EnumerateArray().ToArray();
        Uri Asset(string name)
        {
            var matches = assets.Where(asset => asset.GetProperty("name").GetString() == name).ToArray();
            if (matches.Length != 1 || matches[0].GetProperty("state").GetString() != "uploaded") throw new UpdateUnavailableException();
            string expected = AppUpdateTrust.AssetUrl(tag, name);
            if (matches[0].GetProperty("browser_download_url").GetString() != expected) throw new InvalidDataException("Invalid update asset URL.");
            return new Uri(expected);
        }
        byte[] manifest = await GetBytesAsync(Asset("update-manifest.json"), 1024 * 1024, token).ConfigureAwait(false);
        byte[] signature = await GetBytesAsync(Asset("update-manifest.sig"), 64, token).ConfigureAwait(false);
        var package = await Task.Run(() => AppUpdateTrust.Verify(manifest, signature, key), token).ConfigureAwait(false);
        if (package.Nightly || "v" + package.Version != tag) throw new InvalidDataException("Release and update versions differ.");
        _ = Asset(package.FileName);
        return package;
    }

    public void ReportFailure(Exception error)
    {
        State = State with { LastCheck = now(), FailedChecks = Math.Min(State.FailedChecks + 1, 8) };
        if (downloaded is not null && File.Exists(InstallerPath))
        {
            Package = downloaded;
            State = State with { Manifest = State.DownloadedManifest, Signature = State.DownloadedSignature };
        }
        ErrorKey = error is UpdateUnavailableException ? "Update files are unavailable." :
            error is CryptographicException or InvalidDataException or JsonException or FormatException ? "Update verification failed." : "Could not check for updates. Try again later.";
        StatusKey = Ready ? "Update ready to install." : ErrorKey;
        Log?.Invoke($"Application update operation failed: {error.GetType().Name}; HRESULT=0x{error.HResult:X8}; {error.Message}" +
            (error is HttpRequestException { StatusCode: { } status } ? $"; HTTP {(int)status}." : ""));
    }

    public async Task MarkNotificationAsync(bool acknowledged, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Package is null) return;
            if (acknowledged && State.AcknowledgedVersion == Package!.Version) return;
            State = acknowledged ? State with { AcknowledgedVersion = Package!.Version } :
                State with { NotifiedVersion = Package!.Version, LastNotification = now() };
            await Task.Run(Save, token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private void ClearFiles(bool keepInstaller)
    {
        foreach (string path in Directory.EnumerateFiles(directory))
            if (Path.GetFileName(path) != "state.json" && (!keepInstaller || path != InstallerPath)) File.Delete(path);
    }
    private void Save() => SettingsStore.WriteAtomic(Path.Combine(directory, "state.json"), JsonSerializer.Serialize(State));

    private async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken token)
    {
        for (int redirect = 0; redirect < 6; redirect++)
        {
            if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Port != 443 || (uri.Host is not
                ("nightly.link" or "raw.githubusercontent.com" or "productionresultssa0.blob.core.windows.net" or "api.github.com" or "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com") && !System.Text.RegularExpressions.Regex.IsMatch(uri.Host, @"^productionresults[a-z0-9]+\.blob\.core\.windows\.net$")))
                throw new InvalidDataException("Untrusted update download URL.");
            HttpResponseMessage response;
            for (int attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.UserAgent.ParseAdd("WindowsMegaProxy/" + currentVersion.ToString(3));
                using var headersDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                headersDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                response = await (transport ?? client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersDeadline.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is < 500 or > 599) break;
                int status = (int)response.StatusCode;
                Log?.Invoke($"Application update request to {uri.Host} returned HTTP {status}; attempt {attempt + 1}/4.");
                if (attempt == 3) break;
                response.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), token).ConfigureAwait(false);
            }
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null) throw new InvalidDataException("Invalid update redirect.");
                uri = new Uri(uri, location);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.NotFound) { response.Dispose(); throw new UpdateUnavailableException(); }
            try { response.EnsureSuccessStatusCode(); return response; }
            catch { response.Dispose(); throw; }
        }
        throw new InvalidDataException("Too many update download redirects.");
    }

    private async Task<byte[]> GetBytesAsync(Uri uri, int limit, CancellationToken token)
    {
        using var response = await GetAsync(uri, token).ConfigureAwait(false);
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var target = new MemoryStream();
        byte[] buffer = new byte[8192]; int read;
        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (target.Length + read > limit) throw new InvalidDataException("Update metadata exceeds its size limit.");
            target.Write(buffer, 0, read);
        }
        return target.ToArray();
    }

    private async Task DownloadAsync(AppUpdatePackage package, CancellationToken token)
    {
        using var response = await GetAsync(new Uri(package.Url), token).ConfigureAwait(false);
        if (package.Nightly)
        {
            string archivePath = InstallerPath + ".zip.part";
            try
            {
                await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var target = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    byte[] buffer = new byte[65536]; long total = 0; int read;
                    while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > package.Size + 1024 * 1024) throw new InvalidDataException("Nightly archive is too large.");
                        await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                }
                using (var archive = ZipFile.OpenRead(archivePath))
                {
                    if (archive.Entries.Count != 1 || archive.Entries[0].FullName != package.FileName || archive.Entries[0].Length != package.Size)
                        throw new InvalidDataException("Invalid Nightly archive.");
                    await using var source = archive.Entries[0].Open();
                    await using var target = new FileStream(InstallerPath + ".part", FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                    byte[] buffer = new byte[65536]; long total = 0; int read;
                    while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > package.Size) throw new InvalidDataException("Nightly installer exceeds its signed size.");
                        await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                }
                await AppUpdateTrust.VerifyInstallerAsync(InstallerPath + ".part", package, token).ConfigureAwait(false);
                File.Move(InstallerPath + ".part", InstallerPath, overwrite: true);
                return;
            }
            finally { File.Delete(archivePath); }
        }
        if (response.Content.Headers.ContentLength is long length && length != package.Size) throw new InvalidDataException("Invalid update download size.");
        await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
        await using (var target = new FileStream(InstallerPath + ".part", FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
        {
            byte[] buffer = new byte[65536]; long total = 0; int read;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > package.Size) throw new InvalidDataException("Update download exceeds its signed size.");
                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                int progress = (int)(total * 100 / package.Size);
                if (progress != Progress) { Progress = progress; Changed?.Invoke(); }
            }
            if (total != package.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != package.Sha256)
                throw new CryptographicException("The update download failed its integrity check.");
        }
        File.Move(InstallerPath + ".part", InstallerPath, overwrite: true);
    }

    public void Dispose() { if (ownsClient) client.Dispose(); gate.Dispose(); }
    private sealed class UpdateUnavailableException : IOException { }
}
