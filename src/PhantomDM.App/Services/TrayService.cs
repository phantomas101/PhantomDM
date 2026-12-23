using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using Forms = System.Windows.Forms;

namespace PhantomDM.App.Services;

/// <summary>
/// System tray icon via WinForms NotifyIcon (interop alongside WPF).
/// Menu labels are refreshed on language change; tooltip shows live totals.
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly LocalizationService _loc;
    private Forms.NotifyIcon? _icon;
    private Forms.ToolStripMenuItem? _openItem;
    private Forms.ToolStripMenuItem? _addItem;
    private Forms.ToolStripMenuItem? _pauseAllItem;
    private Forms.ToolStripMenuItem? _resumeAllItem;
    private Forms.ToolStripMenuItem? _stopAllItem;
    private Forms.ToolStripMenuItem? _speedItem;
    private Forms.ToolStripMenuItem? _exitItem;

    public TrayService(LocalizationService loc) => _loc = loc;

    public event EventHandler? OpenRequested;
    public event EventHandler? AddUrlRequested;
    public event EventHandler? PauseAllRequested;
    public event EventHandler? ResumeAllRequested;
    public event EventHandler? StopAllRequested;
    public event EventHandler<long?>? SpeedLimitSelected;
    public event EventHandler? ExitRequested;

    public void Initialize()
    {
        _openItem = new Forms.ToolStripMenuItem();
        _addItem = new Forms.ToolStripMenuItem();
        _pauseAllItem = new Forms.ToolStripMenuItem();
        _resumeAllItem = new Forms.ToolStripMenuItem();
        _stopAllItem = new Forms.ToolStripMenuItem();
        _speedItem = new Forms.ToolStripMenuItem();
        _exitItem = new Forms.ToolStripMenuItem();

        _openItem.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        _addItem.Click += (_, _) => AddUrlRequested?.Invoke(this, EventArgs.Empty);
        _pauseAllItem.Click += (_, _) => PauseAllRequested?.Invoke(this, EventArgs.Empty);
        _resumeAllItem.Click += (_, _) => ResumeAllRequested?.Invoke(this, EventArgs.Empty);
        _stopAllItem.Click += (_, _) => StopAllRequested?.Invoke(this, EventArgs.Empty);
        _exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        foreach (var (labelKey, value) in SpeedLimiterService.Presets)
        {
            var captured = value;
            var item = new Forms.ToolStripMenuItem { Tag = labelKey };
            item.Click += (_, _) => SpeedLimitSelected?.Invoke(this, captured);
            _speedItem.DropDownItems.Add(item);
        }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.AddRange(new Forms.ToolStripItem[]
        {
            _openItem, _addItem, new Forms.ToolStripSeparator(),
            _pauseAllItem, _resumeAllItem, _stopAllItem, new Forms.ToolStripSeparator(),
            _speedItem, new Forms.ToolStripSeparator(), _exitItem,
        });

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "PhantomDM",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

        RefreshLabels();
        _loc.LanguageChanged += (_, _) => RefreshLabels();
    }

    private void RefreshLabels()
    {
        if (_openItem is null) return;
        _openItem.Text = _loc.Get("Str_TrayOpen");
        _addItem!.Text = _loc.Get("Str_AddUrl");
        _pauseAllItem!.Text = _loc.Get("Str_PauseAll");
        _resumeAllItem!.Text = _loc.Get("Str_ResumeAll");
        _stopAllItem!.Text = _loc.Get("Str_StopAll");
        _speedItem!.Text = _loc.Get("Str_SpeedLimiter");
        _exitItem!.Text = _loc.Get("Str_Exit");
        foreach (Forms.ToolStripItem sub in _speedItem.DropDownItems)
        {
            if (sub.Tag is string key) sub.Text = _loc.Get(key);
        }
    }

    public void UpdateTooltip(string text)
    {
        if (_icon is null) return;
        // NotifyIcon.Text is limited to 63 characters.
        _icon.Text = text.Length <= 63 ? text : text[..63];
    }

    public void ShowBalloon(string title, string text, bool isError)
    {
        _icon?.ShowBalloonTip(5000, title, text,
            isError ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Info);
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var exe = Assembly.GetExecutingAssembly().Location;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var icon = Icon.ExtractAssociatedIcon(exe);
                if (icon is not null) return icon;
            }
        }
        catch
        {
            // Fall through to the system default.
        }
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_icon is not null)
        {
            _icon.Visible = false;
            _icon.Dispose();
            _icon = null;
        }
    }
}
