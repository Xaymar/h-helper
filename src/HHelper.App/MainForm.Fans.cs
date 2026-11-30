using HHelper.Core.Broker;

namespace HHelper.App;

internal sealed partial class MainForm
{
    private readonly Dictionary<string, FanEditor> _fanEditors = new();
    private readonly Label _fanReason = Reason();

    private TabPage BuildFans()
    {
        var page = new TabPage("Fan curves") { Padding = new Padding(12), AutoScroll = true };
        var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };

        stack.Controls.Add(Para(
            "Each fan steps up at fixed temperatures (read-only, set by the firmware). You can change the six fan speeds (percent duty) " +
            "used at those steps; the seventh, full-load point is shown but never changed. Speeds must rise from left to right, may be at most " +
            "10 points below the factory value, and the last point must stay at least at its factory value. The factory speeds are saved " +
            "before the first change and put back by \"Return to Auto\" and on exit."));
        _fanReason.MaximumSize = new Size(740, 0);
        stack.Controls.Add(_fanReason);

        if (_host.Broker is { } broker)
        {
            foreach (var fan in broker.Fans)
            {
                var label = broker.Profile.Source.FanCurves!.Fans[fan].Label;
                var editor = new FanEditor(fan, label, ReloadFan, ApplyFan, ReturnToAuto);
                _fanEditors[fan] = editor;
                stack.Controls.Add(editor);
            }
        }
        else
        {
            stack.Controls.Add(new Label { AutoSize = true, Text = "Hardware access is not available.", Margin = new Padding(0, 12, 0, 0) });
        }

        page.Controls.Add(stack);
        return page;
    }

    private void ShowFanControls(Snapshot s)
    {
        var curve = _host.Calibration?.Active == true ? FeatureStatus.No("A battery calibration is running.") : s.Status[Feature.FanCurve];
        _fanReason.Text = curve.Available
            ? (s.Fan.Mode == FanMode.Custom ? "A custom curve is active." : "Fan mode is " + s.Fan.Mode + ".")
            : curve.Reason;
        foreach (var (fan, editor) in _fanEditors)
            editor.SetWritable(curve.Available, _host.Broker!.HasFanSnapshot(fan) || s.Fan.Mode == FanMode.Custom);
    }

    private void ReloadFans()
    {
        foreach (var fan in _fanEditors.Keys) ReloadFan(fan);
    }

    private async void ReloadFan(string fan)
    {
        if (_host.Broker is not { } broker) return;
        try
        {
            var curve = await Task.Run(() => broker.GetFanCurve(fan));
            if (!IsDisposed) _fanEditors[fan].Show(curve);
        }
        catch (Exception e) { OnMessage($"Reading the {fan} fan table failed: {e.Message}"); }
    }

    private async void ApplyFan(string fan, byte[] speeds)
    {
        if (_host.Broker is not { } broker) return;
        var answer = MessageBox.Show(this,
            $"Apply these speeds to the {fan.ToUpperInvariant()} fan and switch the fan mode to Custom?\n\n" +
            "The factory speeds are saved first. Watch temperatures afterwards and use Return to Auto if anything looks wrong.",
            "Apply fan curve", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (answer != DialogResult.OK) return;
        await Run("Fan curve not applied", () => broker.SetFanCurve(fan, speeds));
        ReloadFans();
    }

    private async void ReturnToAuto(string fan)
    {
        if (_host.Broker is not { } broker) return;
        await Run("Return to Auto failed", broker.RestoreFactoryFans);
        ReloadFans();
    }
}

/// <summary>One fan's table: read-only thresholds, six editable speed points, and the read-only seventh point.</summary>
internal sealed class FanEditor : GroupBox
{
    private readonly string _fan;
    private readonly List<Label> _thresholds = new();
    private readonly List<NumericUpDown> _speeds = new();
    private readonly Label _last = new() { AutoSize = true, Margin = new Padding(6, 6, 0, 0) };
    private readonly TableLayoutPanel _grid = new() { AutoSize = true, Dock = DockStyle.Top };
    private readonly Button _apply = new() { Text = "Apply", AutoSize = true, Enabled = false };
    private readonly Button _auto = new() { Text = "Return to Auto", AutoSize = true, Enabled = false };

    public FanEditor(string fan, string label, Action<string> reload, Action<string, byte[]> apply, Action<string> returnToAuto)
    {
        _fan = fan;
        Text = label;
        Width = 740;
        AutoSize = true;
        Padding = new Padding(8);

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, FlowDirection = FlowDirection.LeftToRight };
        var reloadButton = new Button { Text = "Reload", AutoSize = true };
        reloadButton.Click += (_, _) => reload(_fan);
        _apply.Click += (_, _) => apply(_fan, _speeds.Select(n => (byte)n.Value).ToArray());
        _auto.Click += (_, _) => returnToAuto(_fan);
        buttons.Controls.AddRange([reloadButton, _apply, _auto]);

        var stack = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        stack.Controls.Add(_grid);
        stack.Controls.Add(buttons);
        Controls.Add(stack);
    }

    public void Show(FanCurve curve)
    {
        if (_speeds.Count != curve.Speeds.Count) Build(curve.Speeds.Count);
        for (var i = 0; i < _thresholds.Count; i++) _thresholds[i].Text = i < curve.Thresholds.Count ? $"{curve.Thresholds[i]} °C" : "";
        for (var i = 0; i < curve.Speeds.Count; i++) _speeds[i].Value = Math.Min((byte)100, curve.Speeds[i]);
        _last.Text = curve.SpeedLast is byte l ? $"{l} % (fixed)" : "n/a";
    }

    public void SetWritable(bool writable, bool canReturn)
    {
        foreach (var n in _speeds) n.Enabled = writable;
        _apply.Enabled = writable;
        _auto.Enabled = canReturn;
    }

    private void Build(int points)
    {
        _grid.Controls.Clear();
        _thresholds.Clear();
        _speeds.Clear();
        _grid.ColumnCount = points + 2;
        _grid.Controls.Add(new Label { Text = "Steps up at", AutoSize = true, Margin = new Padding(0, 6, 8, 0) }, 0, 0);
        _grid.Controls.Add(new Label { Text = "Fan speed %", AutoSize = true, Margin = new Padding(0, 6, 8, 0) }, 0, 1);
        for (var i = 0; i < points; i++)
        {
            var t = new Label { AutoSize = true, Margin = new Padding(6, 6, 0, 0) };
            _thresholds.Add(t);
            _grid.Controls.Add(t, i + 1, 0);
            var s = new NumericUpDown { Minimum = 0, Maximum = 100, Width = 56, Increment = 1, Enabled = false };
            _speeds.Add(s);
            _grid.Controls.Add(s, i + 1, 1);
        }
        _grid.Controls.Add(new Label { Text = "full load", AutoSize = true, Margin = new Padding(6, 6, 0, 0) }, points + 1, 0);
        _grid.Controls.Add(_last, points + 1, 1);
    }
}
