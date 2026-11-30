using HHelper.Core.Broker;

namespace HHelper.App;

internal sealed partial class MainForm
{
    private readonly ListView _checks = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = false,
        HideSelection = false,
    };
    private readonly Button _runCheck = new() { Text = "Run selected check", AutoSize = true };
    private readonly Label _checkProgress = new() { AutoSize = true, Margin = new Padding(8, 8, 0, 0) };
    private bool _checkRunning;

    private static readonly string[] CheckOrder =
        [CheckIds.P1, CheckIds.P2, CheckIds.F1, CheckIds.F2, CheckIds.F3, CheckIds.C1, CheckIds.B1, CheckIds.B2, CheckIds.R1, CheckIds.R2];

    /// <summary>What each state-changing check does, shown before asking for consent.</summary>
    private static readonly Dictionary<string, string> Consent = new()
    {
        [CheckIds.P2] = "Switches to Quiet and runs a CPU load for 30 s, then Turbo with the same load for 30 s, compares fan duty and temperature, then restores the performance mode. Takes about 70 s.",
        [CheckIds.F2] = "Switches the fan mode to Silent, then Auto, reading it back after each, then restores the original fan mode.",
        [CheckIds.F3] = "Saves the factory fan speeds, sets every CPU fan point to the full-load speed for 30 s and watches the fan speed rise, then restores the factory speeds and Auto. The fan will get loud.",
        [CheckIds.C1] = "Turns the webcam off and on again through the firmware and checks that Windows sees the camera disappear and come back. Close apps that use the camera first.",
        [CheckIds.B2] = "With the charger plugged in and the battery above 50 %, turns on forced discharge for about 30 s and checks that Windows switches to battery, then turns it off and checks that Windows is back on AC.",
        [CheckIds.R2] = "Shows breathing at three speed settings, then static light at three brightness settings, 5 s each, then puts your lighting back. Watch the keyboard; you will be asked what changed.",
    };

    private TabPage BuildChecks()
    {
        var page = new TabPage("Checks") { Padding = new Padding(8) };
        _checks.Columns.Add("Check", 60);
        _checks.Columns.Add("What it verifies", 330);
        _checks.Columns.Add("Result", 70);
        _checks.Columns.Add("Details", 260);
        _checks.Columns.Add("When", 110);
        foreach (var id in CheckOrder)
            _checks.Items.Add(new ListViewItem([id, CheckIds.Descriptions[id], "not run", "", ""]) { Name = id });

        var top = Para(
            "Each feature is only turned on after its checks pass on this laptop. Read-only checks run automatically; the others change a " +
            "setting briefly and always put it back, so they ask first. Results are kept per firmware version.");
        top.Dock = DockStyle.Top;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.LeftToRight };
        buttons.Controls.AddRange([_runCheck, _checkProgress]);
        _runCheck.Click += async (_, _) => await RunSelectedCheck();

        page.Controls.Add(_checks);
        page.Controls.Add(top);
        page.Controls.Add(buttons);
        return page;
    }

    private void RefreshChecks()
    {
        if (_host.Broker is not { } broker) return;
        var results = broker.CheckResults();
        foreach (var id in CheckOrder)
        {
            var item = _checks.Items[id]!;
            var passed = id is CheckIds.R1 or CheckIds.R2 ? _host.Lighting?.CheckPassed(id) ?? false : broker.CheckPassed(id);
            if (results.TryGetValue(id, out var r))
            {
                item.SubItems[2].Text = passed ? "passed" : r.Passed ? "old firmware" : "failed";
                item.SubItems[3].Text = r.Detail;
                item.SubItems[4].Text = r.At.LocalDateTime.ToString("g");
            }
        }
        _runCheck.Enabled = !_checkRunning && _host.Calibration?.Active != true;
    }

    private async Task RunSelectedCheck()
    {
        if (_host.Broker is not { } broker || _checks.SelectedItems.Count == 0) return;
        var id = _checks.SelectedItems[0].Name;

        if (Consent.TryGetValue(id, out var what))
        {
            var answer = MessageBox.Show(this, $"{what}\n\nRun check {id} now?", $"Check {id}", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (answer != DialogResult.OK) return;
        }

        _checkRunning = true;
        _runCheck.Enabled = false;
        _checkProgress.Text = $"Running {id}…";
        try
        {
            CheckResult? result = null;
            switch (id)
            {
                case CheckIds.R1:
                    if (_host.Lighting is not { } l1) throw new WriteRefusedException("The keyboard lighting controller was not found.");
                    result = await Task.Run(l1.RunR1);
                    ReloadLighting();
                    break;
                case CheckIds.R2:
                    if (_host.Lighting is not { } l2) throw new WriteRefusedException("The keyboard lighting controller was not found.");
                    await Task.Run(() => l2.RunR2Demo(step => _ui.Post(_ => _checkProgress.Text = $"R2: {step}", null)));
                    var confirmed = MessageBox.Show(this,
                        "Did the breathing get faster as the steps went on, and did the static light get brighter (0 = darkest)?",
                        "Check R2", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                    result = l2.RecordR2(confirmed);
                    break;
                default:
                    var env = _host.CheckEnvironment;
                    result = await Task.Run(() => broker.RunCheck(id, CheckIds.ReadOnly.Contains(id) ? null : env));
                    break;
            }
            MessageBox.Show(this, $"{(result.Passed ? "Passed" : "Failed")}: {result.Detail}", $"Check {id}", MessageBoxButtons.OK,
                result.Passed ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, e.Message, $"Check {id} not run", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            _checkRunning = false;
            _checkProgress.Text = "";
            RefreshControls();
            ReloadFans();
        }
    }
}
