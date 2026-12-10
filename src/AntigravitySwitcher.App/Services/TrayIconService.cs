using System.Drawing;
using System.IO;
using System.Windows.Forms;
using AntigravitySwitcher.Core.Models;
using AntigravitySwitcher.Core.Services;

namespace AntigravitySwitcher.App.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly Action _onShowWindow;
    private readonly Func<string, Task> _onSwitchToProfile;
    private readonly Action _onExitApp;
    private HostStrings _strings = HostStrings.English;
    private bool _privacy;

    // Deliberately blackboard in both page themes (the menu pops over the taskbar, not the window);
    // it does not follow the page's light/dark choice. Revisit with review AGS-2-CR1 #7.
    // Blackboard look (joyboi foundation.css): shell #1a1a1a, fill-hover #262626, ink-1 #fff,
    // ink-2 #b4b4b4, kind-mem #34c759 (running), status-error #e5484d (exit).
    private static readonly Color Shell = Color.FromArgb(0x1a, 0x1a, 0x1a);
    private static readonly Color FillHover = Color.FromArgb(0x26, 0x26, 0x26);
    private static readonly Color Ink1 = Color.FromArgb(0xff, 0xff, 0xff);
    private static readonly Color Ink2 = Color.FromArgb(0xb4, 0xb4, 0xb4);
    private static readonly Color KindMem = Color.FromArgb(0x34, 0xc7, 0x59);
    private static readonly Color StatusError = Color.FromArgb(0xe5, 0x48, 0x4d);

    public TrayIconService(
        Stream iconStream,
        Action onShowWindow,
        Func<string, Task> onSwitchToProfile,
        Action onExitApp)
    {
        _onShowWindow = onShowWindow;
        _onSwitchToProfile = onSwitchToProfile;
        _onExitApp = onExitApp;

        _menu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            BackColor = Shell,
            ForeColor = Ink1,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            ShowImageMargin = false,
        };

        _notifyIcon = new NotifyIcon
        {
            // Ask for the small-icon frame (24 px at 150%) so the tray shows the hand-tuned small master
            // instead of the shell shrinking the 32/48 px frame.
            Icon = new Icon(iconStream, SystemInformation.SmallIconSize),
            Text = _strings.TrayTooltip,
            ContextMenuStrip = _menu,
            Visible = true,
        };

        _notifyIcon.DoubleClick += (_, _) => _onShowWindow();
    }

    /// <summary>Switches tray wording; takes effect on the next <see cref="UpdateMenu"/>.</summary>
    public void SetStrings(HostStrings strings)
    {
        _strings = strings;
        _notifyIcon.Text = strings.TrayTooltip;
    }

    /// <summary>Privacy mode masks account names in the menu; takes effect on the next <see cref="UpdateMenu"/>.</summary>
    public void SetPrivacy(bool enabled) => _privacy = enabled;

    public void UpdateMenu(
        IReadOnlyList<AccountProfile> profiles,
        IReadOnlyDictionary<string, List<int>> runningPids)
    {
        _menu.Items.Clear();

        foreach (var profile in profiles)
        {
            bool isRunning = runningPids.TryGetValue(profile.Id, out var pids) && pids.Count > 0;
            var item = new ToolStripMenuItem(PrivacyMask.TrayLabel(profile.DisplayName, isRunning, _strings, _privacy))
            {
                ForeColor = isRunning ? KindMem : Ink1,
                Padding = new Padding(6, 3, 6, 3),
            };
            var capturedId = profile.Id;
            item.Click += async (_, _) => await _onSwitchToProfile(capturedId);
            _menu.Items.Add(item);
        }

        _menu.Items.Add(new ToolStripSeparator());

        var openItem = new ToolStripMenuItem(_strings.TrayOpenDashboard)
        {
            ForeColor = Ink2,
            Padding = new Padding(6, 3, 6, 3),
        };
        openItem.Click += (_, _) => _onShowWindow();
        _menu.Items.Add(openItem);

        var exitItem = new ToolStripMenuItem(_strings.TrayExit)
        {
            ForeColor = StatusError,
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
        public override Color ToolStripDropDownBackground => Shell;
        public override Color MenuBorder => FillHover;
        public override Color MenuItemBorder => FillHover;
        public override Color MenuItemSelected => FillHover;
        public override Color MenuItemSelectedGradientBegin => FillHover;
        public override Color MenuItemSelectedGradientEnd => FillHover;
        public override Color ImageMarginGradientBegin => Shell;
        public override Color ImageMarginGradientMiddle => Shell;
        public override Color ImageMarginGradientEnd => Shell;
        public override Color SeparatorDark => FillHover;
        public override Color SeparatorLight => FillHover;
    }
}
