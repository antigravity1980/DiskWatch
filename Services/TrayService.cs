using System.Drawing;
using System.Windows.Forms;
using DiskWatch.ViewModels;

namespace DiskWatch.Services;

public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;

    public TrayService(MainViewModel viewModel, Action showWindow, Action exit)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Open", null, (_, _) => showWindow()));
        menu.Items.Add(new ToolStripMenuItem("Refresh", null, async (_, _) => await viewModel.RefreshAsync()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => exit()));
        _icon = new NotifyIcon { Icon = SystemIcons.Information, Text = "DiskWatch", ContextMenuStrip = menu };
        _icon.DoubleClick += (_, _) => showWindow();
    }

    public void SetVisible(bool visible) => _icon.Visible = visible;
    public void Dispose() => _icon.Dispose();
}
