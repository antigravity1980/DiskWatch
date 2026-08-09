using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DiskWatch.Models;
using DiskWatch.ViewModels;

namespace DiskWatch.Services;

public sealed class TrayService : IDisposable
{
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _refreshItem;
    private readonly ToolStripMenuItem _exitItem;
    private IntPtr _currentIconHandle = IntPtr.Zero;

    public TrayService(MainViewModel viewModel, Action showWindow, Action exit)
    {
        _openItem = new ToolStripMenuItem("Открыть DiskWatch", null, (_, _) => showWindow());
        _refreshItem = new ToolStripMenuItem("Обновить данные", null, async (_, _) => await viewModel.RefreshAsync());
        _exitItem = new ToolStripMenuItem("Выход", null, (_, _) => exit());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_openItem);
        menu.Items.Add(_refreshItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _icon = new NotifyIcon
        {
            Text = "DiskWatch — Здоровье дисков",
            ContextMenuStrip = menu,
            Visible = false
        };
        _icon.DoubleClick += (_, _) => showWindow();

        viewModel.LanguageChanged += (_, lang) => UpdateLanguage(lang);
        viewModel.DisksUpdated += (_, snapshot) => UpdateTrayState(viewModel, snapshot);

        UpdateLanguage(viewModel.Language);
    }

    public void UpdateLanguage(string language)
    {
        bool ru = language.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        _openItem.Text = ru ? "Открыть DiskWatch" : "Open DiskWatch";
        _refreshItem.Text = ru ? "Обновить данные" : "Refresh Data";
        _exitItem.Text = ru ? "Выход" : "Exit";
    }

    public void UpdateTrayState(MainViewModel viewModel, List<DiskInfo> disks)
    {
        if (disks.Count == 0) return;

        DiskInfo targetDisk = disks[0];
        string selectedSerial = viewModel.SelectedTrayDiskSerial;

        if (selectedSerial == "auto_min")
        {
            targetDisk = disks.OrderBy(d => d.HealthPercent).First();
        }
        else
        {
            var match = disks.FirstOrDefault(d => d.SerialNumber == selectedSerial);
            if (match != null) targetDisk = match;
            else targetDisk = disks.OrderBy(d => d.HealthPercent).First();
        }

        // Render dynamic percentage icon
        RenderPercentageIcon(targetDisk.HealthPercent, targetDisk.HealthColor);

        // Build Hover ToolTip string (max 128 chars allowed by NotifyIcon.Text)
        bool ru = viewModel.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        string tooltip = $"DiskWatch ({targetDisk.HealthPercent}%)\n";
        foreach (var d in disks.Take(3))
        {
            string line = $"{d.Name}: {d.HealthPercent}% ({d.Temperature})\n";
            if ((tooltip + line).Length <= 120) tooltip += line;
        }
        _icon.Text = tooltip.TrimEnd();
    }

    private void RenderPercentageIcon(int healthPercent, string hexColor)
    {
        const int size = 32;
        using var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        Color circleColor = ColorTranslator.FromHtml(hexColor);

        // Dark background circle
        using (var bgBrush = new SolidBrush(Color.FromArgb(230, 20, 26, 36)))
        {
            g.FillEllipse(bgBrush, 0, 0, size, size);
        }

        // Glowing colored ring outline
        using (var ringPen = new Pen(circleColor, 3))
        {
            g.DrawEllipse(ringPen, 1, 1, size - 3, size - 3);
        }

        // Percentage text
        string text = healthPercent.ToString();
        using var font = new Font("Segoe UI", healthPercent == 100 ? 11f : 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(Color.White);

        var textSize = g.MeasureString(text, font);
        float x = (size - textSize.Width) / 2f;
        float y = (size - textSize.Height) / 2f;

        g.DrawString(text, font, textBrush, x, y);

        IntPtr hIcon = bitmap.GetHicon();
        Icon icon = Icon.FromHandle(hIcon);

        _icon.Icon = icon;

        if (_currentIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_currentIconHandle);
        }
        _currentIconHandle = hIcon;
    }

    public void SetVisible(bool visible) => _icon.Visible = visible;

    public void Dispose()
    {
        _icon.Dispose();
        if (_currentIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_currentIconHandle);
            _currentIconHandle = IntPtr.Zero;
        }
    }
}
