using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Math.EC.Rfc8032;
using WindowsMegaProxy;

internal static class AppUpdateChecks
{
    internal sealed class Feed : HttpMessageHandler
    {
        private readonly byte[] seed = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        public byte[] Key { get; } = new byte[32];
        public string Version { get; set; } = "0.0.2";
        public bool Nightly { get; set; }
        public bool ExtraArchiveEntry { get; set; }
        public bool ExpiredArtifact { get; set; }
        public bool Unavailable { get; set; }
        public bool MissingInstaller { get; set; }
        public bool BadSignature { get; set; }
        public bool CorruptPayload { get; set; }
        public bool UntrustedRedirect { get; set; }
        public int Downloads { get; private set; }
        public int Requests { get; private set; }
        public int InstallerFailures { get; set; }
        public DateTimeOffset Now { get; set; } = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
        public CancellationTokenSource? CancelDownload { get; set; }
        public Feed() => Ed25519.GeneratePublicKey(seed, 0, Key, 0);
        public byte[] Payload => Encoding.UTF8.GetBytes("MZ synthetic installer " + Version);
        public string FileName => $"WindowsMegaProxy-{Version}-win-x64-setup.exe";
        public AppUpdateManager Manager(string directory, Version? installed = null) => new(directory, installed ?? new Version(0, 0, 1), Key,
            new HttpClient(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }, () => Now);

        private byte[] Manifest()
        {
            var root = new JsonObject
            {
                ["schemaVersion"] = 1, ["preview"] = false, ["platform"] = "win-x64", ["version"] = Version,
                ["signingKeyId"] = Convert.ToHexStringLower(SHA256.HashData(Key)),
                ["components"] = new JsonObject { ["installer"] = new JsonObject
                {
                    ["version"] = Version, ["file"] = FileName, ["url"] = AppUpdateTrust.AssetUrl("v" + Version, FileName),
                    ["size"] = Payload.Length, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(Payload))
                }}
            };
            if (Nightly)
            {
                root["channel"] = "nightly"; root["runId"] = 123L;
                root["components"]!["installer"]!["url"] = $"https://nightly.link/{AppUpdateTrust.Repository}/actions/runs/123/nightly.zip";
            }
            return JsonSerializer.SerializeToUtf8Bytes(root);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            HttpResponseMessage Reply(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            string path = request.RequestUri!.AbsolutePath;
            if (Unavailable) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (Nightly && path.EndsWith("published/github-nightly", StringComparison.Ordinal))
                return Task.FromResult(Reply(Encoding.UTF8.GetBytes("{\"object\":{\"sha\":\"" + new string('a', 40) + "\"}}")));
            if (Nightly && path.EndsWith("/artifacts", StringComparison.Ordinal))
                return Task.FromResult(Reply(JsonSerializer.SerializeToUtf8Bytes(new { artifacts = new[] { new { name = "nightly", expired = ExpiredArtifact } } })));
            if (Nightly && request.RequestUri.Host == "raw.githubusercontent.com")
            {
                byte[] manifest = Manifest(), signature = new byte[64];
                Ed25519.Sign(seed, 0, manifest, 0, manifest.Length, signature, 0);
                if (BadSignature) signature[0] ^= 1;
                return Task.FromResult(Reply(JsonSerializer.SerializeToUtf8Bytes(new { manifest, signature })));
            }
            if (request.RequestUri.Host == "api.github.com")
            {
                var names = new[] { "update-manifest.json", "update-manifest.sig" }.Concat(MissingInstaller ? [] : new[] { FileName });
                var assets = new JsonArray(names.Select(name => (JsonNode)new JsonObject
                { ["name"] = name, ["state"] = "uploaded", ["browser_download_url"] = AppUpdateTrust.AssetUrl("v" + Version, name) }).ToArray());
                return Task.FromResult(Reply(JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["tag_name"] = "v" + Version, ["draft"] = false, ["prerelease"] = false, ["assets"] = assets })));
            }
            if (path.EndsWith("update-manifest.json", StringComparison.Ordinal)) return Task.FromResult(Reply(Manifest()));
            if (path.EndsWith("update-manifest.sig", StringComparison.Ordinal))
            {
                byte[] manifest = Manifest(), signature = new byte[64];
                Ed25519.Sign(seed, 0, manifest, 0, manifest.Length, signature, 0);
                if (BadSignature) signature[0] ^= 1;
                return Task.FromResult(Reply(signature));
            }
            Downloads++;
            if (InstallerFailures > 0)
            {
                InstallerFailures--;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
            }
            if (UntrustedRedirect)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("https://untrusted.example/installer.exe");
                return Task.FromResult(redirect);
            }
            if (CancelDownload is not null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CancelStream(Payload, CancelDownload)) });
            byte[] payload = Payload;
            if (CorruptPayload) payload[0] ^= 1;
            if (Nightly)
            {
                using var buffer = new MemoryStream();
                using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var entry = archive.CreateEntry(FileName).Open()) entry.Write(payload);
                    if (ExtraArchiveEntry) archive.CreateEntry("unexpected.exe");
                }
                payload = buffer.ToArray();
            }
            return Task.FromResult(Reply(payload));
        }
    }

    private sealed class CancelStream(byte[] content, CancellationTokenSource cancellation) : MemoryStream(content)
    {
        private bool started;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (!started) { started = true; return base.ReadAsync(buffer[..Math.Min(4, buffer.Length)], token); }
            cancellation.Cancel();
            return ValueTask.FromCanceled<int>(cancellation.Token);
        }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    public static async Task RunAsync()
    {
        var now = new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
        Check(AppUpdatePolicy.Enabled(new Settings()), "Automatic updates default to enabled.");
        Check(AppUpdatePolicy.CheckDue(default, now) && !AppUpdatePolicy.CheckDue(now.AddHours(-23), now) && AppUpdatePolicy.CheckDue(now.AddDays(-1), now), "Daily checks survive application restarts.");
        Check(!AppUpdatePolicy.NotificationDue("0.0.2", "0.0.2", now.AddDays(-6), null, now) &&
            AppUpdatePolicy.NotificationDue("0.0.2", "0.0.2", now.AddDays(-7), null, now) &&
            AppUpdatePolicy.NotificationDue("0.0.3", "0.0.2", now, null, now) &&
            !AppUpdatePolicy.NotificationDue("0.0.2", "0.0.2", now.AddDays(-20), "0.0.2", now), "Ignored notifications repeat weekly or for a new version; acknowledged versions stay quiet.");
        Check(AppUpdateTrust.PublicKey.Length == 32, "The production update verification key is pinned in the runtime.");
        string root = Path.GetFullPath("artifacts/application-updates/" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Check(AppUpdateTrust.CompareVersion("0.6.0", new Version(0, 6, 0, 0)) == 0 &&
            AppUpdateTrust.CompareVersion("0.6.0", new Version(0, 6, 0)) == 0 &&
            AppUpdateTrust.CompareVersion("0.6.0", new Version(0, 6, 0, 1)) < 0 &&
            AppUpdateTrust.CompareVersion("0.6.0.1", new Version(0, 6, 0, 1)) == 0,
            "Boot recovery permits same-version Stable and Nightly repairs but prevents downgrades.");
        Check(AppUpdateTrust.IsNewer("0.6.0.2", new Version(0, 6, 0, 1)) &&
            !AppUpdateTrust.IsNewer("0.6.0.2", new Version(0, 6, 0, 2)) &&
            AppUpdateTrust.IsNewer("0.6.1", new Version(0, 6, 0, 999)), "Nightly revisions increase without hiding the next Stable patch.");
        var consent = new Settings();
        Check(!AppUpdatePolicy.AutoInstall(consent), "Automatic installation is opt-in.");
        consent.AutoInstallStableUpdates = true;
        Check(AppUpdatePolicy.AutoInstall(consent), "Automatic download does not require permission to interrupt a connection.");
        Check(AppUpdatePolicy.CanAutoInstall(consent, ConnectionState.Disconnected) &&
            !AppUpdatePolicy.CanAutoInstall(consent, ConnectionState.Connected), "Installation defaults to disconnected only.");
        consent.InstallStableUpdatesWhileConnected = true;
        Check(AppUpdatePolicy.CanAutoInstall(consent, ConnectionState.Connected) &&
            !AppUpdatePolicy.CanAutoInstall(consent, ConnectionState.Connecting), "Connecting is never interrupted by auto-install.");
        consent.NightlyUpdates = true;
        Check(!AppUpdatePolicy.AutoInstall(consent), "Each channel has independent consent.");
        using (var nightlyFeed = new Feed { Nightly = true, Version = "0.0.2.5" })
        using (var manager = nightlyFeed.Manager(Path.Combine(root, "nightly")))
        {
            await manager.CheckAsync(default, nightly: true);
            Check(manager.Package?.Nightly == true && !manager.Ready && nightlyFeed.Downloads == 0, "Nightly metadata does not automatically download.");
            await manager.CheckAsync(default, download: true, nightly: true);
            Check(manager.Ready && File.ReadAllBytes(manager.InstallerPath).SequenceEqual(nightlyFeed.Payload), "Extract and verify the signed Nightly installer.");
            nightlyFeed.Version = "0.0.2.6"; nightlyFeed.ExtraArchiveEntry = true;
            await manager.CheckAsync(default, download: true, nightly: true);
            Check(manager.ErrorKey == "Update verification failed." && manager.Package!.Version == "0.0.2.5", "Reject extra ZIP entries and preserve the verified download.");
            nightlyFeed.ExpiredArtifact = true;
            await manager.CheckAsync(default, nightly: true);
            Check(manager.ErrorKey == "Update files are unavailable.", "Expired Nightly artifacts are unavailable during discovery.");
            nightlyFeed.Nightly = false; nightlyFeed.Version = "0.0.3";
            await manager.CheckAsync(default);
            Check(manager.Package?.Nightly == false && !manager.Ready && !File.Exists(manager.InstallerPath), "Switching channel discards its old cached installer.");
        }
        using (var stagedFeed = new Feed())
        using (var staged = stagedFeed.Manager(Path.Combine(root, "two-stage")))
        {
            await staged.CheckAsync(default);
            Check(staged.Package is not null && !staged.Ready && stagedFeed.Downloads == 0 && staged.NotificationDue,
                "Checking finds a signed update and offers notification without downloading the installer.");
            await staged.CheckAsync(default, download: true);
            Check(staged.Ready && stagedFeed.Downloads == 1, "Only the explicit download step fetches the installer.");
            string protectedTarget = Path.Combine(root, "protected-setup.exe");
            File.Copy(staged.InstallerPath, protectedTarget + ".previous");
            File.WriteAllText(protectedTarget, "replacement interrupted before committing its manifest");
            var recover = typeof(Installation).GetMethod("VerifiedStagedInstallerAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            string recovered = await (Task<string>)recover.Invoke(null, [protectedTarget, staged.Package!])!;
            Check(recovered == protectedTarget + ".previous", "A staged replacement interrupted before manifest commit recovers the previous signed installer.");
            File.WriteAllText(protectedTarget + ".previous", "tampered backup");
            try
            {
                await (Task<string>)recover.Invoke(null, [protectedTarget, staged.Package!])!;
                throw new Exception("Recovery accepted an unsigned replacement.");
            }
            catch (CryptographicException) { }
        }
        using var feed = new Feed();
        using (var directFeed = new Feed { Unavailable = true })
        using (var proxyFeed = new Feed())
        using (var proxyClient = new HttpClient(proxyFeed))
        using (var proxied = directFeed.Manager(Path.Combine(root, "proxy-transport")))
        {
            await proxied.CheckAsync(default, transport: proxyClient);
            Check(proxied.Package is not null && proxyFeed.Downloads == 0, "Update discovery uses the supplied proxy transport without downloading.");
            await proxied.CheckAsync(default, download: true, transport: proxyClient);
            Check(proxied.Ready && directFeed.Requests == 0 && proxyFeed.Downloads == 1, "Metadata, signatures and installer all use the proxy transport without direct fallback.");
        }
        string cache = Path.Combine(root, "cache");
        using (var recoveryFeed = new Feed())
        using (var recovery = recoveryFeed.Manager(Path.Combine(root, "recovery")))
        {
            await recovery.CheckAsync(default, download: true);
            byte[] original = File.ReadAllBytes(recovery.InstallerPath);
            recoveryFeed.Version = "0.0.3";
            recoveryFeed.MissingInstaller = true;
            await recovery.CheckAsync(default);
            Check(recovery.Ready && recovery.Package!.Version == "0.0.2" && File.ReadAllBytes(recovery.InstallerPath).SequenceEqual(original),
                "An incomplete newer release preserves the verified recovery installer.");
            Check(!recovery.CheckDue, "Failures must not retry on every UI tick.");
            recoveryFeed.Now = recoveryFeed.Now.AddMinutes(5);
            Check(recovery.CheckDue, "An unsuccessful daily check retries after five minutes instead of waiting a day.");
            using (var resumed = recoveryFeed.Manager(Path.Combine(root, "recovery")))
            {
                await resumed.InitializeAsync(default);
                Check(resumed.Ready && resumed.CheckDue, "The verified package and failure retry schedule survive restart.");
            }
            recoveryFeed.MissingInstaller = false;
            await recovery.CheckAsync(default);
            Check(!recovery.Ready && recovery.Package!.Version == "0.0.3" && File.ReadAllBytes(recovery.InstallerPath).SequenceEqual(original),
                "Discovering a new version preserves the previous payload until a replacement is verified.");
            recoveryFeed.CorruptPayload = true;
            await recovery.CheckAsync(default, download: true);
            Check(recovery.Ready && recovery.Package!.Version == "0.0.2" && File.ReadAllBytes(recovery.InstallerPath).SequenceEqual(original),
                "A failed replacement restores the installable recovery offer.");
            recoveryFeed.CorruptPayload = false;
            await recovery.CheckAsync(default, download: true);
            Check(recovery.Ready && recovery.Package!.Version == "0.0.3" && recovery.State.FailedChecks == 0,
                "A verified replacement resets failure backoff and becomes the only installer.");
        }
        using (var lockedFeed = new Feed())
        using (var lockedManager = lockedFeed.Manager(Path.Combine(root, "locked")))
        {
            Directory.CreateDirectory(Path.Combine(root, "locked"));
            using (var locked = new FileStream(Path.Combine(root, "locked", "orphan.part"), FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await lockedManager.CheckAsync(default);
                Check(lockedManager.ErrorKey is not null && lockedFeed.Requests == 0 && !lockedManager.CheckDue,
                    "Cache initialization failures produce a visible error and bounded retry, without a request.");
            }
            await lockedManager.CheckAsync(default, download: true);
            Check(lockedManager.Ready && lockedManager.ErrorKey is null, "An unlocked cache recovers on a manual retry.");
        }
        Check(!AppUpdatePolicy.CheckDue(now, now.AddMinutes(59), 8) && AppUpdatePolicy.CheckDue(now, now.AddHours(1), 8),
            "Repeated failures use capped hourly backoff.");
        using (var manager = feed.Manager(cache))
        {
            Directory.CreateDirectory(cache);
            File.WriteAllText(Path.Combine(cache, "orphaned-old-version.exe"), "orphan");
            feed.Unavailable = true;
            await manager.CheckAsync(default, download: true);
            Check(manager.StatusKey == "Update files are unavailable." && !manager.Ready && !manager.CheckDue && feed.Requests == 1, "No GitHub release is an explicit unavailable-files result and does not cause a retry loop.");
            Check(!Directory.EnumerateFiles(cache, "*.exe").Any(), "Orphaned updates are removed.");
            feed.Unavailable = false;
            await manager.CheckAsync(default, download: true);
            Check(manager.Ready && manager.NotificationDue && feed.Downloads == 1, "A valid signed release is downloaded and becomes installable.");
            await manager.MarkNotificationAsync(false, default);
            Check(!manager.NotificationDue, "A displayed notification is not repeated immediately.");
            await manager.CheckAsync(default, download: true);
            Check(feed.Downloads == 1, "Repeated checks reuse a verified installer instead of downloading duplicates.");
            File.WriteAllText(manager.InstallerPath, "corrupted cached installer");
            await manager.CheckAsync(default, download: true);
            Check(manager.Ready && feed.Downloads == 2, "A damaged cached installer is discarded and downloaded again.");
            feed.Now = feed.Now.AddDays(7);
            Check(manager.NotificationDue, "An ignored notification becomes due after one week.");
            feed.Version = "0.0.3";
            await manager.CheckAsync(default, download: true);
            Check(manager.Package!.Version == "0.0.3" && Directory.EnumerateFiles(cache, "*.exe").Count() == 1 && !Directory.EnumerateFiles(cache, "*.part").Any(), "Only the newest installer remains in the update cache.");
            await manager.MarkNotificationAsync(true, default);
            Check(!manager.NotificationDue, "Opening the ready update acknowledges the version.");
        }
        using (var restarted = feed.Manager(cache))
        {
            await restarted.InitializeAsync(default);
            Check(restarted.Ready && !restarted.NotificationDue && !restarted.CheckDue, "Verified state and acknowledgement survive a client restart.");
        }
        using (var upgraded = feed.Manager(cache, new Version(0, 0, 3)))
        {
            await upgraded.InitializeAsync(default);
            Check(!upgraded.Ready && !Directory.EnumerateFiles(cache, "*.exe").Any(), "A successfully installed version removes its cached installer.");
        }
        foreach (string failure in new[] { "signature", "payload", "redirect", "missing" })
        {
            using var invalid = new Feed { BadSignature = failure == "signature", CorruptPayload = failure == "payload", UntrustedRedirect = failure == "redirect", MissingInstaller = failure == "missing" };
            string path = Path.Combine(root, failure);
            using var manager = invalid.Manager(path);
            await manager.CheckAsync(default, download: true);
            Check(!manager.Ready && !Directory.EnumerateFiles(path, "*.exe*").Any(), "Invalid or missing updates never leave an installable or partial payload: " + failure);
            if (failure == "signature") Check(invalid.Downloads == 0, "An untrusted manifest cannot cause an installer download.");
        }
        using (var stopping = new CancellationTokenSource())
        using (var interrupted = new Feed { CancelDownload = stopping })
        using (var manager = interrupted.Manager(Path.Combine(root, "cancelled")))
        {
            try { await manager.CheckAsync(stopping.Token, download: true); throw new Exception("Update cancellation was ignored."); }
            catch (OperationCanceledException) { }
            Check(!Directory.EnumerateFiles(Path.Combine(root, "cancelled"), "*.exe*").Any() && manager.CheckDue, "Cancelled downloads are deleted and retried after the next launch.");
        }
        using (var retrying = new Feed { InstallerFailures = 1 })
        using (var manager = retrying.Manager(Path.Combine(root, "retry")))
        {
            var entries = new System.Collections.Generic.List<string>();
            manager.Log += entries.Add;
            await manager.CheckAsync(default, download: true);
            Check(manager.Ready && retrying.Downloads == 2 && entries.Any(line => line.Contains("github.com returned HTTP 504")),
                "A transient installer gateway timeout is logged and retried without bypassing signature or hash verification.");
        }
        using (var retrying = new Feed { InstallerFailures = 10 })
        using (var manager = retrying.Manager(Path.Combine(root, "retry-exhausted")))
        {
            var entries = new System.Collections.Generic.List<string>();
            manager.Log += entries.Add;
            await manager.CheckAsync(default, download: true);
            Check(!manager.Ready && retrying.Downloads == 4 && entries.Last().Contains("HTTP 504"),
                "Repeated server failures stop after four attempts and preserve the HTTP status in the final diagnostic.");
        }
        var profile = ProxyProfile.Create("Update preference fixture"); profile.Proxy["host"] = "proxy.invalid";
        var saved = new Settings { Profiles = [profile], ActiveProfileId = profile.Id }; saved.WindowsOptions[AppUpdatePolicy.Option] = false;
        var exported = PortableConfiguration.Export(saved);
        Check(!AppUpdatePolicy.Enabled(PortableConfiguration.Import(exported.ToJsonString(), new Settings())), "The automatic-update preference survives MegaProxy JSON export/import.");
        saved.WindowsOptions[AppUpdatePolicy.ProxyOption] = true;
        saved.Rules.Add(new RoutingRule { Destination = "podkop:youtube", Action = "system", PodkopThroughProxy = true });
        var imported = PortableConfiguration.Import(PortableConfiguration.Export(saved).ToJsonString(), new Settings());
        Check(AppUpdatePolicy.ThroughProxy(imported) && imported.Rules.Single().PodkopThroughProxy,
            "Application update and per-rule Podkop proxy preferences survive import/export.");
        imported.DefaultAction = "system";
        Check(Configuration.UsesProxy(imported), "Background proxy downloads retain a proxy outbound even when application traffic uses system routing.");
        Console.WriteLine("Signed application updates, missing releases, cache cleanup, notification scheduling and cancellation passed; no installer executed.");
    }
}
