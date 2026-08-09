using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using DiskWatch.ViewModels;

namespace DiskWatch.Services;

public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _refreshItem;
    private readonly ToolStripMenuItem _exitItem;

    public TrayService(MainViewModel viewModel, Action showWindow, Action exit)
    {
        _openItem = new ToolStripMenuItem("Открыть", null, (_, _) => showWindow());
        _refreshItem = new ToolStripMenuItem("Обновить", null, async (_, _) => await viewModel.RefreshAsync());
        _exitItem = new ToolStripMenuItem("Выход", null, (_, _) => exit());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_openItem);
        menu.Items.Add(_refreshItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_exitItem);

        Icon trayIcon = LoadCustomIcon();

        _icon = new NotifyIcon
        {
            Icon = trayIcon,
            Text = "DiskWatch — Мониторинг дисков",
            ContextMenuStrip = menu
        };
        _icon.DoubleClick += (_, _) => showWindow();

        viewModel.LanguageChanged += (_, lang) => UpdateLanguage(lang);
        UpdateLanguage(viewModel.Language);
    }

    public void UpdateLanguage(string language)
    {
        bool ru = language.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        _openItem.Text = ru ? "Открыть DiskWatch" : "Open DiskWatch";
        _refreshItem.Text = ru ? "Обновить данные" : "Refresh Data";
        _exitItem.Text = ru ? "Выход" : "Exit";
        _icon.Text = ru ? "DiskWatch — Мониторинг дисков" : "DiskWatch — Disk Health";
    }

    private static Icon LoadCustomIcon()
    {
        try
        {
            var exePath = AppContext.BaseDirectory;
            var icoFile = Path.Combine(exePath, "Assets", "app_icon.ico");
            if (File.Exists(icoFile))
            {
                return new Icon(icoFile);
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    public void SetVisible(bool visible) => _icon.Visible = visible;
    public void Dispose() => _icon.Dispose();
}
