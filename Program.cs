using System;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Gaming Input
using Windows.Gaming.Input;

// Battery status enum (Discharging/Charging/Idle/NotPresent)
using Windows.System.Power;

// BLE (Opsi C) + Diagnostics
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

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

    private readonly SynchronizationContext _ui;

    // Anti-spam low battery
    private bool _lowBatNotified = false;

    // Connect/disconnect notify
    private int _lastPadCount = 0;
    private bool _suppressConnectOnStartup = true;

    // BLE fallback cache (agar tidak scan tiap tick)
    private string? _bleDeviceIdCache = null;
    private DateTime _lastBleScanUtc = DateTime.MinValue;

    // Sesuaikan filter ini jika nama device Anda berbeda
    private static readonly string[] BleNameHints = new[] { "gamesir", "nova" };

    public TrayAppContext()
    {
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Advance...", null, (_, __) => OpenAdvanceDialog());
        menu.Items.Add("Diagnostics...", null, async (_, __) => await ShowDiagnosticsAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, __) => ExitApp());

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Information,
            Visible = true,
            ContextMenuStrip = menu,
            Text = "Nova Lite Battery"
        };

        Gamepad.GamepadAdded += OnGamepadAdded;
        Gamepad.GamepadRemoved += OnGamepadRemoved;

        _lastPadCount = Gamepad.Gamepads.Count;

        // Setelah beberapa detik, izinkan notifikasi connect (agar tidak muncul di startup)
        var startupUnmute = new System.Windows.Forms.Timer { Interval = 3000 };
        startupUnmute.Tick += (_, __) =>
        {
            _suppressConnectOnStartup = false;
            startupUnmute.Stop();
            startupUnmute.Dispose();
        };
        startupUnmute.Start();

        _timer = new System.Windows.Forms.Timer { Interval = 5000 };
        _timer.Tick += async (_, __) => await UpdateBatteryAsync();
        _timer.Start();

        _ = UpdateBatteryAsync();
    }

    private void RunOnUi(Action action) => _ui.Post(_ => action(), null);

    private void OnGamepadAdded(object? sender, Gamepad pad)
    {
        _lastPadCount = Gamepad.Gamepads.Count;
        if (_suppressConnectOnStartup) return;

        RunOnUi(() =>
        {
            _tray.ShowBalloonTip(
                3500,
                "Gamepad Connected",
                $"A gamepad has been connected. Total: {_lastPadCount}",
                ToolTipIcon.Info
            );
        });
    }

    private void OnGamepadRemoved(object? sender, Gamepad pad)
    {
        _lastPadCount = Gamepad.Gamepads.Count;
        _lowBatNotified = false;

        RunOnUi(() =>
        {
            _tray.ShowBalloonTip(
                3500,
                "Gamepad Disconnected",
                $"A gamepad has been disconnected. Total: {_lastPadCount}",
                ToolTipIcon.Warning
            );
        });
    }

    private void OpenAdvanceDialog()
    {
        _timer.Stop();

        using var dlg = new AdvanceForm(_settings);
        var result = dlg.ShowDialog();

        if (result == DialogResult.OK)
        {
            if (!_settings.LowBatReminderEnabled)
                _lowBatNotified = false;

            _ = UpdateBatteryAsync();
        }

        _timer.Start();
    }

    private async Task UpdateBatteryAsync()
    {
        try
        {
            // 1) Utama: Windows.Gaming.Input
            var primary = TryReadBatteryFromGamingInput();

            if (primary.HasValue)
            {
                var (pct, status, sourceLabel) = primary.Value;
                SetTrayText($"{pct:0}% • {status} • {sourceLabel}");
                HandleLowBatteryReminder(pct, status);
                return;
            }

            // 2) Fallback: BLE Battery Service (Opsi C)
            var blePct = await TryReadBatteryPercentFromBleAsync();
            if (blePct.HasValue)
            {
                SetTrayText($"{blePct.Value}% • BLE");
                HandleLowBatteryReminder(blePct.Value, status: null); // status tidak diketahui di BLE
                return;
            }

            SetTrayText("Battery N/A");
            _lowBatNotified = false;
        }
        catch
        {
            SetTrayText("Battery N/A");
        }
    }

    /// <summary>
    /// Return (pct, status, label) jika tersedia.
    /// Jika tidak tersedia / throw / N/A -> null
    /// </summary>
    private (double pct, BatteryStatus status, string label)? TryReadBatteryFromGamingInput()
    {
        var pads = Gamepad.Gamepads;
        if (pads.Count == 0) return null;

        var pad = pads[0];

        try
        {
            var report = pad.TryGetBatteryReport();

            var status = report.Status;
            var full = report.FullChargeCapacityInMilliwattHours;
            var remaining = report.RemainingCapacityInMilliwattHours;

            if (full.HasValue && remaining.HasValue && full.Value > 0)
            {
                var pct = (double)remaining.Value / full.Value * 100.0;
                pct = Math.Max(0, Math.Min(100, pct));
                return (pct, status, "GamingInput");
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// BLE Battery Service fallback: membaca BatteryLevel (0-100).
    /// Bekerja hanya jika device benar-benar expose GATT Battery Service.
    /// </summary>
    private async Task<int?> TryReadBatteryPercentFromBleAsync()
    {
        try
        {
            bool canRescan = (DateTime.UtcNow - _lastBleScanUtc) > TimeSpan.FromSeconds(60);

            // 1) coba cache dulu
            if (!string.IsNullOrWhiteSpace(_bleDeviceIdCache))
            {
                var pct = await ReadBatteryLevelFromBleDeviceIdAsync(_bleDeviceIdCache);
                if (pct.HasValue) return pct;

                _bleDeviceIdCache = null;
            }

            // 2) scan kalau boleh
            if (!canRescan) return null;

            _lastBleScanUtc = DateTime.UtcNow;

            var devices = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelector());
            foreach (var di in devices)
            {
                var name = di.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                bool match = false;
                foreach (var hint in BleNameHints)
                {
                    if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    {
                        match = true;
                        break;
                    }
                }
                if (!match) continue;

                var pct = await ReadBatteryLevelFromBleDeviceIdAsync(di.Id);
                if (pct.HasValue)
                {
                    _bleDeviceIdCache = di.Id;
                    return pct;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<int?> ReadBatteryLevelFromBleDeviceIdAsync(string deviceId)
    {
        BluetoothLEDevice? ble = null;
        GattDeviceService? batteryService = null;

        try
        {
            ble = await BluetoothLEDevice.FromIdAsync(deviceId);
            if (ble == null) return null;

            // Battery Service UUID (SIG-defined)
            var svcResult = await ble.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached);
            if (svcResult.Status != GattCommunicationStatus.Success || svcResult.Services.Count == 0)
                return null;

            batteryService = svcResult.Services[0];

            // Battery Level Characteristic UUID (SIG-defined)
            var chResult = await batteryService.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Uncached);
            if (chResult.Status != GattCommunicationStatus.Success || chResult.Characteristics.Count == 0)
                return null;

            var ch = chResult.Characteristics[0];

            var read = await ch.ReadValueAsync(BluetoothCacheMode.Uncached);
            if (read.Status != GattCommunicationStatus.Success || read.Value == null)
                return null;

            // BatteryLevel characteristic: 1 byte (0..100)
            var reader = DataReader.FromBuffer(read.Value);
            byte level = reader.ReadByte();

            int pct = Math.Clamp((int)level, 0, 100);
            return pct;
        }
        catch
        {
            return null;
        }
        finally
        {
            batteryService?.Dispose();
            ble?.Dispose();
        }
    }

    /// <summary>
    /// Diagnostics: membuktikan apakah BatteryReport / BLE Battery Service tersedia
    /// </summary>
    private async Task ShowDiagnosticsAsync()
    {
        try
        {
            var sb = new StringBuilder();

            sb.AppendLine("== Windows.Gaming.Input ==");
            sb.AppendLine($"Gamepads.Count: {Gamepad.Gamepads.Count}");
            if (Gamepad.Gamepads.Count > 0)
            {
                try
                {
                    var r = Gamepad.Gamepads[0].TryGetBatteryReport();
                    sb.AppendLine($"BatteryReport.Status: {r.Status}");
                    sb.AppendLine($"Full(mWh): {r.FullChargeCapacityInMilliwattHours?.ToString() ?? "null"}");
                    sb.AppendLine($"Remaining(mWh): {r.RemainingCapacityInMilliwattHours?.ToString() ?? "null"}");
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"TryGetBatteryReport threw: {ex.GetType().Name} (0x{ex.HResult:X8})");
                    sb.AppendLine(ex.Message);
                }
            }

            sb.AppendLine();
            sb.AppendLine("== BLE (Battery Service 0x180F) ==");

            var bleDevices = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelector());
            sb.AppendLine($"BLE devices found: {bleDevices.Count}");

            int shown = 0;

            foreach (var di in bleDevices)
            {
                var name = string.IsNullOrWhiteSpace(di.Name) ? "(no name)" : di.Name;

                BluetoothLEDevice? ble = null;
                GattDeviceService? svc = null;

                try
                {
                    ble = await BluetoothLEDevice.FromIdAsync(di.Id);
                    if (ble == null) continue;

                    var svcResult = await ble.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached);

                    if (svcResult.Status != GattCommunicationStatus.Success || svcResult.Services.Count == 0)
                        continue; // tidak punya Battery service

                    svc = svcResult.Services[0];

                    var chResult = await svc.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Uncached);
                    if (chResult.Status != GattCommunicationStatus.Success || chResult.Characteristics.Count == 0)
                    {
                        sb.AppendLine($"- {name}: Has Battery svc, but BatteryLevel char missing (Status={chResult.Status})");
                        shown++;
                        continue;
                    }

                    var ch = chResult.Characteristics[0];
                    var read = await ch.ReadValueAsync(BluetoothCacheMode.Uncached);

                    if (read.Status == GattCommunicationStatus.Success && read.Value != null)
                    {
                        var reader = DataReader.FromBuffer(read.Value);
                        byte level = reader.ReadByte();
                        sb.AppendLine($"- {name}: BatteryLevel={level}% (OK)");
                    }
                    else
                    {
                        sb.AppendLine($"- {name}: BatteryLevel read failed (Status={read.Status})");
                    }

                    shown++;
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"- {name}: Exception {ex.GetType().Name} (0x{ex.HResult:X8}) {ex.Message}");
                    shown++;
                }
                finally
                {
                    svc?.Dispose();
                    ble?.Dispose();
                }

                if (shown >= 12) break;
            }

            if (shown == 0)
            {
                sb.AppendLine("No BLE device with standard Battery Service (0x180F) was found/readable.");
                sb.AppendLine("This usually means the controller does NOT expose standard BLE battery to Windows.");
            }

            MessageBox.Show(sb.ToString(), "Diagnostics", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Diagnostics Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// Jika status null (BLE), reminder tetap bisa berdasar persen saja.
    /// </summary>
    private void HandleLowBatteryReminder(double pct, BatteryStatus? status)
    {
        if (!_settings.LowBatReminderEnabled)
            return;

        // Jika status diketahui, hanya ingatkan saat discharging
        if (status.HasValue && status.Value != BatteryStatus.Discharging)
        {
            _lowBatNotified = false;
            return;
        }

        int threshold = _settings.LowBatThresholdPercent;

        if (!_lowBatNotified && pct <= threshold)
        {
            _lowBatNotified = true;

            RunOnUi(() =>
            {
                _tray.ShowBalloonTip(
                    4000,
                    "Gamepad: Low Battery",
                    $"Battery is {pct:0}% (threshold {threshold}%).",
                    ToolTipIcon.Warning
                );
            });
        }

        if (_lowBatNotified && pct > threshold + 5)
            _lowBatNotified = false;
    }

    private void SetTrayText(string text)
    {
        const int maxLen = 63;
        if (text.Length > maxLen) text = text.Substring(0, maxLen);
        RunOnUi(() => _tray.Text = text);
    }

    private void ExitApp()
    {
        Gamepad.GamepadAdded -= OnGamepadAdded;
        Gamepad.GamepadRemoved -= OnGamepadRemoved;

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

        _chkLowBat.Checked = _settings.LowBatReminderEnabled;
        _numThreshold.Value = Clamp(_settings.LowBatThresholdPercent, 1, 100);
        _numThreshold.Enabled = _chkLowBat.Checked;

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
