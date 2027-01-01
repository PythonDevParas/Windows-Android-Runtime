using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using WAR.Core;

namespace WAR.Uninstaller;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        using var logger = new Logger();
        var runtimeManager = new RuntimeManager(logger);
        var appIntegration = new AppIntegrationManager(logger);
        var engine = new UninstallEngine(runtimeManager, appIntegration, logger);

        // Optional lightweight CLI mode for diagnostics/testing.
        if (args.Length > 0 && args[0].Equals("--list", StringComparison.OrdinalIgnoreCase))
        {
            var storage = engine.ResolveStorageDirectory();
            var apps = engine.ScanInstalledApps(storage);
            Console.Out.WriteLine(JsonSerializer.Serialize(new
            {
                storage_dir = storage,
                apps
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new UninstallerForm(engine));
        return 0;
    }
}

internal sealed class UninstallerForm : Form
{
    private readonly UninstallEngine _engine;
    private readonly Label _subtitleLabel;
    private readonly ListView _appList;
    private readonly ImageList _icons;
    private readonly Label _statusLabel;
    private readonly Button _refreshButton;
    private readonly Button _uninstallButton;
    private string _storageDir = string.Empty;
    private bool _busy;

    public UninstallerForm(UninstallEngine engine)
    {
        _engine = engine;

        Text = "WAR App Uninstaller";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(560, 380);
        Size = new Size(640, 440);
        Font = new Font("Segoe UI", 9F, FontStyle.Regular);
        TrySetWindowIcon();

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 3
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headerPanel = new Panel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 8) };
        var titleLabel = new Label
        {
            Text = "Installed Android Apps",
            Font = new Font("Segoe UI", 12F, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(0, 0)
        };
        _subtitleLabel = new Label
        {
            Text = "Scanning Android.engine\\storage...",
            ForeColor = Color.FromArgb(90, 90, 90),
            AutoSize = true,
            Location = new Point(1, 26)
        };
        headerPanel.Controls.Add(titleLabel);
        headerPanel.Controls.Add(_subtitleLabel);

        _icons = new ImageList
        {
            ImageSize = new Size(32, 32),
            ColorDepth = ColorDepth.Depth32Bit
        };
        _icons.Images.Add("default", CreateFallbackBitmap());

        _appList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            GridLines = true,
            SmallImageList = _icons
        };
        _appList.Columns.Add("Application", 260);
        _appList.Columns.Add("Package Name", 240);
        _appList.Columns.Add("Size", 86, HorizontalAlignment.Right);
        _appList.SelectedIndexChanged += (_, _) => UpdateButtons();

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            Padding = new Padding(0, 10, 0, 0),
            AutoSize = true
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(70, 70, 70),
            Text = string.Empty
        };

        _refreshButton = new Button
        {
            Text = "Refresh",
            Width = 88,
            Height = 30,
            Margin = new Padding(0, 0, 8, 0)
        };
        _refreshButton.Click += (_, _) => LoadApps();

        _uninstallButton = new Button
        {
            Text = "Uninstall",
            Width = 96,
            Height = 30,
            Enabled = false
        };
        _uninstallButton.Click += async (_, _) => await HandleUninstallAsync();

        footer.Controls.Add(_statusLabel, 0, 0);
        footer.Controls.Add(_refreshButton, 1, 0);
        footer.Controls.Add(_uninstallButton, 2, 0);

        root.Controls.Add(headerPanel, 0, 0);
        root.Controls.Add(_appList, 0, 1);
        root.Controls.Add(footer, 0, 2);
        Controls.Add(root);

        Shown += (_, _) => LoadApps();
    }

    private void LoadApps()
    {
        if (_busy) return;
        _storageDir = _engine.ResolveStorageDirectory();
        _appList.BeginUpdate();
        try
        {
            _appList.Items.Clear();
            ClearExtraIcons();

            var apps = _engine.ScanInstalledApps(_storageDir);
            foreach (var app in apps)
            {
                var iconKey = LoadIconKey(app);
                var label = string.IsNullOrWhiteSpace(app.VersionName)
                    ? app.DisplayName
                    : $"{app.DisplayName} ({app.VersionName})";
                var item = new ListViewItem(label, iconKey)
                {
                    Tag = app
                };
                item.SubItems.Add(app.PackageName);
                item.SubItems.Add(FormatSize(app.EstimatedBytes));
                _appList.Items.Add(item);
            }

            _subtitleLabel.Text = Directory.Exists(_storageDir)
                ? $"Source: {_storageDir}  ({apps.Count} app{(apps.Count == 1 ? "" : "s")})"
                : $"Runtime storage folder not found: {_storageDir}";
            _statusLabel.Text = apps.Count == 0
                ? "No installed Android apps found."
                : "Select an app and click Uninstall.";
        }
        finally
        {
            _appList.EndUpdate();
            UpdateButtons();
        }
    }

    private async Task HandleUninstallAsync()
    {
        if (_busy || _appList.SelectedItems.Count == 0) return;
        var selectedItem = _appList.SelectedItems[0];
        if (selectedItem.Tag is not InstalledPackageEntry entry) return;

        var confirm = MessageBox.Show(
            this,
            $"Completely uninstall '{entry.DisplayName}' ({entry.PackageName})?\n\n" +
            "This removes its APK, app data, cache, OBB files, Desktop shortcut, and Start Menu shortcut.",
            "Confirm Uninstall",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;

        _busy = true;
        UpdateButtons();
        _statusLabel.Text = $"Uninstalling {entry.DisplayName}...";

        try
        {
            var outcome = await Task.Run(() => _engine.UninstallCompletelyAsync(entry, _storageDir));
            if (outcome.Success)
            {
                _appList.Items.Remove(selectedItem);
                var remainingCount = _appList.Items.Count;
                _subtitleLabel.Text = $"Source: {_storageDir}  ({remainingCount} app{(remainingCount == 1 ? "" : "s")})";
                _statusLabel.Text = "Uninstalled Completely";
                MessageBox.Show(
                    this,
                    $"Uninstalled Completely\n\n'{entry.DisplayName}' ({entry.PackageName}) and its leftover data/shortcuts have been removed.",
                    "WAR App Uninstaller",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            else
            {
                _statusLabel.Text = "Uninstall incomplete.";
                MessageBox.Show(
                    this,
                    outcome.Message,
                    "Uninstall Failed",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        _refreshButton.Enabled = !_busy;
        _uninstallButton.Enabled = !_busy && _appList.SelectedItems.Count > 0;
    }

    private string LoadIconKey(InstalledPackageEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.IconPath) || !File.Exists(entry.IconPath))
            return "default";
        try
        {
            using var fs = new FileStream(entry.IconPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (entry.IconPath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                using var ico = new Icon(fs, new Size(32, 32));
                var bmp = new Bitmap(ico.ToBitmap(), 32, 32);
                _icons.Images.Add(entry.PackageName, bmp);
                return entry.PackageName;
            }
            using var img = Image.FromStream(fs);
            var scaled = new Bitmap(img, 32, 32);
            _icons.Images.Add(entry.PackageName, scaled);
            return entry.PackageName;
        }
        catch
        {
            return "default";
        }
    }

    private void ClearExtraIcons()
    {
        for (int i = _icons.Images.Count - 1; i >= 0; i--)
        {
            var key = _icons.Images.Keys[i];
            if (!string.Equals(key, "default", StringComparison.Ordinal))
            {
                _icons.Images.RemoveAt(i);
            }
        }
    }

    private void TrySetWindowIcon()
    {
        try
        {
            var ico = Path.Combine(AppContext.BaseDirectory, "icon", "WAR-Uninstaller.ico");
            if (!File.Exists(ico))
                ico = Path.Combine(AppContext.BaseDirectory, "icon", "WAR.ico");
            if (File.Exists(ico))
            {
                Icon = new Icon(ico);
            }
        }
        catch
        {
        }
    }

    private static Bitmap CreateFallbackBitmap()
    {
        var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(31, 95, 168));
        using var brush = new SolidBrush(Color.White);
        using var font = new Font("Segoe UI", 11F, FontStyle.Bold);
        using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("A", font, brush, new RectangleF(0, 0, 32, 32), fmt);
        return bmp;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "-";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0} KB";
        return $"{bytes / (1024.0 * 1024.0):0.0} MB";
    }
}
