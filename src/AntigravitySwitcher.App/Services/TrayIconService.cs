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
    private TrayPalette _palette = TrayPalette.Blackboard;

    public TrayIconService(
        Stream iconStream,
        Action onShowWindow,
        Func<string, Task> onSwitchToProfile,
        Action onExitApp)
    {
        _onShowWindow = onShowWindow;
        _onSwitchToProfile = onSwitchToProfile;
        _onExitApp = onExitApp;

        _menu = CreateMenu(_palette);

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

    /// <summary>
    /// Follows the page's resolved theme (AGS-2-CR1 #7): blackboard menu in dark, whiteboard menu in light.
    /// Re-colours the items already built, so an open or cached menu changes at once.
    /// </summary>
    public void SetTheme(bool dark)
    {
        _palette = TrayPalette.For(dark);
        ApplyPalette(_menu, _palette);
    }

    public void UpdateMenu(
        IReadOnlyList<AccountProfile> profiles,
        IReadOnlyDictionary<string, List<int>> runningPids) =>
        Populate(_menu, profiles, runningPids, _strings, _privacy, _palette, _onSwitchToProfile, _onShowWindow, _onExitApp);

    /// <summary>A themed, empty menu. Separate from the NotifyIcon so it can be built and drawn on its own.</summary>
    public static ContextMenuStrip CreateMenu(TrayPalette palette)
    {
        var menu = new ContextMenuStrip
        {
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            ShowImageMargin = false,
        };
        ApplyPalette(menu, palette);
        return menu;
    }

    public static void ApplyPalette(ContextMenuStrip menu, TrayPalette palette)
    {
        menu.Renderer = new ThemedMenuRenderer(palette);
        menu.BackColor = ToColor(palette.Shell);
        menu.ForeColor = ToColor(palette.Ink);
        foreach (ToolStripItem item in menu.Items)
        {
            item.ForeColor = (item.Tag as string) switch
            {
                RunningTag => ToColor(palette.Running),
                SecondaryTag => ToColor(palette.Ink2),
                DangerTag => ToColor(palette.Danger),
                _ => ToColor(palette.Ink),
            };
        }
    }

    private const string RunningTag = "running", SecondaryTag = "secondary", DangerTag = "danger", AccountTag = "account";

    /// <summary>Fills <paramref name="menu"/> with one entry per account plus Open / Exit.</summary>
    public static void Populate(
        ContextMenuStrip menu,
        IReadOnlyList<AccountProfile> profiles,
        IReadOnlyDictionary<string, List<int>> runningPids,
        HostStrings strings,
        bool privacy,
        TrayPalette palette,
        Func<string, Task> onSwitchToProfile,
        Action onShowWindow,
        Action onExitApp)
    {
        menu.Items.Clear();

        var running = profiles.Select(p => runningPids.TryGetValue(p.Id, out var pids) && pids.Count > 0).ToList();
        // masked labels that collide get " ·2", " ·3" (PrivacyMask.TrayLabels)
        var labels = PrivacyMask.TrayLabels(profiles.Select((p, i) => (p.DisplayName, running[i])).ToList(), strings, privacy);
        for (int i = 0; i < profiles.Count; i++)
        {
            var item = new ToolStripMenuItem(labels[i])
            {
                Tag = running[i] ? RunningTag : AccountTag,
                Padding = new Padding(6, 3, 6, 3),
            };
            var capturedId = profiles[i].Id;
            item.Click += async (_, _) => await onSwitchToProfile(capturedId);
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());

        var openItem = new ToolStripMenuItem(strings.TrayOpenDashboard) { Tag = SecondaryTag, Padding = new Padding(6, 3, 6, 3) };
        openItem.Click += (_, _) => onShowWindow();
        menu.Items.Add(openItem);

        var exitItem = new ToolStripMenuItem(strings.TrayExit) { Tag = DangerTag, Padding = new Padding(6, 3, 6, 3) };
        exitItem.Click += (_, _) => onExitApp();
        menu.Items.Add(exitItem);

        ApplyPalette(menu, palette);
    }

    private static Color ToColor(string hex) => ColorTranslator.FromHtml(hex);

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
        var font = _menu.Font;   // set once in CreateMenu and owned by this menu; not disposed by the strip itself
        _menu.Dispose();
        font.Dispose();
    }

    private sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly Color _selectedInk, _fillHover;

        public ThemedMenuRenderer(TrayPalette palette) : base(new ThemedColorTable(palette))
        {
            _selectedInk = ToColor(palette.SelectedInk);
            _fillHover = ToColor(palette.FillHover);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            // Painted here rather than left to the colour table: without visual styles (the WPF host never calls
            // EnableVisualStyles) the professional renderer falls back to the system highlight blue.
            if (e.Item.Selected && e.Item.Enabled)
            {
                using var fill = new SolidBrush(_fillHover);
                e.Graphics.FillRectangle(fill, new Rectangle(2, 0, e.Item.Width - 4, e.Item.Height));
                return;
            }
            base.OnRenderMenuItemBackground(e);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            // the hovered entry is drawn in SelectedInk on FillHover (the pair TrayPalette is checked for)
            e.TextColor = e.Item.Selected ? _selectedInk : e.Item.ForeColor;
            base.OnRenderItemText(e);
        }
    }

    private sealed class ThemedColorTable : ProfessionalColorTable
    {
        private readonly Color _shell, _fillHover;

        public ThemedColorTable(TrayPalette p)
        {
            _shell = ToColor(p.Shell);
            _fillHover = ToColor(p.FillHover);
        }

        public override Color ToolStripDropDownBackground => _shell;
        public override Color MenuBorder => _fillHover;
        public override Color MenuItemBorder => _fillHover;
        public override Color MenuItemSelected => _fillHover;
        public override Color MenuItemSelectedGradientBegin => _fillHover;
        public override Color MenuItemSelectedGradientEnd => _fillHover;
        public override Color ImageMarginGradientBegin => _shell;
        public override Color ImageMarginGradientMiddle => _shell;
        public override Color ImageMarginGradientEnd => _shell;
        public override Color SeparatorDark => _fillHover;
        public override Color SeparatorLight => _fillHover;
    }
}
