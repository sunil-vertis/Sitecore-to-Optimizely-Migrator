using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using Migrator.Core.Abstractions;
using Migrator.Core.Config;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Migrator.Optimizely;
using Migrator.Sitecore;
using Serilog;

namespace Migrator.App;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<string> _logLines = [];
    private readonly ObservableCollection<MigrationItemResult> _results = [];
    private CancellationTokenSource? _cts;
    private MigrationRunResult? _lastRun;
    private readonly string _appRoot;
    private readonly Stopwatch _runWatch = new();
    private readonly System.Windows.Threading.DispatcherTimer _runTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _runStartedAt;
    private string? _lastRunTime;
    private string? _lastRunPath;

    public MainWindow()
    {
        InitializeComponent();
        _appRoot = AppContext.BaseDirectory;
        LogList.ItemsSource = _logLines;
        ResultsGrid.ItemsSource = _results;

        var candidates = new[]
        {
            Path.Combine(_appRoot, "Config", "mappings", "content-types.json"),
            Path.GetFullPath(Path.Combine(_appRoot, "..", "..", "..", "..", "Config", "mappings", "content-types.json")),
            Path.Combine(_appRoot, "Config", "mappings", "content-types.sample.json")
        };
        var defaultMapping = candidates.FirstOrDefault(File.Exists);
        if (defaultMapping is not null)
            MappingPath.Text = defaultMapping;

        AppendLog("Ready. Configure connections, load a 1:1 mapping file, then run a dry-run.");
        AnnounceSitecoreCredentials();
        AnnounceOptimizelyCredentials();
        AnnounceDamCredentials();
    }

    private void AnnounceDamCredentials()
    {
        try
        {
            var credentials = DamCredentialsLoader.Load(_appRoot);
            var idPreview = credentials.ClientId.Length <= 8
                ? credentials.ClientId
                : credentials.ClientId[..8] + "…";
            DamCredentialsSource.Text = $"Client ID '{idPreview}' from {credentials.SourcePath}";
            if (!string.IsNullOrWhiteSpace(credentials.FolderId))
                DamFolderId.Text = credentials.FolderId;
            AppendLog(string.IsNullOrWhiteSpace(credentials.FolderId)
                ? $"DAM credentials loaded (clientId '{idPreview}') from {credentials.SourcePath}."
                : $"DAM credentials loaded (clientId '{idPreview}', folder {credentials.FolderId}) from {credentials.SourcePath}.");
        }
        catch (Exception ex)
        {
            DamCredentialsSource.Text = ex.Message;
            AppendLog(ex.Message);
        }
    }

    private DamConnectionSettings ReadDamSettings()
    {
        var credentials = DamCredentialsLoader.Load(_appRoot);
        return new DamConnectionSettings
        {
            ClientId = credentials.ClientId,
            ClientSecret = credentials.ClientSecret,
            FolderId = DamFolderId.Text.Trim(),
            MirrorSitecoreFolders = DamMirrorFoldersCheck.IsChecked == true,
            SitecorePathFieldName = DamPathFieldName.Text.Trim(),
            SitecoreGuidFieldName = DamGuidFieldName.Text.Trim()
        };
    }

    private async void TestDam_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "Testing DAM...");
        try
        {
            var settings = ReadDamSettings();
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            var dam = new OptimizelyDamClient(http, settings);
            if (!await dam.TestConnectionAsync())
            {
                AppendLog("DAM FAILED: could not get an access token. Check Config/cmp.secrets.json.");
                return;
            }

            var names = new[] { settings.SitecorePathFieldName, settings.SitecoreGuidFieldName };
            var ids = await dam.ResolveFieldIdsAsync(names);
            foreach (var name in names)
            {
                AppendLog(ids.TryGetValue(name, out var id)
                    ? $"DAM field '{name}' found (id {id})."
                    : $"DAM field '{name}' NOT found. Create it in CMP Settings > Fields (type Text).");
            }

            AppendLog(ids.Count == names.Length ? "DAM OK." : "DAM connected, but fields are missing.");
        }
        catch (Exception ex)
        {
            AppendLog($"DAM FAILED: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void AnnounceSitecoreCredentials()
    {
        try
        {
            var credentials = SitecoreCredentialsLoader.Load(_appRoot);
            var user = string.IsNullOrWhiteSpace(credentials.Username) ? "(username empty)" : credentials.Username;
            SitecoreCredentialsSource.Text = $"Basic auth user '{user}' from {credentials.SourcePath}";
            AppendLog($"Sitecore credentials loaded for '{user}' from {credentials.SourcePath}.");
        }
        catch (Exception ex)
        {
            SitecoreCredentialsSource.Text = ex.Message;
            AppendLog(ex.Message);
        }
    }

    private void AnnounceOptimizelyCredentials()
    {
        try
        {
            var credentials = OptimizelyCredentialsLoader.Load(_appRoot);
            var idPreview = credentials.ClientId.Length <= 8
                ? credentials.ClientId
                : credentials.ClientId[..8] + "…";
            OptiCredentialsSource.Text = $"Client ID '{idPreview}' from {credentials.SourcePath}";
            AppendLog($"Optimizely credentials loaded (clientId '{idPreview}') from {credentials.SourcePath}.");
        }
        catch (Exception ex)
        {
            OptiCredentialsSource.Text = ex.Message;
            AppendLog(ex.Message);
        }
    }

    private SitecoreConnectionSettings ReadSitecoreSettings()
    {
        var authTag = (SitecoreAuthModeCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString()
                      ?? "Basic";
        var authMode = Enum.TryParse<SitecoreAuthMode>(authTag, ignoreCase: true, out var parsed)
            ? parsed
            : SitecoreAuthMode.Basic;

        var transportTag = (SitecoreTransportCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString()
                           ?? "ItemService";
        var transport = Enum.TryParse<SitecoreTransport>(transportTag, ignoreCase: true, out var t)
            ? t
            : SitecoreTransport.ItemService;

        var credentials = SitecoreCredentialsLoader.Load(_appRoot);

        return new SitecoreConnectionSettings
        {
            BaseUrl = SitecoreBaseUrl.Text.Trim(),
            ApiKey = SitecoreApiKey.Text.Trim(),
            Database = SitecoreDatabase.Text.Trim(),
            Language = SitecoreLanguage.Text.Trim(),
            AuthMode = authMode,
            Transport = transport,
            Username = credentials.Username,
            Password = credentials.Password,
            IgnoreSslErrors = SitecoreIgnoreSsl.IsChecked == true
        };
    }

    private (HttpClient Http, ISitecoreClient Client) CreateSitecoreClient(SitecoreConnectionSettings settings)
    {
        var useLayout = settings.Transport != SitecoreTransport.ItemService;
        // Item Service and Layout Service both put sc_apikey on the query string.
        // Sending the same key as a header as well returns HTTP 400 on this CM.
        var http = SitecoreHttpFactory.Create(settings, TimeSpan.FromMinutes(5), includeApiKeyHeader: false);
        ISitecoreClient client = useLayout
            ? new SitecoreLayoutServiceClient(http, settings)
            : new SitecoreItemServiceClient(http, settings);
        return (http, client);
    }

    private OptimizelyConnectionSettings ReadOptiSettings()
    {
        var credentials = OptimizelyCredentialsLoader.Load(_appRoot);
        return new OptimizelyConnectionSettings
        {
            ApiBaseUrl = OptiApiBase.Text.Trim(),
            ClientId = credentials.ClientId,
            ClientSecret = credentials.ClientSecret,
            Locale = OptiLocale.Text.Trim(),
            Scope = OptiScope.Text.Trim()
        };
    }

    private PathSettings ReadPathSettings() => new()
    {
        SitecoreSourcePath = SitecoreSourcePath.Text.Trim(),
        OptimizelyTargetContainerKey = OptiContainerKey.Text.Trim(),
        OptimizelyTargetPathLabel = OptiTargetLabel.Text.Trim(),
        SingleItemOnly = SingleItemOnlyCheck.IsChecked == true,
        FirstLevelChildrenOnly = FirstLevelChildrenCheck.IsChecked == true,
        SourceIsContainer = SourceIsContainerCheck.IsChecked == true,
        DataBlocksInPageFolders = DataBlocksInPageFoldersCheck.IsChecked == true,
        AlsoMigratePages = AlsoMigratePagesCheck.IsChecked == true
    };

    // The two scope options exclude each other: checking one clears the other.
    private void SingleItemOnlyCheck_Checked(object sender, RoutedEventArgs e) => FirstLevelChildrenCheck.IsChecked = false;

    private void FirstLevelChildrenCheck_Checked(object sender, RoutedEventArgs e) => SingleItemOnlyCheck.IsChecked = false;

    private async void TestSitecore_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true, "Testing Sitecore...");
            var settings = ReadSitecoreSettings();
            var (http, client) = CreateSitecoreClient(settings);
            using (http)
            {
            var result = await client.TestConnectionAsync();

            AppendLog(result.Success
                ? $"Sitecore OK: {result.Message}"
                : $"Sitecore FAILED: {result.Message}");
            if (!string.IsNullOrWhiteSpace(result.RequestUrl))
                AppendLog($"Request: {result.RequestUrl}");
            if (!string.IsNullOrWhiteSpace(result.ResponseSnippet))
                AppendLog($"Response: {result.ResponseSnippet}");

            StatusText.Text = result.Success ? "Sitecore OK" : "Sitecore failed";
            if (!result.Success)
            {
                MessageBox.Show(
                    result.Message +
                    (string.IsNullOrWhiteSpace(result.RequestUrl) ? string.Empty : $"\n\nURL:\n{result.RequestUrl}"),
                    "Sitecore connection failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            } // using http
        }
        catch (Exception ex)
        {
            AppendLog($"Sitecore test error: {ex.Message}");
            StatusText.Text = "Sitecore error";
            MessageBox.Show(ex.Message, "Sitecore connection error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void TestOptimizely_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true, "Testing Optimizely...");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var client = new OptimizelyCmsClient(http, ReadOptiSettings());
            var ok = await client.TestConnectionAsync();
            AppendLog(ok ? "Optimizely OAuth OK." : "Optimizely OAuth FAILED.");
            StatusText.Text = ok ? "Optimizely OK" : "Optimizely failed";
        }
        catch (Exception ex)
        {
            AppendLog($"Optimizely test error: {ex.Message}");
            StatusText.Text = "Optimizely error";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BrowseMapping_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "JSON mapping|*.json|All files|*.*",
            Title = "Select content type mapping file"
        };
        if (dlg.ShowDialog() == true)
            MappingPath.Text = dlg.FileName;
    }

    private void OpenSample_Click(object sender, RoutedEventArgs e)
    {
        var sample = MappingPath.Text;
        if (!File.Exists(sample))
        {
            MessageBox.Show("Mapping file not found. Browse to Config/mappings/content-types.sample.json",
                "Sample mapping", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Process.Start(new ProcessStartInfo(sample) { UseShellExecute = true });
    }

    private void ValidateMapping_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var config = MappingLoader.LoadFromFile(MappingPath.Text);
            var result = MappingValidator.Validate(config);
            var sb = new StringBuilder();
            sb.AppendLine(result.IsValid ? "VALID — 1:1 mapping structure OK." : "INVALID — fix errors before migrating.");
            foreach (var err in result.Errors)
                sb.AppendLine("ERROR: " + err);
            foreach (var warn in result.Warnings)
                sb.AppendLine("WARN: " + warn);
            sb.AppendLine($"Types: {config.Types.Count}");
            foreach (var t in config.Types)
                sb.AppendLine($"  • {t.SitecoreTemplateName} → {t.OptimizelyContentType} ({t.Fields.Count} fields)");

            MappingValidationOutput.Text = sb.ToString();
            AppendLog(result.IsValid ? "Mapping validation passed." : "Mapping validation failed.");
        }
        catch (Exception ex)
        {
            MappingValidationOutput.Text = "ERROR: " + ex.Message;
            AppendLog($"Mapping load error: {ex.Message}");
        }
    }

    private async void Migrate_Click(object sender, RoutedEventArgs e)
    {
        MappingConfig mapping;
        try
        {
            mapping = MappingLoader.LoadFromFile(MappingPath.Text);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Mapping file", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var validation = MappingValidator.Validate(mapping);
        if (!validation.IsValid)
        {
            MessageBox.Show(string.Join(Environment.NewLine, validation.Errors),
                "Invalid mapping", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!MigrationOptions.TryParseSkipItemIds(SkipItemIds.Text, out var skipIds, out var invalidSkip))
        {
            MessageBox.Show(
                "These skip values are not Sitecore GUIDs:" + Environment.NewLine + string.Join(Environment.NewLine, invalidSkip),
                "Skip GUIDs",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var dryRun = DryRunCheck.IsChecked == true;
        if (!dryRun)
        {
            var confirm = MessageBox.Show(
                "Dry run is OFF. This will CREATE/UPDATE content in Optimizely CMS SaaS.\n\nContinue?",
                "Confirm migration",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        _cts = new CancellationTokenSource();
        _results.Clear();
        SetBusy(true, dryRun ? "Dry run in progress..." : "Migrating...");
        StartRunTimer();
        MigrateButton.IsEnabled = false;
        CancelButton.IsEnabled = true;

        try
        {
            var sitecoreSettings = ReadSitecoreSettings();
            var (sitecoreHttp, sitecore) = CreateSitecoreClient(sitecoreSettings);
            using var _sitecoreHttp = sitecoreHttp;
            using var optiHttp = new HttpClient(new Migrator.Core.Http.TransientRetryHandler(new HttpClientHandler())) { Timeout = TimeSpan.FromMinutes(5) };
            var opti = new OptimizelyCmsClient(optiHttp, ReadOptiSettings());

            var useDam = UseDamCheck.IsChecked == true;
            var damSettings = useDam ? ReadDamSettings() : null;
            using var damHttp = new HttpClient(new Migrator.Core.Http.TransientRetryHandler(new HttpClientHandler())) { Timeout = TimeSpan.FromMinutes(10) };
            var dam = damSettings is null ? null : new OptimizelyDamClient(damHttp, damSettings);

            var engine = new MigrationEngine(sitecore, opti, dam: dam);

            engine.Progress += (_, args) =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    AppendLog(args.Message, writeToFile: false);
                    if (args.Total > 0)
                        ProgressBar.Value = Math.Min(100, args.Current * 100.0 / args.Total);
                    if (args.Item is not null)
                        _results.Add(args.Item);
                    StatusText.Text = args.Message;
                });
            };

            var idMapPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SitecoreToOptiMigrator",
                "idmap.db");

            var options = new MigrationOptions
            {
                Sitecore = ReadSitecoreSettings(),
                Optimizely = ReadOptiSettings(),
                Paths = ReadPathSettings(),
                Mapping = mapping,
                IdMapDatabasePath = idMapPath,
                DryRun = dryRun,
                ContinueOnError = ContinueOnErrorCheck.IsChecked == true,
                OverwriteExisting = OverwriteExistingCheck.IsChecked == true,
                PublishAfterSave = PublishAfterSaveCheck.IsChecked == true,
                AllLanguages = AllLanguagesCheck.IsChecked == true,
                SkipLanguages = MigrationOptions.ParseLanguages(SkipLanguagesText.Text),
                UseDam = useDam,
                Dam = damSettings,
                SkipItemIds = skipIds
            };

            _lastRun = await engine.RunAsync(options, _cts.Token);

            // A run stopped by validation (e.g. no container key) processes nothing: say why in the log too.
            foreach (var error in _lastRun.ValidationErrors)
                AppendLog($"Stopped: {error}");

            AppendLog(
                $"Done. Success={_lastRun.Success} Created={_lastRun.Created} Updated={_lastRun.Updated} " +
                $"Skipped={_lastRun.Skipped} Failed={_lastRun.Failed} DryRun={_lastRun.DryRunCount}");
            StopRunTimer();
            StatusText.Text = _lastRun.Success ? "Completed" : "Completed with errors";
            ProgressBar.Value = 100;

            ShowRunSummary(_lastRun);
        }
        catch (OperationCanceledException)
        {
            AppendLog("Migration cancelled.");
            StatusText.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            AppendLog($"Migration error: {ex.Message}");
            StatusText.Text = "Error";
            MessageBox.Show(ex.Message, "Migration failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            StopRunTimer();
            MigrateButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>
    /// Publishes content migrated earlier (from the ID map) under the Sitecore path, for example items
    /// migrated before publishing was added. Folders and DAM files are skipped; published items are left alone.
    /// </summary>
    private async void PublishMigrated_Click(object sender, RoutedEventArgs e)
    {
        var path = SitecoreSourcePath.Text.Trim();
        if (path.Length == 0)
        {
            MessageBox.Show("Enter the Sitecore path whose migrated items should be published.", "Publish migrated",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dryRun = DryRunCheck.IsChecked == true;
        if (!dryRun)
        {
            var confirm = MessageBox.Show(
                $"Publish every migrated page and block under\n{path}\nin Optimizely CMS?",
                "Publish migrated",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        _cts = new CancellationTokenSource();
        _results.Clear();
        SetBusy(true, "Publishing...");
        StartRunTimer();
        MigrateButton.IsEnabled = false;
        PublishMigratedButton.IsEnabled = false;
        CancelButton.IsEnabled = true;

        try
        {
            var (sitecoreHttp, sitecore) = CreateSitecoreClient(ReadSitecoreSettings());
            using var _sitecoreHttp = sitecoreHttp;
            using var optiHttp = new HttpClient(new Migrator.Core.Http.TransientRetryHandler(new HttpClientHandler())) { Timeout = TimeSpan.FromMinutes(5) };
            var engine = new MigrationEngine(sitecore, new OptimizelyCmsClient(optiHttp, ReadOptiSettings()));
            engine.Progress += (_, args) => Dispatcher.InvokeAsync(() =>
            {
                AppendLog(args.Message, writeToFile: false);
                if (args.Item is not null)
                    _results.Add(args.Item);
                StatusText.Text = args.Message;
            });

            _lastRun = await engine.PublishMigratedAsync(new MigrationOptions
            {
                Sitecore = ReadSitecoreSettings(),
                Optimizely = ReadOptiSettings(),
                Paths = ReadPathSettings(),
                Mapping = new MappingConfig(),
                IdMapDatabasePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SitecoreToOptiMigrator",
                    "idmap.db"),
                DryRun = dryRun
            }, _cts.Token);

            StopRunTimer();
            StatusText.Text = _lastRun.Success ? "Published" : "Published with errors";
            ProgressBar.Value = 100;
            ShowRunSummary(_lastRun);
        }
        catch (OperationCanceledException)
        {
            AppendLog("Publishing cancelled.");
            StatusText.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            AppendLog($"Publish error: {ex.Message}");
            StatusText.Text = "Error";
            MessageBox.Show(ex.Message, "Publish failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            StopRunTimer();
            MigrateButton.IsEnabled = true;
            PublishMigratedButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>
    /// Lists the component templates inside the data folder (read-only) and opens the scan window.
    /// A folder value starting with /sitecore scans only that folder; otherwise it is the data folder
    /// name under the Sitecore path (and, with "Include sub-pages", under every page below it).
    /// </summary>
    private async void ScanPageData_Click(object sender, RoutedEventArgs e)
    {
        var root = SitecoreSourcePath.Text.Trim();
        var folder = PageDataFolderName.Text.Trim();
        if (folder.Length == 0)
            folder = "Page Data";
        var fullFolderPath = folder.StartsWith("/sitecore", StringComparison.OrdinalIgnoreCase);
        if (!fullFolderPath && root.Length == 0)
        {
            MessageBox.Show("Enter a Sitecore path (the page) or a full data folder path.", "Scan components",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        MappingConfig? mapping = null;
        try
        {
            if (File.Exists(MappingPath.Text))
                mapping = MappingLoader.LoadFromFile(MappingPath.Text);
        }
        catch (Exception ex)
        {
            AppendLog($"Mapping not loaded for the scan ({ex.Message}); Optimizely types will show as not mapped.");
        }

        _cts = new CancellationTokenSource();
        SetBusy(true, "Scanning components...");
        ScanPageDataButton.IsEnabled = false;
        MigrateButton.IsEnabled = false;
        CancelButton.IsEnabled = true;

        try
        {
            var (http, client) = CreateSitecoreClient(ReadSitecoreSettings());
            using var _http = http;
            var scanner = new PageDataScanner(client);
            var progress = new Progress<string>(message =>
            {
                AppendLog(message);
                StatusText.Text = message;
            });

            var includeSubPages = ScanSubPagesCheck.IsChecked == true;
            var result = fullFolderPath
                ? await scanner.ScanFolderAsync(folder, mapping, progress, _cts.Token)
                : await scanner.ScanAsync(root, folder, mapping, progress, _cts.Token, includeSubPages);

            var scanned = fullFolderPath ? folder : root;
            if (result.FolderCount == 0)
            {
                AppendLog($"No '{folder}' folder found under {root}.");
                MessageBox.Show($"No '{folder}' folder found under:\n{root}", "Scan components",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                StatusText.Text = "Ready";
                return;
            }

            AppendLog($"Scan done: {result.FolderCount} folder(s), {result.Components.Count} components, {result.Summary.Count} templates.");
            StatusText.Text = "Scan done";
            new PageDataScanWindow(result, scanned, folder, m => AppendLog(m)) { Owner = this }.Show();
        }
        catch (OperationCanceledException)
        {
            AppendLog("Scan cancelled.");
            StatusText.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            AppendLog($"Scan error: {ex.Message}");
            StatusText.Text = "Error";
            MessageBox.Show(ex.Message, "Scan failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ScanPageDataButton.IsEnabled = true;
            MigrateButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "Cancelling...";
    }

    private void ShowRunSummary(MigrationRunResult run)
    {
        var sb = new StringBuilder();
        if (_lastRunTime is not null)
            sb.AppendLine(_lastRunTime);
        sb.AppendLine(
            $"Created={run.Created}  Updated={run.Updated}  Skipped={run.Skipped}  Failed={run.Failed}  DryRun={run.DryRunCount}");

        if (run.ValidationErrors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Validation:");
            foreach (var err in run.ValidationErrors.Take(5))
                sb.AppendLine("• " + err);
        }

        var interesting = run.Items
            .Where(i => i.Status is MigrationItemStatus.Failed or MigrationItemStatus.Skipped or MigrationItemStatus.DryRun)
            .Take(8)
            .ToList();
        if (interesting.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Sample results:");
            foreach (var item in interesting)
                sb.AppendLine($"• [{item.Status}] {item.TemplateName}: {item.Message}");
        }

        var wroteNothing = run.Created == 0 && run.DryRunCount == 0 && run.Updated == 0 && run.ValidationErrors.Count == 0;
        // Everything skipped because it is already migrated and up to date: not a problem.
        var allUpToDate = wroteNothing && run.Failed == 0 && run.Skipped > 0;
        if (allUpToDate)
        {
            sb.AppendLine();
            sb.AppendLine("Everything is already migrated and up to date. Nothing needed to change.");
        }
        else if (wroteNothing)
        {
            sb.AppendLine();
            sb.AppendLine(
                "Nothing was written. Check Sitecore path, mapping file (mvp_SitecoreProduct), " +
                "Opti Client ID/Secret, and that the container allows SitecoreProduct components.");
        }

        var title = run.Created > 0 || run.Updated > 0 ? "Migration finished"
            : allUpToDate ? "Already up to date"
            : run.DryRunCount > 0 ? "Dry run finished"
            : "Migration wrote nothing";
        MessageBox.Show(
            sb.ToString(),
            title,
            MessageBoxButton.OK,
            run.Failed > 0 || run.ValidationErrors.Count > 0 || (wroteNothing && !allUpToDate)
                ? MessageBoxImage.Warning
                : MessageBoxImage.Information);
    }

    private void ExportReport_Click(object sender, RoutedEventArgs e)
    {
        if (_lastRun is null || _lastRun.Items.Count == 0)
        {
            MessageBox.Show("No migration results to export yet.", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = "CSV|*.csv",
            FileName = ReportFileName(_lastRunPath, DateTime.Now)
        };
        if (dlg.ShowDialog() != true)
            return;

        var sb = new StringBuilder();
        sb.AppendLine("Status,SitecoreId,Template,OptiType,OptiKey,Path,Message");
        foreach (var item in _lastRun.Items)
        {
            sb.AppendLine(string.Join(',',
                Csv(item.Status.ToString()),
                Csv(item.SitecoreId.ToString("D")),
                Csv(item.TemplateName),
                Csv(item.OptimizelyContentType),
                Csv(item.OptimizelyKey),
                Csv(item.SitecorePath),
                Csv(item.Message)));
        }

        File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
        AppendLog($"Report exported: {dlg.FileName}");
    }

    private static string Csv(string? value)
    {
        value ??= string.Empty;
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }

    /// <param name="writeToFile">False for engine messages: the engine already writes them to the log file.</param>
    private void AppendLog(string message, bool writeToFile = true)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        _logLines.Insert(0, line);
        if (writeToFile)
            Log.Information("{Message}", message);
        while (_logLines.Count > 500)
            _logLines.RemoveAt(_logLines.Count - 1);
    }

    private void StartRunTimer()
    {
        _lastRunTime = null;
        _lastRunPath = SitecoreSourcePath.Text.Trim();
        _runStartedAt = DateTime.Now;
        _runWatch.Restart();
        RunTimerText.Text = "Run time: 00:00:00";
        _runTimer.Tick -= RunTimer_Tick;
        _runTimer.Tick += RunTimer_Tick;
        _runTimer.Start();
        AppendLog($"Run started at {_runStartedAt:HH:mm:ss}.");
    }

    private void RunTimer_Tick(object? sender, EventArgs e) =>
        RunTimerText.Text = $"Run time: {FormatElapsed(_runWatch.Elapsed)}";

    /// <summary>Stops the run timer and logs the total; does nothing when no run is being timed.</summary>
    private void StopRunTimer()
    {
        if (!_runWatch.IsRunning)
            return;
        _runWatch.Stop();
        _runTimer.Stop();
        var elapsed = _runWatch.Elapsed;
        RunTimerText.Text = $"Run time: {FormatElapsed(elapsed)}";
        _lastRunTime = $"Run time: {FormatElapsed(elapsed)} (started {_runStartedAt:HH:mm:ss}, finished {DateTime.Now:HH:mm:ss})";
        AppendLog(_lastRunTime);
    }

    /// <summary>
    /// Default report name with the last part of the run's Sitecore path, for example
    /// "migration-report-20261217-114926 (business-of-change).csv".
    /// </summary>
    internal static string ReportFileName(string? sitecorePath, DateTime now)
    {
        var name = $"migration-report-{now:yyyyMMdd-HHmmss}";
        var last = sitecorePath?.Trim().TrimEnd('/').Split('/').LastOrDefault()?.Trim();
        if (!string.IsNullOrEmpty(last))
        {
            var invalid = Path.GetInvalidFileNameChars();
            last = new string(last.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
            name += $" ({last})";
        }
        return name + ".csv";
    }

    private static string FormatElapsed(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";

    private void SetBusy(bool busy, string? status = null)
    {
        if (status is not null)
            StatusText.Text = status;
        Cursor = busy ? System.Windows.Input.Cursors.Wait : System.Windows.Input.Cursors.Arrow;
    }
}
