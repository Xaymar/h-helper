using System.Text;
using HHelper.Core.Broker;

namespace HHelper.App;

/// <summary>Main window. Layout is built in code (no designer files), per the design doc.</summary>
internal sealed partial class MainForm : Form
{
    private readonly HardwareHost _host;
    private readonly SynchronizationContext _ui;
    private readonly Dictionary<string, Label> _values = new();
    private readonly TextBox _diagnostics = ReadOnlyText();
    private readonly TextBox _log = ReadOnlyText();
    private readonly Label _warning = new() { Dock = DockStyle.Top, AutoSize = false, Height = 0, ForeColor = Color.DarkRed, Padding = new Padding(8, 4, 8, 4) };
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 3000 };
    private bool _allowClose;
    private bool _updating;

    public MainForm(HardwareHost host)
    {
        _host = host;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        Text = "H-Helper";
        Icon = SystemIcons.Application;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(720, 600);
        Size = new Size(820, 680);
        Font = new Font("Segoe UI", 9f);

        var status = new Label { Dock = DockStyle.Top, Height = 28, Padding = new Padding(8, 6, 8, 0), Text = host.Status, AutoEllipsis = true };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildOverview());
        tabs.TabPages.Add(BuildFans());
        tabs.TabPages.Add(BuildLighting());
        tabs.TabPages.Add(BuildCalibration());
        tabs.TabPages.Add(BuildChecks());
        tabs.TabPages.Add(BuildDiagnostics());
        tabs.TabPages.Add(BuildSettings());
        Controls.Add(tabs);
        Controls.Add(_warning);
        Controls.Add(status);

        host.TelemetryUpdated += OnTelemetry;
        host.DiagnosticsUpdated += OnDiagnostics;
        host.EventLogged += OnEvent;
        host.Message += OnMessage;
        if (host.LastTelemetry is { } t) ShowTelemetry(t);
        host.RequestDiagnostics();
        RefreshDiagnosticsText();
        ReloadFans();
        ReloadLighting();

        _refreshTimer.Tick += (_, _) => { if (Visible) RefreshControls(); };
        _refreshTimer.Start();
        RefreshControls();
    }

    public void AllowClose() => _allowClose = true;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the window keeps the tray app running; Exit is in the tray menu.
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _refreshTimer.Stop();
        _host.TelemetryUpdated -= OnTelemetry;
        _host.DiagnosticsUpdated -= OnDiagnostics;
        _host.EventLogged -= OnEvent;
        _host.Message -= OnMessage;
        base.OnFormClosing(e);
    }

    // ---- Shared state refresh -------------------------------------------------------------

    private sealed record Snapshot(
        PerformanceReading Perf,
        FanModeReading Fan,
        bool? Webcam,
        IReadOnlyDictionary<Feature, FeatureStatus> Status,
        IReadOnlyList<string> Conflicts,
        FeatureStatus Lighting,
        bool LightingParameters);

    /// <summary>Reads the feature state off the UI thread, then updates every tab's controls.</summary>
    private async void RefreshControls()
    {
        if (_host.Broker is not { } broker) return;
        Snapshot s;
        try
        {
            s = await Task.Run(() => new Snapshot(
                broker.GetPerformanceMode(),
                broker.GetFanMode(),
                broker.GetWebcam(),
                Enum.GetValues<Feature>().ToDictionary(f => f, broker.Status),
                broker.ConflictingControlProcesses(),
                _host.Lighting?.Status() ?? FeatureStatus.No("Not available."),
                _host.Lighting?.ParametersConfirmed ?? false));
        }
        catch (Exception e)
        {
            OnMessage($"Reading the feature state failed: {e.Message}");
            return;
        }
        if (IsDisposed) return;

        _warning.Text = s.Conflicts.Count > 0
            ? $"MSI Center is running ({string.Join(", ", s.Conflicts)}). Performance, fan and battery controls are off while it runs, so the two tools do not fight. H-Helper never stops MSI's services."
            : "";
        _warning.Height = s.Conflicts.Count > 0 ? 40 : 0;

        _updating = true;
        try
        {
            ShowOverviewControls(s);
            ShowFanControls(s);
            ShowLightingControls(s);
            ShowCalibrationControls(s);
        }
        finally { _updating = false; }
        RefreshChecks();
    }

    /// <summary>Runs a hardware action off the UI thread; shows refusals and failures in a dialog.</summary>
    private async Task<bool> Run(string what, Action action)
    {
        try
        {
            await Task.Run(action);
            return true;
        }
        catch (Exception e)
        {
            MessageBox.Show(this, e.Message, what, MessageBoxButtons.OK, e is WriteRefusedException ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return false;
        }
        finally { RefreshControls(); }
    }

    // ---- Overview -----------------------------------------------------------------------

    private readonly ComboBox _perf = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly Label _perfReason = Reason();
    private readonly ComboBox _fanMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly Label _fanModeReason = Reason();
    private readonly CheckBox _webcam = new() { Text = "Webcam on", AutoSize = true };
    private readonly Label _webcamReason = Reason();

    private TabPage BuildOverview()
    {
        var page = new TabPage("Overview") { Padding = new Padding(12), AutoScroll = true };
        var grid = Grid(3);
        void Row(string key, string label)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 6, 24, 6) });
            var value = new Label { Text = "–", AutoSize = true, Margin = new Padding(0, 6, 0, 6), Font = new Font(Font, FontStyle.Bold) };
            grid.Controls.Add(value);
            grid.SetColumnSpan(value, 2);
            _values[key] = value;
        }
        Row("cpuTemp", "CPU temperature");
        Row("gpuTemp", "GPU / system temperature");
        Row("cpuFan", "CPU fan duty");
        Row("gpuFan", "GPU fan duty");
        Row("cpuTach", "CPU fan tachometer (raw)");
        Row("gpuTach", "GPU fan tachometer (raw)");
        Row("power", "Power source (Windows)");
        Row("updated", "Last update");

        void AddControl(string label, Control control, Label reason)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 10, 24, 6) });
            control.Margin = new Padding(0, 6, 12, 6);
            grid.Controls.Add(control);
            grid.Controls.Add(reason);
        }
        var header = new Label { Text = "Controls", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 16, 0, 4) };
        grid.Controls.Add(header);
        grid.SetColumnSpan(header, 3);

        _perf.Items.AddRange((_host.Broker?.PerformanceModes ?? []).Select(Title).ToArray<object>());
        _perf.SelectedIndexChanged += async (_, _) =>
        {
            if (_updating || _perf.SelectedIndex < 0 || _host.Broker is not { } b) return;
            var mode = b.PerformanceModes[_perf.SelectedIndex];
            await Run("Performance mode not changed", () => b.SetPerformanceMode(mode));
        };
        AddControl("Performance mode", _perf, _perfReason);

        _fanMode.Items.AddRange(["Auto", "Silent", "Custom curve"]);
        _fanMode.SelectedIndexChanged += async (_, _) =>
        {
            if (_updating || _host.Broker is not { } b) return;
            switch (_fanMode.SelectedIndex)
            {
                case 0: await Run("Fan mode not changed", () => b.SetFanMode(FanMode.Auto)); break;
                case 1: await Run("Fan mode not changed", () => b.SetFanMode(FanMode.Silent)); break;
                case 2:
                    MessageBox.Show(this, "Set a custom curve on the Fan curves tab.", "Custom fan curve", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    RefreshControls();
                    break;
            }
        };
        AddControl("Fan mode", _fanMode, _fanModeReason);

        _webcam.CheckedChanged += async (_, _) =>
        {
            if (_updating || _host.Broker is not { } b) return;
            var on = _webcam.Checked;
            await Run("Webcam not changed", () => b.SetWebcam(on));
        };
        AddControl("Webcam", _webcam, _webcamReason);

        var touchpad = new Button { Text = "Toggle touchpad", AutoSize = true };
        touchpad.Click += (_, _) =>
        {
            try { Touchpad.Toggle(); }
            catch (Exception e) { MessageBox.Show(this, e.Message, "Touchpad", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        var touchpadNote = Reason();
        touchpadNote.Text = "Sends the Windows touchpad shortcut (Ctrl + Win + F24). The current state cannot be read.";
        AddControl("Touchpad", touchpad, touchpadNote);

        page.Controls.Add(grid);
        return page;
    }

    private void ShowOverviewControls(Snapshot s)
    {
        var calibrating = _host.Calibration?.Active == true;
        var perf = calibrating ? FeatureStatus.No("A battery calibration is running.") : s.Status[Feature.PerformanceMode];
        _perf.SelectedIndex = s.Perf.Name is { } n && _host.Broker!.PerformanceModes.ToList().IndexOf(n) is var i and >= 0 ? i : -1;
        _perf.Enabled = perf.Available;
        _perfReason.Text = perf.Available
            ? (s.Perf.Name is null ? $"Reads 0x{s.Perf.Raw:X2}" : "")
            : perf.Reason;

        var auto = calibrating ? FeatureStatus.No("A battery calibration is running.") : s.Status[Feature.FanModeAuto];
        var silent = s.Status[Feature.FanModeSilent];
        _fanMode.SelectedIndex = s.Fan.Mode switch { FanMode.Auto => 0, FanMode.Silent => 1, FanMode.Custom => 2, _ => -1 };
        _fanMode.Enabled = auto.Available;
        _fanModeReason.Text = !auto.Available ? auto.Reason : !silent.Available ? $"Silent: {silent.Reason}" : "";

        var cam = s.Status[Feature.Webcam];
        _webcam.Checked = s.Webcam == true;
        _webcam.Enabled = cam.Available && s.Webcam is not null;
        _webcamReason.Text = cam.Available ? "" : cam.Reason;
    }

    private void OnTelemetry(Telemetry t) => _ui.Post(_ => ShowTelemetry(t), null);

    private void ShowTelemetry(Telemetry t)
    {
        if (IsDisposed) return;
        _values["cpuTemp"].Text = t.CpuTemperatureC is int c ? $"{c} °C" : "n/a";
        _values["gpuTemp"].Text = t.GpuTemperatureC is int g ? $"{g} °C" : "n/a";
        _values["cpuFan"].Text = t.CpuFanDuty is int cf ? $"{cf} %" : "n/a";
        _values["gpuFan"].Text = t.GpuFanDuty is int gf ? $"{gf} %" : "n/a";
        _values["cpuTach"].Text = t.CpuFanTach.ToString();
        _values["gpuTach"].Text = t.GpuFanTach.ToString();
        var ps = SystemInformation.PowerStatus;
        _values["power"].Text = $"{(ps.PowerLineStatus == PowerLineStatus.Online ? "AC" : ps.PowerLineStatus == PowerLineStatus.Offline ? "Battery" : "Unknown")}, battery {ps.BatteryLifePercent:P0}";
        _values["updated"].Text = t.At.ToString("HH:mm:ss");
    }

    // ---- Diagnostics --------------------------------------------------------------------

    private TabPage BuildDiagnostics()
    {
        var page = new TabPage("Diagnostics") { Padding = new Padding(8) };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 300 };
        split.Panel1.Controls.Add(_diagnostics);
        split.Panel2.Controls.Add(_log);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, FlowDirection = FlowDirection.LeftToRight };
        var refresh = new Button { Text = "Refresh", AutoSize = true };
        refresh.Click += (_, _) => { _host.RequestDiagnostics(); RefreshDiagnosticsText(); };
        buttons.Controls.Add(refresh);
        page.Controls.Add(split);
        page.Controls.Add(buttons);
        return page;
    }

    private void OnDiagnostics(Diagnostics d) => _ui.Post(_ => RefreshDiagnosticsText(), null);

    private async void RefreshDiagnosticsText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"H-Helper {typeof(MainForm).Assembly.GetName().Version} · GPL-3.0-or-later");
        sb.AppendLine($"Status: {_host.Status}");
        if (_host.Identity is { } id)
        {
            sb.AppendLine($"Board: {id.BaseBoardManufacturer} {id.BaseBoardProduct}");
            sb.AppendLine($"System: {id.SystemProductName} (SKU {id.SystemSku})");
            sb.AppendLine($"BIOS: {id.BiosVersion} ({id.BiosReleaseDate})");
        }

        if (_host.Broker is { } broker)
        {
            try
            {
                var (d, battery) = await Task.Run(() => (_host.LastDiagnostics ?? broker.GetDiagnostics(), broker.GetBatteryExtras()));
                sb.AppendLine($"EC firmware: {d.EcFirmware ?? "n/a"}");
                sb.AppendLine($"WMI instance base: {d.WmiInstanceBase ?? "n/a"}");
                sb.AppendLine($"Graphics: {d.GraphicsMode} (read-only)");
                sb.AppendLine($"Mode A (raw): {Hex(d.ModeA)}   Mode B (raw): {Hex(d.ModeB)}");
                sb.AppendLine($"Performance mode (raw): {Hex(d.PerformanceRaw)}   Fan mode (raw): {Hex(d.FanModeRaw)}");
                sb.AppendLine($"Device flags (raw): {Hex(d.DeviceFlags)}   Device caps (raw): {Hex(d.DeviceCaps)}");
                sb.AppendLine($"Forced-discharge byte (raw): {Hex(d.ForcedDischargeRaw)}");
                sb.AppendLine($"Brightness level (raw): {Hex(d.DisplayBrightness)}   Keyboard backlight (raw): {Hex(d.KeyboardBacklight)}");
                if (_host.Lighting is { Firmware: { } fw }) sb.AppendLine($"Keyboard lighting controller firmware: {fw}");
                sb.AppendLine();
                sb.AppendLine("Main battery, raw values (units unconfirmed):");
                foreach (var v in battery.Main) sb.AppendLine($"  {v.Block} {v.Instance,2}: {v.Value?.ToString() ?? "n/a",7}   {v.Note}");
                var secondStatus = battery.Second.FirstOrDefault()?.Value;
                if (secondStatus is int s && s != 0)
                {
                    sb.AppendLine("Second battery, raw values:");
                    foreach (var v in battery.Second) sb.AppendLine($"  {v.Block} {v.Instance,2}: {v.Value?.ToString() ?? "n/a",7}");
                }
                else
                {
                    sb.AppendLine($"Second battery: not present (status {Hex(secondStatus)}).");
                }
            }
            catch (Exception e) { sb.AppendLine($"Diagnostics read failed: {e.Message}"); }
        }
        if (!IsDisposed) _diagnostics.Text = sb.ToString();
    }

    private static string Hex(int? v) => v is int x ? $"0x{x:X2}" : "n/a";

    private void OnEvent(MsiEvent e) => OnMessage($"Event {e}");

    private void OnMessage(string message) => _ui.Post(_ =>
    {
        if (IsDisposed) return;
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
    }, null);

    // ---- Settings -----------------------------------------------------------------------

    private TabPage BuildSettings()
    {
        var page = new TabPage("Settings") { Padding = new Padding(12), AutoScroll = true };
        var grid = Grid(1);
        var board = _host.Identity?.BaseBoardProduct ?? "unknown";

        grid.Controls.Add(Heading("Experimental controls", 0));
        grid.Controls.Add(Para(
            $"Experimental controls allow writes for fan mode, fan curves, the webcam, keyboard lighting and battery calibration. " +
            $"They are off by default. To turn them on, type this laptop's board ID ({board}). Performance mode only needs its checks to pass."));
        var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        var input = new TextBox { Width = 160, Text = _host.Settings.ExperimentalControlsForBoard ?? "" };
        var apply = new Button { Text = "Save", AutoSize = true };
        var state = new Label { AutoSize = true, Margin = new Padding(8, 6, 0, 0) };
        void ShowState() => state.Text = _host.Settings.ExperimentalEnabledFor(_host.Identity?.BaseBoardProduct) ? "On for this laptop" : "Off";
        apply.Click += (_, _) =>
        {
            _host.Settings.ExperimentalControlsForBoard = string.IsNullOrWhiteSpace(input.Text) ? null : input.Text.Trim();
            _host.SaveSettings();
            ShowState();
            RefreshControls();
        };
        ShowState();
        row.Controls.AddRange([input, apply, state]);
        grid.Controls.Add(row);

        var keep = new CheckBox { AutoSize = true, Text = "Keep a custom fan curve when H-Helper exits (otherwise the factory speeds and Auto are restored)", Checked = _host.Settings.KeepFanCurveOnExit, Margin = new Padding(0, 12, 0, 0) };
        keep.CheckedChanged += (_, _) => { _host.Settings.KeepFanCurveOnExit = keep.Checked; _host.SaveSettings(); };
        grid.Controls.Add(keep);

        grid.Controls.Add(Heading("Performance mode by power source", 20));
        grid.Controls.Add(Para("H-Helper can switch the performance mode when the charger is plugged in or removed. Leave both on \"Don't switch\" to keep this off."));
        var modes = _host.Broker?.PerformanceModes ?? [];
        ComboBox ModeBox(string? current, Action<string?> set)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
            box.Items.Add("Don't switch");
            box.Items.AddRange(modes.Select(Title).ToArray<object>());
            box.SelectedIndex = current is null ? 0 : modes.ToList().IndexOf(current) + 1;
            box.SelectedIndexChanged += (_, _) =>
            {
                set(box.SelectedIndex <= 0 ? null : modes[box.SelectedIndex - 1]);
                _host.SaveSettings();
                _host.ApplyPowerSourceMode();
            };
            return box;
        }
        var power = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        power.Controls.Add(new Label { Text = "On AC", AutoSize = true, Margin = new Padding(0, 6, 12, 0) });
        power.Controls.Add(ModeBox(_host.Settings.AcPerformanceMode, m => _host.Settings.AcPerformanceMode = m));
        power.Controls.Add(new Label { Text = "On battery", AutoSize = true, Margin = new Padding(0, 6, 12, 0) });
        power.Controls.Add(ModeBox(_host.Settings.BatteryPerformanceMode, m => _host.Settings.BatteryPerformanceMode = m));
        grid.Controls.Add(power);

        grid.Controls.Add(Heading("Startup", 20));
        var autostart = new CheckBox { AutoSize = true, Text = "Start H-Helper when I sign in (scheduled task, runs elevated)", Checked = Autostart.IsEnabled() };
        autostart.CheckedChanged += (_, _) =>
        {
            try { Autostart.Set(autostart.Checked); }
            catch (Exception e) { OnMessage($"Changing autostart failed: {e.Message}"); }
        };
        grid.Controls.Add(autostart);
        grid.Controls.Add(Para(Autostart.BootCheckRegistered()
            ? "The boot check task is registered: at every start-up it restores an interrupted battery calibration."
            : "The boot check task is registered automatically before the first battery calibration."));

        page.Controls.Add(grid);
        return page;
    }

    // ---- Helpers ------------------------------------------------------------------------

    private static string Title(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static Label Reason() => new() { AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(0, 10, 0, 6) };

    private Label Heading(string text, int top) => new() { AutoSize = true, Font = new Font(Font, FontStyle.Bold), Text = text, Margin = new Padding(0, top, 0, 4) };

    private static Label Para(string text) => new() { AutoSize = true, MaximumSize = new Size(740, 0), Text = text, Margin = new Padding(0, 2, 0, 6) };

    private static TableLayoutPanel Grid(int columns)
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = columns, AutoSize = true, AutoScroll = true };
        for (var i = 0; i < columns; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        return grid;
    }

    private static TextBox ReadOnlyText() => new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        Font = new Font("Consolas", 9f),
    };
}
