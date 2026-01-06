using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Gaming.Input;
using Windows.System.Power;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _timer;

    private readonly AppSettings _settings = new AppSettings
    {
        LowBatReminderEnabled = false,
        LowBatThresholdPercent = 20
    };

    // Anti-spam state
    private bool _lowBatNotified = false;

    public TrayAppContext()
    {
        // Menu klik kanan
        var menu = new ContextMenuStrip();

        menu.Items.Add("Advance...", null, (_, __) => OpenAdvanceDialog());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, __) => ExitApp());

        // Tray icon
        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Information,
            Visible = true,
            ContextMenuStrip = menu,
            Text = "Nova Lite Battery"
        };

        // Polling loop (jalan terus)
        _timer = new System.Windows.Forms.Timer { Interval = 5000 }; // 5 detik
        _timer.Tick += async (_, __) => await UpdateBatteryAsync();
        _timer.Start();

        _ = UpdateBatteryAsync();
    }

    private void OpenAdvanceDialog()
    {
        // Pause polling sebentar saat dialog terbuka (opsional, tapi rapi)
        _timer.Stop();

        using var dlg = new AdvanceForm(_settings);
        var result = dlg.ShowDialog();

        // Jika Apply (OK), settings sudah ter-update oleh dialog
        if (result == DialogResult.OK)
        {
            // Reset anti-spam jika reminder dimatikan
            if (!_settings.LowBatReminderEnabled)
                _lowBatNotified = false;

            // Update cepat setelah apply
            _ = UpdateBatteryAsync();
        }

        _timer.Start();
    }

    private async Task UpdateBatteryAsync()
    {
        try
        {
            var pads = Gamepad.Gamepads;
            if (pads.Count == 0)
            {
                SetTrayText("No gamepad detected");
                _lowBatNotified = false; // reset state kalau device lepas
                return;
            }

            var pad = pads[0];
            var report = pad.TryGetBatteryReport();

            var full = report.FullChargeCapacityInMilliwattHours;
            var remaining = report.RemainingCapacityInMilliwattHours;
            var status = report.Status; // Discharging, Charging, Idle, NotPresent

            if (full.HasValue && remaining.HasValue && full.Value > 0)
            {
                var pct = (double)remaining.Value / full.Value * 100.0;
                pct = Math.Max(0, Math.Min(100, pct));

                SetTrayText($"{pct:0}% • {status}");

                // Low battery reminder logic
                HandleLowBatteryReminder(pct, status);
            }
            else
            {
                SetTrayText($"Battery N/A • {status}");
                // Jika tidak ada info baterai, jangan spam notif
                _lowBatNotified = false;
            }
        }
        catch
        {
            SetTrayText("Error reading battery");
            // Jangan crash; tetap jalan
        }

        await Task.CompletedTask;
    }

    private void HandleLowBatteryReminder(double pct, BatteryStatus status)
    {
        if (!_settings.LowBatReminderEnabled)
            return;

        // Hanya ingatkan saat discharging
        if (status != BatteryStatus.Discharging)
        {
            // Saat charging/idle, reset supaya bisa ingatkan lagi di sesi berikutnya
            _lowBatNotified = false;
            return;
        }

        int threshold = _settings.LowBatThresholdPercent;

        // Trigger sekali saat <= threshold
        if (!_lowBatNotified && pct <= threshold)
        {
            _lowBatNotified = true;

            _tray.ShowBalloonTip(
                timeout: 4000,
                tipTitle: "Gamepad: Low Battery",
                tipText: $"Battery is {pct:0}% (threshold {threshold}%).",
                tipIcon: ToolTipIcon.Warning
            );
        }

        // Reset notifikasi jika baterai sudah naik lagi cukup jauh (anti-spam / hysteresis)
        // Misal threshold 20%, reset saat > 25%
        if (_lowBatNotified && pct > threshold + 5)
        {
            _lowBatNotified = false;
        }
    }

    private void SetTrayText(string text)
    {
        // NotifyIcon.Text dibatasi (umumnya 63 karakter)
        const int maxLen = 63;
        if (text.Length > maxLen) text = text.Substring(0, maxLen);

        _tray.Text = text;
    }

    private void ExitApp()
    {
        _timer.Stop();
        _timer.Dispose();

        _tray.Visible = false;
        _tray.Dispose();

        ExitThread();
    }
}

internal sealed class AppSettings
{
    public bool LowBatReminderEnabled { get; set; }
    public int LowBatThresholdPercent { get; set; } // 1..100
}

internal sealed class AdvanceForm : Form
{
    private readonly AppSettings _settings;

    private readonly CheckBox _chkLowBat;
    private readonly NumericUpDown _numThreshold;
    private readonly Button _btnApply;

    public AdvanceForm(AppSettings settings)
    {
        _settings = settings;

        Text = "Advance";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(360, 170);

        _chkLowBat = new CheckBox
        {
            Text = "Lowbat reminder",
            AutoSize = true,
            Location = new Point(16, 16)
        };

        var lblThreshold = new Label
        {
            Text = "Percentage lowbat",
            AutoSize = true,
            Location = new Point(16, 52)
        };

        _numThreshold = new NumericUpDown
        {
            Location = new Point(16, 74),
            Width = 120,
            Minimum = 1,
            Maximum = 100,
            Value = 20
        };

        _btnApply = new Button
        {
            Text = "Apply",
            Width = 90,
            Height = 30,
            Location = new Point(ClientSize.Width - 16 - 90, ClientSize.Height - 16 - 30),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right
        };

        var btnCancel = new Button
        {
            Text = "Cancel",
            Width = 90,
            Height = 30,
            Location = new Point(_btnApply.Left - 10 - 90, _btnApply.Top),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right
        };

        btnCancel.Click += (_, __) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };

        _btnApply.Click += (_, __) => ApplyAndClose();

        _chkLowBat.CheckedChanged += (_, __) =>
        {
            _numThreshold.Enabled = _chkLowBat.Checked;
        };

        Controls.Add(_chkLowBat);
        Controls.Add(lblThreshold);
        Controls.Add(_numThreshold);
        Controls.Add(_btnApply);
        Controls.Add(btnCancel);

        // Load settings into UI
        _chkLowBat.Checked = _settings.LowBatReminderEnabled;
        _numThreshold.Value = Clamp(_settings.LowBatThresholdPercent, 1, 100);
        _numThreshold.Enabled = _chkLowBat.Checked;

        // Enter = Apply, Esc = Cancel
        AcceptButton = _btnApply;
        CancelButton = btnCancel;
    }

    private void ApplyAndClose()
    {
        _settings.LowBatReminderEnabled = _chkLowBat.Checked;
        _settings.LowBatThresholdPercent = (int)_numThreshold.Value;

        DialogResult = DialogResult.OK;
        Close();
    }

    private static int Clamp(int value, int min, int max)
        => value < min ? min : (value > max ? max : value);
}
