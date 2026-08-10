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

        // Render ultra-readable high contrast percentage icon
        RenderHighContrastTrayIcon(targetDisk.HealthPercent);

        // Hover ToolTip
        string tooltip = $"DiskWatch ({targetDisk.HealthPercent}%)\n";
        foreach (var d in disks.Take(3))
        {
            string line = $"{d.Name}: {d.HealthPercent}% ({d.Temperature})\n";
            if ((tooltip + line).Length <= 120) tooltip += line;
        }
        _icon.Text = tooltip.TrimEnd();
    }

    private void RenderHighContrastTrayIcon(int healthPercent)
    {
        const int size = 32;
        using var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        Color bgColor;
        Color textColor;

        if (healthPercent >= 90)
        {
            bgColor = Color.FromArgb(255, 0, 230, 118);  // Bright Green
            textColor = Color.Black;                     // High contrast solid black
        }
        else if (healthPercent >= 70)
        {
            bgColor = Color.FromArgb(255, 255, 214, 0);  // Bright Yellow
            textColor = Color.Black;
        }
        else
        {
            bgColor = Color.FromArgb(255, 255, 23, 68);  // Bright Red
            textColor = Color.White;
        }

        // Solid filled rounded rectangle (maximizes drawing area for text)
        using (var bgBrush = new SolidBrush(bgColor))
        {
            g.FillRectangle(bgBrush, 0, 0, size, size);
        }

        // Draw crisp bold text filling the square canvas
        string text = healthPercent.ToString();
        float fontSize = healthPercent >= 100 ? 15f : 18f;

        Font font;
        try
        {
            font = new Font("Impact", fontSize, FontStyle.Regular, GraphicsUnit.Pixel);
        }
        catch
        {
            font = new Font("Arial Black", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        }

        using (font)
        using (var textBrush = new SolidBrush(textColor))
        {
            var textSize = g.MeasureString(text, font);
            float x = (size - textSize.Width) / 2f;
            float y = (size - textSize.Height) / 2f;

            g.DrawString(text, font, textBrush, x, y);
        }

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
