using System.Drawing;
using System.IO;
using System.Windows.Forms;
using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.App.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly Action _onShowWindow;
    private readonly Func<Task> _onSwitchNext;
    private readonly Func<string, Task> _onSwitchToProfile;
    private readonly Action _onExitApp;

    public TrayIconService(
        Stream iconStream,
        Action onShowWindow,
        Func<Task> onSwitchNext,
        Func<string, Task> onSwitchToProfile,
        Action onExitApp)
    {
        _onShowWindow = onShowWindow;
        _onSwitchNext = onSwitchNext;
        _onSwitchToProfile = onSwitchToProfile;
        _onExitApp = onExitApp;

        _menu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            BackColor = Color.FromArgb(18, 25, 41),
            ForeColor = Color.FromArgb(241, 245, 249),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            ShowImageMargin = false,
        };

        _notifyIcon = new NotifyIcon
        {
            Icon = new Icon(iconStream),
            Text = "Antigravity Account Switcher",
            ContextMenuStrip = _menu,
            Visible = true,
        };

        _notifyIcon.DoubleClick += (_, _) => _onShowWindow();
    }

    public void UpdateMenu(
        IReadOnlyList<AccountProfile> profiles,
        IReadOnlyDictionary<string, List<int>> runningPids,
        string nextProfileName)
    {
        _menu.Items.Clear();

        var switchNextItem = new ToolStripMenuItem($"⚡ Switch Next  →  {nextProfileName}")
        {
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(56, 189, 248),
            Padding = new Padding(6, 4, 6, 4),
        };
        switchNextItem.Click += async (_, _) => await _onSwitchNext();
        _menu.Items.Add(switchNextItem);

        _menu.Items.Add(new ToolStripSeparator());

        foreach (var profile in profiles)
        {
            bool isRunning = runningPids.TryGetValue(profile.Id, out var pids) && pids.Count > 0;
            var prefix = isRunning ? "● " : "○ ";
            var suffix = isRunning ? "  (Running)" : string.Empty;
            var item = new ToolStripMenuItem($"{prefix}{profile.DisplayName}{suffix}")
            {
                ForeColor = isRunning ? Color.FromArgb(52, 211, 153) : Color.FromArgb(226, 232, 240),
                Padding = new Padding(6, 3, 6, 3),
            };
            var capturedId = profile.Id;
            item.Click += async (_, _) => await _onSwitchToProfile(capturedId);
            _menu.Items.Add(item);
        }

        _menu.Items.Add(new ToolStripSeparator());

        var openItem = new ToolStripMenuItem("Open Switcher Dashboard")
        {
            ForeColor = Color.FromArgb(226, 232, 240),
            Padding = new Padding(6, 3, 6, 3),
        };
        openItem.Click += (_, _) => _onShowWindow();
        _menu.Items.Add(openItem);

        var exitItem = new ToolStripMenuItem("Exit Switcher")
        {
            ForeColor = Color.FromArgb(248, 113, 113),
            Padding = new Padding(6, 3, 6, 3),
        };
        exitItem.Click += (_, _) => _onExitApp();
        _menu.Items.Add(exitItem);
    }

    public void ShowBalloon(string title, string message)
    {
        _notifyIcon.BalloonTipTitle = title;
        _notifyIcon.BalloonTipText = message;
        _notifyIcon.BalloonTipIcon = ToolTipIcon.Info;
        _notifyIcon.ShowBalloonTip(2000);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
    }

    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? Color.White : e.Item.ForeColor;
            base.OnRenderItemText(e);
        }
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(18, 25, 41);
        public override Color MenuBorder => Color.FromArgb(39, 53, 82);
        public override Color MenuItemBorder => Color.FromArgb(56, 189, 248);
        public override Color MenuItemSelected => Color.FromArgb(30, 43, 69);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(30, 43, 69);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(30, 43, 69);
        public override Color ImageMarginGradientBegin => Color.FromArgb(18, 25, 41);
        public override Color ImageMarginGradientMiddle => Color.FromArgb(18, 25, 41);
        public override Color ImageMarginGradientEnd => Color.FromArgb(18, 25, 41);
        public override Color SeparatorDark => Color.FromArgb(35, 48, 73);
        public override Color SeparatorLight => Color.FromArgb(35, 48, 73);
    }
}
