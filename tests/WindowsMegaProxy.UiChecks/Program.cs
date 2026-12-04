using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Windows.Input;
using WindowsMegaProxy;

internal static partial class Program
{
    private static void CheckReverseDns()
    {
        var resolver = new ReverseDns(0);
        var now = DateTimeOffset.UtcNow;
        int queries = 0;
        (string?, uint) Lookup(System.Net.IPAddress ip) { queries++; return ("example.test", 60); }
        Assert(resolver.Resolve("192.0.2.1:443", Lookup, now) == "example.test:443", "PTR replaces the IP with the domain and preserves the destination port.");
        resolver.Resolve("192.0.2.1:80", Lookup, now.AddSeconds(59));
        Assert(queries == 1, "PTR cache is shared across ports until DNS TTL expires.");
        resolver.Resolve("192.0.2.1:443", Lookup, now.AddSeconds(60));
        Assert(queries == 2, "PTR refreshes at TTL expiry.");
        (string?, uint) Missing(System.Net.IPAddress ip) { queries++; return (null, 0); }
        resolver.Resolve("[2001:db8::1]:443", Missing, now);
        resolver.Resolve("[2001:db8::1]:80", Missing, now.AddSeconds(3599));
        Assert(queries == 3, "Failed IPv6 PTR answers are cached for one hour.");
        resolver.Resolve("[2001:db8::1]:80", Missing, now.AddHours(1));
        Assert(queries == 4, "Negative cache expires after one hour.");
        resolver.Resolve("known.example:443", Lookup, now);
        Assert(queries == 4, "Known domain names do not issue PTR queries.");
        Assert(ReverseDns.Question(System.Net.IPAddress.Parse("192.0.2.1")) == "1.2.0.192.in-addr.arpa", "IPv4 PTR question reverses octets.");
        Assert(ReverseDns.Question(System.Net.IPAddress.IPv6Loopback).StartsWith("1.0.0.0.") &&
            ReverseDns.Question(System.Net.IPAddress.IPv6Loopback).EndsWith(".ip6.arpa"), "IPv6 PTR question reverses nibbles.");
        var full = new ReverseDns();
        for (int i = 0; i < 4097; i++)
            full.Resolve($"10.0.{i / 256}.{i % 256}:443", _ => (null, 0));
        full.Resolve("10.0.16.0:443", _ => throw new Exception("Negative PTR result lost at capacity."));
        var fixedCache = new ReverseDns();
        fixedCache.Resolve("192.0.2.2:443", Lookup, now);
        fixedCache.Resolve("192.0.2.2:80", Lookup, now.AddHours(23));
        Assert(queries == 5, "Default positive cache lasts 24 hours regardless of record TTL.");
        fixedCache.Resolve("192.0.2.3:443", Missing, now);
        fixedCache.Resolve("192.0.2.3:80", Missing, now.AddHours(23));
        Assert(queries == 6, "Default negative cache also lasts 24 hours.");
        fixedCache.Resolve("192.0.2.2:80", Lookup, now.AddHours(24));
        fixedCache.Resolve("192.0.2.3:80", Missing, now.AddHours(24));
        Assert(queries == 8, "Fixed cache entries expire after 24 hours.");
        var settings = new Settings();
        Assert(!settings.ResolveConnectionHosts, "Reverse DNS is opt-in.");
        settings.ResolveConnectionHosts = true;
        var dnsProfile = ProxyProfile.Create("DNS cache fixture");
        dnsProfile.Proxy["host"] = "example.test";
        settings.Profiles.Add(dnsProfile); settings.ActiveProfileId = dnsProfile.Id;
        var document = PortableConfiguration.Export(settings);
        Assert(PortableConfiguration.Import(document.ToJsonString(), new Settings()).ResolveConnectionHosts, "Reverse DNS preference survives config export/import.");
    }

    [STAThread]
    private static void Main(string[] args)
    {
        CheckReverseDns();
        if (args.Contains("--preview-notifications")) { PreviewNotifications(); return; }
        if (args.Contains("--preview-rule-dialog"))
        {
            var preview = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Ui.SetLanguage("ru");
            var dialog = new RuleWindow(new RoutingRule { Name = "Example rule", Source = "folder", Path = @"C:\Example\Apps", Destination = "example.com", Action = "proxy" })
            { WindowStartupLocation = WindowStartupLocation.CenterScreen };
            UiTheme.Apply("ru", "system", dialog);
            dialog.ShowDialog();
            preview.Shutdown();
            return;
        }
        if (args.Contains("--preview-remaining-dialogs")) { PreviewRemainingDialogs(); return; }
        if (args.Contains("--preview-update-dialogs"))
        {
            var preview = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Ui.SetLanguage("ru");
            foreach (bool service in new[] { false, true })
            {
                var dialog = new UpdateInstallWindow(service) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
                UiTheme.Apply("ru", "system", dialog);
                dialog.ShowDialog();
            }
            preview.Shutdown();
            return;
        }
        if (args.Contains("--documentation-screenshots")) { CaptureDocumentation(); return; }
        if (args.Length == 2 && args[0] == "--published-update-check") { PublishedUpdateChecks.Run(args[1]); return; }
        if (args.Length == 2 && args[0] == "--update-preservation-check") { PublishedUpdateChecks.Settings(args[1]); return; }
        InstallationChecks.Run();
        RebootFilesChecks.Run();
        ExistingTcpChecks.Run();
        NativeCoreChecks.Run();
        if (args.Contains("--existing-tcp-check")) return;
        if (args.Contains("--reboot-files-check")) return;
        if (args.Length == 2 && args[0] == "--user-settings-check")
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") throw new Exception("Installed settings fixtures require a disposable CI runner.");
            var personalStore = new MachineSettingsStore(UserInstallation.DataDirectory, machine: false);
            if (args[1] == "seed")
            {
                var profile = ProxyProfile.Create("Personal preservation check");
                profile.Proxy["host"] = "personal.invalid";
                profile.Proxy["password"] = "personal-synthetic-secret";
                var seeded = personalStore.Load(); seeded.Profiles = [profile]; seeded.ActiveProfileId = profile.Id; seeded.AutoConnect = false;
                personalStore.Save(seeded);
            }
            var personal = personalStore.Load();
            if (AppUpdatePolicy.Enabled(personal)) throw new Exception("The personal installer must preserve its automatic-update opt-out.");
            if (File.ReadAllText(Path.Combine(personalStore.DirectoryPath, "settings.json")).Contains("personal-synthetic-secret", StringComparison.Ordinal))
                throw new Exception("Personal secrets must remain encrypted on disk.");
            if (personal.Profiles.Count != 1 || personal.Profiles[0].Name != "Personal preservation check" || personal.Profiles[0].Proxy["password"]?.ToString() != "personal-synthetic-secret")
                throw new Exception("Personal settings were not preserved.");
            return;
        }
        if (args.Length == 2 && args[0] == "--installed-settings-check")
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") throw new Exception("Installed settings fixtures require a disposable CI runner.");
            var store = new MachineSettingsStore();
            if (args[1] == "seed")
            {
                var profile = ProxyProfile.Create("Installer preservation check");
                profile.Proxy["host"] = "proxy.invalid";
                profile.Proxy["password"] = "synthetic-secret";
                var seeded = store.Load(); seeded.Profiles = [profile]; seeded.ActiveProfileId = profile.Id; seeded.AutoConnect = false;
                store.Save(seeded);
            }
            var installedSettings = store.Load();
            if (!AppIdentity.IsDev && AppUpdatePolicy.Enabled(installedSettings)) throw new Exception("The system installer must preserve its automatic-update opt-out.");
            if (installedSettings.Profiles.Count != 1 || installedSettings.Profiles[0].Name != "Installer preservation check" || installedSettings.Profiles[0].Proxy["password"]?.ToString() != "synthetic-secret")
                throw new Exception("Settings were not preserved across operating mode changes.");
            return;
        }
        if (ChannelFixture.Run(args)) return;
        if (args.Contains("--update-install-check")) { UpdateInstallChecks.Run(args.Length == 2 ? args[1] : "now"); return; }
        if (FailoverChecks.RunFixture(args)) return;
        if (args.Contains("--failover-check"))
        {
            try { FailoverChecks.RunAsync().GetAwaiter().GetResult(); }
            catch (Exception error) { Directory.CreateDirectory("artifacts/failover-checks"); File.WriteAllText("artifacts/failover-checks/failure.txt", error.ToString()); throw; }
            return;
        }
        if (CoreProcessChecks.RunFixture(args)) return;
        if (RecoveryChecks.RunFixture(args)) return;
        if (args.Contains("--service-fatal-fixture")) { ServiceLifetime.ExitAfterFailure(() => throw new IOException("Injected event log failure.")); return; }
        if (args.Contains("--service-stability-check")) { ServiceStabilityChecks.RunAsync().GetAwaiter().GetResult(); return; }
        if (args.Contains("--ui-recovery-check") || args.Contains("--startup-check"))
        {
            var recoveryApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(recoveryApp.Dispatcher));
            recoveryApp.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.xaml") });
            if (args.Contains("--startup-check")) StartupChecks.Run();
            else UiRecoveryChecks.Run();
            return;
        }
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
        if (args.Length == 2 && args[0] == "--ipv6-check") { Ipv6Checks.RunAsync(args[1]).GetAwaiter().GetResult(); return; }
        if (args.Length == 2 && args[0] == "--ssh-check") { SshChecks.RunAsync(args[1]).GetAwaiter().GetResult(); return; }
        if (args.Contains("--http3-check")) { Http3Checks.RunAsync().GetAwaiter().GetResult(); return; }
        if (args.Contains("--http3-network-check")) { Http3Checks.RunAsync(network: true).GetAwaiter().GetResult(); return; }
        if (args.Contains("--engine-route-check"))
        {
            try { CheckProbeRouteAsync().GetAwaiter().GetResult(); }
            catch (Exception error) { File.WriteAllText("artifacts/engine-route-check/failure.txt", error.ToString()); throw; }
            return;
        }
        if (args.Contains("--engine-check")) { CheckEngineAsync().GetAwaiter().GetResult(); return; }
        if (args.Contains("--app-update-check")) { AppUpdateChecks.RunAsync().GetAwaiter().GetResult(); return; }
        if (!args.Contains("--ui-only"))
        {
            Http3SpeedChecks.RunAsync().GetAwaiter().GetResult();
            AppUpdateChecks.RunAsync().GetAwaiter().GetResult();
            ControllerChecks.RunAsync().GetAwaiter().GetResult();
            ConfigurationRefreshChecks.RunAsync().GetAwaiter().GetResult();
            FailoverChecks.RunIsolatedAsync().GetAwaiter().GetResult();
            CoreProcessChecks.RunAsync().GetAwaiter().GetResult();
            PerformanceChecks.RunAsync().GetAwaiter().GetResult();
            ServiceChecks.RunAsync().GetAwaiter().GetResult();
            RecoveryChecks.RunAsync().GetAwaiter().GetResult();
            ServiceStabilityChecks.RunAsync().GetAwaiter().GetResult();
            UiRecoveryChecks.RunIsolatedAsync().GetAwaiter().GetResult();
            StartupChecks.RunIsolatedAsync().GetAwaiter().GetResult();
            UpdateInstallChecks.RunIsolatedAsync().GetAwaiter().GetResult();
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.xaml")
        });
        var saved = new System.Collections.Generic.List<Settings>();
        bool rejectSave = false;
        bool slowSave = false;
        using var releaseSave = new System.Threading.ManualResetEventSlim();
        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int diagnosticEntries = 0;
        bool autostartEnabled = false, rejectAutostart = false;
        var fixtureEngine = new TestEngine();
        var testConnection = new ConnectionController(() => fixtureEngine);
        using var updateFeed = new AppUpdateChecks.Feed { Unavailable = true };
        var updateClient = updateFeed.Manager(Path.GetFullPath("artifacts/ui-update-cache/" + Guid.NewGuid().ToString("N")));
        var window = new MainWindow(false, value =>
        {
            if (slowSave)
            {
                slowSave = false;
                saveStarted.TrySetResult();
                if (!releaseSave.Wait(TimeSpan.FromSeconds(10))) throw new IOException("UI did not release the synthetic disk write.");
            }
            if (rejectSave) throw new IOException("Synthetic save failure.");
            saved.Add(PortableConfiguration.Copy(value));
        }, new DiagnosticLog(Path.GetFullPath(AppIdentity.IsDev ? "artifacts/ui-checks-dev/logs" : "artifacts/ui-checks/logs")), enabled =>
        {
            if (rejectAutostart && enabled) throw new IOException("Synthetic task failure.");
            autostartEnabled = enabled;
            return Task.CompletedTask;
        }, () => Task.FromResult(autostartEnabled), () => { diagnosticEntries++; return Task.CompletedTask; }, testConnection, appUpdates: updateClient) { Left = -10000, Top = -10000, ShowInTaskbar = false };
        // Exercise layout without executing startup tasks, autoconnect or any network operations.
        window.Loaded -= typeof(MainWindow).GetMethod("WindowLoaded", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<RoutedEventHandler>(window);
        Assert(!((TabControl)window.FindName("Sections")).IsEnabled && !((Button)window.FindName("ConnectButton")).IsEnabled,
            "Startup cannot edit or overwrite settings before the saved configuration has loaded.");
        try
        {
            string build = ((System.Windows.Documents.Run)window.FindName("BuildInformationText")).Text;
            string version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
            Assert(build.StartsWith($"v{version} · ") && build.Length >= 16, "Footer shows the version and source revision.");
            Assert(window.Title == AppIdentity.DisplayName && window.FindName("AppTitle") is null, "The build's window and header identify its channel.");
            var access = typeof(MainWindow).GetField("canEdit", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var setBusy = typeof(MainWindow).GetMethod("SetBusy", BindingFlags.NonPublic | BindingFlags.Instance)!;
            access.SetValue(window, false);
            ((TabControl)window.FindName("Sections")).IsEnabled = true;
            setBusy.Invoke(window, [false]);
            Assert(((System.Windows.Documents.Run)window.FindName("ReadOnlyModeText")).Text == " · Read-only mode", "Read-only label follows the GitHub link.");
            foreach (string name in new[] { "ConnectButton", "ReconnectButton", "ProfilePicker", "DefaultActionBox", "BypassLanBox", "AutostartBox", "LanguageBox", "TestConnectionButton", "ImportConfigurationButton", "ExportConfigurationButton", "AlwaysMinimizeToTrayBox" })
                Assert(!((Control)window.FindName(name)).IsEnabled, "Read-only control: " + name);
            Assert(((DataGrid)window.FindName("RulesList")).IsEnabled, "Read-only rules remain selectable for copying.");
            Assert(!window.RulesEditable, "Read-only users cannot toggle rules.");
            access.SetValue(window, true);
            ((TabControl)window.FindName("Sections")).IsEnabled = false;
            setBusy.Invoke(window, [false]);
            var fixture = new Settings { DefaultAction = "proxy", Language = "ru" };
            UiTheme.Apply("ru", "auto", window);
            typeof(MainWindow).GetField("settings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, fixture);
            var updateSummary = typeof(MainWindow).GetMethod("UpdateProfileSummary", BindingFlags.NonPublic | BindingFlags.Instance)!;
            updateSummary.Invoke(window, null);
            Assert(((TextBlock)window.FindName("ProfileSummary")).Text.Contains("Добавьте"), "Explain the missing profile.");
            var profile = ProxyProfile.Create("Test proxy");
            profile.Proxy["host"] = "proxy.example.com";
            profile.Data["countryCode"] = "DE";
            fixture.Profiles.Add(profile);
            fixture.ActiveProfileId = profile.Id;
            typeof(MainWindow).GetMethod("ApplySettings", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [fixture]);
            Assert(((TextBlock)window.FindName("ProfileSummary")).Text.Contains("proxy.example.com:443"), "Show the selected proxy endpoint.");
            var settingsField = typeof(MainWindow).GetField("settings", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var applySettings = typeof(MainWindow).GetMethod("ApplySettings", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var originalSettings = PortableConfiguration.Copy((Settings)settingsField.GetValue(window)!);
            var settingsReadyField = typeof(MainWindow).GetField("settingsReady", BindingFlags.NonPublic | BindingFlags.Instance)!;
            bool settingsWereReady = (bool)settingsReadyField.GetValue(window)!;
            settingsReadyField.SetValue(window, false);
            Wait(window, (Task)typeof(MainWindow).GetMethod("RunAppUpdateCheckAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [true, false])!);
            Assert(updateFeed.Requests == 1 && updateClient.StatusKey == "Update files are unavailable.",
                "A manual update check runs while unrelated proxy settings analysis is pending and displays its result.");
            settingsReadyField.SetValue(window, settingsWereReady);
            var pendingSettings = PortableConfiguration.Copy(originalSettings);
            var pendingSsh = ProxyProfile.Create("SSH KZ"); pendingSsh.Proxy["type"] = "SSH";
            pendingSsh.Proxy["host"] = "ssh.example.com"; pendingSsh.Proxy["port"] = 22;
            pendingSsh.Proxy["username"] = "test"; pendingSsh.Proxy["password"] = "secret";
            pendingSettings.Profiles.Add(pendingSsh); pendingSettings.ActiveProfileId = pendingSsh.Id;
            var runningSettings = PortableConfiguration.Copy(originalSettings);
            runningSettings.ActiveProfile!.Data["name"] = "Running H3 profile";
            runningSettings.ActiveProfile.Proxy["type"] = "MASQUE";
            var timer = (DispatcherTimer)typeof(MainWindow).GetField("timer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            timer.Stop();
            {
                var fakeEngine = fixtureEngine;
                Wait(window, testConnection.ConnectAsync(runningSettings));
                var checkedField = typeof(MainWindow).GetField("checkedSettings", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var checkSpeedConnection = typeof(MainWindow).GetMethod("IsCheckedConnectionCurrentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                string? requestedSignature = fakeEngine.AppliedSignature;
                fakeEngine.AppliedSignature = "original-request-before-failover";
                checkedField.SetValue(window, PortableConfiguration.Copy(fakeEngine.AppliedSettings!));
                var currentCheck = (Task<bool>)checkSpeedConnection.Invoke(window, null)!;
                Wait(window, currentCheck);
                Assert(currentCheck.Result, "Speed diagnostics compare applied settings rather than the requested connection signature.");
                var differentSettings = PortableConfiguration.Copy(fakeEngine.AppliedSettings!);
                differentSettings.ActiveProfile!.Proxy["port"] = 8443;
                checkedField.SetValue(window, differentSettings);
                var changedCheck = (Task<bool>)checkSpeedConnection.Invoke(window, null)!;
                Wait(window, changedCheck);
                Assert(!changedCheck.Result, "A changed active proxy still requires diagnostics before speed testing.");
                checkedField.SetValue(window, null);
                fakeEngine.AppliedSignature = requestedSignature;
                var initialTrayText = ((System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!).Text;
                Assert(initialTrayText.Contains("Running H3 profile [") && initialTrayText.Contains("MASQUE"),
                    "The connection event updates tray profile and type immediately, before settings or statistics refresh.");
                try
                {
                    applySettings.Invoke(window, [pendingSettings]);
                    Layout(window);
                    string summary = ((TextBlock)window.FindName("ProfileSummary")).Text;
                    Assert(window.FindName("TransportText") is null, "The status line has no negotiated proxy protocol indicator.");
                    var status = (TextBlock)window.FindName("StatusText");
                    var serviceStatus = (TextBlock)window.FindName("ServiceStateText");
                    var statusInline = (System.Windows.Documents.InlineUIContainer)status.Parent;
                    var statusLine = (TextBlock)statusInline.Parent;
                    var statusItems = statusLine.Inlines.OfType<System.Windows.Documents.InlineUIContainer>().ToArray();
                    Assert(statusItems.Length == 2 && statusItems[0].Child == status && statusItems[1].Child == serviceStatus,
                        "Connection and service status are adjacent without a protocol placeholder.");
                    serviceStatus.Visibility = Visibility.Visible;
                    serviceStatus.Text = "Service: running";
                    Layout(window);
                    double Baseline(TextBlock text) => text.TranslatePoint(new Point(0, text.BaselineOffset), statusLine).Y;
                    Assert(Math.Abs(Baseline(status) - Baseline(serviceStatus)) <= 1,
                        "Connection and service text share a baseline despite different font sizes.");
                    var trayIcon = (System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
                    Assert(summary.Contains("Running H3 profile") && summary.Contains("MASQUE") && !summary.Contains("SSH KZ"), "A pending SSH selection cannot replace the running profile name or mix SSH with the old H3 transport.");
                    Assert(trayIcon.Text.Contains("Running H3 profile") && trayIcon.Text.EndsWith("[" + fakeEngine.AppliedSettings!.ActiveProfile!.TypeLabel + "]") && !trayIcon.Text.Contains('\n') && !trayIcon.Text.Contains("SSH KZ") && !trayIcon.Text.Contains("TLS"), "Tray details show only the applied profile and its type.");
                    fakeEngine.AppliedSettings!.ActiveProfile!.Data["name"] = new string('x', 200) + "😀";
                    updateSummary.Invoke(window, null);
                    Assert(trayIcon.Text.Length <= 127 && trayIcon.Text.EndsWith("[" + fakeEngine.AppliedSettings!.ActiveProfile!.TypeLabel + "]") && !trayIcon.Text.Contains('\n') && trayIcon.Text.Contains("…"), "Long profile names fit the native tray tooltip without losing the profile type.");
                    fakeEngine.AppliedSettings.ActiveProfile.Proxy["type"] = "HTTPS";
                    fakeEngine.Http3Selected = false; fakeEngine.UsedHttp3Fallback = true;
                    updateSummary.Invoke(window, null);
                    Assert(trayIcon.Text.EndsWith("[HTTPS]") && !trayIcon.Text.Contains("HTTP/1.1") && !trayIcon.Text.Contains("HTTP/3"), "HTTP/3 fallback keeps the profile type without reporting a negotiated protocol.");
                    fakeEngine.AppliedSettings.ActiveProfile.Proxy["preferHttp2"] = true;
                    updateSummary.Invoke(window, null);
                    Assert(trayIcon.Text.EndsWith("[HTTPS]") && !trayIcon.Text.Contains("HTTP/1.1") && !trayIcon.Text.Contains("HTTP/2"), "Do not label H2/H1 negotiation as a known HTTP version.");
                    Assert(((Button)window.FindName("ConnectButton")).IsEnabled && ((Button)window.FindName("ReconnectButton")).IsEnabled, "Accept-new enables SSH reconnect without a manually pasted server key.");
                    fakeEngine.AppliedSettings = pendingSettings;
                    fakeEngine.Http3Selected = false;
                    fakeEngine.UsedHttp3Fallback = false;
                    updateSummary.Invoke(window, null);
                    Assert(((TextBlock)window.FindName("ProfileSummary")).Text.Contains("SSH KZ") && !((TextBlock)window.FindName("ProfileSummary")).Text.Contains("HTTP/3"), "After reconnect the summary switches to the applied SSH profile and drops H3.");
                    Assert(trayIcon.Text.Contains("SSH KZ") && trayIcon.Text.EndsWith("SSH KZ [SSH]"), "SSH updates the window and tray without stale H3 details.");
                    Assert(trayIcon.Text == AppIdentity.DisplayName + " — SSH KZ [SSH]", "Application, profile and SSH type occupy one tooltip line.");
                    fakeEngine.AppliedSettings.ActiveProfile!.Proxy["type"] = "SSH_JUMP";
                    updateSummary.Invoke(window, null);
                    Assert(!trayIcon.Text.Contains('\n') && trayIcon.Text.EndsWith("[" + fakeEngine.AppliedSettings.ActiveProfile.TypeLabel + "]"),
                        "SSH Jump does not repeat SSH on a separate tooltip line.");
                    fakeEngine.AppliedSettings.ActiveProfile.Proxy["type"] = "SSH";
                    Wait(window, testConnection.DisconnectAsync());
                    Assert(!trayIcon.Text.Contains("SSH KZ"), "Disconnect updates the tray immediately without a later refresh.");
                    updateSummary.Invoke(window, null);
                    Assert(!trayIcon.Text.Contains("SSH KZ"), "Disconnect clears active transport and profile details.");
                    string key = "ssh-ed25519 " + Convert.ToBase64String(Convert.FromHexString("0000000B7373682D6564323535313900000020" + new string('0', 64)));
                    var update = new SshHostKeyUpdate(pendingSsh.Id, pendingSsh.Name, pendingSsh.Host, pendingSsh.Port, "", SshConfiguration.Fingerprint(key), key);
                    Wait(window, (Task)typeof(MainWindow).GetMethod("SaveSshHostKey", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [update])!);
                    Layout(window);
                    Assert(saved[^1].ActiveProfile!.Proxy["trustedHostKey"]!.ToString() == update.Fingerprint, "Accept-new persists the first SSH fingerprint through the normal settings store.");
                    var keyDialog = new SshHostKeyWindow(update);
                    keyDialog.Show();
                    Layout(keyDialog);
                    var keyButtons = Descendants(keyDialog).OfType<Button>().ToArray();
                    Assert(keyButtons.Single(button => button.IsDefault).IsCancel, "Changed SSH keys default to cancelling the connection.");
                    Assert(Descendants(keyDialog).OfType<TextBox>().Count(box => box.IsReadOnly) == 2, "Both fingerprints can be selected and copied.");
                    keyDialog.Close();
                }
                finally { Wait(window, testConnection.DisconnectAsync()); applySettings.Invoke(window, [originalSettings]); timer.Start(); }
            }
            ((CheckBox)window.FindName("AutoConnectBox")).IsChecked = false;
            var rules = (ObservableCollection<RoutingRule>)typeof(MainWindow).GetField("rules", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            rules.Clear();
            rules.Add(new RoutingRule { Source = "folder", Path = @"C:\Apps\Browser", Destination = "*.example.com" });
            window.Show();
            Layout(window);
            var commit = typeof(MainWindow).GetMethod("CommitSettingsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var beforeSlowSave = ((Settings)settingsField.GetValue(window)!).Copy();
            object profileSource = ((ComboBox)window.FindName("ProfilePicker")).ItemsSource;
            object ruleSource = ((DataGrid)window.FindName("RulesList")).ItemsSource;
            slowSave = true;
            var slowSnapshot = beforeSlowSave.Copy(); slowSnapshot.AutoConnect = !slowSnapshot.AutoConnect;
            var slowCommit = (Task)commit.Invoke(window, [slowSnapshot])!;
            Wait(window, saveStarted.Task);
            bool pulse = false;
            Wait(window, window.Dispatcher.InvokeAsync(() => pulse = true, DispatcherPriority.Input).Task);
            Assert(pulse && !slowCommit.IsCompleted, "Dispatcher processes input while persistence is blocked on disk.");
            var nextSnapshot = slowSnapshot.Copy(); nextSnapshot.ShowAllConnections = true;
            var nextCommit = (Task)commit.Invoke(window, [nextSnapshot])!;
            var lastSnapshot = nextSnapshot.Copy(); lastSnapshot.AutoConnect = false;
            var lastCommit = (Task)commit.Invoke(window, [lastSnapshot])!;
            releaseSave.Set();
            Wait(window, Task.WhenAll(slowCommit, nextCommit, lastCommit)); Layout(window);
            Assert(saved[^1].ShowAllConnections && !saved[^1].AutoConnect, "Rapid UI changes save their latest combined state.");
            Assert(ReferenceEquals(profileSource, ((ComboBox)window.FindName("ProfilePicker")).ItemsSource) && ReferenceEquals(ruleSource, ((DataGrid)window.FindName("RulesList")).ItemsSource), "Preference changes preserve profile and rule views.");
            Wait(window, (Task)commit.Invoke(window, [beforeSlowSave])!); Layout(window);

            timer.Stop();
            Wait(window, testConnection.ConnectAsync((Settings)settingsField.GetValue(window)!));
            var refresh = typeof(MainWindow).GetMethod("RefreshConnectionsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Wait(window, (Task)refresh.Invoke(window, [false])!);
            int polls = fixtureEngine.Polls;
            Assert(polls > 0 && fixtureEngine.PollThread != Environment.CurrentManagedThreadId, "Connection decoding runs outside Dispatcher.");
            fixtureEngine.Connections = _ => Task.FromResult(new ConnectionSnapshot([], 2000, 0, 0));
            Wait(window, (Task)refresh.Invoke(window, [false])!);
            polls = fixtureEngine.Polls;
            Wait(window, (Task)refresh.Invoke(window, [true])!);
            Assert(fixtureEngine.Polls == polls, "Scheduled polling backs off for large connection tables.");
            Wait(window, (Task)refresh.Invoke(window, [false])!);
            Assert(fixtureEngine.Polls == polls + 1, "Explicit refresh bypasses the polling delay.");
            fixtureEngine.Connections = null;
            polls = fixtureEngine.Polls;
            var otherWindow = new Window { Width = 200, Height = 100, Owner = window };
            otherWindow.Show(); otherWindow.Activate(); Layout(otherWindow);
            Wait(window, (Task)refresh.Invoke(window, [false])!);
            Assert(!window.IsActive && fixtureEngine.Polls == polls + 1, "A visible unfocused window continues polling connections.");
            polls = fixtureEngine.Polls;
            otherWindow.Close(); window.Activate(); Layout(window);

            window.WindowState = WindowState.Minimized;
            Wait(window, (Task)refresh.Invoke(window, [false])!);
            Assert(fixtureEngine.Polls == polls, "A minimized window does not poll connections.");
            window.WindowState = WindowState.Normal; Layout(window);

            ((TabControl)window.FindName("Sections")).SelectedIndex = 3;
            Wait(window, (Task)refresh.Invoke(window, [false])!);
            Assert(fixtureEngine.Polls == polls, "An inactive connections page does not poll the core.");
            ((TabControl)window.FindName("Sections")).SelectedIndex = 0;
            window.Hide();
            Wait(window, (Task)refresh.Invoke(window, [false])!);
            Assert(fixtureEngine.Polls == polls, "A hidden tray window does not poll the core.");
            window.Show();
            Wait(window, testConnection.DisconnectAsync()); timer.Start();
            saved.Clear();
            var autoConnect = (CheckBox)window.FindName("AutoConnectBox");
            autoConnect.IsChecked = true;
            autoConnect.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Layout(window);
            Assert(saved.Count == 1 && saved[^1].AutoConnect, "A setting change is saved immediately.");
            ((ComboBox)window.FindName("DefaultActionBox")).SelectedIndex = 1;
            Layout(window);
            Assert(saved.Count == 2 && saved[^1].DefaultAction == "system", "A selection change is saved immediately.");
            rules.Add(new RoutingRule { Destination = "example.net", Action = "block" });
            Layout(window);
            Assert(saved[^1].Rules.Count == 2, "Adding a rule saves without a Save button.");
            rules.Move(1, 0);
            Layout(window);
            Assert(saved[^1].Rules[0].Destination == "example.net", "Reordering rules saves immediately.");
            rules.RemoveAt(0);
            Layout(window);
            Assert(saved[^1].Rules.Count == 1, "Deleting a rule saves immediately.");
            Layout(window);
            int previousSaves = saved.Count;
            typeof(MainWindow).GetMethod("ApplySettings", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [saved[^1]]);
            Layout(window);
            Assert(saved.Count == previousSaves, "Loading settings must not write them back.");
            rejectSave = true;
            autoConnect.IsChecked = false;
            autoConnect.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Layout(window);
            Assert(autoConnect.IsChecked == true, "A failed save restores the persisted value.");
            rejectSave = false;
            ((TextBlock)window.FindName("MessageText")).Text = "";
            var sections = (TabControl)window.FindName("Sections");
            var connect = (Button)window.FindName("ConnectButton");
            string output = Path.GetFullPath(AppIdentity.IsDev ? "artifacts/ui-checks-dev" : "artifacts/ui-checks");
            Directory.CreateDirectory(output);

#pragma warning disable WPF0001
            foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                window.ThemeMode = theme;
                sections.SelectedIndex = 0;
                Layout(window);
                foreach (TabItem tab in sections.Items)
                {
                    var presenter = Descendants(tab).OfType<ContentPresenter>().First(item => item.Content?.ToString() == tab.Header.ToString());
                    var center = presenter.TransformToAncestor(tab).Transform(new Point(presenter.ActualWidth / 2, 0));
                    Assert(Math.Abs(center.X - tab.ActualWidth / 2) < 1.1, "Tab headers must be centered.");
                }
                Assert(Descendants((ComboBox)window.FindName("ProfilePicker")).OfType<TextBlock>().Any(text => text.Text.Contains("HTTPS")), "Profile picker displays the transport type.");
                Assert(connect.ActualHeight is >= 30 and <= 40, "Connect button must stay compact.");
                Assert(connect.ActualWidth is >= 120 and <= 180, "Connect button must not stretch.");
                Assert(Math.Abs(connect.ActualWidth - ((Button)window.FindName("ReconnectButton")).ActualWidth) < 0.1, "Connect and reconnect have identical widths.");
                Assert(connect.Style == window.FindResource("AccentButtonStyle"), "Use the native Fluent accent button.");
                Assert(connect.FontFamily.Source.Contains("Segoe UI"), "Controls use the Windows UI font.");
                Assert(Descendants(window).OfType<Image>().All(image => image.Source is null || image.Source.ToString()!.Contains("/Assets/Flags/")), "Only country flags appear in the content; no duplicate header logo.");
                Assert(!Descendants(window).OfType<Button>().Any(button => button.Content as string == "Выход"), "Exit belongs in the menu.");
                var headers = sections.Items.Cast<TabItem>().ToArray();
                Assert(headers.Length == 6, "Six navigation sections.");
                Assert(headers.All(header => Math.Abs(header.ActualWidth - headers[0].ActualWidth) < 1), "Navigation headers have equal widths.");
                for (int i = 0; i < headers.Length; i++)
                {
                    sections.SelectedIndex = i;
                    Layout(window);
                    foreach (string tableName in new[] { "ConnectionsGrid", "RulesList", "SpeedResultsGrid" })
                    {
                        var table = (DataGrid)window.FindName(tableName);
                        var themeBackground = (SolidColorBrush)table.FindResource("SolidBackgroundFillColorBaseBrush");
                        Assert(table.Background is SolidColorBrush background && background.Color == themeBackground.Color && background.Color.A == 255,
                            "Empty and inactive tables have an opaque theme background, including after theme changes.");
                    }
                    if (i == 0)
                    {
                        var emptyTable = (DataGrid)window.FindName("ConnectionsGrid");
                        Assert(emptyTable.Columns.Sum(column => column.ActualWidth) >= emptyTable.ActualWidth - 40,
                            "Empty connection headers fill the viewport after switching themes.");
                    }
                    var indicator = (Border)headers[i].Template.FindName("SelectionIndicator", headers[i]);
                    Capture((Visual)window.Content, Path.Combine(output, $"{theme}-{i}.png"));
                    Assert(indicator.Visibility == Visibility.Visible && indicator.ActualHeight is >= 2 and <= 4, $"Selected section needs a visible indicator at the current DPI: {theme}/{i}, {indicator.Visibility}, height={indicator.ActualHeight}.");
                    Assert(headers[i].FontWeight == FontWeights.Normal, "Navigation text remains regular; the indicator marks selection.");
                }
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                Layout(window);
                foreach (TabItem tab in sections.Items)
                {
                    var presenter = Descendants(tab).OfType<ContentPresenter>().First(item => item.Content?.ToString() == tab.Header.ToString());
                    var center = presenter.TransformToAncestor(tab).Transform(new Point(presenter.ActualWidth / 2, 0));
                    Assert(Math.Abs(center.X - tab.ActualWidth / 2) < 1.1, "Tab headers must be centered.");
                }
                Assert(Descendants((ComboBox)window.FindName("ProfilePicker")).OfType<TextBlock>().Any(text => text.Text.Contains("HTTPS")), "Profile picker displays the transport type.");
                Assert(connect.ActualHeight <= 40, "Compact button at the minimum window size.");
                Capture((Visual)window.Content, Path.Combine(output, $"{theme}-minimum.png"));
                window.Width = 1100;
                window.Height = 740;
            }
#pragma warning restore WPF0001
            Assert(!Descendants(window).OfType<Button>().Any(button => button.Content as string == "Сохранить"), "Main settings do not have Save buttons.");
            sections.SelectedIndex = 1;
            var profileList = (ListBox)window.FindName("ProfilesList");
            var previousSource = profileList.ItemsSource;
            profileList.ItemsSource = Enumerable.Range(0, 100).Select(index =>
            {
                var item = profile.Copy();
                item.Data["id"] = "scroll-" + index;
                item.Data["name"] = "Profile " + index;
                item.Data["color"] = index % ProfileAppearance.Colors.Count;
                item.Data["countryCode"] = new[] { "DE", "US", "JP", "GB" }[index % 4];
                return item;
            }).ToArray();
            Layout(window);
            var scroll = Descendants(profileList).OfType<ScrollViewer>().First();
            Assert(VirtualizingPanel.GetScrollUnit(profileList) == ScrollUnit.Pixel && scroll.ExtentHeight > 1000, "Profile scrolling uses pixels rather than whole cards.");
            scroll.LineDown();
            Layout(window);
            Assert(scroll.VerticalOffset is > 0 and <= 32, "A scroll line must move a small number of pixels.");
            scroll.ScrollToVerticalOffset(0); Layout(window);
            double expectedWheel = WindowInput.WheelDistance(-120, SystemParameters.WheelScrollLines,
                scroll.FontSize * scroll.FontFamily.LineSpacing, scroll.ViewportHeight);
            scroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            Layout(window);
            Assert(Math.Abs(scroll.VerticalOffset - expectedWheel) < 1.1, "Mouse wheel honors Windows lines using text line height.");
            Assert(WindowInput.WheelDistance(-120, 0, 20, 400) == 0 && WindowInput.WheelDistance(-120, -1, 20, 400) == 400,
                "Zero-line and page-scroll system settings.");
            Capture((Visual)window.Content, Path.Combine(output, "profiles-scroll.png"));
            profileList.ItemsSource = previousSource;
            var autostart = (CheckBox)window.FindName("AutostartBox");
            if (AppIdentity.IsDev) Assert(!autostart.IsEnabled, "DEV cannot register a competing startup entry.");
            else
            {
            autostart.IsChecked = true; autostart.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Layout(window);
            Assert(autostartEnabled && saved[^1].LaunchAtSignIn == true, "Autostart applies immediately through the OS adapter.");
            autostart.IsChecked = false; autostart.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Layout(window);
            rejectAutostart = true;
            autostart.IsChecked = true; autostart.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Layout(window);
            Assert(!autostartEnabled && autostart.IsChecked == false && saved[^1].LaunchAtSignIn == false, "Failed autostart reverts both UI and stored preference.");
            rejectAutostart = false;
            }
            ((ComboBox)window.FindName("LogSizeBox")).Text = "25";
            typeof(MainWindow).GetMethod("SaveLogSize", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
            Layout(window);
            Assert(saved[^1].LogSizeMb == 25, "Log size autosaves.");
            Assert(((CheckBox)window.FindName("ShowAllConnectionsBox")).IsChecked == false, "Default-mode connections are hidden initially.");
            var showAll = (CheckBox)window.FindName("ShowAllConnectionsBox");
            showAll.IsChecked = true;
            showAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Layout(window);
            Assert(saved[^1].ShowAllConnections, "Show all connections saves immediately.");
            typeof(MainWindow).GetMethod("ApplySettings", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [PortableConfiguration.Copy(saved[^1])]);
            Assert(showAll.IsChecked == true, "Show all connections restores from saved settings.");
            var language = (ComboBox)window.FindName("LanguageBox");
            language.SelectedIndex = 0; Layout(window);
            Layout(window);
            Assert(saved[^1].Language == "en" && ((TabItem)sections.Items[3]).Header as string == "Settings", "English resources update in an open window and persist.");
            Assert(ProfileAppearance.Country("DE").Name == "Germany", "Country labels follow the selected application language.");
            Assert(((Button)window.FindName("ConnectButton")).Content as string == "Connect", "Runtime button labels switch to English.");
            var fingerprints = (ComboBox)window.FindName("TlsFingerprintBox");
            Assert(((ComboBoxItem)fingerprints.Items[0]).Content as string == "Default (Chrome)", "Default fingerprint uses its display name without inner padding spaces.");
            fingerprints.SelectedIndex = 1;
            Layout(window);
            Assert(saved[^1].TlsFingerprint == "CHROME_ANDROID", "TCP fingerprint autosaves.");
            var bootstrapDns = (ComboBox)window.FindName("BootstrapDnsBox");
            bootstrapDns.SelectedIndex = 3;
            Layout(window);
            Assert(saved[^1].BootstrapDnsProvider == "GOOGLE", "Bootstrap DNS autosaves.");
            var blockIpv6 = (CheckBox)window.FindName("BlockDisabledIpv6Box");
            Assert(blockIpv6.IsChecked == true, "IPv6 blocking defaults to enabled.");
            blockIpv6.IsChecked = false;
            blockIpv6.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Layout(window);
            Assert(!saved[^1].BlockDisabledIpv6, "IPv6 blocking preference autosaves.");
            var systemIpv6 = (CheckBox)window.FindName("SystemAllowIpv6Box");
            systemIpv6.IsChecked = true;
            systemIpv6.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Layout(window);
            Assert(saved[^1].SystemAllowIpv6, "System IPv6 permission autosaves.");
            var coreLogLevel = (ComboBox)window.FindName("CoreLogLevelBox");
            coreLogLevel.SelectedItem = coreLogLevel.Items.Cast<ComboBoxItem>().Single(item => (string)item.Tag == "debug");
            Layout(window);
            Assert(saved[^1].CoreLogLevel == "debug", "Core log level autosaves.");
            var mtu = (TextBox)window.FindName("MtuBox");
            mtu.Text = "1400";
            mtu.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Layout(window);
            Assert(saved[^1].TunMtu == 1400, "MTU autosaves on leaving the field.");
            ((ComboBox)window.FindName("TrafficUnitsBox")).SelectedIndex = 1;
            Layout(window);
            Assert(saved[^1].TrafficUnits == "SI", "Traffic units autosave.");
            ((ComboBox)window.FindName("SshAuthModeBox")).SelectedIndex = 1;
            Layout(window);
            Assert(SshConfiguration.AuthMode(saved[^1]) == "PASSWORD_ONLY", "SSH authentication mode autosaves in portable shared options.");
            typeof(MainWindow).GetMethod("ApplySettings", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [PortableConfiguration.Copy(saved[^1])]);
            Assert((string)((ComboBoxItem)bootstrapDns.SelectedItem).Tag == "GOOGLE", "Bootstrap DNS restores from saved settings.");
            Assert((string)((ComboBoxItem)coreLogLevel.SelectedItem).Tag == "debug", "Core log level restores from saved settings.");
            foreach (var gridName in new[] { "ConnectionsGrid", "RulesList", "SpeedResultsGrid" })
            {
                var headers = ((DataGrid)window.FindName(gridName)).Columns.Select(column => (string)column.Header).ToArray();
                Assert(headers[0] == (gridName == "SpeedResultsGrid" ? "Metric" : gridName == "RulesList" ? "Enabled" : "Application") && headers.All(header => !System.Text.RegularExpressions.Regex.IsMatch(header, "[А-Яа-яЁё]")),
                    gridName + " column headers switch to English, including hidden tabs.");
            }
            var trayMenu = (ContextMenu)typeof(MainWindow).GetField("trayMenu", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Assert(trayMenu.PlacementTarget == window && ((MenuItem)trayMenu.Items[0]).Header as string == "Open " + AppIdentity.DisplayName, "Tray uses the application's WPF menu and language.");
            var recoveredTray = (System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            string tooltipBeforeRecovery = recoveredTray.Text;
            var trayRegistration = typeof(MainWindow).Assembly.GetType("WindowsMegaProxy.TrayRegistration")!
                .GetMethod("Exists", BindingFlags.Static | BindingFlags.NonPublic)!;
            bool TrayExists() => (bool)trayRegistration.Invoke(null, [recoveredTray])!;
            bool shellAvailable = System.Diagnostics.Process.GetProcessesByName("explorer")
                .Any(process => process.SessionId == System.Diagnostics.Process.GetCurrentProcess().SessionId);
            recoveredTray.Visible = false;
            Assert(!TrayExists(), "Deleting the tray icon removes its actual shell registration.");
            int taskbarMessage = (int)typeof(MainWindow).GetField("TaskbarCreatedMessage", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            Assert(taskbarMessage != 0, "The taskbar creation message is registered.");
            typeof(MainWindow).GetMethod("RestartMessage", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window,
                [IntPtr.Zero, taskbarMessage, IntPtr.Zero, IntPtr.Zero, false]);
            Layout(window);
            Assert(recoveredTray.Visible && recoveredTray.Text == tooltipBeforeRecovery,
                "Taskbar creation restores the tray icon without changing its connection status.");
            if (shellAvailable) Assert(TrayExists(), "Taskbar recovery registers the icon in Explorer, not only in NotifyIcon.Visible.");
            recoveredTray.Visible = false;
            // Reproduce NotifyIcon's state after NIM_ADD failed while Explorer was starting.
            typeof(System.Windows.Forms.NotifyIcon).GetField("_visible", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(recoveredTray, true);
            typeof(System.Windows.Forms.NotifyIcon).GetField("_added", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(recoveredTray, true);
            Assert(recoveredTray.Visible && !TrayExists(), "The fixture reproduces a visible flag without a shell icon.");
            typeof(MainWindow).GetMethod("CheckTrayIcon", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
            if (shellAvailable) Assert(TrayExists(), "The independent watchdog restores a missing shell registration without a TaskbarCreated event.");
            typeof(MainWindow).GetMethod("UpdateSpeedResults", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window,
                [new SpeedResult("Without profile", Status: "Waiting"), new SpeedResult("Through profile", Status: "Error")]);
            Assert(((DataGrid)window.FindName("SpeedResultsGrid")).Items.Cast<SpeedMetricRow>().Last() is { Metric: "Status", Direct: "Waiting", Profile: "Error" }, "Speed results use English display labels.");
            var preferenceThemeBox = (ComboBox)window.FindName("ThemeBox");
            preferenceThemeBox.SelectedIndex = 2; Layout(window);
#pragma warning disable WPF0001
            Layout(window);
            Assert(saved[^1].Theme == "dark" && window.ThemeMode == ThemeMode.Dark, "Theme changes apply and save immediately.");
#pragma warning restore WPF0001
            window.Hide();
            trayMenu.IsOpen = true; Layout(window); trayMenu.UpdateLayout();
            Assert(trayMenu.IsVisible && trayMenu.Background is SolidColorBrush { Color.R: < 128 }, "Tray menu opens in the dark app theme while the main window is hidden.");
            var menuOrigin = trayMenu.PointToScreen(new Point());
            var menuEnd = trayMenu.PointToScreen(new Point(trayMenu.ActualWidth, trayMenu.ActualHeight));
            var cursorPosition = System.Windows.Forms.Cursor.Position;
            var menuArea = System.Windows.Forms.Screen.FromPoint(cursorPosition).WorkingArea;
            Assert(menuOrigin.X >= menuArea.Left - 2 && menuOrigin.Y >= menuArea.Top - 2 && menuEnd.X <= menuArea.Right + 2 && menuEnd.Y <= menuArea.Bottom + 2,
                "The tray menu stays inside the cursor monitor's work area.");
            Assert(Math.Abs(menuOrigin.X - cursorPosition.X) <= menuEnd.X - menuOrigin.X + 16 &&
                Math.Abs(menuOrigin.Y - cursorPosition.Y) <= menuEnd.Y - menuOrigin.Y + 64,
                "The hidden-window tray menu opens beside the cursor, not at the screen origin.");
            Capture(trayMenu, Path.Combine(output, "tray-dark.png"));
            trayMenu.IsOpen = false;
            window.Show();
            preferenceThemeBox.SelectedIndex = 1; Layout(window);
            trayMenu.IsOpen = true; Layout(window); trayMenu.UpdateLayout();
            Assert(trayMenu.Background is SolidColorBrush { Color.R: > 128 }, "Tray menu switches to the light app theme.");
            Capture(trayMenu, Path.Combine(output, "tray-light.png"));
            trayMenu.IsOpen = false;
            preferenceThemeBox.SelectedIndex = 0;
            language.SelectedIndex = 1; Layout(window);
            Layout(window);
            Assert(saved[^1].Language == "ru" && ProfileAppearance.Country("DE").Name == "Германия", "Russian remains an explicit saved translation.");
            foreach (var gridName in new[] { "ConnectionsGrid", "RulesList", "SpeedResultsGrid" })
                Assert(((DataGrid)window.FindName(gridName)).Columns[0].Header as string == (gridName == "SpeedResultsGrid" ? "Параметр" : gridName == "RulesList" ? "Включено" : "Приложение"), "Table headers switch back to Russian.");
            Assert(((MenuItem)trayMenu.Items[0]).Header as string == Ui.T("Open MegaProxy").Replace("MegaProxy", AppIdentity.DisplayName), "Tray menu follows language changes.");
            var groupedRows = new[]
            {
                new ConnectionRow("z-system", "example.com:443", "TCP", "System", "0 B", "0 B", 2),
                new ConnectionRow("a-profile", "example.com:443", "TCP", "Test proxy", "0 B", "0 B", 0),
                new ConnectionRow("a-blocked", "example.com:443", "TCP", "Blocked", "0 B", "0 B", 1),
                new ConnectionRow("z-profile", "example.com:443", "TCP", "Test proxy", "0 B", "0 B", 0)
            };
            var updateConnections = typeof(MainWindow).GetMethod("UpdateConnections", BindingFlags.NonPublic | BindingFlags.Instance)!;
            sections.SelectedIndex = 0;
            var manyRows = Enumerable.Range(0, 1000).Select(i => new ConnectionRow(@"C:\Synthetic\App.exe", "example.com:443", "TCP", "Profile", "0 B", "0 B", i % 3, id: i.ToString())).ToArray();
            updateConnections.Invoke(window, [manyRows]);
            Layout(window);
            var virtualGrid = (DataGrid)window.FindName("ConnectionsGrid");
            Assert(ScrollViewer.GetCanContentScroll(virtualGrid) && Descendants(virtualGrid).OfType<DataGridRow>().Count() < 100,
                "Grouped connection tables must realize only visible rows, not all 1,000 connections.");
            Assert(ScrollViewer.GetCanContentScroll((DataGrid)window.FindName("RulesList")), "Rules also retain logical scrolling and row virtualization.");
            updateConnections.Invoke(window, [groupedRows]);
            var connectionView = (System.Windows.Data.ListCollectionView)((DataGrid)window.FindName("ConnectionsGrid")).ItemsSource;
            connectionView.SortDescriptions.Add(new System.ComponentModel.SortDescription("Process", System.ComponentModel.ListSortDirection.Descending));
            Assert(connectionView.Groups!.Cast<System.Windows.Data.CollectionViewGroup>().Select(group => (int)group.Name).SequenceEqual(new[] { 0, 1, 2 }), "Connection groups retain proxy, blocked, system order regardless of row sorting.");
            Assert(((System.Windows.Data.CollectionViewGroup)connectionView.Groups[0]).Items.Cast<ConnectionRow>().Select(row => row.Process).SequenceEqual(new[] { "z-profile", "a-profile" }), "Column sorting applies within each connection group.");
            updateConnections.Invoke(window, [groupedRows]);
            connectionView = (System.Windows.Data.ListCollectionView)((DataGrid)window.FindName("ConnectionsGrid")).ItemsSource;
            Assert(connectionView.SortDescriptions.Count == 1 && connectionView.SortDescriptions[0].Direction == System.ComponentModel.ListSortDirection.Descending, "Refreshing connections preserves the chosen row sorting.");
            sections.SelectedIndex = 0; Layout(window);
            var liveGrid = (DataGrid)window.FindName("ConnectionsGrid");
            liveGrid.SelectedItem = groupedRows[1];
            liveGrid.Focus();
            var changedRows = groupedRows.Select(row => row.Process == "a-profile"
                ? new ConnectionRow(row.Process, row.Destination, row.Network, row.Route, "2 KiB", "3 KiB", 0, 2048, 3072)
                : row).Append(new ConnectionRow("new-process", "new.example:443", "TCP", "System", "0 B", "0 B")).ToArray();
            updateConnections.Invoke(window, [changedRows]);
            Layout(window);
            Assert(ReferenceEquals(liveGrid.ItemsSource, connectionView) && ReferenceEquals(liveGrid.SelectedItem, groupedRows[1]), "Polling keeps the collection and selected connection alive.");
            Assert(groupedRows[1].UploadedBytes == 2048 && connectionView.Cast<ConnectionRow>().Any(row => row.Process == "new-process"), "A selected table keeps receiving new connections and counter updates.");
            updateConnections.Invoke(window, [changedRows.Where(row => row.Process != "new-process").ToArray()]);
            Assert(!connectionView.Cast<ConnectionRow>().Any(row => row.Process == "new-process"), "Ended connections are removed from the existing view.");
            connectionView.SortDescriptions.Clear();
            connectionView.SortDescriptions.Add(new System.ComponentModel.SortDescription("UploadedBytes", System.ComponentModel.ListSortDirection.Descending));
            Layout(window);
            Assert(((System.Windows.Data.CollectionViewGroup)connectionView.Groups![0]).Items.Cast<ConnectionRow>().First().Process == "a-profile", "Traffic sorting uses numeric counters.");
            updateConnections.Invoke(window, [groupedRows.Select(row => row.Process == "z-profile"
                ? new ConnectionRow(row.Process, row.Destination, row.Network, row.Route, "4 KiB", "0 B", 0, 4096) : row).ToArray()]);
            Layout(window);
            Assert(((System.Windows.Data.CollectionViewGroup)connectionView.Groups![0]).Items.Cast<ConnectionRow>().First().Process == "z-profile", "Live counter updates reorder rows within their existing route group.");
            connectionView.SortDescriptions.Clear();
            connectionView.SortDescriptions.Add(new System.ComponentModel.SortDescription("Process", System.ComponentModel.ListSortDirection.Descending));
            Capture((Visual)window.Content, Path.Combine(output, "connection-groups.png"));
            ((DataGrid)window.FindName("SpeedResultsGrid")).Visibility = Visibility.Collapsed;
            var connectionsContent = (DependencyObject)((TabItem)sections.Items[0]).Content;
            Assert(!Descendants(connectionsContent).Contains((Button)window.FindName("TestConnectionButton")), "The connections page has no diagnostic button.");
            Assert(window.FindName("RttText") is null, "No synthetic RTT is shown in live connection statistics.");
            var diagnosticTab = (TabItem)window.FindName("DiagnosticsTab");
            Assert(((TabItem)sections.Items[sections.Items.IndexOf(diagnosticTab) - 1]).Header as string == "Настройки", "Diagnostics is immediately to the right of settings.");
            Assert(!Descendants((DependencyObject)((TabItem)sections.Items[3]).Content).OfType<TextBlock>().Any(text => text.Text.StartsWith("Закрытие окна")), "Settings have no long explanatory footer.");
            Assert(((StackPanel)window.FindName("SpeedPanel")).Visibility == Visibility.Collapsed, "Speed measurements stay locked until diagnostics succeed.");
            fixtureEngine.Start = token => Task.Delay(System.Threading.Timeout.Infinite, token);
            var pendingConnection = testConnection.ConnectAsync((Settings)settingsField.GetValue(window)!);
            Assert(((System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!).Text ==
                AppIdentity.DisplayName + " — " + Ui.T("Connecting…"), "The tray immediately shows connection progress instead of disconnected.");
            int blockedEntries = diagnosticEntries;
            sections.SelectedItem = diagnosticTab; Layout(window);
            Assert(diagnosticEntries == blockedEntries && testConnection.State == ConnectionState.Connecting, "Entering diagnostics during startup does not launch an automatic check.");
            Assert(((Button)window.FindName("ConnectButton")).IsEnabled && ((Button)window.FindName("ConnectButton")).Content as string == Ui.T("Cancel connection"), "A pending connection exposes an enabled cancel action.");
            testConnection.Cancel();
            var cancelWatch = System.Diagnostics.Stopwatch.StartNew();
            while (!pendingConnection.IsCompleted && cancelWatch.Elapsed < TimeSpan.FromSeconds(5)) Layout(window);
            Assert(pendingConnection.IsCompleted, "The UI can finish startup cancellation without closing the application.");
            try { pendingConnection.GetAwaiter().GetResult(); throw new Exception("Startup was not cancelled."); }
            catch (OperationCanceledException) { }
            fixtureEngine.Start = null;
            sections.SelectedIndex = 0; Layout(window);
            sections.SelectedItem = diagnosticTab; Layout(window);
            Assert(Descendants((DependencyObject)diagnosticTab.Content).Contains((Button)window.FindName("TestConnectionButton")), "The dedicated diagnostics tab owns its controls.");
            typeof(MainWindow).GetMethod("AppendDiagnosticEntry", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, ["Synthetic diagnostic step"]);
            sections.SelectedIndex = 0;
            int entries = diagnosticEntries;
            sections.SelectedItem = diagnosticTab; Layout(window);
            Assert(diagnosticEntries == entries + 1, "Entering the tab starts diagnostics automatically.");
            sections.SelectedItem = diagnosticTab; Layout(window);
            Assert(diagnosticEntries == entries + 1, "Remaining on the selected tab does not restart diagnostics.");
            Assert(((TextBox)window.FindName("TestLogText")).Text.Contains("Synthetic diagnostic step"), "Diagnostic steps are selectable and retained across navigation.");
            typeof(MainWindow).GetMethod("AppendDiagnosticEntry", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, ["Test stopped."]);
            Layout(window);
            Assert(((TextBox)window.FindName("TestLogText")).Text.Contains("Test stopped."), "Diagnostic log entries stay English under the Russian UI.");
            Capture((Visual)window.Content, Path.Combine(output, "diagnostics-log.png"));
            typeof(MainWindow).GetMethod("CompleteDiagnostics", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window,
                [new DiagnosticResult("203.0.113.7", "DE", 32, "", "VPN/proxy detected"), fixture]);
            Assert(((TextBlock)window.FindName("DiagnosticReputationText")).Text == Ui.T("VPN/proxy detected"),
                "Connection diagnostics show localized IP reputation before a speed test.");
            Assert(((TextBlock)window.FindName("DiagnosticHttp3Text")).Visibility == Visibility.Collapsed, "Hide HTTP/3 results when the applied transport has no confirmed UDP support.");
            Assert(((TextBlock)window.FindName("DiagnosticHttp3Label")).Visibility == Visibility.Collapsed, "Hide the HTTP/3 label along with unsupported results.");
            typeof(MainWindow).GetMethod("CompleteDiagnostics", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window,
                [new DiagnosticResult("203.0.113.7", "DE", 32, "HTTP/3 · example.test: confirmed"), fixture]);
            Assert(((TextBlock)window.FindName("DiagnosticHttp3Text")).Visibility == Visibility.Visible, "Show HTTP/3 results for UDP-capable transports.");
            Assert(((TextBlock)window.FindName("DiagnosticHttp3Label")).Visibility == Visibility.Visible, "Restore the HTTP/3 label for supported results.");
            typeof(MainWindow).GetMethod("SetBusy", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [false]);
            Assert(((TextBox)window.FindName("DiagnosticIpText")).Text == "203.0.113.7" && ((TextBox)window.FindName("DiagnosticIpText")).IsReadOnly,
                "Result includes a selectable external IP.");
            var countryPanel = (StackPanel)window.FindName("DiagnosticCountryPanel");
            Assert(((ProfileCountry)countryPanel.DataContext).Name == "Германия" && Descendants(countryPanel).OfType<Image>().Any(image => image.Source?.ToString()?.EndsWith("/DE.png") == true),
                "Diagnostics display the country flag and the country name in the UI language.");
            Assert(((StackPanel)window.FindName("SpeedPanel")).Visibility == Visibility.Visible && ((Button)window.FindName("SpeedTestButton")).IsEnabled,
                "Successful diagnostics reveal and enable the speed test.");
            Assert(((DataGrid)window.FindName("SpeedResultsGrid")).Visibility == Visibility.Collapsed, "No empty results table before a speed measurement.");
            ((ComboBox)window.FindName("SpeedSizeBox")).SelectedIndex = 1;
            Assert(((TextBlock)window.FindName("SpeedTrafficText")).Text.Contains("100"), "Traffic disclosure updates for the selected size.");
            Assert(diagnosticEntries == entries + 1, "Changing speed options must not restart diagnostics.");
            Layout(window); Capture((Visual)window.Content, Path.Combine(output, "diagnostics-success.png"));
#pragma warning disable WPF0001
            foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            foreach (bool minimum in new[] { false, true })
            {
                window.ThemeMode = theme;
                window.Width = minimum ? window.MinWidth : 1100;
                window.Height = minimum ? window.MinHeight : 740;
                var scrollViewer = (ScrollViewer)window.FindName("DiagnosticsScroll");
                scrollViewer.ScrollToTop(); Layout(window);
                var resultCard = (Border)window.FindName("DiagnosticResultCard");
                var speedCard = (Border)window.FindName("DiagnosticSpeedCard");
                Assert(Math.Abs(resultCard.ActualWidth - speedCard.ActualWidth) < 1, "Diagnostic cards share one layout grid.");
                Assert(resultCard.Padding == new Thickness(16) && speedCard.Padding == new Thickness(16), "Cards use consistent 16 DIP padding.");
                Assert(!((Expander)window.FindName("TestLogExpander")).IsExpanded, "Technical log is collapsed by default.");
                Capture((Visual)window.Content, Path.Combine(output, $"diagnostics-{theme}-{(minimum ? "minimum" : "normal")}.png"));
                ((Button)window.FindName("SpeedTestButton")).BringIntoView(); Layout(window);
                var speedButton = (Button)window.FindName("SpeedTestButton");
                var location = speedButton.TransformToAncestor(speedCard).Transform(new Point(0, 0));
                Assert(location.X >= 16 && location.X + speedButton.ActualWidth <= speedCard.ActualWidth - 15, "Speed action fits inside its card at every window size.");
                Assert(((ComboBox)window.FindName("SpeedSizeBox")).ActualWidth >= 140 && ((ComboBox)window.FindName("SpeedProtocolBox")).ActualWidth >= 140, "Settings fields remain readable.");
                Capture((Visual)window.Content, Path.Combine(output, $"diagnostics-speed-{theme}-{(minimum ? "minimum" : "normal")}.png"));
            }
            window.Width = 1100; window.Height = 740;
#pragma warning restore WPF0001
            typeof(MainWindow).GetMethod("UpdateSpeedResults", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window,
                [new SpeedResult("direct", Country: "DE"), new SpeedResult("proxy", Country: "JP")]);
            var speedRows = ((DataGrid)window.FindName("SpeedResultsGrid")).Items.Cast<SpeedMetricRow>().ToArray();
            Assert(speedRows[1].Direct == "Германия (DE)" && speedRows[1].DirectFlag!.EndsWith("/DE.png") && speedRows[1].ProfileFlag!.EndsWith("/JP.png"), "Speed comparison shows localized countries and flags.");
            ((Expander)window.FindName("TestLogExpander")).IsExpanded = true;
            CheckLogScrolling(window, (TextBox)window.FindName("TestLogText"));
            sections.SelectedIndex = sections.Items.Count - 1; Layout(window);
            CheckLogScrolling(window, (TextBox)window.FindName("LogText"));
            Assert(!Descendants(window).OfType<Button>().Any(button => button.Content as string == "Применить автозапуск"), "No separate autostart save button.");
            string fullPath = @"C:\Users\Example\AppData\Local\Programs\VeryLongApplicationDirectory\nested\client.exe";
            string shortened = PathTextBox.Shorten(fullPath, value => value.Length <= 35);
            Assert(PathTextBox.Shorten(fullPath, value => value.Length <= fullPath.Length) == fullPath,
                "Paths that fit are not shortened.");
            string widePath = PathTextBox.Shorten(fullPath, value => value.Length <= 65);
            Assert(widePath.Length == 65 && widePath.EndsWith("client.exe") && widePath.IndexOf('…') > 32,
                "Shortened paths use available width beyond the old 32-character prefix limit.");
            Assert(shortened.StartsWith("C:\\") && shortened.Contains('…') && shortened.EndsWith("client.exe"), "Long paths preserve prefix and exe.");
            sections.SelectedIndex = 0;
            var grid = (DataGrid)window.FindName("ConnectionsGrid");
            grid.ItemsSource = Array.Empty<ConnectionRow>();
            foreach (var theme in new[] { "light", "dark" })
            {
                UiTheme.Apply("ru", theme, window);
                sections.SelectedIndex = 1;
                Layout(window);
                sections.SelectedIndex = 0;
                Layout(window);
                Assert(grid.Columns.All(column => double.IsFinite(column.ActualWidth) && column.ActualWidth >= 80),
                    "Empty connection columns retain readable widths after tab and theme changes.");
            }
            grid.ItemsSource = new[] { new ConnectionRow(fullPath, "example.com:443", "TCP", "Test proxy", "1 КиБ", "2 КиБ") };
            Layout(window);
            var pathBox = Descendants(grid).OfType<PathTextBox>().First();
            Assert(pathBox.ToolTip as string == fullPath && pathBox.FontWeight == FontWeights.Normal, "Full paths available by tooltip with regular text.");
            pathBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, null, pathBox) { RoutedEvent = Keyboard.GotKeyboardFocusEvent });
            Assert(pathBox.Text == fullPath && pathBox.SelectedText == fullPath, "Focusing a path exposes selectable full text.");
            Assert(new[] { 2, 3, 4 }.All(index => grid.Columns[index].Width.IsSizeToHeader && grid.Columns[index].MinWidth == 80),
                "Protocol and traffic columns size to localized headers instead of consuming flexible space.");
            Assert(grid.Columns[0].ActualWidth > grid.Columns[2].ActualWidth,
                "The application column receives more room than the compact protocol column.");
            Assert(((DataGridTemplateColumn)grid.Columns[0]).ClipboardContentBinding is System.Windows.Data.Binding { Path.Path: "Process" }, "Row copy uses the original full path.");
            Assert(grid.FontWeight == FontWeights.Normal, "Connection table uses regular text.");
            typeof(MainWindow).GetMethod("SetBusy", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [true]);
            Assert(((Grid)window.FindName("ProfilePanel")).IsEnabled && ((Grid)window.FindName("RulesPanel")).IsEnabled && ((ComboBox)window.FindName("ProfilePicker")).IsEnabled,
                "Connection transitions do not lock profile and rule editing.");
            typeof(MainWindow).GetMethod("SetBusy", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [false]);
            Capture((Visual)window.Content, Path.Combine(output, "connections-paths.png"));
            grid.ItemsSource = null;
            sections.SelectedIndex = 2; Layout(window);
            var editableRule = new RoutingRule { Source = "folder", Path = @"C:\Apps\Editable", Destination = "*.before.example", Action = "proxy", ProfileId = profile.Id };
            rules.Insert(1, editableRule);
            rules.Add(new RoutingRule { Destination = "tail.example", Action = "block" });
            var ruleGrid = (DataGrid)window.FindName("RulesList");
            Layout(window);
            ruleGrid.SelectedIndex = 1;
            Layout(window);
            int countBeforeEdit = rules.Count, savesBeforeEdit = saved.Count;
            var editRuleButton = Descendants((DependencyObject)((TabItem)sections.Items[2]).Content).OfType<Button>().Single(button => button.Content as string == "Изменить");
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var edit = window.OwnedWindows.OfType<RuleWindow>().Single();
                Assert(RuleField<ComboBox>(edit, "source").SelectedIndex == 2 && RuleField<TextBox>(edit, "path").Text == editableRule.Path,
                    "Rule editor preloads source and recursive folder path.");
                var pathInput = RuleField<TextBox>(edit, "path");
                Assert(pathInput.IsEnabled && !pathInput.IsReadOnly, "Application paths accept typing and standard Ctrl+V.");
                pathInput.Text = "\"" + editableRule.Path + "\"";
                Assert(RuleField<TextBox>(edit, "destination").Text == "*.before.example",
                    "Rule editor preloads destination and named profile.");
                RuleField<TextBox>(edit, "destination").Text = "*.after.example";
                RuleField<TextBox>(edit, "name").Text = "Trace check";
                RuleField<CheckBox>(edit, "enabled").IsChecked = false;
                Assert(editableRule.Destination == "*.before.example", "Editing must not mutate the original rule before confirmation.");
                Descendants(edit).OfType<Button>().Single(button => button.Content as string == "Сохранить").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            editRuleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert(saved.Count == savesBeforeEdit + 1 && rules.Count == countBeforeEdit && rules[1].Destination == "*.after.example" && rules[1].ProfileId is null,
                "Saving replaces the same rule in place and persists immediately.");
            Assert(ruleGrid.SelectedIndex == 1 && rules[^1].Destination == "tail.example", "Editing preserves rule priority and selection.");
            Assert(rules[1].Name == "Trace check" && !rules[1].Enabled && !ruleGrid.CanUserSortColumns, "Rule names and enabled state persist without sorting away priority.");
            Assert(rules[1].Path == editableRule.Path, "Pasted quoted folder paths are normalized.");
            var enableBox = new CheckBox { DataContext = rules[1], IsChecked = true };
            typeof(MainWindow).GetMethod("RuleEnabledClick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [enableBox, new RoutedEventArgs(Button.ClickEvent)]);
            Layout(window);
            Assert(rules[1].Enabled && saved[^1].Rules[1].Enabled, "The table checkbox autosaves enabled state.");
            Layout(window);
            int savedAfterEdit = saved.Count;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var edit = window.OwnedWindows.OfType<RuleWindow>().Single();
                RuleField<TextBox>(edit, "destination").Text = "cancelled.example";
                edit.Close();
            }));
            editRuleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert(saved.Count == savedAfterEdit && rules[1].Destination == "*.after.example", "Cancel leaves the existing rule and storage unchanged.");
            rejectSave = true;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var edit = window.OwnedWindows.OfType<RuleWindow>().Single();
                RuleField<TextBox>(edit, "destination").Text = "failed-save.example";
                Descendants(edit).OfType<Button>().Single(button => button.Content as string == "Сохранить").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            editRuleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout(window);
            Layout(window);
            Assert(saved.Count == savedAfterEdit && rules[1].Destination == "*.after.example", "A failed edit save restores the persisted rule.");
            rejectSave = false;
            CheckUiReview(window, value => rejectSave = value);
            foreach (var input in new[]
            {
                new RoutingRule { Source = "exe", Path = @"C:\Apps\client.exe", Action = "system" },
                new RoutingRule { Action = "block" }
            })
            {
                var edit = new RuleWindow(input);
                Assert(RuleField<ComboBox>(edit, "source").SelectedIndex == (input.Source == "exe" ? 1 : 0) &&
                    RuleField<ComboBox>(edit, "action").SelectedIndex == (input.Action == "system" ? 1 : 2),
                    "EXE, all-app, system and block rules preload without selecting a proxy.");
                edit.Close();
            }
            var dialog = new RuleWindow { Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowInTaskbar = false };
            dialog.Show();
            Layout(dialog);
            Assert(Descendants(dialog).OfType<Button>().Any(button => button.IsCancel), "Rule dialog supports Escape/cancel.");
            Capture((Visual)dialog.Content, Path.Combine(output, "rule-dialog.png"));
            dialog.Close();
            var podkopDialog = new RuleWindow(new RoutingRule { Destination = "podkop:youtube,discord" });
            Assert(RuleField<ComboBox>(podkopDialog, "destinationType").SelectedIndex == 1 &&
                RuleField<System.Collections.Generic.Dictionary<string, CheckBox>>(podkopDialog, "podkop").Values.Count(box => box.IsChecked == true) == 2,
                "Rule editor restores multiple Podkop list choices.");
            podkopDialog.Close();
            Assert(testConnection.Engine is null, "UI check must never start TUN.");
            var editorProfile = profile.Copy();
            editorProfile.Data["browser"] = new System.Text.Json.Nodes.JsonObject { ["futureField"] = "retain" };
            Ipv6UiChecks.Run(window);
            var editor = new ProfileWindow(editorProfile) { Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowInTaskbar = false };
            editor.Show();
            Layout(editor);
            var countryPicker = (ComboBox)editor.FindName("CountryBox");
            Assert(VirtualizingPanel.GetScrollUnit(countryPicker) == ScrollUnit.Pixel && countryPicker.ItemsPanel.LoadContent() is VirtualizingStackPanel,
                "Dropdown lists use the same pixel scrolling panel and global Windows wheel handler.");
            Assert(((TextBox)editor.FindName("AuthProbeHostBox")).Text == "" && ((StackPanel)editor.FindName("AuthProbeHostPanel")).Visibility == Visibility.Visible,
                "HTTPS profiles expose the optional knock host.");
            Capture((Visual)editor.Content, Path.Combine(output, "profile-editor.png"));
            editor.Close();
            foreach (var type in new[] { "HTTPS", "HTTPS_JUMP", "MASQUE", "SSH", "SSH_JUMP" })
            {
                var input = editorProfile.Copy();
                input.Proxy["type"] = type;
                if (type is "SSH" or "SSH_JUMP")
                {
                    string key = "ssh-ed25519 " + Convert.ToBase64String(Convert.FromHexString("0000000B7373682D6564323535313900000020" + new string('0', 64)));
                    input.Proxy["username"] = "test"; input.Proxy["password"] = "secret";
                    input.Proxy["trustedHostKey"] = SshConfiguration.Fingerprint(key);
                    input.Data["windows"] = new System.Text.Json.Nodes.JsonObject { ["sshHostKey"] = key };
                }
                if (type == "SSH_JUMP") input.Proxy["jump"] = new System.Text.Json.Nodes.JsonObject { ["host"] = "jump.example", ["port"] = 22 };
                if (type == "HTTPS_JUMP") input.Proxy["jump"] = new System.Text.Json.Nodes.JsonObject
                { ["host"] = "jump.example", ["port"] = 443, ["sameAuthentication"] = false, ["username"] = "jump-user", ["password"] = "jump-secret", ["futureJump"] = true };
                var edit = new ProfileWindow(input) { Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowInTaskbar = false };
                edit.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    ((TextBox)edit.FindName("NameBox")).Text = "Renamed profile";
                    ((ComboBox)edit.FindName("CountryBox")).SelectedItem = ProfileAppearance.Countries.First(country => country.Code == "JP");
                    ((ComboBox)edit.FindName("ColorBox")).SelectedIndex = 0;
                    if (type == "HTTPS") ((ComboBox)edit.FindName("HttpVersionBox")).SelectedIndex = 2;
                    if (type == "HTTPS") ((ComboBox)edit.FindName("DnsProviderBox")).SelectedIndex = 2;
                    if (type == "SOCKS5")
                    {
                        ((ComboBox)edit.FindName("DnsProviderBox")).SelectedIndex = 6;
                        Assert(((StackPanel)edit.FindName("DnsUrlPanel")).Visibility == Visibility.Visible, "Custom DNS reveals its URL field.");
                        ((TextBox)edit.FindName("DnsUrlBox")).Text = "https://dns.example/query/test";
                    }
                    if (type == "HTTPS_JUMP") ((ComboBox)edit.FindName("HttpVersionBox")).SelectedIndex = 1;
                    Descendants(edit).OfType<Button>().First(button => button.Content as string == "Сохранить")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }));
                Assert(edit.ShowDialog() == true && edit.Profile?.Name == "Renamed profile", "The profile editor saves the user's changes.");
                Assert(edit.Profile!.Data["browser"]!["futureField"]!.ToString() == "retain", "Editing a profile preserves foreign platform fields.");
                Assert(edit.Profile.CountryCode == "JP" && edit.Profile.ColorIndex == 0, "Selecting a country and automatic color uses the flag's dominant color.");
                if (type == "SSH_JUMP") Assert(edit.Profile.Supported && Configuration.BuildOutbound(edit.Profile, "test", allowUnresolvedSsh: true)["detour"]!.ToString() == "jump", "SSH Jump editing creates a chained SSH outbound.");
                if (type == "SSH") Assert(edit.Profile.Supported && SshConfiguration.Build(edit.Profile, "test")["host_key"] is null && SshConfiguration.PublicKey(edit.Profile) == SshConfiguration.PublicKey(input), "SSH editing preserves imported pins for other clients but accepts any server key on Windows.");
                if (type == "HTTPS") Assert(edit.Profile.PreferHttp3, "The profile editor saves the shared preferHttp3 option.");
                if (type == "HTTPS") Assert(ProfileDns.Provider(edit.Profile) == "QUAD9", "The editor saves the portable DNS provider.");
                if (type == "SOCKS5") Assert(ProfileDns.CustomUrl(edit.Profile) == "https://dns.example/query/test", "The editor saves custom DoH URLs.");
                if (type == "HTTPS_JUMP") Assert(edit.Profile.PreferHttp2 && !edit.Profile.PreferHttp3, "The profile editor saves H2 without enabling H3.");
                if (type == "MASQUE") Assert(edit.Profile.Supported && edit.Profile.UsesHttp3 && !edit.Profile.PreferHttp3, "MASQUE is editable and requires HTTP/3 without an optional fallback switch.");
                if (type == "HTTPS_JUMP") Assert(edit.Profile.Supported && edit.Profile.Proxy["jump"]!["username"]!.ToString() == "jump-user" && edit.Profile.Proxy["jump"]!["futureJump"]!.GetValue<bool>(), "Jump editing preserves separate credentials and unknown server options.");
            }
            var exportDialog = new ExportWindow { Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowInTaskbar = false };
            Assert(exportDialog.IncludePasswords && exportDialog.IncludePrivateKeys, "Passwords and private keys are included by default and can be opted out.");
            ((CheckBox)exportDialog.FindName("PasswordsBox")).IsChecked = false;
            ((CheckBox)exportDialog.FindName("PrivateKeysBox")).IsChecked = false;
            Assert(!exportDialog.IncludePasswords && !exportDialog.IncludePrivateKeys, "Export permits excluding both kinds of credentials.");
            ((ComboBox)exportDialog.FindName("FormatBox")).SelectedIndex = 1;
            Assert(exportDialog.ProxyList && !((CheckBox)exportDialog.FindName("PrivateKeysBox")).IsEnabled, "ProxyList export exposes its supported subset and disables private-key export.");
            ((ComboBox)exportDialog.FindName("FormatBox")).SelectedIndex = 0;
            exportDialog.Show();
            Layout(exportDialog);
            Capture((Visual)exportDialog.Content, Path.Combine(output, "export-dialog.png"));
            exportDialog.Close();
            profileList.SelectedIndex = 0;
            var beforeRefresh = (Settings)typeof(MainWindow).GetMethod("CaptureSettings", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
            int savesBeforeRefresh = saved.Count;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var edit = window.OwnedWindows.OfType<ProfileWindow>().Single();
                var refreshed = beforeRefresh.Copy(); refreshed.Profiles[0].Proxy["host"] = "refreshed.example";
                typeof(MainWindow).GetMethod("ApplySettings", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [refreshed]);
                ((TextBox)edit.FindName("NameBox")).Text = "Stale editor";
                Descendants(edit).OfType<Button>().Single(button => button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            typeof(MainWindow).GetMethod("EditProfileClick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [window, new RoutedEventArgs()]);
            Layout(window);
            var afterRefresh = (Settings)typeof(MainWindow).GetMethod("CaptureSettings", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
            Assert(afterRefresh.Profiles[0].Host == "refreshed.example" && afterRefresh.Profiles[0].Name != "Stale editor" && saved.Count == savesBeforeRefresh,
                "An open editor cannot overwrite a subscription/service refresh with stale profile data.");
            var transferSettings = new Settings { Profiles = [profile.Copy()], ActiveProfileId = profile.Id };
            var importReview = new ImportReview(ProfileTransfer.Parse(PortableConfiguration.Export(transferSettings).ToJsonString()), transferSettings);
            var importWindow = new ImportWindow(importReview) { Owner = window, Left = -10000, Top = -10000, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
            importWindow.Show(); Layout(importWindow);
            Assert(importWindow.Selected.Count == 0 && importWindow.RemoveIds.Count == 0 && !importWindow.ApplyGlobals, "Import review defaults to keeping existing options and profiles.");
            Capture((Visual)importWindow.Content, Path.Combine(output, "import-options.png"));
            importWindow.Close();
            CheckSettingsNavigation(window, sections, output);
            CheckApplicationUpdateView(window, sections, updateFeed, saved, output);
            SubscriptionDefinition? savedSubscription = null;
            var subscriptionForm = new SubscriptionForm(new Settings(), definition => { savedSubscription = definition; return Task.CompletedTask; }, () => Task.FromResult(new Settings()));
            var subscriptionWindow = new Window
            { Content = subscriptionForm, Width = 560, Height = 700, Owner = window, Left = -10000, Top = -10000, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
            subscriptionWindow.Show(); Layout(subscriptionWindow);
            var subscriptionUrl = (TextBox)typeof(SubscriptionForm).GetField("url", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(subscriptionForm)!;
            subscriptionUrl.Text = "https://feed.invalid/config";
            Wait(window, Task.Delay(800));
            Assert(savedSubscription?.Url == "https://feed.invalid/config", "Subscription settings autosave without a Save button.");
            Capture((Visual)subscriptionWindow.Content, Path.Combine(output, "subscription-settings.png"));
            subscriptionUrl.Text = "https://feed.invalid/changed-before-navigation";
            Wait(window, subscriptionForm.FlushAsync());
            Assert(savedSubscription?.Url == subscriptionUrl.Text, "Leaving a subscription form flushes edits before the debounce expires.");
            subscriptionWindow.Close();
            var removing = new TaskCompletionSource();
            bool subscriptionRemoved = false;
            bool confirmRemoval = false;
            int restoredSubscriptions = 0;
            var removalForm = new SubscriptionForm(new Settings(), async definition =>
            {
                if (definition is null) { await removing.Task; subscriptionRemoved = true; }
                else restoredSubscriptions++;
            }, () => Task.FromResult(new Settings()), () => confirmRemoval);
            ((TextBox)typeof(SubscriptionForm).GetField("url", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(removalForm)!).Text = "https://feed.invalid/pending-removal";
            var removeSubscription = ((StackPanel)removalForm.Content).Children.OfType<WrapPanel>().Single().Children.OfType<Button>()
                .Single(button => Equals(button.Content, Ui.T("Remove subscription (keep profiles)")));
            removeSubscription.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(!subscriptionRemoved && restoredSubscriptions == 0, "Declining confirmation does not delete the subscription.");
            confirmRemoval = true;
            removeSubscription.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var removalFlush = removalForm.FlushAsync();
            Assert(!removalFlush.IsCompleted, "Leaving settings waits for an in-flight subscription removal.");
            removing.SetResult(); Wait(window, removalFlush);
            Assert(subscriptionRemoved && restoredSubscriptions == 0, "Pending edits cannot re-add a subscription while leaving its form.");
            var protectedData = SettingsStore.Protect("synthetic-profile-password-and-other-platform-secret");
            Assert(!protectedData.Contains("synthetic") && SettingsStore.Unprotect(protectedData) == "synthetic-profile-password-and-other-platform-secret", "DPAPI protects imported data.");
            Assert(SendMessage(new WindowInteropHelper(window).Handle, 0x8487, IntPtr.Zero, IntPtr.Zero).ToInt64() == 0x487,
                "A hidden window accepts the graceful restart command.");
            Console.WriteLine("UI checks passed: compact controls, navigation, light/dark themes, minimum size, dialog. TUN not started.");
        }
        finally
        {
            var quit = (Task)typeof(MainWindow).GetMethod("QuitAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
            Wait(window, quit);
        }
    }

    private static void CheckSettingsNavigation(MainWindow window, TabControl sections, string output)
    {
        ((TextBlock)window.FindName("MessageText")).Text = "";
        sections.SelectedItem = window.FindName("SettingsTab");
        Layout(window);
        var categories = (StackPanel)window.FindName("SettingsCategories");
        var navigate = typeof(MainWindow).GetMethod("NavigateSettingsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Open(string? page) { Wait(window, (Task)navigate.Invoke(window, [page])!); Layout(window); }
        sections.SelectedIndex = 1;
        ((System.Windows.Documents.Hyperlink)window.FindName("ProfileTransferLink")).RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
        Layout(window);
        Assert(ReferenceEquals(sections.SelectedItem, window.FindName("SettingsTab")) && ((Button)window.FindName("ImportConfigurationButton")).IsVisible,
            "The profiles link opens configuration transfer in settings.");
        Open(null);
        Assert(categories.IsVisible && categories.Children.OfType<Button>().Count() == 8, "Settings starts with eight navigable categories.");
        Assert(categories.Children.OfType<Button>().All(button => Math.Abs(button.ActualWidth - categories.ActualWidth) < 2), "Settings category rows stretch to the same full width.");
        Assert(window.FindName("TestResultText") is TextBlock, "Test progress is explanatory text, not an input field.");
        var theme = (ComboBox)window.FindName("ThemeBox");
        var language = (ComboBox)window.FindName("LanguageBox");
        int previousTheme = theme.SelectedIndex, previousLanguage = language.SelectedIndex;
        foreach (var choice in new[] { (Language: 0, Theme: 1, Name: "en-light"), (Language: 1, Theme: 2, Name: "ru-dark") })
        {
            language.SelectedIndex = choice.Language; theme.SelectedIndex = choice.Theme; Layout(window);
            Capture((Visual)window.Content, Path.Combine(output, "settings-categories-" + choice.Name + ".png"));
            ((Button)window.FindName("AppearanceCategoryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert(((ComboBox)window.FindName("TrafficUnitsBox")).IsVisible, "Traffic units belong to appearance settings.");
            Assert(!categories.IsVisible && ((ComboBox)window.FindName("LanguageBox")).IsVisible &&
                ((TextBlock)window.FindName("SettingsPageTitle")).Text == Ui.T("Appearance"), "A category opens its inline form with a localized breadcrumb.");
            Capture((Visual)window.Content, Path.Combine(output, "settings-appearance-" + choice.Name + ".png"));
            ((Button)window.FindName("SettingsRootButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert(categories.IsVisible && !((Button)window.FindName("SettingsBackButton")).IsEnabled, "The root breadcrumb returns to the category overview.");
            Assert(ReferenceEquals(Keyboard.FocusedElement, window.FindName("AppearanceCategoryButton")), "Returning to categories restores keyboard focus to the originating row.");
        }
        foreach (string page in new[] { "transfer", "startup", "connection", "log", "subscription", "failover", "updates" })
        {
            Open(page);
            if (page == "transfer") Assert(((Button)window.FindName("ImportConfigurationButton")).IsVisible && ((Button)window.FindName("ExportConfigurationButton")).IsVisible,
                "Configuration transfer commands share a settings page.");
            Assert(!categories.IsVisible && ((Button)window.FindName("SettingsBackButton")).IsEnabled, "Each settings form has a back action.");
            if (page == "connection") Assert(((ComboBox)window.FindName("TlsFingerprintBox")).IsVisible && ((ComboBox)window.FindName("BootstrapDnsBox")).IsVisible,
                "Connection settings show TLS fingerprints and bootstrap DNS together.");
            var host = (ContentControl)window.FindName("SettingsDetailHost");
            if (page == "subscription") Assert(host.Content is SubscriptionForm && host.IsVisible, "Subscriptions are hosted inline, without an extra window.");
            if (page == "failover") Assert(host.Content is FailoverForm && host.IsVisible, "Failover is hosted inline, without an extra window.");
            Capture((Visual)window.Content, Path.Combine(output, "settings-" + page + ".png"));
            Open(null);
        }
        var canEdit = typeof(MainWindow).GetField("canEdit", BindingFlags.NonPublic | BindingFlags.Instance)!;
        canEdit.SetValue(window, false);
        try
        {
            Open("subscription");
            Assert(categories.IsEnabled && !((ContentControl)window.FindName("SettingsDetailHost")).IsEnabled,
                "Read-only users can navigate settings while editing remains disabled.");
            Open(null);
        }
        finally
        {
            canEdit.SetValue(window, true);
            language.SelectedIndex = previousLanguage; theme.SelectedIndex = previousTheme;
            typeof(MainWindow).GetMethod("SetBusy", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [false]);
            Layout(window);
        }
    }

    private static void CheckApplicationUpdateView(MainWindow window, TabControl sections, AppUpdateChecks.Feed feed, System.Collections.Generic.List<Settings> saved, string output)
    {
        sections.SelectedItem = window.FindName("SettingsTab");
        Wait(window, (Task)typeof(MainWindow).GetMethod("NavigateSettingsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, ["updates"])!);
        var check = (Button)window.FindName("CheckUpdatesButton");
        void CheckNow()
        {
            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(window, (Task)typeof(MainWindow).GetField("updateOperation", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!);
            Layout(window);
        }
        CheckNow();
        Assert(((TextBlock)window.FindName("UpdateStatusText")).Text == Ui.T("Update files are unavailable."), "A missing release shows the unavailable-files error.");
        var pendingField = typeof(MainWindow).GetField("scheduledAppUpdate", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var refreshView = typeof(MainWindow).GetMethod("UpdateAppUpdatesView", BindingFlags.NonPublic | BindingFlags.Instance)!;
        pendingField.SetValue(window, new PendingAppUpdate("0.0.2", "unknown"));
        refreshView.Invoke(window, null);
        Assert(((TextBlock)window.FindName("UpdateStatusText")).Text == Ui.T("Installation status is unknown. You can retry through the elevated installer.") && check.IsEnabled,
            "Unknown installer status is explicit and does not block update checks.");
        pendingField.SetValue(window, null);
        refreshView.Invoke(window, null);
        pendingField.SetValue(window, new PendingAppUpdate("99.0.0", "reboot", FilesQueued: true));
        refreshView.Invoke(window, null);
        Assert(!((Button)window.FindName("InstallUpdateButton")).IsEnabled && !((Button)window.FindName("DownloadUpdateButton")).IsEnabled &&
            ((TextBlock)window.FindName("UpdateStatusText")).Text == Ui.T("Restart Windows to finish the update. File replacement has already been scheduled."),
            "Queued early-boot replacements cannot be rescheduled or overwritten by another download.");
        pendingField.SetValue(window, null);
        refreshView.Invoke(window, null);
        Capture((Visual)window.Content, Path.Combine(output, "application-updates-unavailable.png"));
        var automatic = (CheckBox)window.FindName("AutomaticUpdatesBox");
        automatic.IsChecked = false; automatic.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent)); Layout(window);
        Assert(!AppUpdatePolicy.Enabled(saved[^1]), "Automatic application updates can be disabled without a Save button.");
        feed.Unavailable = false;
        CheckNow();
        var install = (Button)window.FindName("InstallUpdateButton");
        var download = (Button)window.FindName("DownloadUpdateButton");
        Assert(download.IsVisible && !install.IsVisible && feed.Downloads == 0, "Discovering an update offers download without fetching or installing it.");
        var releaseLink = (System.Windows.Documents.Hyperlink)window.FindName("UpdateReleaseLink");
        Assert(releaseLink.NavigateUri.AbsoluteUri == "https://github.com/" + AppUpdateTrust.Repository + "/releases/tag/v" + feed.Version,
            "The changelog link opens the exact discovered release.");
        download.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Wait(window, (Task)typeof(MainWindow).GetField("updateOperation", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!);
        Layout(window);
        Assert(install.IsVisible && install.IsEnabled == !AppIdentity.IsDev, "A verified update exposes installation; DEV cannot replace production.");
        Rect bounds = install.TransformToAncestor((Visual)window.Content).TransformBounds(new Rect(install.RenderSize));
        Assert(bounds.Bottom < ((FrameworkElement)window.Content).ActualHeight && bounds.Top >= 0, "Install update is visible in the settings viewport without scrolling.");
        Capture((Visual)window.Content, Path.Combine(output, "application-updates-ready.png"));
        Wait(window, (Task)typeof(MainWindow).GetMethod("NavigateSettingsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [null])!);
    }

    private static void Wait(Window window, Task task, bool propagate = true)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            System.Threading.Thread.Sleep(1);
        }
        Assert(task.IsCompleted, "Background UI work must finish without blocking Dispatcher.");
        if (propagate) task.GetAwaiter().GetResult();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void Layout(Window window)
    {
        if (window is MainWindow)
        {
            var flush = (Task)typeof(MainWindow).GetMethod("FlushSettingsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
            Wait(window, flush, propagate: false);
            var diagnostics = (Task)typeof(MainWindow).GetField("diagnosticTextUpdate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Wait(window, diagnostics);
        }
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static async Task CheckEngineAsync()
    {
        var directory = Path.GetFullPath("artifacts/engine-check");
        Directory.CreateDirectory(directory);
        string report = Path.Combine(directory, "result.txt");
        File.Delete(report);
        Environment.SetEnvironmentVariable("WINDOWSMEGAPROXY_CORE", NetworkCorePaths.Client());
        var before = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Where(item => item.Name == "MegaProxy").Select(item => item.Id).ToArray();
        using var engine = new Engine(directory, allowEnvironmentOverrides: true);
        var messages = new System.Collections.Generic.List<string>();
        engine.Log += message => { lock (messages) messages.Add(message); };
        try
        {
            await engine.StartAsync(new Settings(), testOnly: true);
            Assert(engine.Running, "Real sing-box runs a diagnostic-only instance.");
            string signature = engine.AppliedSignature!;
            var updated = PortableConfiguration.Copy(engine.AppliedSettings!);
            updated.AutoConnect = !updated.AutoConnect;
            Assert(Configuration.Signature(updated) == signature, "UI-only settings do not require reconnect.");
            updated.BypassLan = !updated.BypassLan;
            Assert(Configuration.Signature(updated) != signature && engine.AppliedSignature == signature, "Connection edits require reconnect while the running snapshot remains unchanged.");
            var snapshot = await engine.GetConnectionsAsync(false);
            Assert(snapshot.Rows.Count == 0, "The real authenticated API supplies a connection snapshot.");
            using var probeClient = engine.CreateProbeClient(false);
            using var probeTimeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(75));
            var details = await NetworkDiagnostics.CheckAsync(probeClient, false, _ => { }, probeTimeout.Token);
            Assert(NetworkDiagnostics.ParseIp(details.ExitIp) is not null && details.Country is not null, "Real diagnostics obtain exit IP and country without logging identity.");
            var speed = await NetworkDiagnostics.MeasureAsync(probeClient, "Без профиля", 10, "h2", false, _ => { }, _ => { }, probeTimeout.Token);
            Assert(speed.Download.Contains("Мбит/с") && speed.Upload.Contains("Мбит/с"), "Cloudflare accepts the streaming 10 MB download and upload.");
            var after = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Where(item => item.Name == "MegaProxy").Select(item => item.Id).ToArray();
            Assert(before.SequenceEqual(after), "Diagnostics must not create a TUN interface.");
        }
        finally { await engine.StopAsync(); }
        Assert(!Directory.GetFiles(directory, "*.json").Any(), "Temporary diagnostic configurations are removed.");
        Assert(messages.Count > 0, "Engine lifecycle and diagnostics reach the log sink.");
        File.WriteAllText(report, "Real sing-box API, HTTPS RTT, exit IP/country, 10 MB download/upload, snapshot and cleanup passed; TUN unchanged. Identity not recorded.");
        Console.WriteLine("Real sing-box diagnostic API, HTTPS RTT, graceful stop and cleanup passed; TUN unchanged.");
    }

    private static async Task CheckProbeRouteAsync()
    {
        string directory = Path.GetFullPath("artifacts/engine-route-check");
        Directory.CreateDirectory(directory);
        File.Delete(Path.Combine(directory, "result.txt"));
        File.Delete(Path.Combine(directory, "failure.txt"));
        Environment.SetEnvironmentVariable("WINDOWSMEGAPROXY_CORE", NetworkCorePaths.Client());
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var rejector = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        rejector.Start();
        int contacts = 0;
        var rejection = Task.Run(async () =>
        {
            using var peer = await rejector.AcceptTcpClientAsync(timeout.Token);
            System.Threading.Interlocked.Increment(ref contacts);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, leaveOpen: true);
            string first = await reader.ReadLineAsync(timeout.Token) ?? "";
            Assert(first.StartsWith("CONNECT example.com:443"), "Diagnostics must reach the configured proxy.");
            int count = first.Length;
            bool preemptiveAuth = false;
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
            { count += line.Length; Assert(count < 16384, "Bounded proxy headers."); preemptiveAuth |= line.Equals("Proxy-Authorization: Basic OnNlY3JldA==", StringComparison.OrdinalIgnoreCase); }
            Assert(preemptiveAuth, "Masked proxies receive authentication on the first CONNECT, including an empty username.");
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n"), timeout.Token);
        });
        var profile = ProxyProfile.Create("Synthetic rejecting proxy");
        profile.Proxy["type"] = "HTTP"; profile.Proxy["host"] = "127.0.0.1";
        profile.Proxy["username"] = ""; profile.Proxy["password"] = "secret";
        profile.Proxy["port"] = ((System.Net.IPEndPoint)rejector.LocalEndpoint).Port;
        using var core = new Engine(directory, allowEnvironmentOverrides: true);
        try
        {
            await core.StartAsync(new Settings { Profiles = [profile], ActiveProfileId = profile.Id, DefaultAction = "proxy" }, true, timeout.Token);
            int port = core.ProbeAccess.Port;
            using var unauthenticated = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler
            { UseProxy = true, Proxy = new System.Net.WebProxy($"socks5://127.0.0.1:{port}") });
            try
            {
                using var response = await unauthenticated.GetAsync("http://example.com/", timeout.Token);
                Assert(response.StatusCode == System.Net.HttpStatusCode.ProxyAuthenticationRequired, "Unauthenticated requests must be rejected.");
            }
            catch (System.Net.Http.HttpRequestException) { }
            Assert(contacts == 0, "Unauthenticated diagnostic requests must not reach the configured proxy.");
            using var client = core.CreateProbeClient(true);
            bool failed = false;
            try { await NetworkDiagnostics.CheckAsync(client, true, _ => { }, timeout.Token); }
            catch (System.Net.Http.HttpRequestException) { failed = true; }
            Assert(failed, "Proxy failure must not fall back to a direct successful test.");
            await rejection;
        }
        finally { timeout.Cancel(); rejector.Stop(); await core.StopAsync(); }
        File.WriteAllText(Path.Combine(directory, "result.txt"), "Authenticated diagnostic ingress, selected proxy routing and no direct fallback passed; TUN not started.");
    }

    private static void Capture(Visual visual, string path)
    {
        var element = (FrameworkElement)visual;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var bounds = new Rect(0, 0, element.ActualWidth, element.ActualHeight);
            context.DrawRectangle((Brush)element.FindResource("SolidBackgroundFillColorBaseBrush"), null, bounds);
            context.DrawRectangle(new VisualBrush(visual), null, bounds);
        }
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void CheckLogScrolling(Window window, TextBox box)
    {
        box.BringIntoView(); Layout(window);
        LogAutoScroll.Replace(box, string.Join(Environment.NewLine, Enumerable.Range(0, 150).Select(i => "Log entry " + i)));
        Layout(window);
        Assert(LogAutoScroll.IsFollowing(box) && box.VerticalOffset > 0, "Logs initially follow the last entry.");
        box.ScrollToHome(); Layout(window);
        Assert(!LogAutoScroll.IsFollowing(box), "Scrolling up disables follow mode.");
        LogAutoScroll.Append(box, Environment.NewLine + "new entry"); Layout(window);
        Assert(!LogAutoScroll.IsFollowing(box) && box.VerticalOffset < 1, "New entries preserve the user's reading position.");
        LogAutoScroll.Replace(box, box.Text + Environment.NewLine + "replacement"); Layout(window);
        Assert(!LogAutoScroll.IsFollowing(box) && box.VerticalOffset < 1, "Refreshing a disk log also preserves the reading position.");
        box.ScrollToEnd(); Layout(window);
        Assert(LogAutoScroll.IsFollowing(box), "Returning to the bottom re-enables follow mode.");
        LogAutoScroll.Append(box, Environment.NewLine + "last entry"); Layout(window);
        Assert(LogAutoScroll.IsFollowing(box) && box.VerticalOffset >= box.ExtentHeight - box.ViewportHeight - 1, "Resumed logs continue to follow new entries.");
        LogAutoScroll.Replace(box, box.Text.Replace("entry", "other")); Layout(window);
        Assert(LogAutoScroll.IsFollowing(box) && box.VerticalOffset >= box.ExtentHeight - box.ViewportHeight - 1, "Replacing a bounded log tail without changing its height preserves follow mode.");
        if (box.TextWrapping == TextWrapping.NoWrap)
        {
            LogAutoScroll.Append(box, Environment.NewLine + new string('W', 500)); Layout(window);
            box.ScrollToHorizontalOffset(0); Layout(window);
            var point = box.PointToScreen(new Point(12, 12));
            int coordinates = (unchecked((ushort)(short)point.Y) << 16) | unchecked((ushort)(short)point.X);
            SendMessage(new WindowInteropHelper(window).Handle, 0x020E, new IntPtr(120 << 16), new IntPtr(coordinates)); Layout(window);
            Assert(box.HorizontalOffset > 0, "Native horizontal touchpad wheel messages scroll the log under the pointer.");
            double horizontal = box.HorizontalOffset;
            LogAutoScroll.Append(box, Environment.NewLine + "horizontal position preserved"); Layout(window);
            Assert(Math.Abs(box.HorizontalOffset - horizontal) < 1 && LogAutoScroll.IsFollowing(box), "Following new log entries preserves horizontal reading position.");
            SendMessage(new WindowInteropHelper(window).Handle, 0x020E, new IntPtr(-120 << 16), new IntPtr(coordinates)); Layout(window);
            Assert(box.HorizontalOffset < horizontal, "Horizontal touchpad scrolling works in both directions.");
        }
        foreach (var (previous, next) in new[] { ("", "new"), ("abcabc", "abc"), ("aaaa", "aaab"), ("old\nretained\n", "retained\nnew\n"), ("x", ""), ("🇯🇵\n", "🇯🇵\nnext") })
        {
            box.Text = previous;
            LogAutoScroll.Replace(box, next);
            Assert(box.Text == next.ReplaceLineEndings(Environment.NewLine), "Incremental log replacement handles rolling tails, repeated prefixes, empty text, Unicode and Windows line endings.");
        }
        LogAutoScroll.Replace(box, "prefix alpha\nbravo\r\ncharlie suffix"); Layout(window);
        box.Select("prefix al".Length, "pha\r\nbravo\r\nchar".Length);
        string selected = box.SelectedText;
        Assert(selected == "pha\r\nbravo\r\nchar", "Log selection can start and end inside lines and include their original line breaks.");
        var clipboard = new DataObject(DataFormats.UnicodeText, "placeholder");
        box.RaiseEvent(new DataObjectCopyingEventArgs(clipboard, false));
        Assert(clipboard.GetData(DataFormats.UnicodeText) as string == selected, "Copy exports only the selected multi-line fragment with Windows line endings.");
        LogAutoScroll.Append(box, "\r\nnew entry while copying"); Layout(window);
        Assert(box.SelectedText == selected && !LogAutoScroll.IsFollowing(box), "New log entries preserve the selection and do not scroll away while copying.");
        box.Select(0, 0);
        Layout(window);
        window.Hide();
        var notifyConflict = typeof(MainWindow).GetMethod("NotifyChannelConflictIfHidden", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert(!(bool)notifyConflict.Invoke(window, [false])!, "A hidden client without a conflict does not request a decision.");
        Assert((bool)notifyConflict.Invoke(window, [true])!, "A hidden client defers the channel decision to a notification.");
        var conflictTray = (System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        Assert(!window.IsVisible && conflictTray.Visible && conflictTray.BalloonTipText.Contains(ChannelControl.OtherDisplayName),
            "The waiting client stays in the tray and identifies the conflicting channel in its notification.");
        var conflictSettings = (Settings)typeof(MainWindow).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        bool autoConnect = conflictSettings.AutoConnect;
        conflictSettings.AutoConnect = false;
        typeof(MainWindow).GetMethod("UpdateNotificationClicked", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [null, EventArgs.Empty]);
        Assert(window.IsVisible && !(bool)typeof(MainWindow).GetField("channelConflictPending", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!,
            "Clicking the conflict notification opens the client and consumes its pending decision independently of update notices.");
        conflictSettings.AutoConnect = autoConnect;
        window.Hide();
        Assert(ChannelControl.ActivateWindow(new WindowInteropHelper(window).Handle), "A duplicate launch can address the existing window through the activation handshake.");
        Layout(window);
        Assert(window.IsVisible, "Activation restores a hidden tray window without starting another connection.");
    }

    private static T RuleField<T>(RuleWindow window, string name) =>
        (T)typeof(RuleWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static System.Collections.Generic.IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
