using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
namespace OfflineP2PShare;
public partial class MainWindow : Window
{
    private readonly TransferService _service = new();
    private readonly ObservableCollection<PeerInfo> _peers = new();
    private string? _selectedPath;
    private bool _started;

    public MainWindow()
    {
        InitializeComponent();
        PeersList.ItemsSource = _peers;
        DeviceNameText.Text = $"Device: {Environment.MachineName}";
        ReceiveFolderText.Text = TransferService.ReceiveFolder;
        _service.StatusChanged += s => Dispatcher.UIThread.Post(() => StatusBadge.Text = s);
        _service.ProgressChanged += p => Dispatcher.UIThread.Post(() =>
        {
            TransferProgress.Value = p.Percent;
            ProgressText.Text = $"{p.Direction}: {TransferService.FormatBytes(p.Bytes)} / {TransferService.FormatBytes(p.Total)} ({p.Percent:0.0}%)";
            SpeedText.Text = $"{p.MegabytesPerSecond:0.00} MB/s";
        });
        _service.PeerDiscovered += peer => Dispatcher.UIThread.Post(() =>
        {
            var old = _peers.FirstOrDefault(p => p.Ip == peer.Ip);
            if (old == null) _peers.Add(peer); else old.Name = peer.Name;
        });
        _service.IncomingFileRequested += request => Dispatcher.UIThread.Post(async () =>
        {
            bool accepted = await ShowIncomingDialogAsync(request);
            request.Decision.TrySetResult(accepted);
        });
        Opened += async (_, _) => await StartServicesAsync();
        ChooseFileButton.Click += async (_, _) => await ChooseFileAsync();
        SendButton.Click += async (_, _) => await SendSelectedFileAsync();
        DiscoverButton.Click += async (_, _) => await RefreshPeersAsync();
        RefreshButton.Click += async (_, _) => await RefreshPeersAsync();
        PeersList.SelectionChanged += (_, _) => { if (PeersList.SelectedItem is PeerInfo p) { IpTextBox.Text = p.Ip; UpdateSendButton(); } };
        IpTextBox.TextChanged += (_, _) => UpdateSendButton();
        OpenFolderButton.Click += (_, _) => OpenReceiveFolder();
        Closing += (_, _) => _service.Stop();
    }

    private async Task StartServicesAsync()
    {
        if (_started) return;
        _started = true;
        try { await _service.StartAsync(); StatusBadge.Text = "Listening for transfers"; await RefreshPeersAsync(); }
        catch (Exception ex) { await ShowMessageAsync("Could not start receiver", ex.Message); }
    }

    private async Task ChooseFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose a file to send", AllowMultiple = false });
        if (files.Count == 0) return;
        _selectedPath = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(_selectedPath)) { await ShowMessageAsync("Unsupported file", "Please choose a local file."); _selectedPath = null; return; }
        var info = new FileInfo(_selectedPath);
        SelectedFileText.Text = info.Name;
        SelectedFileSizeText.Text = $"{TransferService.FormatBytes(info.Length)} · Ready to send";
        UpdateSendButton();
    }

    private async Task SendSelectedFileAsync()
    {
        if (string.IsNullOrWhiteSpace(_selectedPath)) { await ShowMessageAsync("Choose a file", "Select a file before sending."); return; }
        if (!IPAddress.TryParse(IpTextBox.Text?.Trim(), out _)) { await ShowMessageAsync("Invalid IP address", "Enter the receiver's IP address."); return; }
        SetBusy(true);
        try { await _service.SendFileAsync(IpTextBox.Text!.Trim(), _selectedPath); }
        catch (Exception ex) { await ShowMessageAsync("Transfer failed", ex.Message); }
        finally { SetBusy(false); }
    }

    private async Task RefreshPeersAsync()
    {
        DiscoverButton.IsEnabled = RefreshButton.IsEnabled = false;
        StatusBadge.Text = "Searching…";
        try { await _service.DiscoverAsync(TimeSpan.FromSeconds(3)); StatusBadge.Text = $"Found {_peers.Count} device(s)"; }
        catch (Exception ex) { StatusBadge.Text = "Discovery unavailable"; await ShowMessageAsync("Discovery failed", ex.Message); }
        finally { DiscoverButton.IsEnabled = RefreshButton.IsEnabled = true; }
    }

    private async Task<bool> ShowIncomingDialogAsync(IncomingFileRequest request)
    {
        var dialog = new Window { Title = "Incoming file request", Width = 470, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#191F2B")), Padding = new Thickness(24) };
        var title = new TextBlock { Text = "Incoming file", FontSize = 23, FontWeight = Avalonia.Media.FontWeight.Bold };
        var details = new TextBlock { Text = $"{request.SenderName} ({request.RemoteAddress}) wants to send:\n\n{request.FileName}\n{TransferService.FormatBytes(request.Length)}\n\nAccept this file?", TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 22) };
        var accept = new Button { Content = "Accept file", Background = Avalonia.Media.Brushes.SeaGreen, Foreground = Avalonia.Media.Brushes.White, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var reject = new Button { Content = "Reject", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        Grid.SetColumn(reject, 1); buttons.Children.Add(accept); buttons.Children.Add(reject);
        var stack = new StackPanel { Spacing = 8 }; stack.Children.Add(title); stack.Children.Add(details); stack.Children.Add(buttons); dialog.Content = stack;
        bool result = false; accept.Click += (_, _) => { result = true; dialog.Close(); }; reject.Click += (_, _) => { result = false; dialog.Close(); };
        await dialog.ShowDialog(this);
        return result;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new Window { Title = title, Width = 450, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Padding = new Thickness(22) };
        var text = new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var ok = new Button { Content = "OK", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var stack = new StackPanel { Spacing = 16 }; stack.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = Avalonia.Media.FontWeight.Bold }); stack.Children.Add(text); stack.Children.Add(ok);
        ok.Click += (_, _) => dialog.Close(); dialog.Content = stack; await dialog.ShowDialog(this);
    }

    private void UpdateSendButton() => SendButton.IsEnabled = !string.IsNullOrWhiteSpace(_selectedPath) && !string.IsNullOrWhiteSpace(IpTextBox.Text);
    private void SetBusy(bool busy) { SendButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(_selectedPath) && !string.IsNullOrWhiteSpace(IpTextBox.Text); ChooseFileButton.IsEnabled = !busy; IpTextBox.IsEnabled = !busy; DiscoverButton.IsEnabled = RefreshButton.IsEnabled = !busy; if (busy) { TransferProgress.Value = 0; ProgressText.Text = "Preparing transfer…"; SpeedText.Text = "Calculating SHA-256"; } }
    private void OpenReceiveFolder()
    {
        Directory.CreateDirectory(TransferService.ReceiveFolder);
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo("explorer.exe", TransferService.ReceiveFolder) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) Process.Start(new ProcessStartInfo("open", TransferService.ReceiveFolder) { UseShellExecute = false });
            else Process.Start(new ProcessStartInfo("xdg-open", TransferService.ReceiveFolder) { UseShellExecute = false });
        }
        catch (Exception ex) { _ = ShowMessageAsync("Could not open folder", ex.Message); }
    }
}

public sealed class PeerInfo
{
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public override string ToString() => $"{Name} — {Ip}";
}
