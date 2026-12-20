namespace GtaRpc;

/// <summary>
/// Thread-safe ring buffer of formatted log lines. Program.Log appends here;
/// the tray log window subscribes/renders from it. Capped at 2000 lines.
/// </summary>
internal static class LogBuffer
{
    private static readonly List<string> Lines = new();
    private static readonly object Gate = new();

    public static event Action<string>? LineAdded;

    public static void Add(string line)
    {
        lock (Gate)
        {
            Lines.Add(line);
            if (Lines.Count > 2000) Lines.RemoveRange(0, 1000);
        }
        LineAdded?.Invoke(line);
    }

    public static string[] Snapshot()
    {
        lock (Gate) return Lines.ToArray();
    }

    public static void Clear()
    {
        lock (Gate) Lines.Clear();
    }
}

/// <summary>Tray host: NotifyIcon with RPC Log / Pause / Exit menu. Owns the pause gate
/// consulted by the RPC loop thread.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly System.Windows.Forms.Timer _balloonTimer;
    private LogForm? _logForm;

    public ManualResetEventSlim Paused { get; } = new(false);

    public TrayApp()
    {
        var icon = LoadAppIcon();

        _pauseItem = new ToolStripMenuItem("Pause", null, (_, _) => TogglePause());
        var menu = new ContextMenuStrip();
        menu.Items.Add("RPC Log", null, (_, _) => ShowLog());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());

        _icon = new NotifyIcon
        {
            Icon = icon,
            Text = "GtaRpc — GTA Stories Discord RPC",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowLog();
        _icon.BalloonTipClicked += (_, _) => ShowLog();

        // Startup notification: tell the user the app now lives in the tray.
        _balloonTimer = new System.Windows.Forms.Timer { Interval = 600 };
        _balloonTimer.Tick += (_, _) =>
        {
            _balloonTimer.Stop();
            try
            {
                _icon.ShowBalloonTip(5000,
                    "GtaRpc moved to tray",
                    "Right-click the tray icon to view logs (RPC Log), pause, or exit.",
                    ToolTipIcon.Info);
            }
            catch { /* balloon tips can be disabled by shell policy; tray icon still works */ }
        };
        _balloonTimer.Start();
    }

    private void TogglePause()
    {
        if (Paused.IsSet)
        {
            Paused.Reset();
            _pauseItem.Text = "Pause";
        }
        else
        {
            Paused.Set();
            _pauseItem.Text = "Resume";
        }
    }

    private void ShowLog()
    {
        if (_logForm is null || _logForm.IsDisposed)
            _logForm = new LogForm(_icon.Icon);
        _logForm.Show();
        _logForm.BringToFront();
        _logForm.Activate();
    }

    private void ExitApp()
    {
        _icon.Visible = false;
        _logForm?.Dispose();
        _logForm = null;
        Program.RequestStop();
        ExitThread();
    }

    /// <summary>Locate app_icon.png (exe dir, cwd, then parent folders for dev runs) and build a tray icon.</summary>
    internal static Icon LoadAppIcon()
    {
        try
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                var dir = new DirectoryInfo(start);
                for (int depth = 0; dir is not null && depth < 6; depth++, dir = dir.Parent)
                {
                    var candidate = Path.Combine(dir.FullName, "app_icon.png");
                    if (!File.Exists(candidate)) continue;
                    using var bmp = new Bitmap(candidate);
                    using var resized = new Bitmap(bmp, new Size(64, 64));
                    return Icon.FromHandle(resized.GetHicon());
                }
            }

            // Exe-only fallback: use the icon embedded in GtaRpc.exe itself (ApplicationIcon).
            var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                var embedded = Icon.ExtractAssociatedIcon(exePath);
                if (embedded is not null) return embedded;
            }
        }
        catch { /* fall through to the default icon */ }
        return SystemIcons.Application;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _balloonTimer?.Stop();
            _balloonTimer?.Dispose();
            _icon?.Dispose();
            _logForm?.Dispose();
            Paused.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Read-only scrolling log window (tray menu: RPC Log). Closing hides it; Exit disposes.</summary>
internal sealed class LogForm : Form
{
    private readonly TextBox _box = new()
    {
        Multiline = true,
        ReadOnly = true,
        Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        Font = new Font("Consolas", 9f),
    };

    public LogForm(Icon? icon)
    {
        Text = "GtaRpc — RPC Log";
        Width = 860;
        Height = 540;
        MinimumSize = new Size(480, 260);
        if (icon is not null) Icon = icon;

        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 34,
            Padding = new Padding(6, 5, 6, 5),
        };
        var clearBtn = new Button { Text = "Clear", AutoSize = true };
        clearBtn.Click += (_, _) =>
        {
            LogBuffer.Clear();
            _box.Clear();
        };
        var copyBtn = new Button { Text = "Copy", AutoSize = true };
        copyBtn.Click += (_, _) =>
        {
            if (_box.TextLength > 0) Clipboard.SetText(_box.Text);
        };
        panel.Controls.Add(clearBtn);
        panel.Controls.Add(copyBtn);

        Controls.Add(_box);
        Controls.Add(panel);

        Shown += (_, _) =>
        {
            _box.Text = string.Join(Environment.NewLine, LogBuffer.Snapshot());
            if (_box.TextLength > 0) _box.AppendText(Environment.NewLine);
            ScrollToEnd();
        };
        LogBuffer.LineAdded += AppendLine;

        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };
        Disposed += (_, _) => LogBuffer.LineAdded -= AppendLine;
    }

    private void AppendLine(string line)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLine(line));
            return;
        }
        _box.AppendText(line + Environment.NewLine);
        ScrollToEnd();
    }

    private void ScrollToEnd()
    {
        _box.SelectionStart = _box.TextLength;
        _box.ScrollToCaret();
    }
}
