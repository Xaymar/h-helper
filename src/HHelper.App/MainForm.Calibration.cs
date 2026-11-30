using HHelper.Core.Broker;
using HHelper.Core.Calibration;
using HHelper.Core.Platform;

namespace HHelper.App;

internal sealed partial class MainForm
{
    private readonly NumericUpDown _floor = new() { Minimum = 5, Maximum = 15, Value = 8, Width = 60 };
    private readonly ComboBox _load = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    private readonly CheckBox _coolingAssist = new() { Text = "Cooling assist (Turbo and fans at full-load speed while discharging)", AutoSize = true, Checked = true };
    private readonly NumericUpDown _tempLimit = new() { Minimum = 80, Maximum = 95, Value = 90, Width = 60 };
    private readonly CheckBox _quietRecharge = new() { Text = "Quiet recharge (Eco and Silent fans while recharging)", AutoSize = true };
    private readonly Button _startCalibration = new() { Text = "Start calibration", AutoSize = true };
    private readonly Button _cancelCalibration = new() { Text = "Cancel", AutoSize = true, Enabled = false };
    private readonly Button _continueCalibration = new() { Text = "Continue from here", AutoSize = true, Visible = false };
    private readonly Label _calibrationState = new() { AutoSize = true, MaximumSize = new Size(740, 0), Font = new Font("Segoe UI", 9f, FontStyle.Bold), Margin = new Padding(0, 12, 0, 0) };
    private readonly Label _calibrationReason = Reason();

    private TabPage BuildCalibration()
    {
        var page = new TabPage("Battery calibration") { Padding = new Padding(12), AutoScroll = true };
        var grid = Grid(2);
        var intro = Para(
            "Calibration charges the battery to 100 %, then drains it on the charger (the laptop's forced-discharge mode) down to the floor, " +
            "then charges it back to 100 %, so Windows learns the battery's real capacity. An artificial CPU load speeds up the drain. " +
            "Windows' critical-battery action stays on as a safety net and must be set below the floor; H-Helper never changes it. " +
            "If H-Helper or Windows stops during a run, a start-up task restores everything on the next boot.");
        grid.Controls.Add(intro);
        grid.SetColumnSpan(intro, 2);

        _load.Items.AddRange(Enum.GetNames<LoadLevel>());
        _load.SelectedItem = nameof(LoadLevel.Medium);

        void Row(string label, Control c)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 8, 12, 0) });
            grid.Controls.Add(c);
        }
        Row("Floor (%)", _floor);
        Row("CPU load", _load);
        Row("Pause load above (°C)", _tempLimit);
        grid.Controls.Add(_coolingAssist);
        grid.SetColumnSpan(_coolingAssist, 2);
        grid.Controls.Add(_quietRecharge);
        grid.SetColumnSpan(_quietRecharge, 2);

        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.AddRange([_startCalibration, _cancelCalibration, _continueCalibration]);
        grid.Controls.Add(buttons);
        grid.SetColumnSpan(buttons, 2);
        grid.Controls.Add(_calibrationState);
        grid.SetColumnSpan(_calibrationState, 2);
        grid.Controls.Add(_calibrationReason);
        grid.SetColumnSpan(_calibrationReason, 2);

        _startCalibration.Click += async (_, _) => await StartCalibration();
        _cancelCalibration.Click += async (_, _) =>
        {
            if (_host.Calibration is { } c) await Run("Cancel failed", c.Cancel);
        };
        _continueCalibration.Click += async (_, _) =>
        {
            if (_host.Calibration is { } c) await Run("Continue failed", c.ContinueFromStall);
        };

        page.Controls.Add(grid);
        return page;
    }

    private async Task StartCalibration()
    {
        if (_host.Calibration is not { } runner) return;
        var parameters = new CalibrationParameters(
            (int)_floor.Value,
            Enum.Parse<LoadLevel>((string)_load.SelectedItem!),
            _coolingAssist.Checked,
            (int)_tempLimit.Value,
            _quietRecharge.Checked);

        var answer = MessageBox.Show(this,
            $"Start a battery calibration down to {parameters.FloorPercent} %?\n\n" +
            "Keep the charger plugged in for the whole run. It takes several hours; the laptop is kept awake. " +
            "You can cancel at any time and everything H-Helper changed is put back.",
            "Battery calibration", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (answer != DialogResult.OK) return;

        if (!Autostart.BootCheckRegistered())
        {
            try { await Task.Run(Autostart.RegisterBootCheck); }
            catch (Exception e)
            {
                MessageBox.Show(this, $"The start-up safety task could not be registered, so calibration will not start.\n\n{e.Message}",
                    "Battery calibration", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        await Run("Calibration not started", () => runner.Start(parameters));
    }

    private void ShowCalibrationControls(Snapshot s)
    {
        if (_host.Calibration is not { } runner)
        {
            _startCalibration.Enabled = false;
            _calibrationReason.Text = "Not available on this model.";
            return;
        }
        var status = runner.GetStatus();
        var active = runner.Active;
        var gate = s.Status[Feature.Calibration];
        _startCalibration.Enabled = !active && gate.Available;
        _cancelCalibration.Enabled = active;
        _continueCalibration.Visible = status.State == CalibrationState.ChargeStalled;
        foreach (var c in new Control[] { _floor, _load, _coolingAssist, _tempLimit, _quietRecharge }) c.Enabled = !active;

        var extra = status.DischargeEstimate is TimeSpan e ? $" About {(e.TotalHours >= 1 ? $"{(int)e.TotalHours} h {e.Minutes} min" : $"{e.Minutes} min")} to the floor." : "";
        var load = active && status.LoadPaused ? " The load is paused while the CPU cools down." : "";
        _calibrationState.Text = $"{status.State}: {status.Message}{(status.Percent is int p ? $" Battery {p} %." : "")}{extra}{load}";
        _calibrationReason.Text = active || gate.Available ? "" : gate.Reason;
    }
}
