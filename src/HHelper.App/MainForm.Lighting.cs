using HHelper.Core.Broker;
using HHelper.Core.Lighting;

namespace HHelper.App;

internal sealed partial class MainForm
{
    private readonly ComboBox _effect = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly Button _colour = new() { Text = "Colour…", AutoSize = true };
    private readonly TrackBar _speed = new() { Minimum = 0, Maximum = 2, Width = 160, TickStyle = TickStyle.BottomRight };
    private readonly TrackBar _brightness = new() { Minimum = 0, Maximum = 10, Width = 160, TickStyle = TickStyle.BottomRight };
    private readonly Label _speedLabel = new() { Text = "Speed", AutoSize = true, Margin = new Padding(0, 10, 12, 0) };
    private readonly Label _brightnessLabel = new() { Text = "Brightness", AutoSize = true, Margin = new Padding(0, 10, 12, 0) };
    private readonly Button _applyLighting = new() { Text = "Apply", AutoSize = true };
    private readonly Button _restoreLighting = new() { Text = "Restore lighting", AutoSize = true };
    private readonly Label _lightingReason = Reason();
    private Rgb _colourValue = new(255, 255, 255);

    private static readonly (LightingEffect Effect, string Name)[] Effects =
    [
        (LightingEffect.Static, "Static"),
        (LightingEffect.Breathing, "Breathing"),
        (LightingEffect.Flashing, "Flashing"),
        (LightingEffect.DoubleFlash, "Double flash"),
        (LightingEffect.ColourCycle, "Colour cycle"),
        (LightingEffect.Rainbow, "Rainbow"),
        (LightingEffect.Off, "Off"),
    ];

    private TabPage BuildLighting()
    {
        var page = new TabPage("Lighting") { Padding = new Padding(12), AutoScroll = true };
        var grid = Grid(2);
        var intro = Para(
            "Keyboard lighting is set through the keyboard's own controller. Every change starts from the state the keyboard reports, " +
            "and the first state read is saved so \"Restore lighting\" can put it back. Speed and brightness can be changed once check R2 confirms them.");
        grid.Controls.Add(intro);
        grid.SetColumnSpan(intro, 2);

        _effect.Items.AddRange(Effects.Select(e => (object)e.Name).ToArray());
        _effect.SelectedIndex = 0;
        _colour.Click += (_, _) =>
        {
            using var dialog = new ColorDialog { Color = Color.FromArgb(_colourValue.R, _colourValue.G, _colourValue.B), FullOpen = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _colourValue = new Rgb(dialog.Color.R, dialog.Color.G, dialog.Color.B);
                ShowColour();
            }
        };
        _applyLighting.Click += async (_, _) =>
        {
            if (_host.Lighting is not { } l) return;
            var settings = new LightingSettings(Effects[_effect.SelectedIndex].Effect, (byte)_speed.Value, (byte)_brightness.Value, [_colourValue]);
            await Run("Lighting not changed", () => l.Apply(settings));
        };
        _restoreLighting.Click += async (_, _) =>
        {
            if (_host.Lighting is not { } l) return;
            await Run("Lighting not restored", l.RestoreFactory);
            ReloadLighting();
        };

        grid.Controls.Add(new Label { Text = "Effect", AutoSize = true, Margin = new Padding(0, 10, 12, 0) });
        grid.Controls.Add(_effect);
        grid.Controls.Add(new Label { Text = "Colour", AutoSize = true, Margin = new Padding(0, 10, 12, 0) });
        grid.Controls.Add(_colour);
        grid.Controls.Add(_speedLabel);
        grid.Controls.Add(_speed);
        grid.Controls.Add(_brightnessLabel);
        grid.Controls.Add(_brightness);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        buttons.Controls.AddRange([_applyLighting, _restoreLighting]);
        grid.Controls.Add(buttons);
        grid.SetColumnSpan(buttons, 2);
        grid.Controls.Add(_lightingReason);
        grid.SetColumnSpan(_lightingReason, 2);
        ShowColour();
        page.Controls.Add(grid);
        return page;
    }

    private void ShowColour()
    {
        _colour.BackColor = Color.FromArgb(_colourValue.R, _colourValue.G, _colourValue.B);
        _colour.ForeColor = _colourValue.R + _colourValue.G + _colourValue.B > 380 ? Color.Black : Color.White;
    }

    private async void ReloadLighting()
    {
        if (_host.Lighting is not { } l || !l.CheckPassed(CheckIds.R1)) return;
        try
        {
            var state = await Task.Run(l.ReadState);
            if (IsDisposed) return;
            _updating = true;
            var i = Array.FindIndex(Effects, e => e.Effect == state.Effect);
            if (i >= 0) _effect.SelectedIndex = i;
            _speed.Value = Math.Clamp((int)state.Speed, 0, 2);
            _brightness.Value = Math.Clamp((int)state.Brightness, 0, 10);
            if (state.Colours.Count > 0) _colourValue = state.Colours[0];
            ShowColour();
        }
        catch (Exception e) { OnMessage($"Reading the keyboard lighting failed: {e.Message}"); }
        finally { _updating = false; }
    }

    private void ShowLightingControls(Snapshot s)
    {
        var ok = s.Lighting.Available;
        foreach (var c in new Control[] { _effect, _colour, _speed, _brightness, _applyLighting, _restoreLighting }) c.Enabled = ok;
        _speed.Visible = _speedLabel.Visible = _brightness.Visible = _brightnessLabel.Visible = s.LightingParameters;
        _lightingReason.Text = ok ? (s.LightingParameters ? "" : "Speed and brightness stay at their defaults until check R2 passes.") : s.Lighting.Reason;
    }
}
