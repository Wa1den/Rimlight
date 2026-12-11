using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rimlight.Text;

namespace Rimlight;

/// <summary>
/// The release notes and the install button. Closes with DialogResult true once the new
/// file is downloaded and checked; swapping it in and restarting is left to the main
/// window, which owns the port and the settings that have to be let go first.
/// </summary>
sealed class UpdateWindow : Window
{
    readonly Release _release;
    readonly Version _current;
    readonly TextBlock _status;
    readonly ProgressBar _progress;
    readonly Button _install;
    CancellationTokenSource? _download;

    public UpdateWindow(Window owner, Release release, Version current, string? lastError)
    {
        _release = release;
        _current = current;

        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Width = 560;
        Title = string.Format(Loc.T("update.title"), release.Version.ToString(3));
        Icon = owner.Icon;

        var root = new DockPanel { Margin = new Thickness(20, 16, 20, 20) };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        _install = new Button { Content = Loc.T("update.install"), Padding = new Thickness(14, 6, 14, 6) };
        if (TryFindResource("AccentButtonStyle") is Style accent) _install.Style = accent;
        _install.Click += async (_, _) => await InstallAsync();

        var github = new Button
        {
            Content = Loc.T("update.open"),
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(8, 0, 0, 0)
        };
        github.Click += (_, _) => MainWindow.OpenUrl(release.Page);

        // Esc закрывает окно и прерывает скачивание
        var close = new Button
        {
            Content = Loc.T("update.close"),
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(8, 0, 0, 0),
            IsCancel = true
        };

        buttons.Children.Add(_install);
        buttons.Children.Add(github);
        buttons.Children.Add(close);

        _status = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0),
            Visibility = Visibility.Collapsed
        };
        _status.SetResourceReference(TextBlock.ForegroundProperty, "FgDim");
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_status);

        _progress = new ProgressBar { Height = 4, Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
        DockPanel.SetDock(_progress, Dock.Bottom);
        root.Children.Add(_progress);

        var notes = new TextBlock
        {
            Text = release.Notes.Length > 0 ? release.Notes : Loc.T("update.nonotes"),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        };
        notes.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
        root.Children.Add(new ScrollViewer
        {
            Content = notes,
            MaxHeight = 380,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            // полоса прокрутки Fluent ложится поверх текста
            Padding = new Thickness(0, 0, 14, 0)
        });

        Content = root;

        // Причина, по которой установить нельзя, выводится сразу: кнопки тогда нет, и без
        // пояснения непонятно, куда она делась.
        string? whyNot = Updater.WhyNot(release);
        if (whyNot != null)
        {
            _install.Visibility = Visibility.Collapsed;
            Say(whyNot);
        }
        else if (lastError != null)
        {
            Say(lastError, warn: true);
        }

        Closing += (_, _) => _download?.Cancel();
    }

    void Say(string text, bool warn = false)
    {
        _status.Text = text;
        _status.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Warn" : "FgDim");
        _status.Visibility = Visibility.Visible;
    }

    async System.Threading.Tasks.Task InstallAsync()
    {
        _install.IsEnabled = false;
        _progress.Value = 0;
        _progress.Maximum = 1;
        _progress.Visibility = Visibility.Visible;
        Say(string.Format(Loc.T("update.downloading"), 0.0, _release.Size / 1048576.0));

        _download = new CancellationTokenSource();
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            if (p.Total > 0) _progress.Value = (double)p.Done / p.Total;
            Say(string.Format(Loc.T("update.downloading"), p.Done / 1048576.0, Math.Max(p.Total, p.Done) / 1048576.0));
        });

        string? error = await Updater.DownloadAsync(_release, _current, progress, _download.Token);

        // окно закрыли во время скачивания: файл уже удалён, сообщать некому
        if (_download.IsCancellationRequested) return;

        if (error != null)
        {
            _progress.Visibility = Visibility.Collapsed;
            _install.IsEnabled = true;
            Say(error, warn: true);
            return;
        }

        Say(string.Format(Loc.T("update.restarting"), _release.Version.ToString(3)));
        DialogResult = true;
    }
}
